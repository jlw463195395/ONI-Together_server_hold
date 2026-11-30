using System.Collections.Generic;
using System.Linq;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Rockets;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// Host-authoritative rocket assembly. The module side screens call LaunchPad.AddBaseModule and ReorderableBuilding
	/// AddModule / ConvertModule / RemoveModule / SwapWithAbove / SwapWithBelow directly (no BuildTool, so no BuildPacket):
	/// before this, a client's click built a local construction site and a local Clustercraft the host never knew about,
	/// and the host's clicks never reached clients. Now a client's call becomes a request, the host runs the game's own
	/// method, and every client (the requester too) replays what the host did with the host's instant-build choice, then
	/// takes the host's NetIds for the craft and the new module and the host's random rocket name.
	/// </summary>
	internal static class RocketAssemblySync
	{
		/// <summary>Client: replaying a host op or creating a host-announced world; the redirect prefixes let the call through.</summary>
		internal static int HostDirected;

		/// <summary>Host: running a client's request (the active-world placement rule is lifted, see <see cref="AnyWorldPlacement"/>).</summary>
		internal static int ServingRequest;

		/// <summary>Client: deconstruction refunds belong to the host while a Convert is replayed.</summary>
		internal static int NoRefunds;

		private static RocketModuleOp _serving;
		private static bool _servingAnswered;
		private static int _nextRequestId;

		/// <summary>Host: modules a rocket op destroys (instance id, time); the generic cell+layer destroy packets skip them,
		/// because the module above has moved into the cell by the time they would arrive.</summary>
		private static readonly Dictionary<int, float> OwnedDestroys = new Dictionary<int, float>();

		internal static int RequestsSent, RequestsServed, RequestsRefused, RefusalsReceived, OpsBroadcast, OpsApplied, OpsFailed, NetIdFixes, SiteLinks;
		internal static string LastRefusal = string.Empty, LastFailure = string.Empty;

		/// <summary>A client's own side-screen call: send it to the host instead of running it.</summary>
		internal static bool ClientMustRedirect => MultiplayerSession.IsClient && HostDirected == 0 && RocketSyncSwitch.On;

		/// <summary>
		/// BuildingDef.TryPlace (the 4-argument overload these calls use) only places in the world the local player is
		/// looking at. The host runs other players' requests and clients replay the host's ops whatever they look at.
		/// </summary>
		internal static bool AnyWorldPlacement => HostDirected > 0 || ServingRequest > 0;

		internal static string Describe() =>
			$"ops sent={RequestsSent} served={RequestsServed} refused={RequestsRefused}/{RefusalsReceived} broadcast={OpsBroadcast} applied={OpsApplied} failed={OpsFailed} netIdFixes={NetIdFixes} siteLinks={SiteLinks}"
			+ (LastFailure.Length > 0 ? $" lastFailure='{LastFailure}'" : string.Empty)
			+ (LastRefusal.Length > 0 ? $" lastRefusal='{LastRefusal}'" : string.Empty);

		/// <summary>Whether the game builds the module complete right away (debug instant build, sandbox) on this machine.</summary>
		internal static bool LocalInstant(RocketOpKind kind)
		{
			if (DebugHandler.InstantBuildMode)
				return true;
			var game = Game.Instance;
			if (game == null || !game.SandboxModeActive)
				return false;
			if (kind == RocketOpKind.AddBase)
				return true; // AddBaseModule ignores the sandbox instant-build toggle
			var menu = SandboxToolParameterMenu.instance;
			return menu != null && menu.settings != null && menu.settings.InstantBuild;
		}

		// --- client: a side-screen call becomes a request ---

		internal static void Request(RocketOpKind kind, GameObject target, BuildingDef def, IList<Tag> materials)
		{
			RocketSyncRunner.Ensure();
			var op = new RocketModuleOp
			{
				Kind = kind,
				Outcome = RocketOpOutcome.Request,
				RequesterId = MultiplayerSession.LocalUserID,
				RequestId = ++_nextRequestId,
				TargetNetId = NetIdOf(target),
				TargetCell = target != null ? Grid.PosToCell(target) : -1,
				Prefab = def != null ? def.PrefabID : string.Empty,
				Materials = Names(materials),
			};
			PacketSender.SendToHost(new RocketModuleOpPacket { Op = op });
			RequestsSent++;
			DebugConsole.Log($"[Rockets] Asked the host: {op.Describe()}");
		}

		internal static void OnPacket(RocketModuleOp op)
		{
			RocketSyncRunner.Ensure();
			if (MultiplayerSession.IsHost)
			{
				if (op.Outcome == RocketOpOutcome.Request)
				{
					if (RocketSyncSwitch.On)
						Serve(op);
					else
						Refuse(op, "rocket sync off");
				}
				return;
			}
			if (op.Outcome == RocketOpOutcome.Refused)
			{
				if (op.RequesterId == MultiplayerSession.LocalUserID)
				{
					RefusalsReceived++;
					LastRefusal = op.Describe();
					DebugConsole.LogWarning($"[Rockets] The host refused: {op.Describe()}");
				}
				return;
			}
			if (op.Outcome == RocketOpOutcome.Applied && RocketSyncSwitch.On)
				Apply(op);
		}

		// --- host ---

		private static void Serve(RocketModuleOp request)
		{
			string invalid = request.Validate();
			BuildingDef def = null;
			GameObject target = null;
			if (invalid == null)
			{
				target = Resolve(request.Kind, request.TargetNetId, request.TargetCell);
				if (target == null)
					invalid = "target not found on the host";
			}
			if (invalid == null && RocketModuleOp.NeedsPrefab(request.Kind))
			{
				def = Assets.GetBuildingDef(request.Prefab);
				if (def == null || def.BuildingComplete == null || def.BuildingComplete.GetComponent<RocketModuleCluster>() == null)
					invalid = $"'{request.Prefab}' is not a rocket module";
			}
			if (invalid != null)
			{
				Refuse(request, invalid);
				return;
			}

			RequestsServed++;
			_serving = request;
			_servingAnswered = false;
			ServingRequest++;
			try
			{
				Invoke(request.Kind, target, def, Tags(request.Materials, def), selectOnComplete: false);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[Rockets] Host failed {request.Describe()}: {ex}");
				if (!_servingAnswered)
					Refuse(request, "host error: " + ex.Message);
			}
			finally
			{
				ServingRequest--;
				if (!_servingAnswered)
					Refuse(request, "the game did not do it");
				_serving = null;
			}
		}

		private static void Refuse(RocketModuleOp request, string reason)
		{
			_servingAnswered = true;
			RequestsRefused++;
			var answer = new RocketModuleOp
			{
				Kind = request.Kind,
				Outcome = RocketOpOutcome.Refused,
				RequesterId = request.RequesterId,
				RequestId = request.RequestId,
				TargetNetId = request.TargetNetId,
				TargetCell = request.TargetCell,
				Prefab = request.Prefab,
				Materials = request.Materials,
				Reason = reason,
			};
			LastRefusal = answer.Describe();
			DebugConsole.LogWarning($"[Rockets] Refused: {answer.Describe()}");
			PacketSender.SendToPlayer(request.RequesterId, new RocketModuleOpPacket { Op = answer });
		}

		/// <summary>Host, after the game's method ran (own click or a served request): everyone replays it.</summary>
		internal static void OnHostApplied(RocketOpKind kind, int targetNetId, int targetCell, GameObject target, BuildingDef def, IList<Tag> materials, GameObject result, bool instantBefore)
		{
			if (!MultiplayerSession.IsHostInSession || !RocketSyncSwitch.On)
				return;
			bool deferredBuild = kind == RocketOpKind.Convert && instantBefore; // instant Convert builds once the old interior is gone
			if (RocketModuleOp.NeedsPrefab(kind) && result == null && !deferredBuild)
				return; // the game placed nothing; a served request is refused in Serve
			// A Harmony postfix of the host player's side-screen click: a throw here is ONI's crash dialog on the host.
			try
			{
				Broadcast(kind, targetNetId, targetCell, target, def, materials, result, instantBefore);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[Rockets] Host op {kind} on {targetNetId}@{targetCell} not broadcast: {ex}");
			}
		}

		private static void Broadcast(RocketOpKind kind, int targetNetId, int targetCell, GameObject target, BuildingDef def, IList<Tag> materials, GameObject result, bool instantBefore)
		{
			RocketSyncRunner.Ensure();
			var craft = CraftOf(result) ?? CraftOf(target);
			var op = new RocketModuleOp
			{
				Kind = kind,
				Outcome = RocketOpOutcome.Applied,
				TargetNetId = targetNetId,
				TargetCell = targetCell,
				Prefab = def != null ? def.PrefabID : string.Empty,
				Materials = Names(materials),
				Instant = result != null ? result.GetComponent<BuildingComplete>() != null : instantBefore,
				CraftNetId = craft != null ? EnsureNetId(craft.gameObject) : 0,
				CraftName = craft != null ? craft.Name : string.Empty,
				ResultNetId = result != null ? EnsureNetId(result) : 0,
				ResultCell = result != null ? Grid.PosToCell(result) : -1,
			};
			if (_serving != null)
			{
				op.RequesterId = _serving.RequesterId;
				op.RequestId = _serving.RequestId;
				_servingAnswered = true;
			}
			PacketSender.SendToAllClients(new RocketModuleOpPacket { Op = op });
			OpsBroadcast++;
			DebugConsole.Log($"[Rockets] Host applied: {op.Describe()}");
			RocketCraftStateSync.MarkDirty(craft);
		}

		/// <summary>Host: the op about to run destroys this module; its destruction reaches clients through the op replay.</summary>
		internal static void OwnDestruction(GameObject module)
		{
			if (module == null || !MultiplayerSession.IsHostInSession || !RocketSyncSwitch.On)
				return; // rocket sync off: no op replay, so the generic destroy packets carry the removal again
			OwnedDestroys[module.GetInstanceID()] = Time.unscaledTime;
		}

		/// <summary>Host: the generic DeconstructCompletePacket senders skip modules a rocket op destroys.</summary>
		internal static bool OwnsDestruction(GameObject go)
		{
			return go != null && OwnedDestroys.Count > 0 && OwnedDestroys.ContainsKey(go.GetInstanceID());
		}

		internal static void PruneOwnedDestroys()
		{
			if (OwnedDestroys.Count == 0)
				return;
			float now = Time.unscaledTime;
			foreach (var key in OwnedDestroys.Where(e => now - e.Value > 10f).Select(e => e.Key).ToList())
				OwnedDestroys.Remove(key);
		}

		// --- client: replay ---

		private static void Apply(RocketModuleOp op)
		{
			var target = Resolve(op.Kind, op.TargetNetId, op.TargetCell);
			if (target == null)
			{
				Fail(op, "target not found");
				return;
			}
			BuildingDef def = null;
			if (RocketModuleOp.NeedsPrefab(op.Kind))
			{
				def = Assets.GetBuildingDef(op.Prefab);
				if (def == null)
				{
					Fail(op, "unknown module");
					return;
				}
			}
			var craftBefore = CraftOf(target);
			GameObject result = null;
			bool savedInstant = DebugHandler.InstantBuildMode;
			HostDirected++;
			try
			{
				DebugHandler.InstantBuildMode = op.Instant;
				if (op.Kind == RocketOpKind.Remove)
				{
					RemoveWithoutRefund(target);
				}
				else
				{
					NoRefunds++;
					try { result = Invoke(op.Kind, target, def, Tags(op.Materials, def), selectOnComplete: false); }
					finally { NoRefunds--; }
				}
			}
			catch (System.Exception ex)
			{
				Fail(op, ex.Message);
				DebugConsole.LogError($"[Rockets] Replay failed {op.Describe()}: {ex}");
				return;
			}
			finally
			{
				DebugHandler.InstantBuildMode = savedInstant;
				HostDirected--;
			}

			bool deferredBuild = op.Kind == RocketOpKind.Convert && op.Instant;
			if (RocketModuleOp.NeedsPrefab(op.Kind) && result == null && !deferredBuild)
			{
				Fail(op, "the game did not place the module here");
				return;
			}
			if (result != null && op.Instant != (result.GetComponent<BuildingComplete>() != null))
				Fail(op, op.Instant ? "built a site where the host built the module" : "built the module where the host placed a site (sandbox instant build on?)");
			if (result != null)
				TakeNetId(result, op.ResultNetId);
			var craft = CraftOf(result) ?? craftBefore ?? CraftOf(target);
			if (craft != null)
			{
				TakeNetId(craft.gameObject, op.CraftNetId);
				if (op.Kind == RocketOpKind.AddBase && !string.IsNullOrEmpty(op.CraftName) && craft.Name != op.CraftName)
					craft.SetRocketName(op.CraftName);
			}
			OpsApplied++;
			DebugConsole.Log($"[Rockets] Replayed: {op.Describe()}");
		}

		private static void Fail(RocketModuleOp op, string reason)
		{
			OpsFailed++;
			LastFailure = $"{op.Kind} {op.Prefab} @{op.TargetCell}: {reason}";
			DebugConsole.LogWarning($"[Rockets] Could not replay {op.Describe()}: {reason}");
		}

		/// <summary>
		/// The game's RemoveModule minus its deconstruction refund: a complete module goes through Deconstructable.CompleteWork,
		/// which drops the materials again here (the host's drops reach clients as loose items). Same order as the game: the
		/// module goes, its area is unmarked, the modules above move down by its height.
		/// </summary>
		private static void RemoveWithoutRefund(GameObject module)
		{
			var building = module.GetComponent<Building>();
			var attach = module.GetComponent<BuildingAttachPoint>();
			AttachableBuilding above = attach != null && attach.points != null && attach.points.Length > 0 ? attach.points[0].attachedBuilding : null;
			int height = building != null && building.Def != null ? building.Def.HeightInCells : 0;
			module.DeleteObject();
			if (building != null && building.Def != null)
				building.Def.UnmarkArea(Grid.PosToCell(module), building.Orientation, building.Def.ObjectLayer, module);
			var reorderable = above != null ? above.GetComponent<ReorderableBuilding>() : null;
			if (reorderable != null && height > 0)
				reorderable.MoveVertical(-height);
		}

		/// <summary>The game's own method for the op (what the side screens call).</summary>
		internal static GameObject Invoke(RocketOpKind kind, GameObject target, BuildingDef def, IList<Tag> materials, bool selectOnComplete)
		{
			switch (kind)
			{
				case RocketOpKind.AddBase:
					return target.GetComponent<LaunchPad>().AddBaseModule(def, materials);
				case RocketOpKind.Add:
					return target.GetComponent<ReorderableBuilding>().AddModule(def, materials);
				case RocketOpKind.Convert:
					return target.GetComponent<ReorderableBuilding>().ConvertModule(def, materials);
				case RocketOpKind.Remove:
					target.GetComponent<ReorderableBuilding>().RemoveModule();
					return null;
				case RocketOpKind.SwapUp:
					target.GetComponent<ReorderableBuilding>().SwapWithAbove(selectOnComplete);
					return null;
				case RocketOpKind.SwapDown:
					target.GetComponent<ReorderableBuilding>().SwapWithBelow(selectOnComplete);
					return null;
				default:
					return null;
			}
		}

		// --- client: a habitat finished by the host's BuildCompletePacket ---

		/// <summary>The construction site at a BuildCompletePacket's cell when it is a rocket module's (null otherwise).</summary>
		internal static Constructable SiteOf(GameObject existing)
		{
			if (existing == null || existing.GetComponent<RocketModuleCluster>() == null)
				return null;
			return existing.GetComponent<Constructable>();
		}

		/// <summary>
		/// Constructable.FinishConstruction tells the new building which site it replaces (GameHashes.NewConstruction); a
		/// rocket module joins the site's craft that way, the base module only that way (nothing below it has a craft).
		/// The client builds finished buildings through BuildingDef.Build, so it sends the same event.
		/// </summary>
		internal static void AfterClientBuild(GameObject built, Constructable site)
		{
			if (built == null || site == null || MultiplayerSession.IsHost)
				return;
			var module = built.GetComponent<RocketModuleCluster>();
			var siteModule = site.GetComponent<RocketModuleCluster>();
			if (module == null || siteModule == null || siteModule.CraftInterface == null || module.CraftInterface != null)
				return;
			built.Trigger((int)GameHashes.NewConstruction, site);
			SiteLinks++;
		}

		// --- helpers ---

		internal static GameObject Resolve(RocketOpKind kind, int netId, int cell)
		{
			bool pad = kind == RocketOpKind.AddBase;
			if (netId != 0 && NetworkIdentityRegistry.TryGetGameObject(netId, out var go) && go != null && Fits(go, pad))
				return go;
			if (Grid.IsValidCell(cell))
			{
				var at = Grid.Objects[cell, (int)ObjectLayer.Building];
				if (at != null && Fits(at, pad))
					return at;
			}
			return null;
		}

		private static bool Fits(GameObject go, bool pad) =>
			pad ? go.GetComponent<LaunchPad>() != null : go.GetComponent<ReorderableBuilding>() != null;

		internal static Clustercraft CraftOf(GameObject go)
		{
			if (go == null)
				return null;
			var pad = go.GetComponent<LaunchPad>();
			if (pad != null)
			{
				var landed = pad.LandedRocket;
				return landed != null ? CraftOf(landed.gameObject) : null;
			}
			var module = go.GetComponent<RocketModuleCluster>();
			if (module == null || module.CraftInterface == null)
				return null;
			return module.CraftInterface.GetComponent<Clustercraft>();
		}

		internal static int NetIdOf(GameObject go)
		{
			if (go == null)
				return 0;
			var identity = go.GetComponent<NetworkIdentity>();
			return identity != null ? identity.NetId : 0;
		}

		internal static int EnsureNetId(GameObject go)
		{
			if (go == null)
				return 0;
			var identity = go.AddOrGet<NetworkIdentity>();
			if (identity.NetId == 0)
				identity.RegisterIdentity();
			return identity.NetId;
		}

		/// <summary>Client: the object takes the host's NetId (no-op when it has it already).</summary>
		internal static bool TakeNetId(GameObject go, int hostNetId)
		{
			if (go == null || hostNetId == 0)
				return false;
			var identity = go.AddOrGet<NetworkIdentity>();
			if (identity.NetId == hostNetId)
				return false;
			identity.OverrideNetId(hostNetId);
			NetIdFixes++;
			return true;
		}

		private static List<string> Names(IList<Tag> materials)
		{
			var names = new List<string>();
			if (materials == null)
				return names;
			foreach (var tag in materials)
				if (tag.IsValid && names.Count < RocketModuleOp.MaxMaterials)
					names.Add(tag.Name);
			return names;
		}

		/// <summary>The op's materials as tags; the module's default materials when they do not fit its recipe.</summary>
		internal static IList<Tag> Tags(List<string> names, BuildingDef def)
		{
			var tags = new List<Tag>();
			if (names != null)
				foreach (var name in names)
					if (!string.IsNullOrEmpty(name))
						tags.Add(new Tag(name));
			if (def == null)
				return tags;
			int needed = def.CraftRecipe != null && def.CraftRecipe.Ingredients != null ? def.CraftRecipe.Ingredients.Count : tags.Count;
			if (tags.Count == needed && tags.All(t => ElementLoader.GetElement(t) != null || Assets.TryGetPrefab(t) != null))
				return tags;
			var defaults = def.DefaultElements();
			return defaults != null ? new List<Tag>(defaults) : tags;
		}
	}
}
