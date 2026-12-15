using Database;
using Klei.AI;
using KSerialization;
using ONI_Together.Networking.Packets.World;
using ONI_Together.SharedUniverse;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using Shared.Profiling;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;

namespace ONI_Together.Networking.OxySync.Components
{
    [SkipSaveFileSerialization]
    public class StatusItemsSyncer : NetworkBehaviour
    {
        private const string SyncedPrefix = "ONIT_Sync_";
        private const string PrintablesStatusId = "NewDuplicantsAvailable";

        public enum StatusRecieverType
        {
            DUPLICANT,
            CREATURE,
            MISC,
            BUILDING,
            ROBOT
        }

        private sealed class SyncedSlot
        {
            public Guid Guid;
            public StatusItem Item;
            public string DisplayName;
            public string Tooltip;
            public string CategoryId;
            public bool NotifyEnabled;
            public bool Live;
            public object Data;
        }

        public StatusRecieverType recieverType = StatusRecieverType.MISC;

        [MyCmpGet]
        private KSelectable _selectable;

        [SyncVar(Hook = nameof(OnStatusItemsChanged), SendMode = (int)PacketSendMode.Reliable)]
        private byte[] _statusBlob;

        private static readonly HashSet<StatusItemsSyncer> _activeInstances = new HashSet<StatusItemsSyncer>();
        private static readonly HashSet<StatusItemsSyncer> _duplicantInstances = new HashSet<StatusItemsSyncer>();
        private static readonly List<StatusItemsSyncer> _ownershipSnapshot = new List<StatusItemsSyncer>();

        // Vanilla ONI constructs all 94 CreatureStatusItems (including Growing, ReadyForHarvest, WiltingDomestic),
        // all 11 RobotStatusItems, and 34 Building/Duplicant/MiscStatusItems directly via `new StatusItem(...)` on
        // fields without calling ResourceSet.Add(), so ResourceSet.TryGet(id) returns null for all of them.
        private static Db _cachedDb;
        private static Dictionary<string, StatusItem> _duplicantStatusIndex;
        private static Dictionary<string, StatusItem> _creatureStatusIndex;
        private static Dictionary<string, StatusItem> _buildingStatusIndex;
        private static Dictionary<string, StatusItem> _miscStatusIndex;
        private static Dictionary<string, StatusItem> _robotStatusIndex;

        internal bool HasAppliedSync => _lastAppliedEntries != null;

        static StatusItemsSyncer()
        {
            PerPlayerOwnership.OnOwnershipChanged += OnGlobalOwnershipChanged;
        }

        private readonly Dictionary<string, SyncedSlot> _activeSlots = new Dictionary<string, SyncedSlot>();
        private readonly List<Guid> _staleLocalScratch = new List<Guid>(4);
        private readonly Dictionary<string, Shared.Perf.StatusBlobEntry> _desiredScratch = new Dictionary<string, Shared.Perf.StatusBlobEntry>(8);
        private readonly Dictionary<string, int> _dupCountsScratch = new Dictionary<string, int>(8);
        private readonly List<string> _removedKeysScratch = new List<string>(4);
        private List<Shared.Perf.StatusBlobEntry> _lastAppliedEntries;
        private int _lastNotifyState = -1;
        private int _lastOwnershipVersion = -1;
        private int _lastWorldId = -1;
        private int _lastSigCount = -1;
        private int _lastSigHash;
        private float _lastFullEncodeTime = -10f;
        private const float TooltipRefreshInterval = 2.0f;

        public override void OnSpawn()
        {
            // Duplicant alerts (Suffocating, Starving, Scalding, Entombed, etc.) must sync even when
            // the duplicant is off-screen so clients receive live notifications for their planet.
            if (recieverType == StatusRecieverType.DUPLICANT || TryGetComponent<MinionIdentity>(out _))
            {
                recieverType = StatusRecieverType.DUPLICANT;
                InterestGroup = -1;
                _duplicantInstances.Add(this);
            }
            _activeInstances.Add(this);
            base.OnSpawn();
        }

        public override void OnCleanUp()
        {
            _activeInstances.Remove(this);
            _duplicantInstances.Remove(this);
            base.OnCleanUp();
        }

        public override void OnForcedCleanUp()
        {
            _activeInstances.Remove(this);
            _duplicantInstances.Remove(this);
            base.OnForcedCleanUp();
        }

        public override void RefreshHostSyncVars()
        {
            if (!inSession || !isServer || _selectable == null)
                return;

            // Off-screen chunk entities receive a reliable full snapshot when a
            // player subscribes, so do not continually rebuild status strings.
            // Duplicants keep InterestGroup == -1 and broadcast on change across all worlds.
            if (InterestGroup != -1 && !InterestGroupManager.HasPlayersInGroup(InterestGroup))
                return;

            TryUpdateStatusBlob(_selectable.GetStatusItemGroup());
        }

        private static void OnGlobalOwnershipChanged()
        {
            if (_activeInstances.Count == 0)
                return;

            int ownershipVersion = PerPlayerOwnership.OwnershipVersion;
            _ownershipSnapshot.Clear();
            foreach (var syncer in _activeInstances)
                _ownershipSnapshot.Add(syncer);

            for (int i = 0; i < _ownershipSnapshot.Count; i++)
            {
                var syncer = _ownershipSnapshot[i];
                if (syncer == null || syncer.IsNullOrDestroyed())
                {
                    _activeInstances.Remove(syncer);
                    continue;
                }
                if (!syncer.inSession || syncer.isServer)
                    continue;
                syncer.RefreshLocalNotifyVisibility(ownershipVersion);
            }
            _ownershipSnapshot.Clear();
        }

        private void RefreshLocalNotifyVisibility(int ownershipVersion)
        {
            if (_lastOwnershipVersion == ownershipVersion)
                return;
            _lastOwnershipVersion = ownershipVersion;

            if (_lastAppliedEntries != null && _selectable != null && !_selectable.IsNullOrDestroyed())
            {
                int notifyState = ShouldNotifyLocally() ? 1 : 0;
                if (_lastNotifyState != -1 && notifyState != _lastNotifyState)
                    Apply(_lastAppliedEntries);
            }
        }

        /// <summary>CLIENT: re-evaluates alert visibility when a duplicant travels between worlds/rockets.</summary>
        internal static void CheckDuplicantWorldMoves()
        {
            if (_duplicantInstances.Count == 0 || MultiplayerSession.IsHost)
                return;

            _ownershipSnapshot.Clear();
            foreach (var syncer in _duplicantInstances)
                _ownershipSnapshot.Add(syncer);

            for (int i = 0; i < _ownershipSnapshot.Count; i++)
            {
                var syncer = _ownershipSnapshot[i];
                if (syncer == null || syncer.IsNullOrDestroyed())
                {
                    _activeInstances.Remove(syncer);
                    _duplicantInstances.Remove(syncer);
                    continue;
                }
                if (!syncer.inSession || syncer.isServer)
                    continue;
                if (syncer._lastAppliedEntries == null || syncer._selectable == null || syncer._selectable.IsNullOrDestroyed())
                    continue;

                int worldId = syncer.gameObject != null ? syncer.gameObject.GetMyWorldId() : -1;
                if (worldId == syncer._lastWorldId)
                    continue;

                syncer._lastWorldId = worldId;
                int notifyState = syncer.ShouldNotifyLocally() ? 1 : 0;
                if (syncer._lastNotifyState != -1 && notifyState != syncer._lastNotifyState)
                    syncer.Apply(syncer._lastAppliedEntries);
            }
            _ownershipSnapshot.Clear();
        }

        private static readonly byte[] EmptyStatusBlob = new byte[] { 0 };
        [ThreadStatic]
        private static MemoryStream _encodeStream;
        [ThreadStatic]
        private static BinaryWriter _encodeWriter;
        [ThreadStatic]
        private static List<StatusItemGroup.Entry> _encodeEntries;

        // perf/net M4 (G2): ids + data descriptors; formatted text only where the client cannot format the item
        // itself (Shared.Perf.StatusBlobCodec). Items a client reported it cannot resolve get text from then on, and
        // items whose text reads state clients do not simulate (Shared.Perf.StatusTextPolicy) get it from the start.
        internal static readonly HashSet<string> TextRequiredIds = Shared.Perf.StatusTextPolicy.NewTextRequiredSet();
        internal static int TextPolicyVersion;
        private static readonly Dictionary<Type, int> TypeHashes = new Dictionary<Type, int>();
        private static readonly Dictionary<int, Type> TypesByHash = new Dictionary<int, Type>();
        private bool _lastHasText;

        private static int TypeHashOf(Type t)
        {
            if (!TypeHashes.TryGetValue(t, out int h))
            {
                TypeHashes[t] = h = Shared.Helpers.DeterministicHash.Hash32(t.FullName ?? t.Name);
                TypesByHash[h] = t;
            }
            return h;
        }

        /// <summary>Host: TestHarness / client request: send text for these item ids from now on.</summary>
        internal static void RequireText(IEnumerable<string> itemIds)
        {
            bool added = false;
            foreach (var id in itemIds)
                if (!string.IsNullOrEmpty(id) && TextRequiredIds.Count < 512 && TextRequiredIds.Add(id))
                    added = true;
            if (added)
                TextPolicyVersion++;
        }

        private Shared.Perf.StatusDataKind ClassifyData(object data, out int typeHash)
        {
            typeHash = 0;
            if (data == null)
                return Shared.Perf.StatusDataKind.Null;
            if (data is UnityEngine.GameObject go)
                return go != null && ReferenceEquals(go, gameObject) ? Shared.Perf.StatusDataKind.SelfObject : Shared.Perf.StatusDataKind.Opaque;
            if (data is UnityEngine.Component c)
            {
                if (c == null || !ReferenceEquals(c.gameObject, gameObject))
                    return Shared.Perf.StatusDataKind.Opaque;
                var type = c.GetType();
                // Two components of the type on one object: the client could pick the other one.
                if (gameObject.GetComponents(type).Length != 1)
                    return Shared.Perf.StatusDataKind.Opaque;
                typeHash = TypeHashOf(type);
                return Shared.Perf.StatusDataKind.SelfComponent;
            }
            return Shared.Perf.StatusDataKind.Opaque;
        }

        private void TryUpdateStatusBlob(StatusItemGroup group)
        {
            var entries = _encodeEntries ??= new List<StatusItemGroup.Entry>(16);
            entries.Clear();
            if (group != null)
            {
                foreach (var entry in group)
                {
                    if (entry.item == null || entry.item.Id == PrintablesStatusId)
                        continue;
                    entries.Add(entry);
                    if (entries.Count >= StatusItemsPacket.MaxEntries)
                        break;
                }
            }

            if (entries.Count == 0)
            {
                _lastSigCount = 0;
                _lastSigHash = 0;
                _lastHasText = false;
                if (_statusBlob == null || _statusBlob.Length != 1 || _statusBlob[0] != 0)
                    _statusBlob = EmptyStatusBlob;
                return;
            }

            // Fast zero-alloc signature check: item ids, categories and data objects. Unchanged and no entry with
            // host text: nothing to do at all (the client formats the live text itself). Text entries refresh 2 s.
            int sig = entries.Count;
            unchecked
            {
                for (int i = 0; i < entries.Count; i++)
                {
                    var e = entries[i];
                    sig = (sig * 397) ^ (e.item.Id != null ? e.item.Id.GetHashCode() : 0);
                    sig = (sig * 397) ^ (e.category?.Id != null ? e.category.Id.GetHashCode() : 0);
                    sig = (sig * 397) ^ System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(e.data);
                }
                sig = (sig * 397) ^ TextPolicyVersion;
            }
            float now = UnityEngine.Time.unscaledTime;
            if (sig == _lastSigHash && entries.Count == _lastSigCount && _statusBlob != null
                && (!_lastHasText || (now - _lastFullEncodeTime) < TooltipRefreshInterval))
            {
                return;
            }
            bool sameSignature = sig == _lastSigHash && entries.Count == _lastSigCount && _statusBlob != null;
            _lastSigHash = sig;
            _lastSigCount = entries.Count;
            _lastFullEncodeTime = now;

            var stream = _encodeStream;
            var writer = _encodeWriter;
            if (stream == null)
            {
                stream = new MemoryStream(256);
                writer = new BinaryWriter(stream, Encoding.UTF8, true);
                _encodeStream = stream;
                _encodeWriter = writer;
            }
            else
            {
                stream.Position = 0;
                stream.SetLength(0);
            }

            bool anyText = false;
            Shared.Perf.StatusBlobCodec.WriteHeader(writer, entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                string id = entry.item.Id ?? string.Empty;
                var kind = ClassifyData(entry.data, out int typeHash);
                bool text = Shared.Perf.StatusBlobCodec.NeedsText(kind, TextRequiredIds.Count > 0 && TextRequiredIds.Contains(id));
                string name = null, tooltip = null;
                if (text)
                {
                    anyText = true;
                    name = entry.GetName() ?? string.Empty;
                    tooltip = entry.item.GetTooltip(entry.data) ?? string.Empty;
                }
                Shared.Perf.StatusBlobCodec.WriteEntry(writer, id, entry.category?.Id ?? string.Empty, kind, typeHash, name, tooltip);
            }
            writer.Flush();
            _lastHasText = anyText;

            int len = (int)stream.Length;
            byte[] buf = stream.GetBuffer();
            if (_statusBlob != null && _statusBlob.Length == len && BuffersEqual(_statusBlob, buf, len))
                return;

            if (sameSignature)
                ONI_Together.DebugTools.NetPerf.StatusTextOnly++;
            else
                ONI_Together.DebugTools.NetPerf.StatusSigChange++;
            var next = new byte[len];
            Buffer.BlockCopy(buf, 0, next, 0, len);
            _statusBlob = next;
        }

        private static bool BuffersEqual(byte[] a, byte[] b, int len)
        {
            for (int i = 0; i < len; i++)
                if (a[i] != b[i])
                    return false;
            return true;
        }

        private bool ShouldNotifyLocally()
        {
            int worldId = gameObject != null ? gameObject.GetMyWorldId() : -1;
            return PerPlayerOwnership.IsWorldRelevantToLocalPlayer(worldId);
        }

        private void OnStatusItemsChanged(byte[] oldValue, byte[] newValue)
        {
			if (_selectable == null || _selectable.IsNullOrDestroyed() || newValue == null)
                return;

            var decoded = Shared.Perf.StatusBlobCodec.Decode(newValue);
            _lastAppliedEntries = decoded;
            Apply(decoded);
        }

        internal static List<Shared.Perf.StatusBlobEntry> Decode(byte[] blob) => Shared.Perf.StatusBlobCodec.Decode(blob);

        // perf/net M4 (G2): status items the client's own entities registered (class statics such as
        // Wire.WireCircuitStatus are in no Db set), so the host's id resolves to the same item and callbacks.
        private static readonly Dictionary<string, StatusItem> LocalCatalog = new Dictionary<string, StatusItem>(StringComparer.Ordinal);
        private static readonly HashSet<string> TextRequested = new HashSet<string>(StringComparer.Ordinal);

        private static void RequestText(string itemId)
        {
            if (string.IsNullOrEmpty(itemId) || !MultiplayerSession.InActiveSession || MultiplayerSession.IsHost)
                return;
            if (TextRequested.Count >= 512 || !TextRequested.Add(itemId))
                return;
            PacketSender.SendToHost(new ONI_Together.Networking.Packets.World.StatusTextRequestPacket { ItemIds = new[] { itemId } });
        }

        private bool TryResolveData(in Shared.Perf.StatusBlobEntry entry, out object data)
        {
            data = null;
            switch (entry.Kind)
            {
                case Shared.Perf.StatusDataKind.Null:
                    return true;
                case Shared.Perf.StatusDataKind.SelfObject:
                    data = gameObject;
                    return true;
                case Shared.Perf.StatusDataKind.SelfComponent:
                    if (!TypesByHash.TryGetValue(entry.TypeHash, out var type))
                    {
                        foreach (var c in gameObject.GetComponents<UnityEngine.Component>())
                            if (c != null)
                                TypeHashOf(c.GetType());
                        TypesByHash.TryGetValue(entry.TypeHash, out type);
                    }
                    if (type == null)
                        return false;
                    var comp = gameObject.GetComponent(type);
                    if (comp == null)
                        return false;
                    data = comp;
                    return true;
                default:
                    return false;
            }
        }

        private static Func<string, object, string> Guard(Func<string, object, string> callback)
        {
            if (callback == null)
                return null;
            // A callback that throws on the client's state must not reach ONI's crash screen from the UI.
            return (str, data) =>
            {
                try { return callback(str, data); }
                catch (Exception) { return str; }
            };
        }

        private static string SafeGetName(StatusItem item, object data)
        {
            try { return item.GetName(data); }
            catch (Exception) { return item.Name; }
        }

        private static string SafeGetTooltip(StatusItem item, object data)
        {
            try { return item.GetTooltip(data); }
            catch (Exception) { return item.tooltipText; }
        }

        internal void PruneStaleLocalStatusItems()
        {
            if (_selectable == null || _selectable.IsNullOrDestroyed())
                return;
            var group = _selectable.GetStatusItemGroup();
            if (group == null)
                return;

            _staleLocalScratch.Clear();
            foreach (var existing in group)
            {
                string id = existing.item?.Id;
                if (id == PrintablesStatusId)
                    continue;
                if (string.IsNullOrEmpty(id) || !id.StartsWith(SyncedPrefix, StringComparison.Ordinal))
                {
                    // perf/net M4: remember the item the client's own entity registered (same instance the host uses).
                    if (!string.IsNullOrEmpty(id) && LocalCatalog.Count < 4096 && !LocalCatalog.ContainsKey(id))
                        LocalCatalog[id] = existing.item;
                    _staleLocalScratch.Add(existing.id);
                }
            }
            for (int i = 0; i < _staleLocalScratch.Count; i++)
                group.RemoveStatusItem(_staleLocalScratch[i], immediate: true);
        }

        private void Apply(List<Shared.Perf.StatusBlobEntry> entries)
        {
            using var _ = Profiler.Scope();

            var group = _selectable.GetStatusItemGroup();
            if (group == null)
                return;

            bool allowNotify = ShouldNotifyLocally();
            _lastNotifyState = allowNotify ? 1 : 0;
            _lastOwnershipVersion = PerPlayerOwnership.OwnershipVersion;
            _lastWorldId = gameObject != null ? gameObject.GetMyWorldId() : -1;

            // 1. Remove any non-synced local status items (except per-world printing pod availability)
            // so host-authoritative status items never duplicate local state machine alerts.
            PruneStaleLocalStatusItems();

            // 2. Build desired map keyed by ItemId (disambiguating rare duplicate ids).
            _desiredScratch.Clear();
            _dupCountsScratch.Clear();
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (string.IsNullOrEmpty(entry.ItemId) || entry.ItemId == PrintablesStatusId)
                    continue;
                _dupCountsScratch.TryGetValue(entry.ItemId, out int n);
                _dupCountsScratch[entry.ItemId] = n + 1;
                string key = n == 0 ? entry.ItemId : $"{entry.ItemId}#{n}";
                _desiredScratch[key] = entry;
            }

            // 3. Remove synced slots no longer present on the host (clears notifications cleanly).
            _removedKeysScratch.Clear();
            foreach (var kv in _activeSlots)
            {
                if (!_desiredScratch.ContainsKey(kv.Key))
                    _removedKeysScratch.Add(kv.Key);
            }
            for (int i = 0; i < _removedKeysScratch.Count; i++)
            {
                string key = _removedKeysScratch[i];
                var slot = _activeSlots[key];
                group.RemoveStatusItem(slot.Guid, immediate: true);
                _activeSlots.Remove(key);
            }

            // 4. Add new items or update existing items in-place without tearing down DetailsScreen UI
            // or re-firing notification sounds every 0.5s. perf/net M4: an item whose StatusItem and data object
            // the client resolves is "live": ONI formats its text from the client's own state on every refresh.
            foreach (var kv in _desiredScratch)
            {
                string key = kv.Key;
                var entry = kv.Value;
                StatusItem original = ResolveOriginal(entry.ItemId);
                object data = null;
                // Host text wins: the host sends it only for items the client cannot format right (StatusTextPolicy).
                bool dataResolved = !entry.HasText && original != null && entry.Kind != Shared.Perf.StatusDataKind.Opaque
                    && TryResolveData(entry, out data);
                bool live = Shared.Perf.StatusTextPolicy.ShowLive(original != null, entry.Kind, dataResolved, entry.HasText);
                if (!live && !entry.HasText)
                {
                    // Unknown item or data object here: the host sends text for it once asked; keep what is shown.
                    RequestText(entry.ItemId);
                    continue;
                }
                bool wantNotify = allowNotify && original != null && original.shouldNotify;
                string displayName = live ? null : (entry.Name ?? original?.Name ?? string.Empty);
                string tooltip = live ? null : (entry.Tooltip ?? original?.tooltipText ?? string.Empty);
                string categoryId = entry.CategoryId ?? string.Empty;

                if (_activeSlots.TryGetValue(key, out var slot) && slot.Item != null && group.HasStatusItem(slot.Item))
                {
                    if (slot.CategoryId == categoryId && slot.NotifyEnabled == wantNotify && slot.Live == live && ReferenceEquals(slot.Data, data))
                    {
                        if (!live && (slot.DisplayName != displayName || slot.Tooltip != tooltip))
                        {
                            slot.Item.Name = displayName;
                            slot.Item.tooltipText = tooltip;
                            if (wantNotify)
                                slot.Item.notificationTooltipText = !string.IsNullOrEmpty(tooltip) ? tooltip : slot.Item.notificationTooltipText;
                            slot.DisplayName = displayName;
                            slot.Tooltip = tooltip;
                        }
                        continue;
                    }

                    group.RemoveStatusItem(slot.Guid, immediate: true);
                    _activeSlots.Remove(key);
                }

                var syncedItem = BuildSyncedItem(entry, original, wantNotify, live, data);
                if (syncedItem == null)
                    continue;

                Guid guid = group.AddStatusItem(syncedItem, live ? data : null, ResolveCategory(categoryId));
                if (guid != Guid.Empty)
                {
                    _activeSlots[key] = new SyncedSlot
                    {
                        Guid = guid,
                        Item = syncedItem,
                        DisplayName = displayName,
                        Tooltip = tooltip,
                        CategoryId = categoryId,
                        NotifyEnabled = wantNotify,
                        Live = live,
                        Data = data,
                    };
                }
            }
        }

        private StatusItem BuildSyncedItem(Shared.Perf.StatusBlobEntry entry, StatusItem original, bool enableNotify, bool live, object data)
        {
            if (string.IsNullOrEmpty(entry.ItemId))
                return null;

            if (original != null)
            {
                var item = new StatusItem(
                    SyncedPrefix + entry.ItemId,
                    live ? original.Name : (entry.Name ?? original.Name),
                    live ? original.tooltipText : (entry.Tooltip ?? original.tooltipText),
                    original.iconName,
                    original.iconType,
                    original.notificationType,
                    original.allowMultiples,
                    original.render_overlay,
                    original.status_overlays,
                    original.ShouldShowIcon()
                );
                item.sprite = original.sprite;
                item.showInHoverCardOnly = original.showInHoverCardOnly;
                item.soundPath = original.soundPath;
                item.unique = original.unique;
                if (live)
                {
                    // The name / tooltip above are the templates; the original's callbacks fill them in.
                    item.resolveStringCallback = Guard(original.resolveStringCallback);
                    item.resolveTooltipCallback = Guard(original.resolveTooltipCallback);
                    item.resolveStringCallback_shouldStillCallIfDataIsNull = original.resolveStringCallback_shouldStillCallIfDataIsNull;
                    item.resolveTooltipCallback_shouldStillCallIfDataIsNull = original.resolveTooltipCallback_shouldStillCallIfDataIsNull;
                }
                if (enableNotify)
                {
                    string name = live ? SafeGetName(item, data) : (entry.Name ?? original.Name);
                    string tip = live ? SafeGetTooltip(item, data) : entry.Tooltip;
                    item.shouldNotify = true;
                    item.notificationText = !string.IsNullOrEmpty(original.notificationText)
                        ? original.notificationText
                        : name;
                    item.notificationTooltipText = !string.IsNullOrEmpty(tip)
                        ? tip
                        : (original.notificationTooltipText ?? original.tooltipText);
                    item.notificationClickCallback = original.notificationClickCallback;
                }
                return item;
            }

            var effect = Db.Get().effects.TryGet(entry.ItemId);
            if (effect != null)
                return BuildFromEffect(entry.ItemId, entry.Name, entry.Tooltip, effect);

            // Fallback for custom/modded or non-ResourceSet status items so host status lines are never silently dropped.
            if (!string.IsNullOrEmpty(entry.Name))
            {
                return new StatusItem(
                    SyncedPrefix + entry.ItemId,
                    entry.Name,
                    entry.Tooltip ?? string.Empty,
                    string.Empty,
                    StatusItem.IconType.Info,
                    NotificationType.Neutral,
                    false,
                    OverlayModes.None.ID,
                    129022,
                    false
                );
            }

            return null;
        }

        private StatusItem ResolveOriginal(string itemId)
        {
            return ResolveOriginalFromAllDbs(recieverType, itemId);
        }

        internal static StatusItem ResolveOriginalFromAllDbs(StatusRecieverType receiverType, string itemId)
        {
            if (string.IsNullOrEmpty(itemId))
                return null;

            EnsureStatusItemIndices();

            Dictionary<string, StatusItem> preferred = receiverType switch
            {
                StatusRecieverType.DUPLICANT => _duplicantStatusIndex,
                StatusRecieverType.CREATURE => _creatureStatusIndex,
                StatusRecieverType.BUILDING => _buildingStatusIndex,
                StatusRecieverType.ROBOT => _robotStatusIndex,
                _ => _miscStatusIndex,
            };

            if (TryLookup(preferred, itemId, out var found)) return found;
            if (TryLookup(_miscStatusIndex, itemId, out found)) return found;
            if (TryLookup(_buildingStatusIndex, itemId, out found)) return found;
            if (TryLookup(_creatureStatusIndex, itemId, out found)) return found;
            if (TryLookup(_duplicantStatusIndex, itemId, out found)) return found;
            if (TryLookup(_robotStatusIndex, itemId, out found)) return found;

            var db = Db.Get();
            if (db == null)
                return null;
            return db.MiscStatusItems?.TryGet(itemId)
                ?? db.BuildingStatusItems?.TryGet(itemId)
                ?? db.CreatureStatusItems?.TryGet(itemId)
                ?? db.DuplicantStatusItems?.TryGet(itemId)
                ?? db.RobotStatusItems?.TryGet(itemId)
                ?? (LocalCatalog.TryGetValue(itemId, out var local) ? local : null);
        }

        private static bool TryLookup(Dictionary<string, StatusItem> index, string itemId, out StatusItem item)
        {
            if (index != null && index.TryGetValue(itemId, out item) && item != null)
                return true;
            item = null;
            return false;
        }

        private static void EnsureStatusItemIndices()
        {
            var db = Db.Get();
            if (db == null || ReferenceEquals(_cachedDb, db))
                return;

            _duplicantStatusIndex = BuildStatusItemIndex(db.DuplicantStatusItems);
            _creatureStatusIndex = BuildStatusItemIndex(db.CreatureStatusItems);
            _buildingStatusIndex = BuildStatusItemIndex(db.BuildingStatusItems);
            _miscStatusIndex = BuildStatusItemIndex(db.MiscStatusItems);
            _robotStatusIndex = BuildStatusItemIndex(db.RobotStatusItems);
            _cachedDb = db;
        }

        private static Dictionary<string, StatusItem> BuildStatusItemIndex(ResourceSet<StatusItem> statusSet)
        {
            var dict = new Dictionary<string, StatusItem>(64, StringComparer.Ordinal);
            if (statusSet == null)
                return dict;

            if (statusSet.resources != null)
            {
                for (int i = 0; i < statusSet.resources.Count; i++)
                {
                    var item = statusSet.resources[i];
                    if (item != null && !string.IsNullOrEmpty(item.Id) && !dict.ContainsKey(item.Id))
                        dict[item.Id] = item;
                }
            }

            var fields = statusSet.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            for (int i = 0; i < fields.Length; i++)
            {
                if (!typeof(StatusItem).IsAssignableFrom(fields[i].FieldType))
                    continue;
                if (fields[i].GetValue(statusSet) is StatusItem item && !string.IsNullOrEmpty(item.Id) && !dict.ContainsKey(item.Id))
                    dict[item.Id] = item;
            }

            return dict;
        }

        private static StatusItem BuildFromEffect(string itemId, string name, string tooltip, Effect effect)
        {
            var iconType = effect.isBad ? StatusItem.IconType.Exclamation : StatusItem.IconType.Info;
            var notificationType = effect.isBad ? NotificationType.Bad : NotificationType.Neutral;
            string iconName = effect.isBad ? "status_item_exclamation" : "dash";

            if (!effect.customIcon.IsNullOrWhiteSpace())
            {
                iconType = StatusItem.IconType.Custom;
                iconName = effect.customIcon;
            }

            return new StatusItem(
                "ONIT_Sync_" + itemId,
                name ?? effect.Name,
                tooltip ?? effect.description,
                iconName,
                iconType,
                notificationType,
                false,
                OverlayModes.None.ID,
                2,
                false
            );
        }

        private static StatusItemCategory ResolveCategory(string id)
        {
            return string.IsNullOrEmpty(id) ? null : Db.Get().StatusItemCategories.TryGet(id);
        }
    }
}
