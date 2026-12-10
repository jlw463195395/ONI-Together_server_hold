using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;

namespace ONI_Together.Networking.Packets.World
{
	public enum PlantCatalogSyncMode : byte
	{
		Discover = 0,
		Identify = 1,
		FullSnapshot = 2,
	}

	/// <summary>
	/// Host -> Client per-entity sync of MutantPlant mutationIDs & analyzed state.
	/// Avoids duplicate PlantMutation.CreateFXObject calls when applied post-spawn.
	/// </summary>
	public class MutantPlantStatePacket : IPacket
	{
		public const int MaxMutationsPerPlant = 32;
		public static bool IsApplying { get; private set; }

		public int NetId;
		public bool Analyzed;
		public string[] MutationIDs;

		private static readonly FieldInfo AnalyzedField = AccessTools.Field(typeof(MutantPlant), "analyzed");

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Analyzed);
			int count = MutationIDs != null ? Math.Min(MutationIDs.Length, MaxMutationsPerPlant) : 0;
			writer.Write(count);
			for (int i = 0; i < count; i++)
				writer.Write(MutationIDs[i] ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Analyzed = reader.ReadBoolean();
			int count = reader.ReadInt32();
			if (count < 0 || count > MaxMutationsPerPlant)
			{
				DebugConsole.LogWarning($"[MutantPlantStatePacket] Invalid mutation count {count}; clamping.");
				MutationIDs = Array.Empty<string>();
				return;
			}

			MutationIDs = new string[count];
			for (int i = 0; i < count; i++)
				MutationIDs[i] = reader.ReadString() ?? string.Empty;
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient || NetId == 0)
				return;

			if (!NetworkIdentityRegistry.TryGetComponent<MutantPlant>(NetId, out var mutant) || mutant == null)
				return;

			IsApplying = true;
			try
			{
				var incoming = new List<string>(MutationIDs != null ? MutationIDs.Length : 0);
				if (MutationIDs != null)
				{
					for (int i = 0; i < MutationIDs.Length; i++)
					{
						string id = MutationIDs[i];
						if (!string.IsNullOrEmpty(id) && Db.Get()?.PlantMutations?.TryGet(id) != null)
							incoming.Add(id);
					}
				}

				bool mutationsChanged = !SequenceEquals(mutant.MutationIDs, incoming);
				AnalyzedField?.SetValue(mutant, Analyzed);

				if (mutationsChanged)
				{
					mutant.SetSubSpecies(incoming);
					if (!mutant.IsOriginal)
					{
						mutant.AddTag(GameTags.MutatedSeed);
						if (mutant.SubSpeciesID.IsValid)
							mutant.AddTag(mutant.SubSpeciesID);
					}

					// Only invoke ApplyMutations once per (instance, signature) when already spawned,
					// preventing duplicate PlantMutation.CreateFXObject BGFX/FGFX children.
					if (mutant.isSpawned && !mutant.IsOriginal)
					{
						string sig = string.Join("|", incoming);
						if (MutantPlantSyncManager.MarkMutationAppliedIfNew(mutant.GetInstanceID(), sig))
							mutant.ApplyMutations();
					}
				}
				else
				{
					mutant.UpdateNameAndTags();
				}

				if (!mutant.IsOriginal && PlantSubSpeciesCatalog.Instance != null)
					MutantPlantSyncManager.EnsureCatalogContains(mutant.GetSubSpeciesInfo());
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[MutantPlantStatePacket] Apply failed for NetId={NetId}: {ex.Message}");
			}
			finally
			{
				IsApplying = false;
			}
		}

		private static bool SequenceEquals(List<string> a, List<string> b)
		{
			int countA = a != null ? a.Count : 0;
			int countB = b != null ? b.Count : 0;
			if (countA != countB)
				return false;
			for (int i = 0; i < countA; i++)
			{
				if (!string.Equals(a[i], b[i], StringComparison.Ordinal))
					return false;
			}
			return true;
		}
	}

	/// <summary>
	/// Host -> Client synchronization of PlantSubSpeciesCatalog discoveries and identifications
	/// (incremental updates + FullSnapshot on client join / HardSync).
	/// </summary>
	public class PlantSubSpeciesCatalogPacket : IPacket
	{
		public const int MaxEntries = 1024;
		public const int MaxMutationsPerEntry = 32;
		public const int MaxIdentified = 1024;

		public static bool IsApplying { get; private set; }

		public struct CatalogEntry
		{
			public string SpeciesTag;
			public string SubSpeciesTag;
			public string[] MutationIDs;
		}

		public byte Mode;
		public CatalogEntry[] Entries;
		public string[] IdentifiedSubSpecies;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(Mode);

			int entryCount = Entries != null ? Math.Min(Entries.Length, MaxEntries) : 0;
			writer.Write(entryCount);
			for (int i = 0; i < entryCount; i++)
			{
				var e = Entries[i];
				writer.Write(e.SpeciesTag ?? string.Empty);
				writer.Write(e.SubSpeciesTag ?? string.Empty);
				int mCount = e.MutationIDs != null ? Math.Min(e.MutationIDs.Length, MaxMutationsPerEntry) : 0;
				writer.Write(mCount);
				for (int j = 0; j < mCount; j++)
					writer.Write(e.MutationIDs[j] ?? string.Empty);
			}

			int idCount = IdentifiedSubSpecies != null ? Math.Min(IdentifiedSubSpecies.Length, MaxIdentified) : 0;
			writer.Write(idCount);
			for (int i = 0; i < idCount; i++)
				writer.Write(IdentifiedSubSpecies[i] ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			Mode = reader.ReadByte();

			int entryCount = reader.ReadInt32();
			if (entryCount < 0 || entryCount > MaxEntries)
			{
				DebugConsole.LogWarning($"[PlantSubSpeciesCatalogPacket] Invalid entry count {entryCount}; aborting deserialize.");
				Entries = Array.Empty<CatalogEntry>();
				IdentifiedSubSpecies = Array.Empty<string>();
				return;
			}

			Entries = new CatalogEntry[entryCount];
			for (int i = 0; i < entryCount; i++)
			{
				string sp = reader.ReadString() ?? string.Empty;
				string sub = reader.ReadString() ?? string.Empty;
				int mCount = reader.ReadInt32();
				if (mCount < 0 || mCount > MaxMutationsPerEntry)
				{
					DebugConsole.LogWarning($"[PlantSubSpeciesCatalogPacket] Invalid mutation count {mCount}; aborting deserialize.");
					Entries = Array.Empty<CatalogEntry>();
					IdentifiedSubSpecies = Array.Empty<string>();
					return;
				}
				var muts = new string[mCount];
				for (int j = 0; j < mCount; j++)
					muts[j] = reader.ReadString() ?? string.Empty;

				Entries[i] = new CatalogEntry
				{
					SpeciesTag = sp,
					SubSpeciesTag = sub,
					MutationIDs = muts,
				};
			}

			int idCount = reader.ReadInt32();
			if (idCount < 0 || idCount > MaxIdentified)
			{
				DebugConsole.LogWarning($"[PlantSubSpeciesCatalogPacket] Invalid identified count {idCount}; clamping.");
				IdentifiedSubSpecies = Array.Empty<string>();
				return;
			}

			IdentifiedSubSpecies = new string[idCount];
			for (int i = 0; i < idCount; i++)
				IdentifiedSubSpecies[i] = reader.ReadString() ?? string.Empty;
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient)
				return;

			var catalog = PlantSubSpeciesCatalog.Instance;
			if (catalog == null)
				return;

			IsApplying = true;
			try
			{
				var mode = (PlantCatalogSyncMode)Mode;

				if (Entries != null && (mode == PlantCatalogSyncMode.Discover || mode == PlantCatalogSyncMode.FullSnapshot))
				{
					for (int i = 0; i < Entries.Length; i++)
					{
						var e = Entries[i];
						if (string.IsNullOrEmpty(e.SpeciesTag))
							continue;
						var mutList = new List<string>();
						if (e.MutationIDs != null)
						{
							for (int j = 0; j < e.MutationIDs.Length; j++)
							{
								if (!string.IsNullOrEmpty(e.MutationIDs[j]))
									mutList.Add(e.MutationIDs[j]);
							}
						}
						var info = new PlantSubSpeciesCatalog.SubSpeciesInfo(new Tag(e.SpeciesTag), mutList);
						MutantPlantSyncManager.EnsureCatalogContains(info);
					}
				}

				if (IdentifiedSubSpecies != null && (mode == PlantCatalogSyncMode.Identify || mode == PlantCatalogSyncMode.FullSnapshot))
				{
					if (mode == PlantCatalogSyncMode.Identify)
					{
						for (int i = 0; i < IdentifiedSubSpecies.Length; i++)
						{
							if (!string.IsNullOrEmpty(IdentifiedSubSpecies[i]))
								catalog.IdentifySubSpecies(new Tag(IdentifiedSubSpecies[i]));
						}
					}
					else
					{
						// Silent bulk restore on join snapshot to avoid notification storm
						MutantPlantSyncManager.RestoreIdentifiedBulk(catalog, IdentifiedSubSpecies);
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[PlantSubSpeciesCatalogPacket] Apply failed: {ex.Message}");
			}
			finally
			{
				IsApplying = false;
			}
		}
	}

	/// <summary>
	/// Lifecycle hooks & deduplication state for MutantPlant and PlantSubSpeciesCatalog sync.
	/// </summary>
	public static class MutantPlantSyncManager
	{
		private static readonly Dictionary<int, string> _appliedClientMutationSig = new Dictionary<int, string>();

		private static readonly FieldInfo DiscoveredBySpeciesField =
			AccessTools.Field(typeof(PlantSubSpeciesCatalog), "discoveredSubspeciesBySpecies");
		private static readonly FieldInfo IdentifiedSubSpeciesField =
			AccessTools.Field(typeof(PlantSubSpeciesCatalog), "identifiedSubSpecies");
		private static readonly FieldInfo MutantAnalyzedField =
			AccessTools.Field(typeof(MutantPlant), "analyzed");

		public static void ResetOnLevelLoad()
		{
			_appliedClientMutationSig.Clear();
		}

		internal static bool MarkMutationAppliedIfNew(int instanceId, string sig)
		{
			if (_appliedClientMutationSig.TryGetValue(instanceId, out var existing) && existing == sig)
				return false;
			_appliedClientMutationSig[instanceId] = sig;
			return true;
		}

		internal static void EnsureCatalogContains(PlantSubSpeciesCatalog.SubSpeciesInfo info)
		{
			var catalog = PlantSubSpeciesCatalog.Instance;
			if (catalog == null || !info.speciesID.IsValid)
				return;

			var dict = DiscoveredBySpeciesField?.GetValue(catalog) as Dictionary<Tag, List<PlantSubSpeciesCatalog.SubSpeciesInfo>>;
			if (dict == null)
				return;

			if (!dict.TryGetValue(info.speciesID, out var list) || list == null)
			{
				list = new List<PlantSubSpeciesCatalog.SubSpeciesInfo>();
				dict[info.speciesID] = list;
			}

			if (!list.Contains(info))
				list.Add(info);
		}

		internal static void RestoreIdentifiedBulk(PlantSubSpeciesCatalog catalog, string[] identifiedTags)
		{
			var set = IdentifiedSubSpeciesField?.GetValue(catalog) as HashSet<Tag>;
			if (set == null || identifiedTags == null)
				return;

			bool anyAdded = false;
			for (int i = 0; i < identifiedTags.Length; i++)
			{
				if (string.IsNullOrEmpty(identifiedTags[i]))
					continue;
				if (set.Add(new Tag(identifiedTags[i])))
					anyAdded = true;
			}

			if (anyAdded && global::Components.MutantPlants != null)
			{
				foreach (var mp in global::Components.MutantPlants)
				{
					if (mp != null && !mp.IsOriginal)
						mp.UpdateNameAndTags();
				}
			}
		}

		public static void SendJoinSnapshot(ulong clientId)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;

			try
			{
				var catalog = PlantSubSpeciesCatalog.Instance;
				if (catalog != null)
				{
					var entries = new List<PlantSubSpeciesCatalogPacket.CatalogEntry>();
					var dict = DiscoveredBySpeciesField?.GetValue(catalog) as Dictionary<Tag, List<PlantSubSpeciesCatalog.SubSpeciesInfo>>;
					if (dict != null)
					{
						foreach (var kv in dict)
						{
							if (kv.Value == null)
								continue;
							for (int i = 0; i < kv.Value.Count; i++)
							{
								if (entries.Count >= PlantSubSpeciesCatalogPacket.MaxEntries)
									break;
								var info = kv.Value[i];
								if (info.IsOriginal)
									continue;
								entries.Add(new PlantSubSpeciesCatalogPacket.CatalogEntry
								{
									SpeciesTag = info.speciesID.Name,
									SubSpeciesTag = info.ID.Name,
									MutationIDs = info.mutationIDs != null ? info.mutationIDs.ToArray() : Array.Empty<string>(),
								});
							}
						}
					}

					var identifiedList = new List<string>();
					var idSet = IdentifiedSubSpeciesField?.GetValue(catalog) as HashSet<Tag>;
					if (idSet != null)
					{
						foreach (var tag in idSet)
						{
							if (identifiedList.Count >= PlantSubSpeciesCatalogPacket.MaxIdentified)
								break;
							if (tag.IsValid)
								identifiedList.Add(tag.Name);
						}
					}

					if (entries.Count > 0 || identifiedList.Count > 0)
					{
						PacketSender.SendToPlayer(clientId, new PlantSubSpeciesCatalogPacket
						{
							Mode = (byte)PlantCatalogSyncMode.FullSnapshot,
							Entries = entries.ToArray(),
							IdentifiedSubSpecies = identifiedList.ToArray(),
						});
					}
				}

				if (global::Components.MutantPlants != null)
				{
					foreach (var mp in global::Components.MutantPlants)
					{
						if (mp == null || mp.IsOriginal || mp.gameObject == null)
							continue;
						var nid = mp.gameObject.GetComponent<NetworkIdentity>();
						if (nid == null || nid.NetId == 0)
							continue;
						PacketSender.SendToPlayer(clientId, BuildPlantStatePacket(nid.NetId, mp));
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[MutantPlantSyncManager] SendJoinSnapshot({clientId}) error: {ex.Message}");
			}
		}

		internal static MutantPlantStatePacket BuildPlantStatePacket(int netId, MutantPlant mutant)
		{
			bool analyzed = MutantAnalyzedField != null && (bool)MutantAnalyzedField.GetValue(mutant);
			return new MutantPlantStatePacket
			{
				NetId = netId,
				Analyzed = analyzed,
				MutationIDs = mutant.MutationIDs != null ? mutant.MutationIDs.ToArray() : Array.Empty<string>(),
			};
		}

		internal static void BroadcastPlantState(MutantPlant mutant)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || mutant == null || mutant.gameObject == null)
				return;
			if (MutantPlantStatePacket.IsApplying)
				return;

			var nid = mutant.gameObject.AddOrGet<NetworkIdentity>();
			if (nid.NetId == 0)
				nid.RegisterIdentity();
			if (nid.NetId == 0)
				return;

			PacketSender.SendToAllClients(BuildPlantStatePacket(nid.NetId, mutant));
		}
	}
}
