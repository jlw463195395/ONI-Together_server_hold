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
		private PlayerDefaultsSnapshot _pendingHostSnapshot;
		private readonly object _resolveLock = new object();
		private volatile bool _resolved;
		private volatile bool _shared;
		private int _mainThreadId;
		private int _cachedOwnershipVersion = -1;
		private int _cachedModelVersion = -1;
		private int _cachedUniformOwnershipVersion = -1;
		private int _cachedUniformModelVersion = -1;
		private int _cachedUniformWorldCount = -1;
		private bool _uniformAdv;
		private bool _uniformAdvValue;
		private bool _uniformAutoDisinfect;
		private bool _uniformAutoEnabled;
		private int _uniformAutoMinGerms;

		// Immutable snapshot published on the main thread for lock-free worker-thread reads
		// inside Chore.Precondition.Context.SetPriority (MultithreadedCollectChoreContext).
		internal sealed class ThreadSafeAdvancedSnapshot
		{
			public static readonly ThreadSafeAdvancedSnapshot Inactive = new ThreadSafeAdvancedSnapshot(false, true, false, null);

			public readonly bool IsPerPlayer;
			public readonly bool IsUniform;
			public readonly bool UniformValue;
			public readonly bool[] PerWorld;

			public ThreadSafeAdvancedSnapshot(bool isPerPlayer, bool isUniform, bool uniformValue, bool[] perWorld)
			{
				IsPerPlayer = isPerPlayer;
				IsUniform = isUniform;
				UniformValue = uniformValue;
				PerWorld = perWorld;
			}
		}

		private volatile ThreadSafeAdvancedSnapshot _advancedSnapshot = ThreadSafeAdvancedSnapshot.Inactive;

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

		public bool IsPerPlayer => (_resolved || TryResolve()) && _shared;

		public static bool Active => Instance != null && Instance.IsPerPlayer;

		internal bool IsMainThread => _mainThreadId != 0 && System.Threading.Thread.CurrentThread.ManagedThreadId == _mainThreadId;

		internal static ThreadSafeAdvancedSnapshot GetThreadSafeAdvancedSnapshot()
		{
			var inst = Instance;
			return inst != null ? inst._advancedSnapshot : ThreadSafeAdvancedSnapshot.Inactive;
		}

		internal void EnsureSnapshotReadyOnMainThread()
		{
			if (_mainThreadId == 0)
				_mainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
			if (!_resolved && !TryResolve())
				return;
			if (!_shared)
			{
				_advancedSnapshot = ThreadSafeAdvancedSnapshot.Inactive;
				return;
			}
			EnsureUniformCache();
		}

		static PlayerDefaultsState()
		{
			PerPlayerOwnership.OnOwnershipChanged += () => Instance?.InvalidateWorldCache();
		}

		public override void OnPrefabInit()
		{
			base.OnPrefabInit();
			_mainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
			Instance = this;
		}

		public override void OnSpawn()
		{
			base.OnSpawn();
			_mainThreadId = System.Threading.Thread.CurrentThread.ManagedThreadId;
			EnsureSnapshotReadyOnMainThread();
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
			if (IsAuthority && _shared)
				MirrorStartOwnerToVanilla();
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

		private void MirrorStartOwnerToVanilla()
		{
			string owner = ResolvePolicyOwnerForWorld(PerPlayerOwnership.StartWorldId());
			if (string.IsNullOrEmpty(owner) || !Model.TryGet(owner, out var entry))
				return;
			if (Game.Instance != null)
				Game.Instance.advancedPersonalPriorities = entry.AdvancedPersonalPriorities;
			if (SaveGame.Instance != null)
			{
				SaveGame.Instance.enableAutoDisinfect = entry.EnableAutoDisinfect;
				SaveGame.Instance.minGermCountForDisinfect = entry.MinGermCountForDisinfect;
			}
			if (Immigration.Instance?.defaultPersonalPriorities != null && Db.Get()?.ChoreGroups?.resources != null)
			{
				foreach (var group in Db.Get().ChoreGroups.resources)
				{
					if (group != null && group.userPrioritizable && entry.PersonalPriorities.TryGetValue(group.Id, out int val))
						Immigration.Instance.defaultPersonalPriorities[group.IdHash] = val;
				}
			}
			if (ConsumerManager.instance?.DefaultForbiddenTagsList != null)
			{
				ConsumerManager.instance.DefaultForbiddenTagsList.Clear();
				foreach (string tagName in entry.ForbiddenConsumables)
				{
					if (!string.IsNullOrEmpty(tagName))
						ConsumerManager.instance.DefaultForbiddenTagsList.Add(tagName.ToTag());
				}
			}
		}

		private bool TryResolve()
		{
			if (_resolved)
				return true;
			// Never run Unity / Dictionary initialization on GlobalJobManager worker threads.
			if (_mainThreadId != 0 && System.Threading.Thread.CurrentThread.ManagedThreadId != _mainThreadId)
				return false;
			lock (_resolveLock)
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
				_shared = universe.IsSharedUniverse;

				if (!IsAuthority && _pendingHostSnapshot != null)
				{
					Model.ApplySnapshot(_pendingHostSnapshot);
					_pendingHostSnapshot = null;
				}

				// Migrate legacy saves (no saved per-player defaults yet) BEFORE setting _resolved = true
				// so reading vanilla Immigration defaults cannot recurse into our Harmony prefix.
				if (IsAuthority && _shared && (_saved == null || !_saved.HasData))
				{
					string seedOwner = PerPlayerOwnership.StartWorldOwner();
					if (string.IsNullOrEmpty(seedOwner) && !SharedUniverseSettings.IsDedicatedServer)
						seedOwner = PerPlayerOwnership.LocalKey;
					if (!string.IsNullOrEmpty(seedOwner))
						SeedEntryFromVanilla(seedOwner);
				}
				_resolved = true;
				InvalidateWorldCache();
				if (_shared)
					EnsureUniformCache();
				else
					_advancedSnapshot = ThreadSafeAdvancedSnapshot.Inactive;
				return true;
			}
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

		internal static string CurrentScopedOwner => _scopedApplyOwner;
		internal static string BeginApplyForOwner(string ownerKey)
		{
			string prev = _scopedApplyOwner;
			_scopedApplyOwner = ownerKey;
			return prev;
		}
		internal static void EndApplyForOwner(string previous = null) => _scopedApplyOwner = previous;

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
			_cachedUniformOwnershipVersion = -1;
			_cachedUniformModelVersion = -1;
			_cachedUniformWorldCount = -1;
			Array.Clear(_worldCachePopulated, 0, _worldCachePopulated.Length);
			if (_resolved && _shared && IsMainThread)
				EnsureUniformCache();
			else if (!_shared)
				_advancedSnapshot = ThreadSafeAdvancedSnapshot.Inactive;
		}

		private void EnsureUniformCache()
		{
			var worlds = ClusterManager.Instance?.WorldContainers;
			int worldCount = worlds != null ? worlds.Count : 0;
			int ov = PerPlayerOwnership.OwnershipVersion;
			int mv = Model.Version;
			if (_cachedUniformOwnershipVersion == ov && _cachedUniformModelVersion == mv && _cachedUniformWorldCount == worldCount)
				return;

			_cachedUniformOwnershipVersion = ov;
			_cachedUniformModelVersion = mv;
			_cachedUniformWorldCount = worldCount;

			bool first = true;
			bool advAllSame = true, advRef = false;
			bool autoAllSame = true, autoEnRef = true;
			int autoGermsRef = PlayerDefaultsEntry.DefaultMinGermCount;
			bool[] perWorldCopy = null;

			if (worlds != null)
			{
				for (int i = 0; i < worlds.Count; i++)
				{
					var w = worlds[i];
					if (w == null) continue;
					bool adv = GetAdvancedPrioritiesForWorld(w.id);
					GetAutoDisinfectForWorld(w.id, out bool en, out int germs);
					if (first)
					{
						advRef = adv;
						autoEnRef = en;
						autoGermsRef = germs;
						first = false;
					}
					else
					{
						if (adv != advRef) advAllSame = false;
						if (en != autoEnRef || germs != autoGermsRef) autoAllSame = false;
					}
				}
			}

			_uniformAdv = !first && advAllSame;
			_uniformAdvValue = advRef;
			_uniformAutoDisinfect = !first && autoAllSame;
			_uniformAutoEnabled = autoEnRef;
			_uniformAutoMinGerms = autoGermsRef;

			if (!_uniformAdv && worlds != null)
			{
				perWorldCopy = new bool[_worldAdvancedCache.Length];
				for (int i = 0; i < worlds.Count; i++)
				{
					var w = worlds[i];
					if (w != null && w.id >= 0 && w.id < perWorldCopy.Length)
						perWorldCopy[w.id] = _worldAdvancedCache[w.id];
				}
			}
			_advancedSnapshot = _shared
				? new ThreadSafeAdvancedSnapshot(true, _uniformAdv, _uniformAdvValue, perWorldCopy)
				: ThreadSafeAdvancedSnapshot.Inactive;
		}

		public bool TryGetUniformAdvanced(out bool adv)
		{
			EnsureUniformCache();
			adv = _uniformAdvValue;
			return _uniformAdv;
		}

		public bool TryGetUniformAutoDisinfect(out bool enabled, out int minGerms)
		{
			EnsureUniformCache();
			enabled = _uniformAutoEnabled;
			minGerms = _uniformAutoMinGerms;
			return _uniformAutoDisinfect;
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
			bool fallbackAuto = SaveGame.Instance == null || SaveGame.Instance.enableAutoDisinfect;
			int fallbackGerms = SaveGame.Instance != null ? SaveGame.Instance.minGermCountForDisinfect : PlayerDefaultsEntry.DefaultMinGermCount;

			// Align missing-entry fallback with GetAdvancedPersonalPriorities (default false, never host's Game.advancedPersonalPriorities).
			_worldAdvancedCache[worldId] = Model.GetAdvancedPersonalPriorities(owner, false);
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
			string senderKey = null;
			bool hasSenderKey = req.SenderId != 0 && PlayerIdentityService.TryGetPlayerKey(req.SenderId, out senderKey)
				&& PlayerDefaultsModel.TryNormalizeOwner(senderKey, out senderKey);

			string owner = req.OwnerKey;
			if (string.IsNullOrEmpty(owner) && hasSenderKey)
				owner = senderKey;
			if (!PlayerDefaultsModel.TryNormalizeOwner(owner, out string key))
				return;

			// Enforce per-player isolation: remote clients may only edit their own PlayerDefaults entry.
			if (req.SenderId != 0 && req.SenderId != MultiplayerSession.HostUserID && hasSenderKey
				&& !string.Equals(key, senderKey, StringComparison.Ordinal))
			{
				DebugConsole.LogWarning($"[PerPlayer] Rejected cross-player PlayerDefaults request {req.Action} from {PlayerKey.Abbreviate(senderKey)} targeting {PlayerKey.Abbreviate(key)}.");
				if (MultiplayerSession.IsHostInSession)
					PacketSender.SendToPlayer(req.SenderId, new PlayerDefaultsStatePacket { Snapshot = Model.BuildSnapshot() }, PacketSendMode.Reliable);
				return;
			}

			bool changed = false;
			bool refreshDisinfect = false;
			switch (req.Action)
			{
				case PlayerDefaultsAction.SetPersonalPriority:
					var cg = !string.IsNullOrEmpty(req.Key) ? Db.Get()?.ChoreGroups?.TryGet(req.Key) : null;
					if (cg != null && cg.userPrioritizable)
						changed = Model.SetPersonalPriority(key, cg.Id, req.IntValue);
					break;
				case PlayerDefaultsAction.ResetPersonalPriorities:
					changed = Model.ResetPersonalPriorities(key, BuildDefaultPriorityList(Model.GetAdvancedPersonalPriorities(key, req.BoolValue)));
					break;
				case PlayerDefaultsAction.SetConsumablePermitted:
					if (!string.IsNullOrEmpty(req.Key) && req.Key.Length <= 128)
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
				DebugConsole.Log($"[PerPlayer] Applied PlayerDefaults {req.Action} ({req.Key}={req.IntValue}/{req.BoolValue}) for {PlayerKey.Abbreviate(key)}.");
				NotifyAndBroadcast();
				if (refreshDisinfect)
					RefreshHostAutoDisinfectables();
			}
		}

		internal void ApplyHostSnapshot(PlayerDefaultsSnapshot snapshot)
		{
			if (snapshot == null)
				return;
			if (!TryResolve())
			{
				// Save snapshot until TryResolve() completes so Model.Restore(_saved) cannot overwrite it.
				if (!WorldImmigrationState.IsClientRoleNow())
					return;
				_pendingHostSnapshot = snapshot;
				return;
			}
			if (IsAuthority)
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

		public static void EnsureOwnerEntry(string key)
		{
			var state = Instance;
			if (state == null || !state.IsPerPlayer || !state.IsAuthority)
				return;
			if (!state.Model.TryGet(key, out _))
			{
				if (state.Model.GetOrCreate(key) == null)
					DebugConsole.LogWarning($"[PerPlayer] PlayerDefaults table full ({PlayerDefaultsModel.MaxOwners}); could not create entry for {PlayerKey.Abbreviate(key)}.");
				else
					state.NotifyAndBroadcast();
			}
		}

		public static void OnHomeClaimed(int worldId, string key, ClaimOutcome outcome)
		{
			var state = Instance;
			if (!ClaimOutcomes.IsAccepted(outcome) || state == null || !state.IsPerPlayer || !state.IsAuthority)
				return;
			// Ensure each newly claimed player has a clean vanilla-defaults entry (not inheriting host's edits).
			if (!state.Model.TryGet(key, out _))
			{
				if (state.Model.GetOrCreate(key) != null)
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
