using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Reflection;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Packets;
using ONI_Together.Networking.Synchronization;
using ONI_Together.SharedUniverse;
using Shared.Helpers;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using Shared.Profiling;
using Shared.Sync;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components
{
    public class OxySyncManager : MonoBehaviour
    {
        public static OxySyncManager? Instance { get; private set; }

        private const int WheelSize = OxySyncWheelMath.WheelSize;
        private const int WheelMask = OxySyncWheelMath.WheelMask;

        private readonly List<ISyncBehaviour> _behaviours = new();
        private readonly Dictionary<ISyncBehaviour, int> _allIndex = new();
        private readonly List<ISyncBehaviour> _transformBehaviours = new();
        private readonly Dictionary<ISyncBehaviour, int> _transformIndex = new();
        private readonly List<ISyncBehaviour>[] _wheel = CreateWheel();
        private readonly Dictionary<ISyncBehaviour, (int Slot, int Index)> _wheelPos = new();
        private readonly Dictionary<NetworkBehaviour, NativeSyncBehaviour> _nativeToAdapter = new();
        private readonly Dictionary<(int Group, PacketSendMode Mode), List<(int Hash, Variant Value)>> _changedByGroup = new();
        private readonly Stack<List<(int Hash, Variant Value)>> _changeListPool = new();
        private readonly Dictionary<int, HashSet<ISyncBehaviour>> _behavioursByGroup = new();
        private readonly HashSet<int> _indexGroupScratch = new();

        private readonly BehaviourLookupIndex<ISyncBehaviour> _behaviourLookup = new();
        private readonly Dictionary<int, List<ISyncBehaviour>> _behavioursByObjectId = new();
        private readonly Dictionary<ISyncBehaviour, int> _objectIdByBehaviour = new();

        private static readonly Dictionary<Type, bool> _fixedGroupAttrCache = new();
        private static readonly double StopwatchTicksToMs = 1000.0 / Stopwatch.Frequency;
        private double _tickAccumulator;
        private double _nextClientWorldMoveTime;
        private int _wheelSlot;
        private int _spawnStagger;
        private const double NON_TRANSFORM_BUDGET_MS_LISTEN = 2.5;
        private const double NON_TRANSFORM_BUDGET_MS_DEDICATED = 5.0;
        private const double CLIENT_WORLD_MOVE_INTERVAL = 2.0;

        private static List<ISyncBehaviour>[] CreateWheel()
        {
            var wheel = new List<ISyncBehaviour>[WheelSize];
            for (int i = 0; i < WheelSize; i++)
                wheel[i] = new List<ISyncBehaviour>();
            return wheel;
        }

        private static bool IsFixedInterestGroupType(Type type)
        {
            if (_fixedGroupAttrCache.TryGetValue(type, out bool fixedGroup))
                return fixedGroup;
            fixedGroup = type.GetCustomAttribute<FixedInterestGroupAttribute>() != null;
            _fixedGroupAttrCache[type] = fixedGroup;
            return fixedGroup;
        }

        public int RegisteredCount => _behaviours.Count;
        public IReadOnlyList<ISyncBehaviour> AllBehaviours => _behaviours;

        /// <summary>
        /// Native (ONI Together) behaviours only, for tooling that needs the typed
        /// <see cref="Shared.OxySync.NetworkBehaviour"/> surface (e.g. the debug inspector).
        /// </summary>
        public IReadOnlyList<NetworkBehaviour> NativeBehaviours
        {
            get
            {
                var result = new List<NetworkBehaviour>(_behaviours.Count);
                for (int i = 0; i < _behaviours.Count; i++)
                {
                    if (_behaviours[i] is NativeSyncBehaviour native && !native.IsDestroyed)
                        result.Add(native.Native);
                }
                return result;
            }
        }

        /// <summary>
        /// Behaviours that came from the ONI_Together_API assembly, exposed for the debug inspector.
        /// </summary>
        public IReadOnlyList<ForeignSyncBehaviour> ForeignBehaviours
        {
            get
            {
                var result = new List<ForeignSyncBehaviour>(_behaviours.Count);
                for (int i = 0; i < _behaviours.Count; i++)
                {
                    if (_behaviours[i] is ForeignSyncBehaviour foreign && !foreign.IsDestroyed)
                        result.Add(foreign);
                }
                return result;
            }
        }

        /// <summary>
        /// Adds or fetches a <see cref="NetworkIdentity"/> on a GameObject and resolves its NetId,
        /// preferring a supplied override. Shared by the native OxySync path and the API bridge.
        /// </summary>
        public static int SetOrGetIdentity(GameObject go, int netId)
        {
            var identity = go.AddOrGet<NetworkIdentity>();
            if (netId != 0)
                identity.OverrideNetId(netId);
            else if (identity.NetId == 0)
                identity.RegisterIdentity();
            return identity.NetId;
        }

        /// <summary>
        /// Adds a <see cref="NetworkIdentity"/> to a GameObject and registers it if it has no NetId,
        /// returning the resolved NetId. Equivalent to <see cref="SetOrGetIdentity"/> with no override.
        /// </summary>
        public static int AddIdentity(GameObject go)
        {
            var identity = go.AddOrGet<NetworkIdentity>();
            if (identity.NetId == 0)
                identity.RegisterIdentity();
            return identity.NetId;
        }

        /// <summary>
        /// Reads the NetId of an existing <see cref="NetworkIdentity"/> on a GameObject without
        /// creating or registering one. Returns 0 when none exists.
        /// </summary>
        public static int GetIdentity(GameObject go)
        {
            if (go == null)
                return 0;

            return go.TryGetComponent<NetworkIdentity>(out var identity) && identity != null
                ? identity.NetId
                : 0;
        }

        /// <summary>
        /// Forces a <see cref="NetworkIdentity"/> on a GameObject to a specific NetId.
        /// </summary>
        public static int OverrideIdentity(GameObject go, int netId)
        {
            var identity = go.AddOrGet<NetworkIdentity>();
            identity.OverrideNetId(netId);
            return identity.NetId;
        }

        public static bool TryGetBehaviour(int NetId, int BehaviourId, out NetworkBehaviour behaviour)
        {
            behaviour = null;
            if (Instance == null)
                return false;

            if (Instance._behaviourLookup.TryGet(NetId, BehaviourId, out var syncBehaviour)
                && syncBehaviour is NativeSyncBehaviour native)
            {
                if (syncBehaviour.IsDestroyed)
                {
                    Instance._behaviourLookup.Remove(syncBehaviour);
                    return false;
                }
                behaviour = native.Native;
                return true;
            }
            return false;
        }

        public static bool TryGetSyncBehaviour(int NetId, int BehaviourId, out ISyncBehaviour behaviour)
        {
            if (Instance == null)
            {
                behaviour = null;
                return false;
            }

            if (Instance._behaviourLookup.TryGet(NetId, BehaviourId, out behaviour))
            {
                if (behaviour == null || behaviour.IsDestroyed)
                {
                    if (behaviour != null)
                        Instance._behaviourLookup.Remove(behaviour);
                    behaviour = null;
                    return false;
                }
                return true;
            }
            return false;
        }

        private void Awake()
        {
            Instance = this;

            NetworkBehaviour.OnSpawned += Register;
            NetworkBehaviour.OnBehaviourCleanUp += Unregister;
            NetworkIdentity.OnNetIdChanged += HandleNetIdChanged;

            NetworkBehaviour.NetIdQuery = (behaviour) =>
            {
                var id = behaviour._cachedIdentityObj as NetworkIdentity;
                if (id == null && !behaviour.IsNullOrDestroyed())
                {
                    behaviour.TryGetComponent(out id);
                    if (id != null)
                        behaviour._cachedIdentityObj = id;
                }
                return id != null ? id.NetId : 0;
            };

            NetworkBehaviour.NetIdSetter = (behaviour, newNetId) => behaviour.gameObject.AddOrGet<NetworkIdentity>().OverrideNetId(newNetId);

            NetIdentityHelper.SetIdentity = SetOrGetIdentity;
            NetIdentityHelper.AddIdentity = AddIdentity;
            NetIdentityHelper.GetIdentity = GetIdentity;
            NetIdentityHelper.OverrideIdentity = OverrideIdentity;

            NetworkBehaviour.LogWarning = (msg) => DebugConsole.LogWarning(msg);

            NetworkBehaviour.IsHostQuery = () => MultiplayerSession.IsHost;
            NetworkBehaviour.IsClientQuery = () => MultiplayerSession.IsClient;
            NetworkBehaviour.InSessionQuery = () => MultiplayerSession.InActiveSession;

            NetworkBehaviour.SendCommandToHost = (netId, behaviourId, methodHash, args, sendType) =>
            {
                PacketSender.SendToHost(new CommandPacket
                {
                    NetId = netId,
                    BehaviourId = behaviourId,
                    MethodHash = methodHash,
                    Args = args,
                }, (PacketSendMode)sendType);
                return true;
            };

            NetworkBehaviour.SendClientRpcToAll = (netId, behaviourId, methodHash, args, sendType) =>
            {
                PacketSender.SendToAllClients(new ClientRpcPacket
                {
                    NetId = netId,
                    BehaviourId = behaviourId,
                    MethodHash = methodHash,
                    Args = args,
                    TargetPlayerId = ulong.MaxValue,
                }, (PacketSendMode)sendType);
                return true;
            };

            NetworkBehaviour.SendClientRpcToGroup = (group, netId, behaviourId, methodHash, args, sendType) =>
            {
                PacketSender.SendToGroup(group, new ClientRpcPacket
                {
                    NetId = netId,
                    BehaviourId = behaviourId,
                    MethodHash = methodHash,
                    Args = args,
                    TargetPlayerId = ulong.MaxValue,
                }, (PacketSendMode)sendType);
                return true;
            };

            NetworkBehaviour.LocalUserIdQuery = () => MultiplayerSession.LocalUserID;
            NetworkTransform.GetCurrentRttMs = () => NetworkConfig.CurrentRttMs;

            NetworkBehaviour.SendTargetRpcToPlayer = (targetPlayer, netId, behaviourId, methodHash, args, sendType) =>
            {
                PacketSender.SendToPlayer(targetPlayer, new ClientRpcPacket
                {
                    NetId = netId,
                    BehaviourId = behaviourId,
                    MethodHash = methodHash,
                    Args = args,
                    TargetPlayerId = targetPlayer,
                }, (PacketSendMode)sendType);
                return true;
            };
        }

        private void OnDestroy()
        {
            NetworkBehaviour.OnSpawned -= Register;
            NetworkBehaviour.OnBehaviourCleanUp -= Unregister;
            NetworkIdentity.OnNetIdChanged -= HandleNetIdChanged;

            if (Instance == this)
                Instance = null;
        }

		private void Register(NetworkBehaviour behaviour)
		{
            if (behaviour == null) return;
            if (_nativeToAdapter.ContainsKey(behaviour)) return;
            var adapter = new NativeSyncBehaviour(behaviour);
            _nativeToAdapter[behaviour] = adapter;
            RegisterSyncBehaviour(adapter);
		}

        private static bool IsTransformBehaviour(ISyncBehaviour behaviour)
            => behaviour is NativeSyncBehaviour native && native.Native is NetworkTransform;

        /// <summary>
        /// Registers an already-adapted behaviour. Used by the native path (via <see cref="Register"/>)
        /// and by <c>OxySync_API_Helper</c> for behaviours loaded from the ONI Together API assembly.
        /// </summary>
        public void RegisterSyncBehaviour(ISyncBehaviour behaviour)
        {
            if (behaviour == null) return;

            bool added = false;
            if (!_allIndex.ContainsKey(behaviour))
            {
                _allIndex[behaviour] = _behaviours.Count;
                _behaviours.Add(behaviour);
                added = true;
            }

            behaviour.RefreshSyncVars();

            // If a NetworkBehaviour spawns before its sibling NetworkIdentity.OnSpawn() has run
            // (for example, worldgen/hatched critters or food), assign the identity eagerly so
            // BehaviourId resolution uses the real NetId instead of 0.
            var go = behaviour.GameObject;
            if (behaviour.NetId == 0 && go != null && go.TryGetComponent<NetworkIdentity>(out var siblingIdentity) && siblingIdentity.NetId == 0)
            {
                siblingIdentity.RegisterIdentity();
            }

            TrackBehaviourObject(behaviour, go);
            ReindexLookup(behaviour, behaviour.NetId);
            AssignChunkInterestGroupIfNeeded(behaviour);

            IndexBehaviour(behaviour);

            if (added)
            {
                if (IsTransformBehaviour(behaviour))
                {
                    _transformIndex[behaviour] = _transformBehaviours.Count;
                    _transformBehaviours.Add(behaviour);
                }
                else
                {
                    ScheduleInWheel(behaviour, staggerInitial: true);
                }
            }
        }

        private void Unregister(NetworkBehaviour behaviour)
        {
            if (behaviour == null) return;
            if (Instance == null) return;

            if (_nativeToAdapter.TryGetValue(behaviour, out var adapter))
            {
                _nativeToAdapter.Remove(behaviour);
                UnregisterSyncBehaviour(adapter);
                return;
            }
        }

        private static void SwapRemoveIndexed(List<ISyncBehaviour> list, Dictionary<ISyncBehaviour, int> indexMap, ISyncBehaviour item)
        {
            if (!indexMap.TryGetValue(item, out int idx))
                return;
            indexMap.Remove(item);
            int last = list.Count - 1;
            if (idx != last)
            {
                var moved = list[last];
                list[idx] = moved;
                indexMap[moved] = idx;
            }
            list.RemoveAt(last);
        }

        private void ScheduleInWheel(ISyncBehaviour behaviour, bool staggerInitial)
        {
            int ticksAhead = OxySyncWheelMath.ComputeTicksAhead(behaviour.SyncInterval, GameServer.TickInterval);
            int targetSlot = OxySyncWheelMath.ComputeTargetSlot(_wheelSlot, ticksAhead, staggerInitial, _spawnStagger++);
            var list = _wheel[targetSlot];
            _wheelPos[behaviour] = (targetSlot, list.Count);
            list.Add(behaviour);
        }

        private void RemoveFromWheel(ISyncBehaviour behaviour)
        {
            if (!_wheelPos.TryGetValue(behaviour, out var pos))
                return;
            _wheelPos.Remove(behaviour);
            if (pos.Slot < 0)
                return; // currently popped by active tick loop
            var list = _wheel[pos.Slot];
            int last = list.Count - 1;
            if (pos.Index != last)
            {
                var moved = list[last];
                list[pos.Index] = moved;
                _wheelPos[moved] = (pos.Slot, pos.Index);
            }
            list.RemoveAt(last);
        }

        /// <summary>
        /// Unregisters an adapted behaviour. Used by the native path and the API bridge.
        /// </summary>
        public void UnregisterSyncBehaviour(ISyncBehaviour behaviour)
        {
            if (behaviour == null) return;

            if (_allIndex.ContainsKey(behaviour))
            {
                SwapRemoveIndexed(_behaviours, _allIndex, behaviour);
                if (IsTransformBehaviour(behaviour))
                    SwapRemoveIndexed(_transformBehaviours, _transformIndex, behaviour);
                else
                    RemoveFromWheel(behaviour);
            }
            // Use ReferenceEquals because UnityEngine.Object overrides != null to return false on destroyed
            // instances, which bypassed removal and leaked every destroyed NetworkBehaviour in _nativeToAdapter.
            if (behaviour is NativeSyncBehaviour native && !ReferenceEquals(native.Native, null))
                _nativeToAdapter.Remove(native.Native);

            _behaviourLookup.Remove(behaviour);
            UntrackBehaviourObject(behaviour);

            RemoveBehaviourFromGroupIndex(behaviour, behaviour.InterestGroup);
            int fieldCount = behaviour.SyncVarCount;
            for (int i = 0; i < fieldCount; i++)
            {
                int g = behaviour.GetSyncVar(i).InterestGroup;
                if (g != -1)
                    RemoveBehaviourFromGroupIndex(behaviour, g);
            }
        }

        private void Update()
        {
            ONI_Together.DebugTools.NetPerf.OnFrame();
            if (!MultiplayerSession.IsHost)
            {
                if (MultiplayerSession.InActiveSession)
                {
                    double clientNow = MonotonicClock.Seconds;
                    if (clientNow >= _nextClientWorldMoveTime)
                    {
                        _nextClientWorldMoveTime = clientNow + CLIENT_WORLD_MOVE_INTERVAL;
                        StatusItemsSyncer.CheckDuplicantWorldMoves();
                    }
                }
                return;
            }
            if (_behaviours.Count == 0) return;

            _tickAccumulator += Time.unscaledDeltaTime;
            double maxAccum = GameServer.TickInterval * (double)GameServer.MaxMissedTicks;
            if (_tickAccumulator > maxAccum)
                _tickAccumulator = maxAccum;
            if (_tickAccumulator < GameServer.TickInterval)
                return;
            _tickAccumulator -= GameServer.TickInterval;
            ONI_Together.DebugTools.NetStats.RecordServerTick();

            long startTicks = Stopwatch.GetTimestamp();
            long startAlloc = ONI_Together.DebugTools.NetPerf.ThreadAllocatedBytes();
            _tickSubscribedVisits = 0;
            int totalChanges = 0;
            double now = MonotonicClock.Seconds;
            long tickTimestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            double nonTransformBudgetMs = MultiplayerSession.IsDedicatedServer
                ? NON_TRANSFORM_BUDGET_MS_DEDICATED
                : NON_TRANSFORM_BUDGET_MS_LISTEN;

            // Pass 1: Process only NetworkTransform behaviours directly (O(dupes+critters), not O(all buildings/plants)).
            for (int i = _transformBehaviours.Count - 1; i >= 0; i--)
            {
                var behaviour = _transformBehaviours[i];
                if (behaviour.IsDestroyed)
                {
                    UnregisterSyncBehaviour(behaviour);
                    continue;
                }

                totalChanges += ProcessBehaviourTick(behaviour, now, tickTimestamp, isTransform: true);
            }

            // Pass 2: Process only due non-transform behaviours via 1024-slot time wheel under per-tick budget.
            _wheelSlot = (_wheelSlot + 1) & WheelMask;
            var slotList = _wheel[_wheelSlot];
            int visited = 0;
            while (slotList.Count > 0)
            {
                int last = slotList.Count - 1;
                var behaviour = slotList[last];
                slotList.RemoveAt(last);
                _wheelPos[behaviour] = (-1, -1);

                if (behaviour.IsDestroyed)
                {
                    UnregisterSyncBehaviour(behaviour);
                    continue;
                }

                visited++;
                totalChanges += ProcessBehaviourTick(behaviour, now, tickTimestamp, isTransform: false);

                if (_allIndex.ContainsKey(behaviour))
                    ScheduleInWheel(behaviour, staggerInitial: false);

                if ((visited & 63) == 0 && (Stopwatch.GetTimestamp() - startTicks) * StopwatchTicksToMs >= nonTransformBudgetMs)
                {
                    int nextSlot = (_wheelSlot + 1) & WheelMask;
                    var nextList = _wheel[nextSlot];
                    while (slotList.Count > 0)
                    {
                        int remIdx = slotList.Count - 1;
                        var rem = slotList[remIdx];
                        slotList.RemoveAt(remIdx);
                        _wheelPos[rem] = (nextSlot, nextList.Count);
                        nextList.Add(rem);
                    }
                    break;
                }
            }

            DupeWorldInterest.Tick(now);

            // perf/net M1: fractional milliseconds (the old long cast reported 0 for every sub-ms tick).
            double tickMs = (Stopwatch.GetTimestamp() - startTicks) * StopwatchTicksToMs;
            long endAlloc = startAlloc >= 0 ? ONI_Together.DebugTools.NetPerf.ThreadAllocatedBytes() : -1;
            ONI_Together.DebugTools.NetPerf.RecordOxyTick(tickMs, endAlloc >= startAlloc && startAlloc >= 0 ? endAlloc - startAlloc : 0,
                visited + _transformBehaviours.Count, _tickSubscribedVisits);
            if (totalChanges > 0)
                SyncStats.RecordSync(SyncStats.OxySync, totalChanges, totalChanges * 16, (float)tickMs);
        }

        private int _tickSubscribedVisits;
        private readonly Dictionary<(ulong Player, int Group), double> _lastFullStateAt = new();
        private const double FullStateRepeatWindowSeconds = 60.0;

        /// <summary>perf/net M1: players that receive a send to <paramref name="groupId"/> (the host excluded).</summary>
        private static int RecipientCount(int groupId)
        {
            if (groupId == -1)
                return MultiplayerSession.RemotePlayerCount;
            var members = InterestGroupManager.GetGroupMembersDirect(groupId);
            int n = members.Count;
            if (n > 0 && members.Contains(MultiplayerSession.HostUserID))
                n--;
            return n;
        }

        /// <summary>perf/net M1: attributes one SyncVar send (single packet or batch) to its fields.</summary>
        private static void RecordSyncVarSends(ISyncBehaviour behaviour, List<(int Hash, Variant Value)> updates, int recipients, ONI_Together.DebugTools.SyncSendReason reason)
        {
            if (!ONI_Together.DebugTools.NetPerf.Enabled || recipients <= 0 || updates.Count == 0)
                return;
            var type = behaviour.UnderlyingType;
            int count = updates.Count;
            for (int i = 0; i < count; i++)
            {
                var value = updates[i].Value;
                int size = ONI_Together.DebugTools.NetPerf.VariantSize(in value);
                // SyncVarPacket: id 4 + NetId 4 + BehaviourId 4 + FieldHash 4 + value + Timestamp 8;
                // SyncVarBatchPacket: id 4 + NetId 4 + BehaviourId 4 + Timestamp 8 + Count 4 shared, then hash 4 + value per field.
                int bytes = count == 1 ? 24 + size : 4 + size + 24 / count;
                ONI_Together.DebugTools.NetPerf.RecordSyncVar(type, updates[i].Hash, bytes, recipients, reason);
            }
        }

        private static bool ShouldSuppressHostPickupableSync(ISyncBehaviour behaviour)
        {
            var go = behaviour?.GameObject;
            if (go == null)
                return false;
            if (!go.TryGetComponent<Pickupable>(out var pickupable))
                return false;
            if (go.GetComponent<MinionIdentity>() != null
                || go.GetComponent<Building>() != null)
                return false;
            if (go.GetComponent<CreatureBrain>() != null || go.GetComponent<Baggable>() != null)
            {
                bool animEnabled = !go.TryGetComponent<KAnimControllerBase>(out var kbac) || kbac == null || kbac.enabled;
                return Shared.Sync.CritterVisibilityRules.ShouldSuppressHostCritterTransformSync(
                    isLivingCritter: true,
                    inStorage: pickupable.storage != null,
                    isActive: go.activeSelf,
                    animEnabled: animEnabled);
            }
            // Clients destroy carried Pickupables inside duplicant storages (visualized via DuplicantCarryItemPacket)
            // and never spawn unannounced internal splits; skip SyncVar spam for both.
            if (pickupable.storage != null && pickupable.storage.GetComponent<MinionIdentity>() != null)
                return true;
            // Status items of stored items (a pump's gas chunk, a purifier's water) show nowhere on clients, and those
            // chunks are recreated and merged every tick, so their SyncVars mostly missed (2026-12-14 SyncVarPacket lookups).
            if (Shared.Sync.StoredItemSyncRules.SuppressStatusSync(
                    behaviour is NativeSyncBehaviour native && native.Native is StatusItemsSyncer,
                    pickupable.storage != null,
                    isLivingCritter: false))
                return true;
            if (go.TryGetComponent<NetworkIdentity>(out var identity) && !identity.AnnouncedToClients)
                return true;
            return false;
        }

        private void RecycleChangedByGroup()
        {
            if (_changedByGroup.Count == 0)
                return;
            foreach (var list in _changedByGroup.Values)
            {
                list.Clear();
                if (_changeListPool.Count < 32)
                    _changeListPool.Push(list);
            }
            _changedByGroup.Clear();
        }

        private static double ResolveTransformSyncInterval(ISyncBehaviour behaviour, int resolvedWorldId)
        {
            var category = EntitySyncCategory.Other;
            if (behaviour is NativeSyncBehaviour native && native.Native is OxySyncEntityPositionHandler posHandler)
                category = posHandler.SyncCategory;

            EntityVisibilityTier tier = EntityVisibilityTier.ActiveViewport;
            var ws = WorldStateSyncer.Instance;
            if (ws != null && ws.ClientViewports.Count > 0 && behaviour.GameObject != null)
            {
                int cell = Grid.PosToCell(behaviour.GameObject.transform.position);
                if (Grid.IsValidCell(cell) && ws.IsCellVisibleToAnyClientViewport(cell, 2))
                {
                    tier = EntityVisibilityTier.ActiveViewport;
                }
                else if (resolvedWorldId < 0 || WorldViewRegistry.IsWorldViewedByAnyClient(resolvedWorldId))
                {
                    tier = EntityVisibilityTier.SameWorldOffViewport;
                }
                else
                {
                    tier = EntityVisibilityTier.OtherActiveWorld;
                }
            }

            bool highTick64 = MultiplayerSession.IsDedicatedServer || GameServer.EffectiveTps >= 64;
            return EntitySyncRatePolicy.ComputeTransformInterval(category, tier, behaviour.SyncInterval, highTick64);
        }

        private int ProcessBehaviourTick(ISyncBehaviour behaviour, double now, long tickTimestamp, bool isTransform)
        {
            int resolvedWorldId = -1;
            bool worldFrozen = false;
            if (WorldTimelineService.HasAnyPausedWorld)
            {
                resolvedWorldId = WorldTimelineService.TryResolveGameObjectWorldId(behaviour.GameObject);
                worldFrozen = resolvedWorldId >= 0 && WorldTimelineService.IsWorldPaused(resolvedWorldId);
                if (worldFrozen)
                {
                    // Skip periodic transform and wheel sync for entities on frozen planets,
                    // while ALWAYS flushing manualDirty != 0 non-transform edits (e.g. user side-screen changes).
                    if (isTransform || behaviour.SyncVarDirtyBits == 0)
                        return 0;
                }
            }

            double effectiveInterval;
            if (isTransform)
            {
                if (resolvedWorldId < 0)
                    resolvedWorldId = behaviour.GetMyWorldId();
                effectiveInterval = ResolveTransformSyncInterval(behaviour, resolvedWorldId);
            }
            else
            {
                effectiveInterval = behaviour.SyncInterval;
            }

            bool forceManualFlush = worldFrozen && !isTransform && behaviour.SyncVarDirtyBits != 0;
            if (!forceManualFlush && !SyncCadence.IsDue(now - behaviour.LastSyncTime, effectiveInterval, GameServer.TickInterval))
                return 0;

            behaviour.LastSyncTime = now;

            // Reindex moving/relocated behaviours (such as landed rocket modules) BEFORE checking
            // subscriber presence or SyncVar deltas: a storage whose mass stopped changing before
            // landing would otherwise stay indexed in its departure asteroid's interest group.
            if (behaviour.InterestGroup != -1 && !IsFixedInterestGroupType(behaviour.UnderlyingType))
            {
                int currentWorld = behaviour.GetMyWorldId();
                if (currentWorld >= 0 && behaviour.GameObject != null)
                {
                    // Entities in transit (rocket interiors, teleports) can sit outside the grid for a
                    // frame; keep their current group instead of hashing an invalid cell.
                    int cell = Grid.PosToCell(behaviour.GameObject.transform.position);
                    int newGroup = Grid.IsValidCell(cell) ? WorldChunkHelper.GetGroupId(currentWorld, cell) : behaviour.InterestGroup;
                    if (newGroup != behaviour.InterestGroup)
                    {
                        RemoveBehaviourFromGroupIndex(behaviour, behaviour.InterestGroup);
                        behaviour.InterestGroup = newGroup;
                        AddBehaviourToGroupIndex(behaviour, newGroup);
                        behaviour.MarkAllDirty();
                    }
                }
            }

            // Skip RefreshSyncVars + SyncVar diffing completely for off-screen chunk behaviours with
            // zero subscribers; when a player later enters the chunk, SendFullStateToPlayerForGroup
            // refreshes and ships the full state reliably.
            if (behaviour.InterestGroup != -1
                && !behaviour.HasCustomFieldGroups
                && !InterestGroupManager.HasPlayersInGroup(behaviour.InterestGroup))
            {
                return 0;
            }

            if (ShouldSuppressHostPickupableSync(behaviour))
                return 0;

            _tickSubscribedVisits++;
            behaviour.RefreshSyncVars();

            ulong manualDirty = behaviour.GetAndClearDirtyBits();

            RecycleChangedByGroup();
            CollectChanges(behaviour, manualDirty, _changedByGroup, _changeListPool);

            if (_changedByGroup.Count == 0)
                return 0;

            int netId = behaviour.NetId;
            if (netId == 0)
                return 0;

            if (!_behaviourLookup.IsIndexedAt(behaviour, netId))
                ReindexLookup(behaviour, netId);

            int behaviourId = behaviour.BehaviourId;
            int changesCount = 0;

            foreach (var kvp in _changedByGroup)
            {
                int groupId = kvp.Key.Group;
                var sendMode = kvp.Key.Mode;
                var updates = kvp.Value;
                changesCount += updates.Count;
                RecordSyncVarSends(behaviour, updates, RecipientCount(groupId), ONI_Together.DebugTools.SyncSendReason.Delta);

                if (updates.Count == 1)
                {
                    var update = updates[0];
                    SendChanges(behaviour, groupId, new SyncVarPacket
                    {
                        NetId = netId,
                        BehaviourId = behaviourId,
                        FieldHash = update.Hash,
                        Value = update.Value,
                        Timestamp = tickTimestamp,
                    }, sendMode);
                }
                else
                {
                    var batch = new SyncVarBatchPacket(netId, behaviourId, updates)
                    {
                        Timestamp = tickTimestamp,
                    };
                    SendChanges(behaviour, groupId, batch, sendMode);
                }
            }

            bool hasSubscribers = false;
            foreach (var key in _changedByGroup.Keys)
            {
                if (InterestGroupManager.HasPlayersInGroup(key.Group))
                {
                    hasSubscribers = true;
                    break;
                }
            }

            if (hasSubscribers)
                behaviour.LastActiveSyncTime = now;

            behaviour.SyncLastSentValues();

            return changesCount;
        }

        /// <summary>Broadcast duplicant state may go by world interest instead (M5, <see cref="DupeWorldInterest"/>).</summary>
        private static void SendChanges(ISyncBehaviour behaviour, int groupId, Networking.Packets.Architecture.IPacket packet, PacketSendMode sendMode)
        {
            if (groupId == -1 && DupeWorldInterest.TrySendDelta(behaviour, packet, sendMode))
                return;
            PacketSender.SendToGroup(groupId, packet, sendMode);
        }

        internal static void CollectChanges(NetworkBehaviour behaviour, ulong manualDirty, Dictionary<(int Group, PacketSendMode Mode), List<(int Hash, Variant Value)>> changes)
        {
            CollectChanges(new NativeSyncBehaviour(behaviour), manualDirty, changes, null);
        }

        internal static void CollectChanges(ISyncBehaviour behaviour, ulong manualDirty, Dictionary<(int Group, PacketSendMode Mode), List<(int Hash, Variant Value)>> changes, Stack<List<(int Hash, Variant Value)>> listPool = null)
        {
            if (behaviour is NativeSyncBehaviour native)
            {
                native.CollectChangesFast(manualDirty, changes, listPool);
                return;
            }

            int fieldCount = behaviour.SyncVarCount;

            ulong remaining = manualDirty;
            while (remaining != 0)
            {
                int index = BitUtils.TrailingZeroCount(remaining);
                remaining &= remaining - 1;

                if (index >= fieldCount) continue;

                var field = behaviour.GetSyncVar(index);
                AddChange(changes, behaviour, field, VariantHelper.ObjectToVariant(field.GetValue()), listPool);
            }

            for (int j = 0; j < fieldCount; j++)
            {
                if ((manualDirty & (1UL << j)) != 0) continue;

                var field = behaviour.GetSyncVar(j);
                var currentValue = field.GetValue();
                var currentVariant = VariantHelper.ObjectToVariant(currentValue);
                var lastVariant = VariantHelper.ObjectToVariant(field.LastSentValue);
                if (!VariantHelper.ValuesDiffer(in currentVariant, in lastVariant, field.Epsilon))
                    continue;

                AddChange(changes, behaviour, field, currentVariant, listPool);
            }
        }

        private static void AddChange(Dictionary<(int Group, PacketSendMode Mode), List<(int Hash, Variant Value)>> changes, ISyncBehaviour behaviour, SyncVarDescriptor field, Variant value, Stack<List<(int Hash, Variant Value)>> listPool)
        {
            int group = field.InterestGroup;
            if (group == -1) group = behaviour.InterestGroup;
            var key = (group, (PacketSendMode)field.SendMode);
            if (!changes.TryGetValue(key, out var list))
            {
                list = (listPool != null && listPool.Count > 0) ? listPool.Pop() : new List<(int Hash, Variant Value)>();
                changes[key] = list;
            }
            list.Add((field.Hash, value));
        }

        private void IndexBehaviour(ISyncBehaviour behaviour)
        {
            _indexGroupScratch.Clear();

            int primaryGroup = behaviour.InterestGroup;
            if (primaryGroup != -1 && _indexGroupScratch.Add(primaryGroup))
                AddBehaviourToGroupIndex(behaviour, primaryGroup);

            int fieldCount = behaviour.SyncVarCount;
            for (int i = 0; i < fieldCount; i++)
            {
                int g = behaviour.GetSyncVar(i).InterestGroup;
                if (g == -1) continue;
                if (_indexGroupScratch.Add(g))
                    AddBehaviourToGroupIndex(behaviour, g);
            }
        }

        private void AddBehaviourToGroupIndex(ISyncBehaviour behaviour, int groupId)
        {
            if (!_behavioursByGroup.TryGetValue(groupId, out var set))
            {
                set = new HashSet<ISyncBehaviour>();
                _behavioursByGroup[groupId] = set;
            }
            set.Add(behaviour);
        }

        private void RemoveBehaviourFromGroupIndex(ISyncBehaviour behaviour, int groupId)
        {
            if (_behavioursByGroup.TryGetValue(groupId, out var set))
            {
                set.Remove(behaviour);
                if (set.Count == 0)
                    _behavioursByGroup.Remove(groupId);
            }
        }

        public static void SendFullStateToPlayerForGroup(ulong playerId, int groupId)
        {
            if (Instance == null) return;
            if (!MultiplayerSession.IsHost) return;
            if (!MultiplayerSession.ConnectedPlayers.TryGetValue(playerId, out var targetPlayer) || targetPlayer?.Connection == null)
                return;

            if (!Instance._behavioursByGroup.TryGetValue(groupId, out var behavioursInGroup))
                return;

            double nowSec = MonotonicClock.Seconds;
            var reason = ONI_Together.DebugTools.SyncSendReason.FullState;
            if (Instance._lastFullStateAt.TryGetValue((playerId, groupId), out double lastFull) && nowSec - lastFull < FullStateRepeatWindowSeconds)
            {
                reason = ONI_Together.DebugTools.SyncSendReason.FullStateRepeat;
                ONI_Together.DebugTools.NetPerf.FullStateRepeats++;
            }
            Instance._lastFullStateAt[(playerId, groupId)] = nowSec;
            ONI_Together.DebugTools.NetPerf.FullStateGroups++;

            long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updates = new List<(int Hash, Variant Value)>();
            foreach (var behaviour in behavioursInGroup)
            {
                if (behaviour.IsDestroyed) continue;
                if (ShouldSuppressHostPickupableSync(behaviour)) continue;

                int netId = behaviour.NetId;
                if (netId == 0) continue;
                if (!Instance._behaviourLookup.IsIndexedAt(behaviour, netId))
                    Instance.ReindexLookup(behaviour, netId);
                int behaviourId = behaviour.BehaviourId;

                behaviour.RefreshSyncVars();
                int fieldCount = behaviour.SyncVarCount;
                if (fieldCount == 0) continue;

                updates.Clear();
                var native = behaviour as NativeSyncBehaviour;
                for (int i = 0; i < fieldCount; i++)
                {
                    var field = behaviour.GetSyncVar(i);
                    int fieldGroup = field.InterestGroup;
                    if (fieldGroup == -1) fieldGroup = behaviour.InterestGroup;
                    if (fieldGroup != groupId) continue;

                    var val = native != null ? native.ReadVariantAt(i) : VariantHelper.ObjectToVariant(field.GetValue());
                    updates.Add((field.Hash, val));
                }

                if (updates.Count == 0) continue;
                RecordSyncVarSends(behaviour, updates, 1, reason);

                if (updates.Count == 1)
                {
                    var update = updates[0];
                    PacketSender.SendToPlayer(playerId, new SyncVarPacket
                    {
                        NetId = netId,
                        BehaviourId = behaviourId,
                        FieldHash = update.Hash,
                        Value = update.Value,
                        Timestamp = timestamp,
                    }, PacketSendMode.Reliable);
                }
                else
                {
                    PacketSender.SendToPlayer(playerId, new SyncVarBatchPacket(netId, behaviourId, updates)
                    {
                        Timestamp = timestamp,
                    }, PacketSendMode.Reliable);
                }
            }
        }

        /// <summary>
        /// Hot-join / targeted resync helper: pushes current global (-1) and subscribed-group SyncVar state
        /// directly to a single client without broadcasting to other players.
        /// </summary>
        public static void SendDirtyCatchUpToPlayer(ulong playerId)
        {
            if (Instance == null || !MultiplayerSession.IsHost)
                return;
            if (!MultiplayerSession.ConnectedPlayers.TryGetValue(playerId, out var targetPlayer) || targetPlayer?.Connection == null)
                return;

            long timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var updates = new List<(int Hash, Variant Value)>();
            var behaviours = Instance._behaviours;
            for (int b = 0; b < behaviours.Count; b++)
            {
                var behaviour = behaviours[b];
                if (behaviour == null || behaviour.IsDestroyed || behaviour.InterestGroup != -1)
                    continue;
                if (ShouldSuppressHostPickupableSync(behaviour))
                    continue;

                int netId = behaviour.NetId;
                if (netId == 0)
                    continue;
                if (!Instance._behaviourLookup.IsIndexedAt(behaviour, netId))
                    Instance.ReindexLookup(behaviour, netId);

                behaviour.RefreshSyncVars();
                int fieldCount = behaviour.SyncVarCount;
                if (fieldCount == 0)
                    continue;

                updates.Clear();
                var native = behaviour as NativeSyncBehaviour;
                for (int i = 0; i < fieldCount; i++)
                {
                    var field = behaviour.GetSyncVar(i);
                    var val = native != null ? native.ReadVariantAt(i) : VariantHelper.ObjectToVariant(field.GetValue());
                    updates.Add((field.Hash, val));
                }
                RecordSyncVarSends(behaviour, updates, 1, ONI_Together.DebugTools.SyncSendReason.CatchUp);

                if (updates.Count == 1)
                {
                    var u = updates[0];
                    PacketSender.SendToPlayer(playerId, new SyncVarPacket
                    {
                        NetId = netId,
                        BehaviourId = behaviour.BehaviourId,
                        FieldHash = u.Hash,
                        Value = u.Value,
                        Timestamp = timestamp,
                    }, PacketSendMode.Reliable);
                }
                else if (updates.Count > 1)
                {
                    PacketSender.SendToPlayer(playerId, new SyncVarBatchPacket(netId, behaviour.BehaviourId, updates)
                    {
                        Timestamp = timestamp,
                    }, PacketSendMode.Reliable);
                }
            }

            var groups = InterestGroupManager.GetGroupsPlayerIsIn(playerId);
            for (int i = 0; i < groups.Count; i++)
                SendFullStateToPlayerForGroup(playerId, groups[i]);
        }

        private static int GetBaseBehaviourId(ISyncBehaviour behaviour)
        {
            var type = behaviour.UnderlyingType;
            if (type != null)
                return DeterministicHash.Hash32(type.FullName ?? type.Name);
            return behaviour.BehaviourId;
        }

        private void TrackBehaviourObject(ISyncBehaviour behaviour, GameObject go)
        {
            if (go == null) return;
            int objectId = go.GetInstanceID();
            if (_objectIdByBehaviour.TryGetValue(behaviour, out int prevId))
            {
                if (prevId == objectId)
                    return;
                UntrackBehaviourObject(behaviour);
            }
            _objectIdByBehaviour[behaviour] = objectId;
            if (!_behavioursByObjectId.TryGetValue(objectId, out var list))
            {
                list = new List<ISyncBehaviour>(2);
                _behavioursByObjectId[objectId] = list;
            }
            list.Add(behaviour);
        }

        private void UntrackBehaviourObject(ISyncBehaviour behaviour)
        {
            if (!_objectIdByBehaviour.TryGetValue(behaviour, out int objectId))
                return;
            _objectIdByBehaviour.Remove(behaviour);
            if (_behavioursByObjectId.TryGetValue(objectId, out var list))
            {
                list.Remove(behaviour);
                if (list.Count == 0)
                    _behavioursByObjectId.Remove(objectId);
            }
        }

        private void ReindexLookup(ISyncBehaviour behaviour, int netId)
        {
            int baseId = GetBaseBehaviourId(behaviour);
            behaviour.BehaviourId = _behaviourLookup.Index(behaviour, netId, baseId, b => b.IsDestroyed || b.NetId != netId);
        }

        private void AssignChunkInterestGroupIfNeeded(ISyncBehaviour behaviour)
        {
            var behaviourType = behaviour.UnderlyingType;
            bool isFixedGroup = behaviourType != null && IsFixedInterestGroupType(behaviourType);
            if (behaviour.InterestGroup != -1 || isFixedGroup)
                return;

            var go = behaviour.GameObject;
            bool isMinionBroadcast = go != null
                && go.TryGetComponent<MinionIdentity>(out _)
                && behaviour is NativeSyncBehaviour nat
                && (nat.Native is NetworkTransform || nat.Native is StatusItemsSyncer);

            bool isRocketModuleStorageBroadcast = go != null
                && go.TryGetComponent<RocketModuleCluster>(out _)
                && behaviour is NativeSyncBehaviour natMod
                && (natMod.Native is StorageSyncer || natMod.Native is HighEnergyParticleStorageSyncer);

            if (isMinionBroadcast || isRocketModuleStorageBroadcast || go == null)
                return;

            int worldId = behaviour.GetMyWorldId();
            if (worldId >= 0)
            {
                int cell = Grid.PosToCell(go.transform.position);
                if (Grid.IsValidCell(cell))
                    behaviour.InterestGroup = WorldChunkHelper.GetGroupId(worldId, cell);
            }
        }

        private void HandleNetIdChanged(NetworkIdentity identity, int oldNetId, int newNetId)
        {
            if (identity == null || identity.gameObject == null)
                return;

            int objectId = identity.gameObject.GetInstanceID();
            if (!_behavioursByObjectId.TryGetValue(objectId, out var list) || list.Count == 0)
                return;

            for (int i = 0; i < list.Count; i++)
            {
                var behaviour = list[i];
                if (behaviour == null || behaviour.IsDestroyed)
                    continue;

                // Use the behaviour's own NetId in case a subclass overrides NetId with a custom ID.
                int effectiveNetId = behaviour.NetId;
                ReindexLookup(behaviour, effectiveNetId);

                int prevGroup = behaviour.InterestGroup;
                AssignChunkInterestGroupIfNeeded(behaviour);
                if (prevGroup == -1 && behaviour.InterestGroup != -1)
                    IndexBehaviour(behaviour);
            }
        }
    }
}