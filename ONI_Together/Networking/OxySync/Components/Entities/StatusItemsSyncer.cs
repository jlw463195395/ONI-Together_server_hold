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
        }

        public StatusRecieverType recieverType = StatusRecieverType.MISC;

        [MyCmpGet]
        private KSelectable _selectable;

        [SyncVar(Hook = nameof(OnStatusItemsChanged), SendMode = (int)PacketSendMode.ReliableImmediate)]
        private byte[] _statusBlob;

        private static readonly HashSet<StatusItemsSyncer> _activeInstances = new HashSet<StatusItemsSyncer>();
        private static readonly List<StatusItemsSyncer> _ownershipSnapshot = new List<StatusItemsSyncer>();

        static StatusItemsSyncer()
        {
            PerPlayerOwnership.OnOwnershipChanged += OnGlobalOwnershipChanged;
        }

        private readonly Dictionary<string, SyncedSlot> _activeSlots = new Dictionary<string, SyncedSlot>();
        private readonly List<Guid> _staleLocalScratch = new List<Guid>(4);
        private readonly Dictionary<string, StatusItemEntry> _desiredScratch = new Dictionary<string, StatusItemEntry>(8);
        private readonly Dictionary<string, int> _dupCountsScratch = new Dictionary<string, int>(8);
        private readonly List<string> _removedKeysScratch = new List<string>(4);
        private List<StatusItemEntry> _lastAppliedEntries;
        private int _lastNotifyState = -1;
        private int _lastOwnershipVersion = -1;
        private int _lastWorldId = -1;

        public override void OnSpawn()
        {
            // Duplicant alerts (Suffocating, Starving, Scalding, Entombed, etc.) must sync even when
            // the duplicant is off-screen so clients receive live notifications for their planet.
            if (recieverType == StatusRecieverType.DUPLICANT || TryGetComponent<MinionIdentity>(out _))
            {
                recieverType = StatusRecieverType.DUPLICANT;
                InterestGroup = -1;
            }
            _activeInstances.Add(this);
            base.OnSpawn();
        }

        public override void OnCleanUp()
        {
            _activeInstances.Remove(this);
            base.OnCleanUp();
        }

        public override void OnForcedCleanUp()
        {
            _activeInstances.Remove(this);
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
            if (_activeInstances.Count == 0 || MultiplayerSession.IsHost)
                return;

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
                if (!syncer.inSession || syncer.isServer || syncer.recieverType != StatusRecieverType.DUPLICANT)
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
                if (_statusBlob == null || _statusBlob.Length != 1 || _statusBlob[0] != 0)
                    _statusBlob = EmptyStatusBlob;
                return;
            }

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

            writer.Write((byte)entries.Count);
            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                writer.Write(entry.item.Id ?? string.Empty);
                writer.Write(entry.category?.Id ?? string.Empty);
                writer.Write(entry.GetName() ?? string.Empty);
                writer.Write(entry.item.GetTooltip(entry.data) ?? string.Empty);
            }
            writer.Flush();

            int len = (int)stream.Length;
            byte[] buf = stream.GetBuffer();
            if (_statusBlob != null && _statusBlob.Length == len && BuffersEqual(_statusBlob, buf, len))
                return;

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

            var decoded = Decode(newValue);
            _lastAppliedEntries = decoded;
            Apply(decoded);
        }

        internal static byte[] Encode(StatusItemGroup group)
        {
            using var stream = new MemoryStream();
            using var writer = new BinaryWriter(stream, Encoding.UTF8, true);

            var entries = new List<StatusItemGroup.Entry>();
            if (group != null)
            {
                foreach (var entry in group)
                {
                    if (entry.item == null)
                        continue;
                    // Per-world printing pod availability is driven locally by WorldImmigrationPatches.
                    if (entry.item.Id == PrintablesStatusId)
                        continue;
                    entries.Add(entry);
                    if (entries.Count >= StatusItemsPacket.MaxEntries)
                        break;
                }
            }

            writer.Write((byte)entries.Count);
            foreach (var entry in entries)
            {
                writer.Write(entry.item.Id ?? string.Empty);
                writer.Write(entry.category?.Id ?? string.Empty);
                writer.Write(entry.GetName() ?? string.Empty);
                writer.Write(entry.item.GetTooltip(entry.data) ?? string.Empty);
            }

            return stream.ToArray();
        }

        internal static List<StatusItemEntry> Decode(byte[] blob)
        {
            var result = new List<StatusItemEntry>();
            if (blob == null || blob.Length == 0)
                return result;

            try
            {
                using var stream = new MemoryStream(blob, false);
                using var reader = new BinaryReader(stream, Encoding.UTF8, true);
                int count = Math.Min((int)reader.ReadByte(), StatusItemsPacket.MaxEntries);
                for (int i = 0; i < count; i++)
                {
                    result.Add(new StatusItemEntry
                    {
                        ItemId = reader.ReadString(),
                        CategoryId = reader.ReadString(),
                        DisplayName = reader.ReadString(),
                        Tooltip = reader.ReadString(),
                    });
                }
            }
            catch (EndOfStreamException)
            {
                result.Clear();
            }

            return result;
        }

        private void Apply(List<StatusItemEntry> entries)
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
            _staleLocalScratch.Clear();
            foreach (var existing in group)
            {
                string id = existing.item?.Id;
                if (id == PrintablesStatusId)
                    continue;
                if (string.IsNullOrEmpty(id) || !id.StartsWith(SyncedPrefix, StringComparison.Ordinal))
                    _staleLocalScratch.Add(existing.id);
            }
            for (int i = 0; i < _staleLocalScratch.Count; i++)
                group.RemoveStatusItem(_staleLocalScratch[i], immediate: true);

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
            // or re-firing notification sounds every 0.5s.
            foreach (var kv in _desiredScratch)
            {
                string key = kv.Key;
                var entry = kv.Value;
                StatusItem original = ResolveOriginal(entry.ItemId);
                bool wantNotify = allowNotify && original != null && original.shouldNotify;
                string displayName = entry.DisplayName ?? original?.Name ?? string.Empty;
                string tooltip = entry.Tooltip ?? original?.tooltipText ?? string.Empty;
                string categoryId = entry.CategoryId ?? string.Empty;

                if (_activeSlots.TryGetValue(key, out var slot) && slot.Item != null && group.HasStatusItem(slot.Item))
                {
                    if (slot.CategoryId == categoryId && slot.NotifyEnabled == wantNotify)
                    {
                        if (slot.DisplayName != displayName || slot.Tooltip != tooltip)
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

                var syncedItem = BuildSyncedItem(entry, original, wantNotify);
                if (syncedItem == null)
                    continue;

                Guid guid = group.AddStatusItem(syncedItem, null, ResolveCategory(categoryId));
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
                    };
                }
            }
        }

        private StatusItem BuildSyncedItem(StatusItemEntry entry, StatusItem original, bool enableNotify)
        {
            if (string.IsNullOrEmpty(entry.ItemId))
                return null;

            if (original != null)
            {
                var item = new StatusItem(
                    SyncedPrefix + entry.ItemId,
                    entry.DisplayName ?? original.Name,
                    entry.Tooltip ?? original.tooltipText,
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
                if (enableNotify)
                {
                    item.shouldNotify = true;
                    item.notificationText = !string.IsNullOrEmpty(original.notificationText)
                        ? original.notificationText
                        : (entry.DisplayName ?? original.Name);
                    item.notificationTooltipText = !string.IsNullOrEmpty(entry.Tooltip)
                        ? entry.Tooltip
                        : (original.notificationTooltipText ?? original.tooltipText);
                    item.notificationClickCallback = original.notificationClickCallback;
                }
                return item;
            }

            var effect = Db.Get().effects.TryGet(entry.ItemId);
            return effect != null ? BuildFromEffect(entry, effect) : null;
        }

        private StatusItem ResolveOriginal(string itemId)
        {
            StatusItem preferred = recieverType switch
            {
                StatusRecieverType.DUPLICANT => Db.Get().DuplicantStatusItems.TryGet(itemId),
                StatusRecieverType.CREATURE => Db.Get().CreatureStatusItems.TryGet(itemId),
                StatusRecieverType.BUILDING => Db.Get().BuildingStatusItems.TryGet(itemId),
                StatusRecieverType.ROBOT => Db.Get().RobotStatusItems.TryGet(itemId),
                _ => Db.Get().MiscStatusItems.TryGet(itemId),
            };

            return preferred
                ?? Db.Get().MiscStatusItems.TryGet(itemId)
                ?? Db.Get().BuildingStatusItems.TryGet(itemId)
                ?? Db.Get().CreatureStatusItems.TryGet(itemId)
                ?? Db.Get().DuplicantStatusItems.TryGet(itemId)
                ?? Db.Get().RobotStatusItems.TryGet(itemId);
        }

        private static StatusItem BuildFromEffect(StatusItemEntry entry, Effect effect)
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
                "ONIT_Sync_" + entry.ItemId,
                entry.DisplayName ?? effect.Name,
                entry.Tooltip ?? effect.description,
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

        private static bool ByteArraysEqual(byte[] left, byte[] right)
        {
            if (ReferenceEquals(left, right)) return true;
            if (left == null || right == null || left.Length != right.Length) return false;
            for (int i = 0; i < left.Length; i++)
                if (left[i] != right[i]) return false;
            return true;
        }
    }
}
