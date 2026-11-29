using HarmonyLib;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Overlay;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Core;
using ONI_Together.Networking.Packets.DuplicantActions;
using ONI_Together.Networking.Packets.Tools.Build;
using ONI_Together.Networking.Packets.Tools.Deconstruct;
using ONI_Together.Networking.Packets.World;
using Shared.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.DebugTools
{
	/// <summary>
	/// Test harness only (ONI_TOGETHER_TEST_DIR): a journal of the entity lifecycle on this instance.
	/// Which lifecycle packets the host sent (S), which ones this instance dispatched (R) or dropped
	/// before dispatch (X), and when a NetworkIdentity registered (A), had its NetId overridden (O),
	/// found its NetId taken (C) or was cleaned up (D), tagged with the packet being dispatched at the
	/// time. The patches are applied by hand from TestHarness.Init, so players never run them.
	/// </summary>
	internal static class EntityJournal
	{
		private const int MaxEvents = 400000;
		private static readonly List<JournalEvent> Events = new List<JournalEvent>(16384);
		internal static readonly Dictionary<string, int> SentCounts = new Dictionary<string, int>();
		internal static readonly Dictionary<string, int> DroppedCounts = new Dictionary<string, int>();
		private static readonly Stack<string> Context = new Stack<string>();
		private static Dictionary<int, NetworkIdentity> _registry;
		private static AccessTools.FieldRef<NetworkIdentity, bool> _isRegistered;
		private static readonly Dictionary<string, FieldInfo> Fields = new Dictionary<string, FieldInfo>();

		/// <summary>Packets that create, finish or remove objects; their S/R/X events are journaled.</summary>
		private static readonly HashSet<string> Lifecycle = new HashSet<string>
		{
			nameof(SpawnPrefabPacket), nameof(WorldDamageSpawnResourcePacket), nameof(BuildCompletePacket), nameof(DeconstructCompletePacket),
			nameof(GroundItemPickedUpPacket), nameof(PickupItemPacket), nameof(StorageItemPacket), nameof(DuplicantCarryItemPacket),
			nameof(TelepadEntitySpawnPacket), nameof(BuildPacket), nameof(DigCompletePacket), nameof(FallingObjectPacket),
		};

		/// <summary>First frame whose registrations count as new objects (the world was up), int.MaxValue until then.</summary>
		private static int _worldFrame = int.MaxValue;

		internal static int Count { get { lock (Events) return Events.Count; } }

		internal static void Install(Harmony harmony)
		{
			_registry = (Dictionary<int, NetworkIdentity>)AccessTools.Field(typeof(NetworkIdentityRegistry), "identities").GetValue(null);
			_isRegistered = AccessTools.FieldRefAccess<NetworkIdentity, bool>("IsRegistered");
			var self = typeof(EntityJournal);
			HarmonyMethod Hook(string name) => new HarmonyMethod(AccessTools.Method(self, name));
			harmony.Patch(AccessTools.Method(typeof(NetworkIdentity), nameof(NetworkIdentity.RegisterIdentity)), prefix: Hook(nameof(RegisterPrefix)), postfix: Hook(nameof(RegisterPostfix)));
			harmony.Patch(AccessTools.Method(typeof(NetworkIdentity), nameof(NetworkIdentity.OverrideNetId)), prefix: Hook(nameof(OverridePrefix)), postfix: Hook(nameof(OverridePostfix)));
			harmony.Patch(AccessTools.Method(typeof(NetworkIdentity), nameof(NetworkIdentity.OnCleanUp)), prefix: Hook(nameof(CleanUpPrefix)));
			harmony.Patch(AccessTools.Method(typeof(PacketSender), nameof(PacketSender.SendToAll)), prefix: Hook(nameof(SendPrefix)));
			harmony.Patch(AccessTools.Method(typeof(PacketHandler), nameof(PacketHandler.HandleIncoming)), prefix: Hook(nameof(IncomingPrefix)));
			// Who asks for an object's destruction (OnCleanUp runs at the end of the frame, its stack says nothing).
			harmony.Patch(AccessTools.Method(AccessTools.TypeByName("TracesExtesions"), "DeleteObject", new[] { typeof(GameObject) }), prefix: Hook(nameof(DeletePrefix)));
			// Who creates an object (it registers in Start, a frame later).
			harmony.Patch(AccessTools.Method(typeof(Util), nameof(Util.KInstantiate), new[] { typeof(GameObject), typeof(Vector3), typeof(Quaternion), typeof(GameObject), typeof(string), typeof(bool), typeof(int) }), postfix: Hook(nameof(InstantiatePostfix)));
			// Writes that turn the cell of a constructed solid tile into something else; SimCellOccupier then destroys the tile.
			harmony.Patch(AccessTools.Method(typeof(SimMessages), nameof(SimMessages.ModifyCell)), prefix: Hook(nameof(ModifyCellPrefix)));
			harmony.Patch(AccessTools.Method(typeof(SimMessages), nameof(SimMessages.Dig)), prefix: Hook(nameof(DigPrefix)));
			int patched = 0;
			foreach (var type in AccessTools.GetTypesFromAssembly(self.Assembly))
			{
				// Open generics (ModApiPacket<T>) cannot be patched; Harmony threw and left every later packet type unhooked.
				if (type.IsAbstract || type.IsInterface || type.ContainsGenericParameters || !typeof(IPacket).IsAssignableFrom(type)) continue;
				var method = AccessTools.DeclaredMethod(type, nameof(IPacket.OnDispatched));
				if (method == null || method.IsAbstract || method.GetMethodBody() == null) continue;
				harmony.Patch(method, prefix: Hook(nameof(DispatchPrefix)), finalizer: Hook(nameof(DispatchFinalizer)));
				patched++;
			}
			DebugConsole.Log($"[EntityJournal] installed, {patched} packet types traced");
		}

		/// <summary>Called every harness tick: new objects are journaled once the world is up.</summary>
		internal static void Tick()
		{
			if (_worldFrame == int.MaxValue && Utils.IsInGame() && Game.Instance != null && Game.Instance.isSpawned && MultiplayerSession.InActiveSession)
			{
				_worldFrame = Time.frameCount + 1;
				Add(new JournalEvent { Kind = "W", Packet = MultiplayerSession.IsHost ? "host" : "client" });
			}
		}

		internal static List<JournalEvent> Snapshot() { lock (Events) return Events.ToList(); }

		private static bool Tracking => Time.frameCount >= _worldFrame;

		private static void Add(JournalEvent e)
		{
			e.Time = System.Math.Round(Time.realtimeSinceStartup, 3);
			e.Frame = Time.frameCount;
			lock (Events)
				if (Events.Count < MaxEvents) Events.Add(e);
		}

		private static string CurrentPacket => Context.Count > 0 ? Context.Peek() : "";

		private static void FillObject(JournalEvent e, NetworkIdentity identity)
		{
			e.NetId = identity.NetId;
			e.Instance = identity.GetInstanceID();
			var go = identity.gameObject;
			e.Prefab = EntityDump.PrefabOf(go);
			e.Cell = Grid.PosToCell(go);
		}

		// Every hook swallows its own failures: an exception here would surface in the game's call.
		private static void Guard(System.Action record)
		{
			try { record(); }
			catch (System.Exception ex)
			{
				if (++_failures <= 5) DebugConsole.LogWarning($"[EntityJournal] hook failed: {ex.Message}");
			}
		}

		private static int _failures;

		/// <summary>Creation stack and packet context of objects instantiated during the session, by GameObject instance id.</summary>
		private static readonly Dictionary<int, (string Context, string Stack)> Born = new Dictionary<int, (string, string)>();

		private static void InstantiatePostfix(GameObject __result)
		{
			if (!Tracking || __result == null || !__result.TryGetComponent<KPrefabID>(out _)) return;
			Guard(() =>
			{
				if (Born.Count > 50000) Born.Clear();
				Born[__result.GetInstanceID()] = (CurrentPacket, ShortStack());
			});
		}

		private static void DeletePrefix(GameObject go)
		{
			if (!Tracking || go == null) return;
			Guard(() =>
			{
				if (!go.TryGetComponent<NetworkIdentity>(out var identity) || identity.NetId == 0) return;
				var e = new JournalEvent { Kind = "K", Packet = CurrentPacket };
				FillObject(e, identity);
				e.Stack = ShortStack();
				Add(e);
			});
		}

		private static GameObject SolidTileAt(int cell)
		{
			if (!Grid.IsValidCell(cell)) return null;
			var go = Grid.Objects[cell, (int)ObjectLayer.FoundationTile];
			return go != null && go.TryGetComponent<SimCellOccupier>(out var occupier) && occupier.doReplaceElement && go.GetComponent<BuildingComplete>() != null ? go : null;
		}

		private static void ModifyCellPrefix(int gameCell, ushort elementIdx)
		{
			if (!Tracking) return;
			var tile = SolidTileAt(gameCell);
			if (tile == null || (elementIdx < ElementLoader.elements.Count && ElementLoader.elements[elementIdx].IsSolid)) return;
			Guard(() => AddTileWrite(tile, gameCell, "ModifyCell " + ElementName(elementIdx)));
		}

		private static void DigPrefix(int gameCell)
		{
			if (!Tracking) return;
			var tile = SolidTileAt(gameCell);
			if (tile != null) Guard(() => AddTileWrite(tile, gameCell, "Dig"));
		}

		/// <summary>T: something replaces the solid cell of a constructed tile with a non-solid element.</summary>
		private static void AddTileWrite(GameObject tile, int cell, string what)
		{
			var e = new JournalEvent { Kind = "T", Packet = CurrentPacket, Cell = cell, Prefab = EntityDump.PrefabOf(tile) + " " + what };
			var identity = tile.GetComponent<NetworkIdentity>();
			if (identity != null) { e.NetId = identity.NetId; e.Instance = identity.GetInstanceID(); }
			e.Stack = ShortStack();
			Add(e);
		}

		private static void RegisterPrefix(NetworkIdentity __instance, out bool __state) => __state = _isRegistered(__instance);

		private static void RegisterPostfix(NetworkIdentity __instance, bool __state)
		{
			if (__state || !Tracking || !_isRegistered(__instance)) return;
			Guard(() =>
			{
				var e = new JournalEvent { Kind = JournalEvent.Registered, Packet = CurrentPacket };
				FillObject(e, __instance);
				if (_registry.TryGetValue(__instance.NetId, out var holder) && holder != __instance)
				{
					e.Kind = JournalEvent.Collision;
					e.Other = holder != null ? holder.GetInstanceID() : 0;
				}
				int go = __instance.gameObject.GetInstanceID();
				if (Born.TryGetValue(go, out var born))
				{
					Born.Remove(go);
					if (e.Packet.Length == 0) e.Packet = born.Context;
					e.Stack = "new: " + born.Stack;
				}
				else e.Stack = ShortStack();
				Add(e);
			});
		}

		private static void OverridePrefix(NetworkIdentity __instance, out int __state) => __state = __instance.NetId;

		private static void OverridePostfix(NetworkIdentity __instance, int __state)
		{
			if (!Tracking) return;
			Guard(() =>
			{
				var e = new JournalEvent { Kind = JournalEvent.Overridden, Packet = CurrentPacket, Other = __state };
				FillObject(e, __instance);
				Add(e);
			});
		}

		private static void CleanUpPrefix(NetworkIdentity __instance)
		{
			if (!Tracking || __instance.NetId == 0) return;
			Guard(() =>
			{
				var e = new JournalEvent { Kind = JournalEvent.CleanedUp, Packet = CurrentPacket };
				FillObject(e, __instance);
				Add(e);
			});
		}

		private static void SendPrefix(IPacket packet)
		{
			Guard(() =>
			{
				string type = packet.GetType().Name;
				SentCounts[type] = SentCounts.TryGetValue(type, out int n) ? n + 1 : 1;
				if (Lifecycle.Contains(type)) Add(Describe(JournalEvent.Sent, packet, type));
			});
		}

		private static void DispatchPrefix(IPacket __instance)
		{
			string type = __instance.GetType().Name;
			Context.Push(type);
			if (Lifecycle.Contains(type)) Guard(() => Add(Describe(JournalEvent.Dispatched, __instance, type)));
		}

		private static System.Exception DispatchFinalizer(System.Exception __exception)
		{
			if (Context.Count > 0) Context.Pop();
			return __exception;
		}

		/// <summary>HandleIncoming is about to drop the packet: not ready to process, or no world yet.</summary>
		private static void IncomingPrefix(byte[] data)
		{
			bool notReady = !PacketHandler.readyToProcess;
			bool noWorld = !MultiplayerSession.IsHost && Utils.IsInMenu();
			if (!notReady && !noWorld) return;
			try
			{
				using var reader = new BinaryReader(new MemoryStream(data));
				int id = reader.ReadInt32();
				if (!PacketRegistry.HasRegisteredPacket(id)) return;
				var packet = PacketRegistry.Create(id);
				packet.Deserialize(reader);
				if (!notReady && PacketHandler.ShouldDispatchWithoutWorld(packet)) return;
				string why = notReady ? "notReady" : "noWorld";
				var inner = packet is BulkSenderPacket bulk ? Unpack(bulk) : new List<IPacket> { packet };
				foreach (var p in inner) RecordDrop(p, why);
			}
			catch (System.Exception) { }
		}

		private static List<IPacket> Unpack(BulkSenderPacket bulk)
		{
			var list = new List<IPacket>(bulk.SerializedInnerPackets.Count);
			foreach (var bytes in bulk.SerializedInnerPackets)
			{
				var inner = PacketRegistry.Create(bulk.InnerPacketId);
				inner.Deserialize(new BinaryReader(new MemoryStream(bytes)));
				list.Add(inner);
			}
			return list;
		}

		private static void RecordDrop(IPacket packet, string why)
		{
			string type = packet.GetType().Name;
			DroppedCounts[type + " " + why] = DroppedCounts.TryGetValue(type + " " + why, out int n) ? n + 1 : 1;
			if (!Lifecycle.Contains(type)) return;
			var e = Describe(JournalEvent.Dropped, packet, type);
			e.Stack = why;
			Add(e);
		}

		private static JournalEvent Describe(string kind, IPacket packet, string type)
		{
			var e = new JournalEvent { Kind = kind, Packet = type };
			switch (packet)
			{
				case SpawnPrefabPacket p: e.NetId = p.NetId; e.Cell = Grid.PosToCell(p.Position); e.Prefab = p.PrefabName.Length > 0 ? p.PrefabName : "#" + p.Hash; break;
				case WorldDamageSpawnResourcePacket p: e.NetId = p.NetId; e.Cell = Grid.PosToCell(p.Position); e.Prefab = ElementName(p.ElementIndex); break;
				case BuildCompletePacket p: e.Cell = p.Cell; e.Prefab = p.PrefabID; break;
				case DeconstructCompletePacket p: e.Cell = p.Cell; e.Prefab = "layer" + p.ObjectLayer; break;
				case GroundItemPickedUpPacket p: e.NetId = p.NetId; break;
				case PickupItemPacket p: e.NetId = p.NetId; break;
				case StorageItemPacket p: e.NetId = p.NetId; e.Other = p.StorageNetId; break;
				case DuplicantCarryItemPacket p: e.NetId = p.PickupableNetId; e.Other = p.NetId; e.Prefab = p.IsCarrying ? "carry" : "putdown"; break;
				case TelepadEntitySpawnPacket p: e.NetId = p.NetId; e.Cell = Grid.PosToCell(p.Pos); break;
				case BuildPacket p: e.Cell = Read<int>(p, "Cell"); e.Prefab = Read<string>(p, "PrefabID") ?? ""; break;
				case DigCompletePacket p: e.Cell = p.Cell; break;
				case FallingObjectPacket p: e.Cell = p.Cell; e.Prefab = ElementName(p.ElementIndex); break;
				default: e.NetId = NetIdActivityTracker.GetNetIdFromPacket(packet); break;
			}
			return e;
		}

		private static string ElementName(ushort index) =>
			ElementLoader.elements != null && index < ElementLoader.elements.Count ? ElementLoader.elements[index].tag.Name : "#" + index;

		private static T Read<T>(object target, string field)
		{
			string key = target.GetType().FullName + "." + field;
			if (!Fields.TryGetValue(key, out var info)) Fields[key] = info = AccessTools.Field(target.GetType(), field);
			return info != null && info.GetValue(target) is T value ? value : default;
		}

		/// <summary>The game methods that led to a registration, innermost first, without Harmony and journal frames.</summary>
		private static string ShortStack()
		{
			var frames = new System.Diagnostics.StackTrace(1, false).GetFrames();
			if (frames == null) return "";
			var names = new List<string>(10);
			foreach (var frame in frames)
			{
				var method = frame.GetMethod();
				var owner = method?.DeclaringType;
				if (owner == null || owner == typeof(EntityJournal) || owner.DeclaringType == typeof(EntityJournal) || owner.Namespace == "HarmonyLib") continue;
				string name = owner.Name + "." + method.Name;
				if (owner.Name == "DynamicMethodDefinition")
				{
					// A Harmony-patched method: "Namespace.Type.Method_Patch1" -> "Type.Method"
					var parts = method.Name.Split('.');
					name = parts.Length >= 2 ? parts[parts.Length - 2] + "." + parts[parts.Length - 1].Split('_')[0] : method.Name;
				}
				if (names.Count > 0 && names[names.Count - 1] == name) continue;
				names.Add(name);
				if (names.Count == 10) break;
			}
			return string.Join("<", names);
		}
	}
}
