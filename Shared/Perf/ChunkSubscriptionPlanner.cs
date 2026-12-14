#nullable enable
using System.Collections.Generic;

namespace Shared.Perf
{
    /// <summary>
    /// perf/net M2 (B-F2): chunk-group subscriptions of one player with a margin and a retention period.
    /// The host used to subscribe exactly the camera rectangle and drop a chunk the moment it left it, so every
    /// pan across a chunk border re-sent that chunk's whole SyncVar state reliably (2 MB / 11,400 messages for
    /// the 40 densest base chunks). Now:
    /// <list type="bullet">
    /// <item>the wanted set is the viewport (core) plus a one-chunk margin, so a chunk is already subscribed
    /// and streaming deltas before it scrolls into view;</item>
    /// <item>a chunk that left the wanted set stays subscribed for <see cref="RetentionSeconds"/> (deltas keep
    /// flowing), so panning back within that time needs no full state at all;</item>
    /// <item>at most <see cref="MaxRetained"/> chunks are kept beyond the wanted set (oldest dropped first).</item>
    /// </list>
    /// Pure: the caller turns the lists into InterestGroupManager calls and paced full-state jobs.
    /// </summary>
    public sealed class ChunkSubscriptionPlanner
    {
        public const double DefaultRetentionSeconds = 15.0;
        public const int DefaultMaxRetained = 192;

        public double RetentionSeconds { get; set; } = DefaultRetentionSeconds;
        public int MaxRetained { get; set; } = DefaultMaxRetained;

        private readonly Dictionary<int, double> _lastWanted = new Dictionary<int, double>();
        private readonly HashSet<int> _wantedNow = new HashSet<int>();
        private readonly List<KeyValuePair<int, double>> _retained = new List<KeyValuePair<int, double>>();

        public int Count => _lastWanted.Count;
        public bool IsSubscribed(int group) => _lastWanted.ContainsKey(group);
        public IEnumerable<int> Subscribed => _lastWanted.Keys;

        /// <summary>
        /// One viewport update. <paramref name="subscribeCore"/> / <paramref name="subscribeMargin"/> receive the
        /// groups to subscribe now (viewport chunks first: their full state goes out first), and
        /// <paramref name="unsubscribe"/> the ones whose retention ran out. Margin may repeat core ids.
        /// </summary>
        public void Plan(IEnumerable<int> core, IEnumerable<int> margin, double now,
            List<int> subscribeCore, List<int> subscribeMargin, List<int> unsubscribe)
        {
            subscribeCore.Clear();
            subscribeMargin.Clear();
            unsubscribe.Clear();
            _wantedNow.Clear();

            foreach (int g in core)
            {
                if (!_wantedNow.Add(g)) continue;
                if (!_lastWanted.ContainsKey(g)) subscribeCore.Add(g);
                _lastWanted[g] = now;
            }
            foreach (int g in margin)
            {
                if (!_wantedNow.Add(g)) continue;
                if (!_lastWanted.ContainsKey(g)) subscribeMargin.Add(g);
                _lastWanted[g] = now;
            }

            _retained.Clear();
            foreach (var kv in _lastWanted)
            {
                if (_wantedNow.Contains(kv.Key)) continue;
                // A clock that went backwards keeps the chunk (age negative) instead of dropping it.
                if (now - kv.Value >= RetentionSeconds) unsubscribe.Add(kv.Key);
                else _retained.Add(kv);
            }
            if (_retained.Count > MaxRetained)
            {
                _retained.Sort((a, b) => a.Value != b.Value ? a.Value.CompareTo(b.Value) : a.Key.CompareTo(b.Key));
                for (int i = 0; i < _retained.Count - MaxRetained; i++)
                    unsubscribe.Add(_retained[i].Key);
            }
            for (int i = 0; i < unsubscribe.Count; i++)
                _lastWanted.Remove(unsubscribe[i]);
            _retained.Clear();
        }

        public void Forget(int group) => _lastWanted.Remove(group);

        public void Clear()
        {
            _lastWanted.Clear();
            _wantedNow.Clear();
            _retained.Clear();
        }
    }

    /// <summary>
    /// perf/net M2/M6: packs serialized inner packets of one type into bulk messages no larger than
    /// <see cref="MaxBytes"/> on the wire (the existing BulkSenderPacket layout: outer packet id, inner packet id,
    /// count, then length + bytes per item), so a burst of hundreds of small reliable messages becomes a few
    /// MTU-sized ones: fewer slots in LiteNetLib's 64-message reliable window, fewer headers, same content.
    /// An item that does not fit even alone is refused (<see cref="Add"/> returns false) for a stand-alone send.
    /// </summary>
    public sealed class BulkPacker
    {
        /// <summary>Stays under TransportPacketSender's 1000-byte chunking threshold.</summary>
        public const int DefaultMaxBytes = 960;
        public const int OuterOverhead = 12; // outer packet id + inner packet id + item count
        public const int ItemOverhead = 4;   // item length prefix

        public int MaxBytes { get; }
        public List<byte[]> Current { get; private set; } = new List<byte[]>();
        public int CurrentBytes { get; private set; } = OuterOverhead;

        public BulkPacker(int maxBytes = DefaultMaxBytes)
        {
            MaxBytes = maxBytes < OuterOverhead + ItemOverhead + 1 ? OuterOverhead + ItemOverhead + 1 : maxBytes;
        }

        public bool IsEmpty => Current.Count == 0;

        /// <summary>Wire size of a bulk message holding items of these lengths.</summary>
        public static int WireSize(IEnumerable<int> itemLengths)
        {
            int n = OuterOverhead;
            foreach (int len in itemLengths) n += ItemOverhead + len;
            return n;
        }

        /// <summary>
        /// Adds <paramref name="item"/>. When it does not fit the current message, the full message is handed
        /// back in <paramref name="flushed"/> (the caller sends it) and a new one starts with the item.
        /// Returns false (nothing added) for an item too large for any bulk message.
        /// </summary>
        public bool Add(byte[] item, out List<byte[]>? flushed)
        {
            flushed = null;
            int cost = ItemOverhead + item.Length;
            if (OuterOverhead + cost > MaxBytes)
                return false;
            if (CurrentBytes + cost > MaxBytes)
                flushed = TakeCurrent();
            Current.Add(item);
            CurrentBytes += cost;
            return true;
        }

        /// <summary>The pending message (possibly empty); the packer starts a fresh list.</summary>
        public List<byte[]> TakeCurrent()
        {
            var taken = Current;
            Current = new List<byte[]>();
            CurrentBytes = OuterOverhead;
            return taken;
        }
    }
}
