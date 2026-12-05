using System;
using System.Collections.Generic;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Protocol 20 per-player colony defaults &amp; policies saved on SaveGame next to SharedUniverseState:
	/// default personal priorities (Immigration), default forbidden consumables (ConsumerManager),
	/// Enable Proximity (Game.advancedPersonalPriorities), and Auto-Disinfect toggle/threshold (SaveGame).
	/// Maintains O(1) per-world arrays for hot-path Chore and AutoDisinfectable lookups.
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public class PlayerDefaultsState : KMonoBehaviour
	{
		public static PlayerDefaultsState Instance { get; private set; }

		[Serialize] private int dataVersion;
		[Serialize] private List<string> ownerKeys = new List<string>();
		[Serialize] private List<bool> advancedPriorities = new List<bool>();
		[Serialize] private List<bool> autoDisinfectEnabled = new List<bool>();
		[Serialize] private List<int> autoDisinfectMinGerms = new List<int>();
		[Serialize] private List<string> priorityOwnerKeys = new List<string>();
		[Serialize] private List<string> priorityGroupIds = new List<string>();
		[Serialize] private List<int> priorityValues = new List<int>();
		[Serialize] private List<string> forbiddenOwnerKeys = new List<string>();
		[Serialize] private List<string> forbiddenTags = new List<string>();

		private PlayerDefaultsSaveData _saved;
		private bool _resolved;
		private int _cachedOwnershipVersion = -1;
		private int _cachedModelVersion = -1;

		// O(1) hot-path caches indexed by worldId (0..255), rebuilt only on ownership or model version change.
		private readonly bool[] _worldAdvancedCache = new bool[256];
		private readonly bool[] _worldAutoDisinfectCache = new bool[256];
		private readonly int[] _worldMinGermsCache = new int[256];
		private readonly bool[] _worldCachePopulated = new bool[256];

		[ThreadStatic]
		private static string _scopedApplyOwner;

		public PlayerDefaultsModel Model { get; } = new PlayerDefaultsModel();
		public bool IsAuthority { get; private set; }

		public static event System.Action OnChanged;

		public bool IsPerPlayer => (_resolved || TryResolve()) && SharedUniverseState.Instance != null && SharedUniverseState.Instance.IsSharedUniverse;

		public static bool Active => Instance != null && Instance.IsPerPlayer;

		static PlayerDefaultsState()
		{
			PerPlayerOwnership.OnOwnershipChanged += () => Instance?.InvalidateWorldCache();
		}

		public override void OnPrefabInit()
		{
			base.OnPrefabInit();
			Instance = this;
		}

		public override void OnCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnCleanUp();
		}

		public override void OnForcedCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnForcedCleanUp();
		}

		[System.Runtime.Serialization.OnDeserialized]
		private void OnDeserialized()
		{
			_saved = new PlayerDefaultsSaveData
			{
				Version = dataVersion,
				OwnerKeys = ownerKeys,
				AdvancedPriorities = advancedPriorities,
				AutoDisinfectEnabled = autoDisinfectEnabled,
				AutoDisinfectMinGerms = autoDisinfectMinGerms,
				PriorityOwnerKeys = priorityOwnerKeys,
				PriorityGroupIds = priorityGroupIds,
				PriorityValues = priorityValues,
				ForbiddenOwnerKeys = forbiddenOwnerKeys,
				ForbiddenTags = forbiddenTags,
			};
		}

		[System.Runtime.Serialization.OnSerializing]
		private void OnSerializing()
		{
			if (!_resolved && !TryResolve())
				return;
			var data = Model.Capture();
			dataVersion = data.Version;
			ownerKeys = data.OwnerKeys;
			advancedPriorities = data.AdvancedPriorities;
			autoDisinfectEnabled = data.AutoDisinfectEnabled;
			autoDisinfectMinGerms = data.AutoDisinfectMinGerms;
			priorityOwnerKeys = data.PriorityOwnerKeys;
			priorityGroupIds = data.PriorityGroupIds;
			priorityValues = data.PriorityValues;
			forbiddenOwnerKeys = data.ForbiddenOwnerKeys;
			forbiddenTags = data.ForbiddenTags;
		}

		private bool TryResolve()
		{
			if (_resolved)
				return true;
			var universe = SharedUniverseState.Instance;
			var immigration = Immigration.Instance;
			var cm = ClusterManager.Instance;
			if (universe == null || Game.Instance == null || SaveGame.Instance == null
				|| immigration == null || !immigration.isSpawned
				|| cm == null || cm.WorldContainers == null || cm.WorldContainers.Count == 0)
				return false;
			IsAuthority = !WorldImmigrationState.IsClientRoleNow();
			Model.Restore(_saved);

			// Migrate legacy saves (no saved per-player defaults yet) BEFORE setting _resolved = true
			// so reading vanilla Immigration defaults cannot recurse into our Harmony prefix.
			if (IsAuthority && universe.IsSharedUniverse && (_saved == null || !_saved.HasData))
			{
				string seedOwner = PerPlayerOwnership.StartWorldOwner();
				if (string.IsNullOrEmpty(seedOwner) && !SharedUniverseSettings.IsDedicatedServer)
					seedOwner = PerPlayerOwnership.LocalKey;
				if (!string.IsNullOrEmpty(seedOwner))
					SeedEntryFromVanilla(seedOwner);
			}
			_resolved = true;
			InvalidateWorldCache();
			return true;
		}

		private void SeedEntryFromVanilla(string ownerKey)
		{
			var entry = Model.GetOrCreate(ownerKey);
			if (entry == null)
				return;
			if (Game.Instance != null)
				entry.AdvancedPersonalPriorities = Game.Instance.advancedPersonalPriorities;
			if (SaveGame.Instance != null)
			{
				entry.EnableAutoDisinfect = SaveGame.Instance.enableAutoDisinfect;
				entry.MinGermCountForDisinfect = PlayerDefaultsModel.ClampGermThreshold(SaveGame.Instance.minGermCountForDisinfect);
			}
			if (Immigration.Instance != null && Immigration.Instance.defaultPersonalPriorities != null && Db.Get()?.ChoreGroups?.resources != null)
			{
				foreach (var group in Db.Get().ChoreGroups.resources)
				{
					if (group != null && group.userPrioritizable && Immigration.Instance.defaultPersonalPriorities.TryGetValue(group.IdHash, out int val))
						entry.PersonalPriorities[group.Id] = PlayerDefaultsModel.ClampPriority(val);
				}
			}
			if (ConsumerManager.instance?.DefaultForbiddenTagsList != null)
			{
				foreach (var tag in ConsumerManager.instance.DefaultForbiddenTagsList)
				{
					if (tag.IsValid)
						entry.ForbiddenConsumables.Add(tag.Name);
				}
			}
		}

		internal static void BeginApplyForOwner(string ownerKey) => _scopedApplyOwner = ownerKey;
		internal static void EndApplyForOwner() => _scopedApplyOwner = null;

		/// <summary>Owner to read/write when Immigration methods run (spawned minion's owner during delivery, else viewed table owner).</summary>
		public static string ResolveActiveOwner()
		{
			if (!string.IsNullOrEmpty(_scopedApplyOwner))
				return _scopedApplyOwner;
			return TableOwnerUi.ViewedOwnerOrLocal();
		}

		public static string ResolvePolicyOwnerForWorld(int worldId)
		{
			string owner = PerPlayerOwnership.OwnerOfWorld(worldId);
			if (!string.IsNullOrEmpty(owner))
				return owner;
			string startOwner = PerPlayerOwnership.StartWorldOwner();
			if (!string.IsNullOrEmpty(startOwner))
				return startOwner;
			return PerPlayerOwnership.LocalKey;
		}

		public void InvalidateWorldCache()
		{
			_cachedOwnershipVersion = -1;
			_cachedModelVersion = -1;
			Array.Clear(_worldCachePopulated, 0, _worldCachePopulated.Length);
		}

		private void EnsureWorldCacheSlot(int worldId)
		{
			int ov = PerPlayerOwnership.OwnershipVersion;
			int mv = Model.Version;
			if (_cachedOwnershipVersion != ov || _cachedModelVersion != mv)
			{
				Array.Clear(_worldCachePopulated, 0, _worldCachePopulated.Length);
				_cachedOwnershipVersion = ov;
				_cachedModelVersion = mv;
			}
			if (_worldCachePopulated[worldId])
				return;

			string owner = ResolvePolicyOwnerForWorld(worldId);
			bool fallbackAdv = Game.Instance != null && Game.Instance.advancedPersonalPriorities;
			bool fallbackAuto = SaveGame.Instance == null || SaveGame.Instance.enableAutoDisinfect;
			int fallbackGerms = SaveGame.Instance != null ? SaveGame.Instance.minGermCountForDisinfect : PlayerDefaultsEntry.DefaultMinGermCount;

			_worldAdvancedCache[worldId] = Model.GetAdvancedPersonalPriorities(owner, fallbackAdv);
			Model.GetAutoDisinfect(owner, out bool autoDis, out int minGerms, fallbackAuto, fallbackGerms);
			_worldAutoDisinfectCache[worldId] = autoDis;
			_worldMinGermsCache[worldId] = minGerms;
			_worldCachePopulated[worldId] = true;
		}

		public bool GetAdvancedPrioritiesForWorld(int worldId)
		{
			if (worldId < 0 || worldId >= _worldCachePopulated.Length)
				return Game.Instance != null && Game.Instance.advancedPersonalPriorities;
			EnsureWorldCacheSlot(worldId);
			return _worldAdvancedCache[worldId];
		}

		public void GetAutoDisinfectForWorld(int worldId, out bool enabled, out int minGerms)
		{
			if (worldId < 0 || worldId >= _worldCachePopulated.Length)
			{
				enabled = SaveGame.Instance == null || SaveGame.Instance.enableAutoDisinfect;
				minGerms = SaveGame.Instance != null ? SaveGame.Instance.minGermCountForDisinfect : PlayerDefaultsEntry.DefaultMinGermCount;
				return;
			}
			EnsureWorldCacheSlot(worldId);
			enabled = _worldAutoDisinfectCache[worldId];
			minGerms = _worldMinGermsCache[worldId];
		}

		// ---- Read helpers ----

		public int GetPersonalPriority(string ownerKey, ChoreGroup group)
		{
			if (group == null)
				return PlayerDefaultsEntry.DefaultPriorityValue;
			bool adv = GetAdvancedPersonalPriorities(ownerKey);
			int fallback = adv ? group.DefaultPersonalPriority : PlayerDefaultsEntry.DefaultPriorityValue;
			return Model.GetPersonalPriority(ownerKey, group.Id, fallback);
		}

		public bool IsConsumableForbidden(string ownerKey, string consumableId) =>
			Model.IsConsumableForbidden(ownerKey, consumableId);

		public bool GetAdvancedPersonalPriorities(string ownerKey) =>
			Model.GetAdvancedPersonalPriorities(ownerKey, false);

		public void GetAutoDisinfect(string ownerKey, out bool enabled, out int minGerms) =>
			Model.GetAutoDisinfect(ownerKey, out enabled, out minGerms);

		// ---- Local / network mutations ----

		public void SetPersonalPriority(string ownerKey, ChoreGroup group, int value)
		{
			if (group == null || !PlayerDefaultsModel.TryNormalizeOwner(ownerKey, out string key))
				return;
			int clamped = PlayerDefaultsModel.ClampPriority(value);
			if (IsAuthority)
			{
				if (Model.SetPersonalPriority(key, group.Id, clamped))
					NotifyAndBroadcast();
			}
			else
			{
				Model.SetPersonalPriority(key, group.Id, clamped, bumpVersion: false);
				NotifyLocalOnly();
				SendRequest(key, PlayerDefaultsAction.SetPersonalPriority, group.Id, clamped, false);
			}
		}

		public void ResetPersonalPriorities(string ownerKey)
		{
			if (!PlayerDefaultsModel.TryNormalizeOwner(ownerKey, out string key))
				return;
			bool adv = GetAdvancedPersonalPriorities(key);
			var defaults = BuildDefaultPriorityList(adv);
			if (IsAuthority)
			{
				if (Model.ResetPersonalPriorities(key, defaults))
					NotifyAndBroadcast();
			}
			else
			{
				Model.ResetPersonalPriorities(key, defaults, bumpVersion: false);
				NotifyLocalOnly();
				SendRequest(key, PlayerDefaultsAction.ResetPersonalPriorities, string.Empty, 0, adv);
			}
		}

		public void SetConsumablePermitted(string ownerKey, string consumableId, bool permitted)
		{
			if (string.IsNullOrEmpty(consumableId) || !PlayerDefaultsModel.TryNormalizeOwner(ownerKey, out string key))
				return;
			if (IsAuthority)
			{
				if (Model.SetConsumablePermitted(key, consumableId, permitted))
					NotifyAndBroadcast();
			}
			else
			{
				Model.SetConsumablePermitted(key, consumableId, permitted, bumpVersion: false);
				NotifyLocalOnly();
				SendRequest(key, PlayerDefaultsAction.SetConsumablePermitted, consumableId, 0, permitted);
			}
		}

		public void SetAdvancedPersonalPriorities(string ownerKey, bool enabled)
		{
			if (!PlayerDefaultsModel.TryNormalizeOwner(ownerKey, out string key))
				return;
			if (IsAuthority)
			{
				if (Model.SetAdvancedPersonalPriorities(key, enabled))
					NotifyAndBroadcast();
			}
			else
			{
				Model.SetAdvancedPersonalPriorities(key, enabled, bumpVersion: false);
				NotifyLocalOnly();
				SendRequest(key, PlayerDefaultsAction.SetAdvancedPersonalPriorities, string.Empty, 0, enabled);
			}
		}

		public void SetAutoDisinfect(string ownerKey, bool enabled, int minGerms)
		{
			if (!PlayerDefaultsModel.TryNormalizeOwner(ownerKey, out string key))
				return;
			int clamped = PlayerDefaultsModel.ClampGermThreshold(minGerms);
			if (IsAuthority)
			{
				if (Model.SetAutoDisinfect(key, enabled, clamped))
				{
					NotifyAndBroadcast();
					RefreshHostAutoDisinfectables();
				}
			}
			else
			{
				Model.SetAutoDisinfect(key, enabled, clamped, bumpVersion: false);
				NotifyLocalOnly();
				SendRequest(key, PlayerDefaultsAction.SetAutoDisinfect, string.Empty, clamped, enabled);
			}
		}

		// ---- Host request / sync lifecycle ----

		internal void HandleClientRequest(PlayerDefaultsRequestPacket req)
		{
			if (!IsAuthority || !IsPerPlayer || req == null)
				return;
			string owner = req.OwnerKey;
			if (string.IsNullOrEmpty(owner) && !PlayerIdentityService.TryGetPlayerKey(req.SenderId, out owner))
				return;
			if (!PlayerDefaultsModel.TryNormalizeOwner(owner, out string key))
				return;

			bool changed = false;
			bool refreshDisinfect = false;
			switch (req.Action)
			{
				case PlayerDefaultsAction.SetPersonalPriority:
					changed = Model.SetPersonalPriority(key, req.Key, req.IntValue);
					break;
				case PlayerDefaultsAction.ResetPersonalPriorities:
					changed = Model.ResetPersonalPriorities(key, BuildDefaultPriorityList(Model.GetAdvancedPersonalPriorities(key, req.BoolValue)));
					break;
				case PlayerDefaultsAction.SetConsumablePermitted:
					changed = Model.SetConsumablePermitted(key, req.Key, req.BoolValue);
					break;
				case PlayerDefaultsAction.SetAdvancedPersonalPriorities:
					changed = Model.SetAdvancedPersonalPriorities(key, req.BoolValue);
					break;
				case PlayerDefaultsAction.SetAutoDisinfect:
					changed = Model.SetAutoDisinfect(key, req.BoolValue, req.IntValue);
					refreshDisinfect = changed;
					break;
			}

			if (changed)
			{
				NotifyAndBroadcast();
				if (refreshDisinfect)
					RefreshHostAutoDisinfectables();
			}
		}

		internal void ApplyHostSnapshot(PlayerDefaultsSnapshot snapshot)
		{
			TryResolve();
			if (IsAuthority || snapshot == null)
				return;
			if (!Model.ApplySnapshot(snapshot))
				return;
			NotifyLocalOnly();
		}

		public static void OnClientReady(ulong connectionId)
		{
			var state = Instance;
			if (state == null || !state.IsPerPlayer || !MultiplayerSession.IsHostInSession)
				return;
			PacketSender.SendToPlayer(connectionId, new PlayerDefaultsStatePacket { Snapshot = state.Model.BuildSnapshot() }, PacketSendMode.Reliable);
		}

		public static void OnHomeClaimed(int worldId, string key, ClaimOutcome outcome)
		{
			var state = Instance;
			if (!ClaimOutcomes.IsAccepted(outcome) || state == null || !state.IsPerPlayer || !state.IsAuthority)
				return;
			// Ensure each newly claimed player has a clean vanilla-defaults entry (not inheriting host's edits).
			if (!state.Model.TryGet(key, out _))
			{
				state.Model.GetOrCreate(key);
				state.NotifyAndBroadcast();
			}
			else
			{
				state.InvalidateWorldCache();
			}
		}

		private void SendRequest(string ownerKey, PlayerDefaultsAction action, string key, int intValue, bool boolValue)
		{
			if (!MultiplayerSession.InActiveSession)
				return;
			PacketSender.SendToHost(new PlayerDefaultsRequestPacket
			{
				SenderId = MultiplayerSession.LocalUserID,
				OwnerKey = ownerKey,
				Action = action,
				Key = key ?? string.Empty,
				IntValue = intValue,
				BoolValue = boolValue,
			}, PacketSendMode.Reliable);
		}

		private void NotifyLocalOnly()
		{
			InvalidateWorldCache();
			OnChanged?.Invoke();
		}

		private void NotifyAndBroadcast()
		{
			InvalidateWorldCache();
			if (IsAuthority && MultiplayerSession.IsHostInSession)
				PacketSender.SendToAllClients(new PlayerDefaultsStatePacket { Snapshot = Model.BuildSnapshot() }, PacketSendMode.Reliable);
			OnChanged?.Invoke();
		}

		private static List<KeyValuePair<string, int>> BuildDefaultPriorityList(bool advanced)
		{
			var list = new List<KeyValuePair<string, int>>();
			var groups = Db.Get()?.ChoreGroups?.resources;
			if (groups != null)
			{
				for (int i = 0; i < groups.Count; i++)
				{
					var g = groups[i];
					if (g != null && g.userPrioritizable)
						list.Add(new KeyValuePair<string, int>(g.Id, advanced ? g.DefaultPersonalPriority : PlayerDefaultsEntry.DefaultPriorityValue));
				}
			}
			return list;
		}

		private static void RefreshHostAutoDisinfectables()
		{
			if (!MultiplayerSession.IsHost)
				return;
			try
			{
				var items = UnityEngine.Object.FindObjectsByType<AutoDisinfectable>(UnityEngine.FindObjectsSortMode.None);
				if (items == null) return;
				for (int i = 0; i < items.Length; i++)
					items[i]?.RefreshChore();
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[PerPlayer] AutoDisinfect refresh failed: {ex.Message}");
			}
		}
	}
}
