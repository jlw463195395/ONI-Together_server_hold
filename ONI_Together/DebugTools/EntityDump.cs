using Newtonsoft.Json;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using Shared.Diagnostics;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using UnityEngine;

namespace ONI_Together.DebugTools
{
	/// <summary>
	/// Test harness only: every live object that carries a NetworkIdentity (registered or not), so a
	/// host dump and a client dump can be compared object by object ("entities" / "entdiff").
	/// </summary>
	internal static class EntityDump
	{
		internal sealed class DumpFile
		{
			public bool host;
			public double time;
			public int cycle;
			public int registry;
			public List<EntityRecord> entities = new List<EntityRecord>();
			public List<JournalEvent> journal = new List<JournalEvent>();
			public Dictionary<string, int> sent = new Dictionary<string, int>();
			public Dictionary<string, int> dropped = new Dictionary<string, int>();
		}

		internal static string Write(string path)
		{
			var registry = new Dictionary<int, NetworkIdentity>();
			foreach (var identity in NetworkIdentityRegistry.AllIdentities)
				if (identity != null) registry[identity.NetId] = identity;

			var file = new DumpFile
			{
				host = MultiplayerSession.IsHost,
				time = GameClock.Instance != null ? System.Math.Round(GameClock.Instance.GetTime(), 1) : 0,
				cycle = GameClock.Instance != null ? GameClock.Instance.GetCycle() : 0,
				registry = NetworkIdentityRegistry.Count,
				journal = EntityJournal.Snapshot(),
				sent = new Dictionary<string, int>(EntityJournal.SentCounts),
				dropped = new Dictionary<string, int>(EntityJournal.DroppedCounts),
			};
			int failed = 0;
			foreach (var identity in Object.FindObjectsByType<NetworkIdentity>(FindObjectsInactive.Include, FindObjectsSortMode.None))
			{
				// Prefab templates carry identities too, but never spawn and have no NetId.
				if (identity == null || (identity.NetId == 0 && !identity.isSpawned)) continue;
				try
				{
					var record = Describe(identity, registry);
					if (record != null) file.entities.Add(record);
				}
				catch (System.Exception ex)
				{
					failed++;
					if (failed <= 3) DebugConsole.LogWarning($"[EntityDump] {identity.name}: {ex.Message}");
				}
			}
			File.WriteAllText(path, JsonConvert.SerializeObject(file));
			int unregistered = file.entities.Count(e => e.Registered != 1);
			return $"{path} live={file.entities.Count} registry={file.registry} unregistered={unregistered} journal={file.journal.Count} failed={failed}";
		}

		internal static EntityRecord Describe(NetworkIdentity identity, Dictionary<int, NetworkIdentity> registry)
		{
			var go = identity.gameObject;
			if (go == null) return null;
			var record = new EntityRecord
			{
				NetId = identity.NetId,
				Instance = identity.GetInstanceID(),
				Prefab = PrefabOf(go),
				Cell = Grid.PosToCell(go),
				World = go.GetMyWorldId(),
				Registered = registry.TryGetValue(identity.NetId, out var entry) ? (entry == identity ? 1 : 2) : 0,
			};
			var primary = go.GetComponent<PrimaryElement>();
			if (primary != null)
			{
				record.Mass = (float)System.Math.Round(primary.Mass, 3);
				record.Temperature = (float)System.Math.Round(primary.Temperature, 1);
			}
			var pickupable = go.GetComponent<Pickupable>();
			if (go.GetComponent<MinionIdentity>() != null) record.Kind = "minion";
			else if (go.GetComponent<CreatureBrain>() != null) record.Kind = "creature";
			else if (go.GetComponent<Constructable>() != null) record.Kind = "construction";
			else if (go.GetComponent<BuildingComplete>() != null) record.Kind = "building";
			else if (go.GetComponent<Diggable>() != null) record.Kind = "dig";
			else if (pickupable != null)
			{
				var storage = pickupable.storage;
				if (storage == null) record.Kind = ONI_Together.Patches.World.SolidConduitSyncHelper.IsOnSolidConduit(pickupable) ? "rail" : "item";
				else
				{
					record.Kind = storage.GetComponent<MinionIdentity>() != null ? "carried" : "stored";
					var holder = storage.gameObject.GetExistingNetIdentity();
					record.Holder = holder != null ? holder.NetId : 0;
					record.HolderPrefab = PrefabOf(storage.gameObject);
					record.HolderMirrored = storage.GetComponent<ONI_Together.Networking.OxySync.Components.StorageSyncer>() != null
						|| storage.GetComponent<ONI_Together.Networking.Components.StructureStateSyncers.StorageStateSyncer>() != null
						|| storage.GetComponent<ONI_Together.SharedUniverse.PodMailbox>() != null; // outbox and transit: PodMailStatePacket
					record.StorageIndex = System.Array.IndexOf(storage.gameObject.GetComponents<Storage>(), storage);
					record.Cell = Grid.PosToCell(storage.gameObject);
				}
				if (go.GetComponent<ElementChunk>() != null && primary != null) record.State = primary.ElementID.ToString();
			}
			else if (ONI_Together.Networking.OxySync.Components.PlantLifecycleSyncer.IsPlantObject(go)) record.Kind = "plant";
			else record.Kind = "other";

			if (record.Kind == "building" || record.Kind == "construction")
			{
				var rotatable = go.GetComponent<Rotatable>();
				record.State = (rotatable != null ? rotatable.GetOrientation().ToString() : "") + (primary != null ? " " + primary.ElementID : "");
			}
			return record;
		}

		/// <summary>The prefab id; objects without a KPrefabID (PrefabID() throws on them) go by their name.</summary>
		internal static string PrefabOf(GameObject go) =>
			go.TryGetComponent<KPrefabID>(out var kpid) ? kpid.PrefabTag.Name : "~" + go.name;

		/// <summary>
		/// "storages [filter]": every live storage with its holder (prefab#NetId:index), cell, whether StorageReconciler
		/// covers it, and its items (prefab#NetId mass temperature). The filter is a holder prefab substring or a holder NetId.
		/// </summary>
		internal static string WriteStorages(string path, string filter)
		{
			int.TryParse(filter, out int netIdFilter);
			var lines = new List<string>();
			int storages = 0, items = 0, counted = 0;
			foreach (var storage in Networking.Synchronization.StorageReconciler.AllStorages.OrderBy(s => Grid.PosToCell(s)).ToList())
			{
				if (storage == null || storage.gameObject == null) continue;
				var holder = storage.gameObject.GetExistingNetIdentity();
				int holderId = holder != null ? holder.NetId : 0;
				string prefab = PrefabOf(storage.gameObject);
				if (!string.IsNullOrEmpty(filter) && filter != "all" && (netIdFilter == 0 || holderId != netIdFilter)
					&& prefab.IndexOf(filter, System.StringComparison.OrdinalIgnoreCase) < 0) continue;
				bool covered = Networking.Synchronization.StorageReconciler.Counts(storage, out _, out int index);
				if (!covered) index = System.Array.IndexOf(storage.gameObject.GetComponents<Storage>(), storage);
				storages++;
				if (covered) counted++;
				var parts = new List<string>();
				foreach (var go in storage.items)
				{
					if (go == null) continue;
					items++;
					var id = go.GetExistingNetIdentity();
					var pe = go.GetComponent<PrimaryElement>();
					parts.Add(string.Format(System.Globalization.CultureInfo.InvariantCulture, "{0}#{1} {2:0.###}kg {3:0.#}K",
						PrefabOf(go), id != null ? id.NetId : 0, pe != null ? pe.Mass : 0f, pe != null ? pe.Temperature : 0f));
				}
				lines.Add($"STORAGE {prefab}#{holderId}:{index} cell={Grid.PosToCell(storage)} covered={covered} items={parts.Count} :: {string.Join("; ", parts)}");
			}
			File.WriteAllLines(path, lines);
			return $"{path} storages={storages} covered={counted} items={items} tracked={Networking.Synchronization.StorageReconciler.Tracked}";
		}

		/// <summary>Compares two dumps and writes the text report next to <paramref name="outPath"/>; returns its summary line.</summary>
		internal static string Diff(string hostPath, string clientPath, string outPath, int maxDetail)
		{
			var host = JsonConvert.DeserializeObject<DumpFile>(File.ReadAllText(hostPath));
			var client = JsonConvert.DeserializeObject<DumpFile>(File.ReadAllText(clientPath));
			var report = EntityDiff.Compare(host.entities, client.entities, host.journal, client.journal);
			var lines = EntityOrigin.Format(report, maxDetail);
			lines.Add("  SENT(host) " + string.Join(" ", host.sent.OrderByDescending(p => p.Value).Take(25).Select(p => p.Key + "=" + p.Value)));
			lines.Add("  DROPPED(client) " + (client.dropped.Count == 0 ? "none" : string.Join(" ", client.dropped.OrderByDescending(p => p.Value).Take(25).Select(p => p.Key + "=" + p.Value))));
			File.WriteAllLines(outPath, lines);
			return lines[0];
		}
	}
}
