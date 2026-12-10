using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Rockets;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// Rocket interior worlds are created by the host only. ClustercraftExteriorDoor.OnSpawn calls
	/// ClusterManager.CreateRocketInteriorWorld, which takes the lowest unused world id and the first free grid area
	/// (BestFit over the live worlds and the interiors still being freed) and stamps the interior template there. Both
	/// depend on what each machine created or freed so far, so a client creating its own interior could get another id or
	/// offset than the host, and then cell sync, interest groups and duplicant positions all point at different worlds.
	/// The host announces every interior it creates (id, offset, size, template, craft); a client's door waits for that
	/// announcement (or finds it already here) and the client creates exactly that world, forcing the game's id and area
	/// pick. Destruction stays the game's (the module's door cleans up) on both sides, but a client skips the parts that
	/// spawn things (refunds, space pods, debris): the host's results reach it as entities.
	/// </summary>
	internal static class RocketInteriorSync
	{
		/// <summary>The door whose OnSpawn is running (CreateRocketInteriorWorld is not told which door asks).</summary>
		internal static ClustercraftExteriorDoor CurrentDoor;

		/// <summary>Client: the host's spec while the game creates the world (GetNextWorldId and BestFit return it).</summary>
		internal static InteriorWorldSpec? Forced;
		private static bool _forcedInPlace;

		private sealed class PendingWorld
		{
			public RocketInteriorWorldPacket Announcement;
			public int Attempts;
			public float NextTry;
		}

		private sealed class DeferredDoor
		{
			public ClustercraftExteriorDoor Door;
			public GameObject Craft;
			public string Template;
			public System.Action Callback;
		}

		private sealed class RemovalCheck
		{
			public RocketInteriorWorldPacket Announcement;
			public float When;
		}

		private static readonly List<PendingWorld> Pending = new List<PendingWorld>();
		private static readonly List<DeferredDoor> Deferred = new List<DeferredDoor>();
		private static readonly List<RemovalCheck> RemovalChecks = new List<RemovalCheck>();
		private static readonly Dictionary<int, float> LastCreated = new Dictionary<int, float>();

		internal static int Announced, Received, Created, CreatedInPlace, AlreadyPresent, Deferrals, Conflicts, Rejected, GaveUp, Mismatched, DestroyAnnounced, DestroyFallbacks, Orphans, DoorGuards, SkippedSpawns, DoorDedupes;
		internal static string LastProblem = string.Empty;

		internal static int PendingCount => Pending.Count;
		internal static int DeferredCount => Deferred.Count;

		internal static string Describe() =>
			$"interiors announced={Announced} received={Received} created={Created}+{CreatedInPlace} present={AlreadyPresent} deferred={Deferrals} pending={Pending.Count}/{Deferred.Count} conflicts={Conflicts} rejected={Rejected} gaveUp={GaveUp} mismatched={Mismatched} destroyAnnounced={DestroyAnnounced} destroyFallbacks={DestroyFallbacks} orphans={Orphans} doorGuards={DoorGuards} skippedSpawns={SkippedSpawns} doorDedupes={DoorDedupes}"
			+ (LastProblem.Length > 0 ? $" lastProblem='{LastProblem}'" : string.Empty);

		/// <summary>Session over or the game unloaded: nothing pending survives into the next one.</summary>
		internal static void Reset()
		{
			Pending.Clear();
			Deferred.Clear();
			RemovalChecks.Clear();
			LastCreated.Clear();
			Forced = null;
			_forcedInPlace = false;
			CurrentDoor = null;
		}

		internal static InteriorWorldSpec SpecOf(WorldContainer world, string template) => new InteriorWorldSpec
		{
			WorldId = world.id,
			OffsetX = world.WorldOffset.x,
			OffsetY = world.WorldOffset.y,
			Width = world.WorldSize.x,
			Height = world.WorldSize.y,
			Template = template ?? string.Empty,
		};

		// --- host ---

		internal static void OnHostCreated(GameObject craftGo, string template, WorldContainer world)
		{
			if (!MultiplayerSession.IsHostInSession || world == null || craftGo == null)
				return;
			RocketSyncRunner.Ensure();
			var packet = new RocketInteriorWorldPacket
			{
				Created = true,
				CraftNetId = RocketAssemblySync.EnsureNetId(craftGo),
				DoorCell = CurrentDoor != null ? Grid.PosToCell(CurrentDoor) : -1,
				Spec = SpecOf(world, template),
			};
			PacketSender.SendToAllClients(packet);
			Announced++;
			DebugConsole.Log($"[Rockets] Host created interior {packet.Spec} for craft {packet.CraftNetId} (door cell {packet.DoorCell})");
			RocketCraftStateSync.MarkDirty(craftGo.GetComponent<Clustercraft>());
		}

		internal static void OnHostDestroying(int worldId, ClustercraftExteriorDoor door)
		{
			if (!MultiplayerSession.IsHostInSession || App.IsExiting || Game.IsQuitting() || GameServerHardSync.IsHardSyncInProgress)
				return;
			var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
			if (world == null || !world.IsModuleInterior)
				return;
			var craft = door != null ? RocketAssemblySync.CraftOf(door.gameObject) : null;
			PacketSender.SendToAllClients(new RocketInteriorWorldPacket
			{
				Created = false,
				CraftNetId = craft != null ? RocketAssemblySync.EnsureNetId(craft.gameObject) : 0,
				DoorCell = door != null ? Grid.PosToCell(door) : -1,
				Spec = SpecOf(world, door != null ? door.interiorTemplateName : string.Empty),
			});
			DestroyAnnounced++;
			DebugConsole.Log($"[Rockets] Host destroys interior w{worldId}");
		}

		// --- client: CreateRocketInteriorWorld ---

		/// <summary>Prefix of CreateRocketInteriorWorld. False: a client's door waits for the host's announcement.</summary>
		internal static bool MayCreate(GameObject craftGo, string template, System.Action callback)
		{
			if (InteriorPlanner.MayCreateLocally(MultiplayerSession.IsClient, Forced.HasValue))
				return true;
			RocketSyncRunner.Ensure();
			var door = CurrentDoor;
			var pending = FindPendingFor(craftGo, door);
			if (pending != null && InteriorPlanner.Decide(Facts(pending.Announcement.Spec, door, craftGo)) == InteriorAction.Create)
			{
				// The announcement came first: create it right here, inside the door's own OnSpawn, which then keeps the id.
				Pending.Remove(pending);
				Forced = pending.Announcement.Spec;
				_forcedInPlace = true;
				return true;
			}
			Deferred.Add(new DeferredDoor { Door = door, Craft = craftGo, Template = template, Callback = callback });
			Deferrals++;
			DebugConsole.Log($"[Rockets] Interior for craft {RocketAssemblySync.NetIdOf(craftGo)} waits for the host's announcement");
			return false;
		}

		/// <summary>Postfix of CreateRocketInteriorWorld.</summary>
		internal static void AfterCreate(GameObject craftGo, string template, WorldContainer result)
		{
			if (MultiplayerSession.IsHost)
			{
				OnHostCreated(craftGo, template, result);
				return;
			}
			if (!_forcedInPlace)
				return;
			var spec = Forced.Value;
			_forcedInPlace = false;
			Forced = null;
			Finish(result, spec, inPlace: true);
		}

		internal static void AbortForcedInPlace()
		{
			if (!_forcedInPlace)
				return;
			_forcedInPlace = false;
			Forced = null;
			Problem("the game threw while creating the host's interior in the door's spawn");
		}

		internal static void OnAnnouncement(RocketInteriorWorldPacket packet)
		{
			RocketSyncRunner.Ensure();
			if (!packet.Created)
			{
				RemovalChecks.Add(new RemovalCheck { Announcement = packet, When = Time.unscaledTime + 2f });
				return;
			}
			Received++;
			var pending = new PendingWorld { Announcement = packet };
			if (!TryResolve(pending))
				Pending.Add(pending);
		}

		/// <summary>True when the announcement is done with (created, present, or given up).</summary>
		private static bool TryResolve(PendingWorld pending)
		{
			var a = pending.Announcement;
			var deferred = FindDeferred(a);
			ClustercraftExteriorDoor door = deferred != null ? deferred.Door : FindDoor(a);
			GameObject craftGo = deferred != null ? deferred.Craft : CraftObjectOf(door);
			var action = InteriorPlanner.Decide(Facts(a.Spec, door, craftGo));
			switch (action)
			{
				case InteriorAction.Create:
					if (deferred != null)
						Deferred.Remove(deferred);
					CreateNow(a.Spec, door, craftGo, deferred != null ? deferred.Template : door.interiorTemplateName, deferred != null ? deferred.Callback : null);
					return true;
				case InteriorAction.AlreadyPresent:
					if (deferred != null)
						Deferred.Remove(deferred);
					AlreadyPresent++;
					return true;
				case InteriorAction.WaitForDoor:
				case InteriorAction.WaitForSpace:
					pending.Attempts++;
					if (InteriorPlanner.ShouldRetry(action, pending.Attempts))
					{
						pending.NextTry = Time.unscaledTime + InteriorPlanner.RetrySeconds;
						return false;
					}
					GaveUp++;
					Problem($"gave up on {a.Spec} for craft {a.CraftNetId}: {action}");
					return true;
				case InteriorAction.Conflict:
					Conflicts++;
					Problem($"{a.Spec} for craft {a.CraftNetId} conflicts with a world here (door world {(door != null ? door.targetWorldId : -1)})");
					return true;
				default:
					Rejected++;
					Problem($"{a.Spec} does not fit the grid {Grid.WidthInCells}x{Grid.HeightInCells}");
					return true;
			}
		}

		private static void CreateNow(InteriorWorldSpec spec, ClustercraftExteriorDoor door, GameObject craftGo, string template, System.Action callback)
		{
			string use = string.IsNullOrEmpty(spec.Template) ? template : spec.Template;
			if (!string.IsNullOrEmpty(template) && template != use)
				Problem($"template '{template}' here, '{use}' on the host");
			// The game calls this when the template stamp finishes, frames later (a game callback: a throw is ONI's crash
			// dialog). A host op or destroy packet can delete the habitat in between; its door is gone then.
			System.Action pair = () =>
			{
				if (door == null)
				{
					Problem($"door of {spec} gone before its interior was stamped");
					return;
				}
				try
				{
					if (callback != null)
						callback();
					else
						door.PairWithInteriorDoor();
				}
				catch (System.Exception ex)
				{
					Problem($"pairing the doors of {spec} failed: {ex.GetType().Name} {ex.Message}");
				}
			};
			WorldContainer world = null;
			Forced = spec;
			RocketAssemblySync.HostDirected++;
			try
			{
				world = ClusterManager.Instance.CreateRocketInteriorWorld(craftGo, use, pair);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[Rockets] Creating {spec} failed: {ex}");
			}
			finally
			{
				Forced = null;
				RocketAssemblySync.HostDirected--;
			}
			if (world == null)
			{
				Problem($"the game did not create {spec}");
				return;
			}
			door.targetWorldId = world.id;
			Finish(world, spec, inPlace: false);
		}

		private static void Finish(WorldContainer world, InteriorWorldSpec spec, bool inPlace)
		{
			if (world == null)
			{
				Problem($"the game did not create {spec}");
				return;
			}
			if (inPlace) CreatedInPlace++; else Created++;
			LastCreated[world.id] = Time.unscaledTime;
			if (!spec.SameArea(world.id, world.WorldOffset.x, world.WorldOffset.y, world.WorldSize.x, world.WorldSize.y))
			{
				Mismatched++;
				Problem($"created {SpecOf(world, spec.Template)}, host has {spec}");
			}
			DebugConsole.Log($"[Rockets] Created the host's interior {spec}{(inPlace ? " in the door's spawn" : string.Empty)}");
			RocketCraftStateSync.NoteLocalChange();
			InteriorCellResync.Schedule(world.id);
		}

		/// <summary>
		/// Client side of WorldContainer.TransferBuildingMaterials: the interior's buildings go, but nothing is refunded
		/// (the game spawns their materials, drops storage and seeds there; the host's results reach clients as items).
		/// </summary>
		internal static void DeleteBuildingsWithoutRefund(WorldContainer world)
		{
			var doomed = new List<GameObject>();
			foreach (var building in global::Components.BuildingCompletes.Items)
				if (building != null && building.GetMyWorldId() == world.id)
					doomed.Add(building.gameObject);
			foreach (var go in doomed)
				go.DeleteObject();
			SkippedSpawns++;
		}

		/// <summary>Client: ClustercraftExteriorDoor.OnSpawn threw (its module has no craft here); logged instead of crashing.</summary>
		internal static void DoorSpawnFailed(ClustercraftExteriorDoor door, System.Exception ex)
		{
			DoorGuards++;
			Problem($"door at {(door != null ? Grid.PosToCell(door) : -1)} spawned without a craft: {ex.GetType().Name}");
			DebugConsole.LogError($"[Rockets] Exterior door spawn failed on the client (module without craft?): {ex}");
		}

		// --- client: runner ---

		internal static void Tick()
		{
			if (Pending.Count == 0 && RemovalChecks.Count == 0 && Deferred.Count == 0)
				return;
			if (!Utils.IsInGame() || ClusterManager.Instance == null)
				return;
			float now = Time.unscaledTime;
			for (int i = Pending.Count - 1; i >= 0; i--)
			{
				if (i >= Pending.Count || Pending[i].NextTry > now)
					continue;
				var pending = Pending[i];
				if (TryResolve(pending))
					Pending.Remove(pending);
			}
			Deferred.RemoveAll(d => d.Door == null || d.Craft == null);
			for (int i = RemovalChecks.Count - 1; i >= 0; i--)
			{
				if (RemovalChecks[i].When > now)
					continue;
				var check = RemovalChecks[i];
				RemovalChecks.RemoveAt(i);
				CheckRemoved(check);
			}
		}

		/// <summary>
		/// The host destroyed an interior two seconds ago. Normally the client's habitat module went with the host's op or
		/// destroy packet and took the world along; if the world is still here with the same area, its habitat is deleted
		/// the same way (its door's cleanup destroys the world). A newer world with the same id is left alone.
		/// </summary>
		private static void CheckRemoved(RemovalCheck check)
		{
			var spec = check.Announcement.Spec;
			if (LastCreated.TryGetValue(spec.WorldId, out float created) && created > check.When - 2f)
				return;
			var world = ClusterManager.Instance.GetWorld(spec.WorldId);
			if (world == null || !world.IsModuleInterior || !spec.SameArea(world.id, world.WorldOffset.x, world.WorldOffset.y, world.WorldSize.x, world.WorldSize.y))
				return;
			var craft = world.GetComponent<Clustercraft>();
			var passenger = craft != null && craft.ModuleInterface != null ? craft.ModuleInterface.GetPassengerModule() : null;
			if (passenger == null)
			{
				Orphans++;
				// Habitat module already went (e.g. rocket self-destruct) without tearing down the interior world.
				// Prefer a live exterior door if one still points to this world; otherwise clean up the orphaned WorldContainer safely.
				ClustercraftExteriorDoor door = null;
				var allDoors = UnityEngine.Object.FindObjectsByType<ClustercraftExteriorDoor>(UnityEngine.FindObjectsSortMode.None);
				if (allDoors != null)
				{
					for (int i = 0; i < allDoors.Length; i++)
					{
						if (allDoors[i] != null && allDoors[i].targetWorldId == spec.WorldId)
						{
							door = allDoors[i];
							break;
						}
					}
				}

				if (door != null)
				{
					DestroyFallbacks++;
					Problem($"interior {spec} outlived host without habitat; destroying via door");
					ClusterManager.Instance.DestoryRocketInteriorWorld(spec.WorldId, door);
					return;
				}

				DestroyFallbacks++;
				Problem($"interior {spec} is still here without a habitat; tearing down orphaned WorldContainer");
				try
				{
					if (ClusterManager.Instance.activeWorldId == spec.WorldId)
					{
						int fallbackWorldId = world.ParentWorldId != ClusterManager.INVALID_WORLD_IDX && world.ParentWorldId != spec.WorldId
							? world.ParentWorldId
							: ClusterManager.Instance.GetStartWorld().id;
						ClusterManager.Instance.SetActiveWorld(fallbackWorldId);
					}
					Vector2I size = world.WorldSize;
					Vector2I offset = world.WorldOffset;
					WorldInventory inventory = world.GetComponent<WorldInventory>();
					DeleteBuildingsWithoutRefund(world);
					world.CancelChores();
					ClusterManager.Instance.UnregisterWorldContainer(world);
					if (inventory != null && inventory.gameObject != world.gameObject)
						Util.KDestroyGameObject(inventory.gameObject);
					Util.KDestroyGameObject(world.gameObject);
					if (size.x > 0 && size.y > 0)
						Grid.FreeGridSpace(size, offset);
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[Rockets] Orphaned interior teardown for w{spec.WorldId} failed: {ex.Message}");
				}
				return;
			}
			DestroyFallbacks++;
			Problem($"interior {spec} outlived the host's; deleting its habitat here");
			passenger.gameObject.DeleteObject();
		}

		// --- helpers ---

		private static InteriorFacts Facts(InteriorWorldSpec spec, ClustercraftExteriorDoor door, GameObject craftGo)
		{
			var facts = new InteriorFacts
			{
				SpecValid = spec.IsValid,
				FitsGrid = spec.FitsGrid(Grid.WidthInCells, Grid.HeightInCells),
				DoorFound = door != null && craftGo != null,
			};
			if (!facts.DoorFound)
				return facts;
			var cluster = ClusterManager.Instance;
			var craftWorld = craftGo.GetComponent<WorldContainer>();
			bool craftWorldLive = craftWorld != null && cluster.WorldContainers.Contains(craftWorld);
			WorldContainer own = door.targetWorldId >= 0 ? cluster.GetWorld(door.targetWorldId) : (craftWorldLive ? craftWorld : null);
			facts.DoorHasWorld = own != null;
			facts.DoorWorldMatches = own != null && spec.SameArea(own.id, own.WorldOffset.x, own.WorldOffset.y, own.WorldSize.x, own.WorldSize.y);
			if (craftWorld != null && !craftWorldLive)
				facts.OverlapsPendingRemoval = true; // the craft's previous interior is still being freed
			foreach (var world in cluster.WorldContainers)
			{
				if (world == null || world == own)
					continue;
				if (world.id == spec.WorldId)
					facts.IdTakenByOther = true;
				if (InteriorWorldSpec.Overlaps(spec.OffsetX, spec.OffsetY, spec.Width, spec.Height, world.WorldOffset.x, world.WorldOffset.y, world.WorldSize.x, world.WorldSize.y))
					facts.OverlapsLiveWorld = true;
			}
			foreach (var removal in cluster.PendingRocketInteriorDestructions)
				if (InteriorWorldSpec.Overlaps(spec.OffsetX, spec.OffsetY, spec.Width, spec.Height, removal.position.x, removal.position.y, removal.size.x, removal.size.y))
					facts.OverlapsPendingRemoval = true;
			return facts;
		}

		private static PendingWorld FindPendingFor(GameObject craftGo, ClustercraftExteriorDoor door)
		{
			int craftNetId = RocketAssemblySync.NetIdOf(craftGo);
			int doorCell = door != null ? Grid.PosToCell(door) : -1;
			foreach (var pending in Pending)
			{
				var a = pending.Announcement;
				if ((craftNetId != 0 && a.CraftNetId == craftNetId) || (doorCell >= 0 && a.DoorCell == doorCell))
					return pending;
			}
			return null;
		}

		private static DeferredDoor FindDeferred(RocketInteriorWorldPacket a)
		{
			foreach (var deferred in Deferred)
			{
				if (deferred.Door == null || deferred.Craft == null)
					continue;
				if ((a.CraftNetId != 0 && RocketAssemblySync.NetIdOf(deferred.Craft) == a.CraftNetId) || (a.DoorCell >= 0 && Grid.PosToCell(deferred.Door) == a.DoorCell))
					return deferred;
			}
			return null;
		}

		/// <summary>The habitat door of the announced craft (by NetId, else the door at the announced cell).</summary>
		private static ClustercraftExteriorDoor FindDoor(RocketInteriorWorldPacket a)
		{
			if (a.CraftNetId != 0)
			{
				foreach (var craft in global::Components.Clustercrafts.Items)
				{
					if (craft == null || RocketAssemblySync.NetIdOf(craft.gameObject) != a.CraftNetId || craft.ModuleInterface == null)
						continue;
					var passenger = craft.ModuleInterface.GetPassengerModule();
					var door = passenger != null ? passenger.GetComponent<ClustercraftExteriorDoor>() : null;
					if (door != null)
						return door;
				}
			}
			if (Grid.IsValidCell(a.DoorCell))
			{
				var at = Grid.Objects[a.DoorCell, (int)ObjectLayer.Building];
				var door = at != null ? at.GetComponent<ClustercraftExteriorDoor>() : null;
				if (door != null)
					return door;
			}
			return null;
		}

		private static GameObject CraftObjectOf(ClustercraftExteriorDoor door)
		{
			if (door == null)
				return null;
			var module = door.GetComponent<RocketModuleCluster>();
			return module != null && module.CraftInterface != null ? module.CraftInterface.gameObject : null;
		}

		internal static ClustercraftInteriorDoor FindInteriorDoor(int worldId)
		{
			if (worldId < 0 || ClusterManager.Instance == null)
				return null;
			var world = ClusterManager.Instance.GetWorld(worldId);
			if (world == null || !world.IsModuleInterior)
				return null;
			foreach (var door in global::Components.ClusterCraftInteriorDoors.Items)
			{
				if (door != null && door.GetMyWorldId() == worldId)
					return door;
			}
			return null;
		}

		/// <summary>Client: template stamped the interior door before the host's SpawnPrefabPacket arrived; adopt the host NetId onto it.</summary>
		internal static bool TryAdoptHostDoorNetId(int cell, int hostNetId)
		{
			if (!MultiplayerSession.IsClient || hostNetId == 0 || !Grid.IsValidCell(cell))
				return false;
			int worldId = Grid.WorldIdx[cell];
			var existing = FindInteriorDoor(worldId);
			if (existing == null)
				return false;
			RocketAssemblySync.TakeNetId(existing.gameObject, hostNetId);
			DoorDedupes++;
			DebugConsole.Log($"[Rockets] Adopted host NetId {hostNetId} onto client interior door in w{worldId}");
			return true;
		}

		/// <summary>Client: host's SpawnPrefabPacket already spawned the interior door; skip the template's second copy.</summary>
		internal static bool TryReuseExistingHostDoor(int cell, out GameObject existingDoorGo)
		{
			existingDoorGo = null;
			if (!MultiplayerSession.IsClient || !Grid.IsValidCell(cell))
				return false;
			int worldId = Grid.WorldIdx[cell];
			var existing = FindInteriorDoor(worldId);
			if (existing == null)
				return false;
			DoorDedupes++;
			existingDoorGo = existing.gameObject;
			DebugConsole.Log($"[Rockets] Skipping template interior door in w{worldId} (host door netId={RocketAssemblySync.NetIdOf(existingDoorGo)} already present)");
			return true;
		}

		private static void Problem(string message)
		{
			LastProblem = message;
			DebugConsole.LogWarning("[Rockets] " + message);
		}
	}
}
