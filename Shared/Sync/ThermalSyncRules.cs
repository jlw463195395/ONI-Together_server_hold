#nullable enable
using System;
using System.Collections.Generic;
using System.IO;

namespace Shared.Sync
{
    /// <summary>
    /// Slice 4b (protocol 39): the host's thermal streams to a native-mirror client (ClientNativeMirror). Under B0 only the
    /// host's native step moves building and item temperatures and the DLC1 radiation field, so the host sends them for each
    /// client's viewport at 1 Hz (unreliable), against a per-client shadow of what that client was told.
    /// </summary>
    public enum ThermalStream : byte
    {
        /// <summary>Structure temperatures (StructureTemperatureComponents), keyed by origin cell and object layer.</summary>
        Building = 0,
        /// <summary>Loose items and stored food (SimTemperatureTransfer) by NetId; rottables with the host's rot state.</summary>
        Item = 1,
        /// <summary>The DLC1 radiation field, by cell.</summary>
        Radiation = 2,
    }

    /// <summary>Why an entry goes out (priority and diagnostics).</summary>
    public enum ThermalSendReason : byte
    {
        None = 0,
        /// <summary>The shadow has nothing (first sight, after a prune or a live swap): the client's value is unknown.</summary>
        Unknown = 1,
        /// <summary>Over the threshold.</summary>
        Delta = 2,
        /// <summary>A food threshold crossing (255.15 K / 277.15 K), or radiation 0 &lt;-&gt; &gt;0.</summary>
        Crossing = 3,
        /// <summary>The host's rot state changed.</summary>
        State = 4,
        /// <summary>Age-out refresh: repairs a lost unreliable packet.</summary>
        Aged = 5,
    }

    /// <summary>Why a world's entries are held back from one client.</summary>
    public enum ThermalSkip : byte
    {
        None = 0,
        /// <summary>The world is paused (WorldTimelineService): no traffic.</summary>
        Paused = 1,
        /// <summary>The client has not acknowledged this world's live swap yet.</summary>
        Swap = 2,
    }

    /// <summary>What the host last sent one client for one key.</summary>
    public struct ThermalShadowEntry
    {
        /// <summary>The value as the client decoded it (quantized).</summary>
        public float Value;
        /// <summary>The stream's scan number when it went out (age-out and prune).</summary>
        public uint SentScan;
        /// <summary>Item: the packed rot state (0 = none).</summary>
        public byte State;
        public byte World;
        /// <summary>Radiation: a zero went out a second time (the age-out repeat); the next age-out forgets the entry.</summary>
        public bool ZeroRepeated;
    }

    /// <summary>A host candidate.</summary>
    public struct ThermalEntry
    {
        /// <summary>Building: <see cref="ThermalSyncRules.TryBuildingKey"/>; item: the NetId; radiation: the cell.</summary>
        public uint Key;
        /// <summary>Quantized (what the client decodes).</summary>
        public float Value;
        public byte State;
        public byte World;
        public float Priority;
        public ThermalSendReason Reason;
    }

    public static class ThermalSyncRules
    {
        public const int StreamCount = 3;

        // ---- encoding
        /// <summary>Temperatures go as varints of 0.05 K steps (2 bytes up to 819.15 K, 3 up to <see cref="MaxKelvin"/>).</summary>
        public const double KelvinStepsPerKelvin = 20.0;
        public const float MinKelvin = 0.05f;
        public const float MaxKelvin = 10000f;
        /// <summary>Radiation goes as varints of 0.1 rad steps (2 bytes up to 1638.3 rads).</summary>
        public const double RadiationStepsPerRad = 10.0;
        public const float MaxRadiation = 1000000f;

        // ---- thresholds
        public const float CoarseKelvin = 1.0f;
        public const float FineKelvin = 0.2f;
        /// <summary>Rottable.Def.preserveTemperature: below it food is deep frozen.</summary>
        public const float FrozenKelvin = 255.15f;
        /// <summary>Rottable.Def.rotTemperature: below it food is refrigerated.</summary>
        public const float RefrigeratedKelvin = 277.15f;
        public const float FoodBandKelvin = 2f;
        public const float RadiationAbsolute = 5f;
        public const float RadiationRelative = 0.05f;

        // ---- shadows, caps, packets
        /// <summary>Scans (seconds) after which an entry in view goes out again: a lost unreliable packet is repaired.</summary>
        public const uint AgeOutScans = 30;
        /// <summary>Scans after which an entry not sent again (out of view) leaves the shadow.</summary>
        public const uint PruneScans = 64;
        public const uint PruneEveryScans = 16;
        /// <summary>Cells added around each client viewport.</summary>
        public const int ViewportMargin = 8;
        /// <summary>Unreliable bodies stay under the transport's chunking line (like the cell and pipe packets).</summary>
        public const int MaxBodyBytes = 900;
        public const int MaxBuildingsPerScan = 384;
        public const int MaxItemsPerScan = 256;
        public const int MaxRadiationPerScan = 768;
        /// <summary>Radiation zeros a client is told for the first time (or once more): run-length coded, their own cap.</summary>
        public const int MaxZeroConfirmsPerScan = 8192;
        public const float UnknownPriority = 4f;
        public const float AgedPriority = 0.01f;
        public const float CrossingPriority = 100f;
        /// <summary>Most radiation cells one client's scan reads: a zoomed-out viewport is read in a rotating band of rows.</summary>
        public const int MaxRadiationCellsPerScan = 32768;

        /// <summary>
        /// The rows of a viewport (<paramref name="rows"/> of <paramref name="rowCells"/> cells) one radiation scan reads: all
        /// of them, or as many as <paramref name="maxCells"/> allows from <paramref name="cursor"/> on (wrapping), the cursor
        /// moving past them. Returns the row count; <paramref name="start"/> is the first row.
        /// </summary>
        public static int RowWindow(int rows, int rowCells, int maxCells, ref int cursor, out int start)
        {
            start = 0;
            if (rows <= 0 || rowCells <= 0) return 0;
            int per = Math.Max(1, maxCells / rowCells);
            if (per >= rows)
            {
                cursor = 0;
                return rows;
            }
            start = ((cursor % rows) + rows) % rows;
            cursor = (start + per) % rows;
            return per;
        }

        public static int CapOf(ThermalStream stream) =>
            stream == ThermalStream.Building ? MaxBuildingsPerScan : stream == ThermalStream.Item ? MaxItemsPerScan : MaxRadiationPerScan;

        public static uint QuantizeKelvin(float kelvin)
        {
            double k = float.IsNaN(kelvin) ? MinKelvin : Math.Max(MinKelvin, Math.Min(kelvin, MaxKelvin));
            return (uint)Math.Round(k * KelvinStepsPerKelvin);
        }

        public static float DequantizeKelvin(uint steps) => (float)Math.Min(steps / KelvinStepsPerKelvin, MaxKelvin);

        public static float RoundKelvin(float kelvin) => DequantizeKelvin(QuantizeKelvin(kelvin));

        public static uint QuantizeRadiation(float rads)
        {
            if (float.IsNaN(rads) || rads <= 0f) return 0;
            return (uint)Math.Round(Math.Min(rads, MaxRadiation) * RadiationStepsPerRad);
        }

        public static float DequantizeRadiation(uint steps) => (float)Math.Min(steps / RadiationStepsPerRad, MaxRadiation);

        public static float RoundRadiation(float rads) => DequantizeRadiation(QuantizeRadiation(rads));

        /// <summary>Below half a step (0.05 rads) a cell counts as 0.</summary>
        public static bool IsZeroRadiation(float rads) => QuantizeRadiation(rads) == 0;

        // ---- building keys: layer-major, so a sorted packet gap-codes each layer's cells
        public const int MaxKeyCell = (1 << 25) - 1;
        public const int MaxKeyLayer = 63;

        public static bool TryBuildingKey(int cell, int layer, out uint key)
        {
            key = 0;
            if (cell < 0 || cell > MaxKeyCell || layer < 0 || layer > MaxKeyLayer) return false;
            key = ((uint)layer << 25) | (uint)cell;
            return true;
        }

        public static int CellOfBuildingKey(uint key) => (int)(key & MaxKeyCell);
        public static int LayerOfBuildingKey(uint key) => (int)(key >> 25);

        // ---- the rules
        public static bool BuildingNeedsSend(float clientKelvin, float hostKelvin, bool fine) =>
            Math.Abs(hostKelvin - clientKelvin) > (fine ? FineKelvin : CoarseKelvin);

        public static bool InFoodBand(float kelvin) =>
            Math.Abs(kelvin - FrozenKelvin) <= FoodBandKelvin || Math.Abs(kelvin - RefrigeratedKelvin) <= FoodBandKelvin;

        public static bool CrossesFoodThreshold(float a, float b) =>
            (a < FrozenKelvin) != (b < FrozenKelvin) || (a < RefrigeratedKelvin) != (b < RefrigeratedKelvin);

        /// <summary>Food: 0.2 K when either value is within 2 K of a rot threshold; everything else 1 K.</summary>
        public static float ItemThreshold(float clientKelvin, float hostKelvin, bool food) =>
            food && (InFoodBand(clientKelvin) || InFoodBand(hostKelvin)) ? FineKelvin : CoarseKelvin;

        public static bool ItemNeedsSend(float clientKelvin, float hostKelvin, bool food) =>
            (food && CrossesFoodThreshold(clientKelvin, hostKelvin))
            || Math.Abs(hostKelvin - clientKelvin) > ItemThreshold(clientKelvin, hostKelvin, food);

        public static float RadiationThreshold(float a, float b) =>
            Math.Max(RadiationAbsolute, RadiationRelative * Math.Max(Math.Abs(a), Math.Abs(b)));

        public static bool RadiationNeedsSend(float clientRads, float hostRads) =>
            IsZeroRadiation(clientRads) != IsZeroRadiation(hostRads)
            || Math.Abs(hostRads - clientRads) > RadiationThreshold(clientRads, hostRads);

        // ---- rot state (Rottable.RotRefrigerationLevel / RotAtmosphereQuality, 0..2 each)
        public const byte RotKnown = 0x80;

        public static byte PackRot(int refrigerationLevel, int atmosphereQuality) =>
            (byte)(RotKnown | (refrigerationLevel & 3) | ((atmosphereQuality & 3) << 2));

        public static bool TryUnpackRot(byte state, out int refrigerationLevel, out int atmosphereQuality)
        {
            refrigerationLevel = state & 3;
            atmosphereQuality = (state >> 2) & 3;
            return (state & RotKnown) != 0 && (state & 0x70) == 0 && refrigerationLevel <= 2 && atmosphereQuality <= 2;
        }

        // ---- decisions (the shadow entry against the host's value now)
        public static bool IsAged(in ThermalShadowEntry entry, uint scan) => unchecked(scan - entry.SentScan) >= AgeOutScans;

        public static ThermalSkip Classify(bool worldPaused, bool pendingSwap) =>
            pendingSwap ? ThermalSkip.Swap : worldPaused ? ThermalSkip.Paused : ThermalSkip.None;

        /// <summary>Scans back by more than this are a restarted host stream, not a late packet.</summary>
        public const int RestartedScanGap = 1000;

        /// <summary>Client: a packet of an older scan than the last applied one of its stream (a late unreliable packet).</summary>
        public static bool IsStaleScan(bool hasLast, uint last, uint scanSeq)
        {
            if (!hasLast) return false;
            int d = unchecked((int)(scanSeq - last));
            return d < 0 && d > -RestartedScanGap;
        }

        /// <summary>A building: unknown, over 1 K (0.2 K fine: hot cell or temperature-control building), or aged.</summary>
        public static ThermalSendReason DecideBuilding(bool known, in ThermalShadowEntry entry, float hostKelvin, bool fine, uint scan, out float priority)
        {
            if (!known)
            {
                priority = UnknownPriority;
                return ThermalSendReason.Unknown;
            }
            float d = Math.Abs(hostKelvin - entry.Value);
            if (BuildingNeedsSend(entry.Value, hostKelvin, fine))
            {
                priority = d;
                return ThermalSendReason.Delta;
            }
            if (IsAged(entry, scan))
            {
                priority = AgedPriority + d;
                return ThermalSendReason.Aged;
            }
            priority = 0f;
            return ThermalSendReason.None;
        }

        /// <summary>An item: unknown, rot state changed, a food threshold crossed, over its threshold, or aged.</summary>
        public static ThermalSendReason DecideItem(bool known, in ThermalShadowEntry entry, float hostKelvin, byte state, bool food, uint scan, out float priority)
        {
            if (!known)
            {
                priority = UnknownPriority;
                return ThermalSendReason.Unknown;
            }
            float d = Math.Abs(hostKelvin - entry.Value);
            if (state != entry.State)
            {
                priority = CrossingPriority + d;
                return ThermalSendReason.State;
            }
            if (food && CrossesFoodThreshold(entry.Value, hostKelvin))
            {
                priority = CrossingPriority + d;
                return ThermalSendReason.Crossing;
            }
            if (d > ItemThreshold(entry.Value, hostKelvin, food))
            {
                priority = d;
                return ThermalSendReason.Delta;
            }
            if (IsAged(entry, scan))
            {
                priority = AgedPriority + d;
                return ThermalSendReason.Aged;
            }
            priority = 0f;
            return ThermalSendReason.None;
        }

        /// <summary>
        /// A radiation cell. Not <paramref name="confirmed"/>: the client was never told this cell (it may hold anything from
        /// its save), so it goes out, zeros included. Confirmed without an entry: the client has 0. A zero goes out once more
        /// at its age-out and is then forgotten (<paramref name="forget"/>: the default 0 holds).
        /// </summary>
        public static ThermalSendReason DecideRadiation(bool confirmed, bool known, in ThermalShadowEntry entry, float hostRads, uint scan, out float priority, out bool forget)
        {
            forget = false;
            bool hostZero = IsZeroRadiation(hostRads);
            if (!confirmed)
            {
                priority = hostZero ? 0f : Math.Max(hostRads, AgedPriority);
                return ThermalSendReason.Unknown;
            }
            if (!known)
            {
                if (hostZero)
                {
                    priority = 0f;
                    return ThermalSendReason.None;
                }
                priority = CrossingPriority + hostRads;
                return ThermalSendReason.Crossing;
            }
            float d = Math.Abs(hostRads - entry.Value);
            bool clientZero = IsZeroRadiation(entry.Value);
            if (hostZero != clientZero)
            {
                priority = CrossingPriority + d;
                return ThermalSendReason.Crossing;
            }
            if (d > RadiationThreshold(entry.Value, hostRads))
            {
                priority = d;
                return ThermalSendReason.Delta;
            }
            if (IsAged(entry, scan))
            {
                if (hostZero && entry.ZeroRepeated)
                {
                    forget = true;
                    priority = 0f;
                    return ThermalSendReason.None;
                }
                priority = AgedPriority + d;
                return ThermalSendReason.Aged;
            }
            priority = 0f;
            return ThermalSendReason.None;
        }
    }

    /// <summary>Slice 4b, host: one client's shadow of one stream (key -> what it was last sent).</summary>
    public sealed class ThermalShadow
    {
        private readonly Dictionary<uint, ThermalShadowEntry> _entries = new Dictionary<uint, ThermalShadowEntry>();
        private readonly List<uint> _removeScratch = new List<uint>();

        public int Count => _entries.Count;
        public bool TryGet(uint key, out ThermalShadowEntry entry) => _entries.TryGetValue(key, out entry);
        public void Set(uint key, in ThermalShadowEntry entry) => _entries[key] = entry;
        public bool Remove(uint key) => _entries.Remove(key);
        public void Clear() => _entries.Clear();

        public int RemoveWhere(Func<uint, ThermalShadowEntry, bool> match, Action<uint>? removed = null)
        {
            _removeScratch.Clear();
            foreach (var kv in _entries)
                if (match(kv.Key, kv.Value)) _removeScratch.Add(kv.Key);
            for (int i = 0; i < _removeScratch.Count; i++)
            {
                _entries.Remove(_removeScratch[i]);
                removed?.Invoke(_removeScratch[i]);
            }
            int n = _removeScratch.Count;
            _removeScratch.Clear();
            return n;
        }

        public int RemoveWorld(byte world, Action<uint>? removed = null) => RemoveWhere((_, e) => e.World == world, removed);

        /// <summary>Entries not sent again for <see cref="ThermalSyncRules.PruneScans"/> scans leave (out of view); a paused world's stay.</summary>
        public int Prune(uint scan, Func<byte, bool>? keepWorld = null, Action<uint>? removed = null) =>
            RemoveWhere((_, e) => unchecked(scan - e.SentScan) >= ThermalSyncRules.PruneScans && (keepWorld == null || !keepWorld(e.World)), removed);
    }

    /// <summary>One bit per grid cell.</summary>
    public sealed class CellBitSet
    {
        private ulong[] _bits = Array.Empty<ulong>();

        public int Size { get; private set; }
        public int CountSet { get; private set; }

        /// <summary>Sizes the set for a grid (emptied when the size changes).</summary>
        public void EnsureSize(int cells)
        {
            if (cells < 0) cells = 0;
            if (cells == Size) return;
            _bits = new ulong[(cells + 63) >> 6];
            Size = cells;
            CountSet = 0;
        }

        public bool Get(int cell) => (uint)cell < (uint)Size && (_bits[cell >> 6] & (1UL << (cell & 63))) != 0;

        public void Set(int cell)
        {
            if ((uint)cell >= (uint)Size) return;
            ulong mask = 1UL << (cell & 63);
            if ((_bits[cell >> 6] & mask) != 0) return;
            _bits[cell >> 6] |= mask;
            CountSet++;
        }

        public void Unset(int cell)
        {
            if ((uint)cell >= (uint)Size) return;
            ulong mask = 1UL << (cell & 63);
            if ((_bits[cell >> 6] & mask) == 0) return;
            _bits[cell >> 6] &= ~mask;
            CountSet--;
        }

        public void Clear()
        {
            Array.Clear(_bits, 0, _bits.Length);
            CountSet = 0;
        }

        /// <summary>Unsets the cells of the rectangle [x0, x1] x [y0, y1] (inclusive, clipped to the grid).</summary>
        public void UnsetRect(int x0, int y0, int x1, int y1, int width)
        {
            if (width <= 0 || Size == 0) return;
            int height = Size / width;
            x0 = Math.Max(0, x0); y0 = Math.Max(0, y0);
            x1 = Math.Min(width - 1, x1); y1 = Math.Min(height - 1, y1);
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                    Unset(y * width + x);
        }
    }

    /// <summary>Slice 4b, host: everything one client was sent (one shadow per stream, the confirmed radiation cells).</summary>
    public sealed class ThermalPeerShadow
    {
        public readonly ThermalShadow Buildings = new ThermalShadow();
        public readonly ThermalShadow Items = new ThermalShadow();
        public readonly ThermalShadow Radiation = new ThermalShadow();
        /// <summary>Cells whose radiation this client was told at least once since its shadow started.</summary>
        public readonly CellBitSet RadiationConfirmed = new CellBitSet();
        /// <summary>The next viewport row a zoomed-out radiation scan starts at (<see cref="ThermalSyncRules.RowWindow"/>).</summary>
        public int RadiationRowCursor;

        public ThermalShadow Of(ThermalStream stream) =>
            stream == ThermalStream.Building ? Buildings : stream == ThermalStream.Item ? Items : Radiation;

        public int Count => Buildings.Count + Items.Count + Radiation.Count;

        public void Clear()
        {
            Buildings.Clear();
            Items.Clear();
            Radiation.Clear();
            RadiationConfirmed.Clear();
            RadiationRowCursor = 0;
        }

        /// <summary>A live swap of <paramref name="world"/> (its rect inclusive): its entries go, its cells are unknown again.</summary>
        public int ForgetWorld(byte world, int x0, int y0, int x1, int y1, int gridWidth)
        {
            int n = Buildings.RemoveWorld(world) + Items.RemoveWorld(world) + Radiation.RemoveWorld(world);
            RadiationConfirmed.UnsetRect(x0, y0, x1, y1, gridWidth);
            return n;
        }

        /// <summary>Prunes one stream; a pruned radiation cell is unknown again.</summary>
        public int Prune(ThermalStream stream, uint scan, Func<byte, bool>? keepWorld = null)
        {
            if (stream != ThermalStream.Radiation) return Of(stream).Prune(scan, keepWorld);
            return Radiation.Prune(scan, keepWorld, key => RadiationConfirmed.Unset((int)key));
        }
    }

    /// <summary>Keeps the entries with the largest priority (|delta|, crossings and state changes first).</summary>
    public static class ThermalCap
    {
        private static readonly Comparison<ThermalEntry> ByPriority = (a, b) =>
        {
            int c = b.Priority.CompareTo(a.Priority);
            return c != 0 ? c : a.Key.CompareTo(b.Key);
        };

        /// <summary>Drops all but the <paramref name="cap"/> largest; returns how many were dropped.</summary>
        public static int Apply(List<ThermalEntry> entries, int cap)
        {
            if (cap < 0) cap = 0;
            int over = entries.Count - cap;
            if (over <= 0) return 0;
            entries.Sort(ByPriority);
            entries.RemoveRange(cap, over);
            return over;
        }
    }

    /// <summary>
    /// Slice 4b, host: one client's candidates of one stream in one scan. The caller holds back paused / swapping worlds
    /// (<see cref="Hold"/>), offers the rest, applies the caps (<see cref="Select"/>) and marks what reached the transport
    /// (<see cref="MarkSent"/>); only sent entries change the shadow.
    /// </summary>
    public sealed class ThermalCollector
    {
        public readonly List<ThermalEntry> Selected = new List<ThermalEntry>(256);
        private readonly List<ThermalEntry> _zeros = new List<ThermalEntry>(256);
        private ThermalPeerShadow? _peer;
        private ThermalShadow? _shadow;
        private uint _scan;

        public ThermalStream Stream { get; private set; }
        public int Offered, SkippedPaused, SkippedSwap, Forgotten, Capped, Sent;
        public readonly int[] SentByReason = new int[6];

        public void Begin(ThermalPeerShadow peer, ThermalStream stream, uint scan)
        {
            _peer = peer;
            _shadow = peer.Of(stream);
            Stream = stream;
            _scan = scan;
            Selected.Clear();
            _zeros.Clear();
            Offered = SkippedPaused = SkippedSwap = Forgotten = Capped = Sent = 0;
            Array.Clear(SentByReason, 0, SentByReason.Length);
        }

        /// <summary>An entry of a held-back world: counted, nothing else (no send, no age-out, the shadow untouched).</summary>
        public void Hold(ThermalSkip skip)
        {
            if (skip == ThermalSkip.Paused) SkippedPaused++;
            else if (skip == ThermalSkip.Swap) SkippedSwap++;
        }

        public void OfferBuilding(uint key, byte world, float hostKelvin, bool fine)
        {
            Offered++;
            bool known = _shadow!.TryGet(key, out var entry);
            var reason = ThermalSyncRules.DecideBuilding(known, entry, hostKelvin, fine, _scan, out float priority);
            if (reason != ThermalSendReason.None)
                Selected.Add(new ThermalEntry { Key = key, Value = ThermalSyncRules.RoundKelvin(hostKelvin), World = world, Priority = priority, Reason = reason });
        }

        public void OfferItem(uint netId, byte world, float hostKelvin, byte rotState, bool food)
        {
            Offered++;
            bool known = _shadow!.TryGet(netId, out var entry);
            var reason = ThermalSyncRules.DecideItem(known, entry, hostKelvin, rotState, food, _scan, out float priority);
            if (reason != ThermalSendReason.None)
                Selected.Add(new ThermalEntry { Key = netId, Value = ThermalSyncRules.RoundKelvin(hostKelvin), State = rotState, World = world, Priority = priority, Reason = reason });
        }

        public void OfferRadiation(int cell, byte world, float hostRads)
        {
            Offered++;
            uint key = (uint)cell;
            bool confirmed = _peer!.RadiationConfirmed.Get(cell);
            ThermalShadowEntry entry = default;
            bool known = confirmed && _shadow!.TryGet(key, out entry);
            var reason = ThermalSyncRules.DecideRadiation(confirmed, known, entry, hostRads, _scan, out float priority, out bool forget);
            if (forget)
            {
                _shadow!.Remove(key);
                Forgotten++;
                return;
            }
            if (reason == ThermalSendReason.None) return;
            float value = ThermalSyncRules.RoundRadiation(hostRads);
            var candidate = new ThermalEntry { Key = key, Value = value, World = world, Priority = priority, Reason = reason };
            // First zeros and their one repeat are cheap (run-length coded): their own lane and cap.
            if (value == 0f && (reason == ThermalSendReason.Unknown || reason == ThermalSendReason.Aged)) _zeros.Add(candidate);
            else Selected.Add(candidate);
        }

        /// <summary>Applies the stream's cap (largest priority first) and the zero lane's; returns how many were dropped.</summary>
        public int Select()
        {
            int dropped = ThermalCap.Apply(Selected, ThermalSyncRules.CapOf(Stream));
            int zeros = Math.Min(_zeros.Count, ThermalSyncRules.MaxZeroConfirmsPerScan);
            dropped += _zeros.Count - zeros;
            for (int i = 0; i < zeros; i++) Selected.Add(_zeros[i]);
            _zeros.Clear();
            Capped = dropped;
            return dropped;
        }

        /// <summary><see cref="Selected"/>[start, start + count) reached the transport: the shadow takes them.</summary>
        public void MarkSent(int start, int count)
        {
            int end = Math.Min(Selected.Count, start + count);
            bool radiation = Stream == ThermalStream.Radiation;
            for (int i = Math.Max(0, start); i < end; i++)
            {
                var c = Selected[i];
                _shadow!.Set(c.Key, new ThermalShadowEntry
                {
                    Value = c.Value,
                    SentScan = _scan,
                    State = c.State,
                    World = c.World,
                    ZeroRepeated = radiation && c.Value == 0f && c.Reason == ThermalSendReason.Aged,
                });
                if (radiation) _peer!.RadiationConfirmed.Set((int)c.Key);
                SentByReason[(int)c.Reason]++;
                Sent++;
            }
        }
    }

    /// <summary>One wire record: a building, an item, or a run of radiation cells.</summary>
    public struct ThermalRecord
    {
        public uint Key;
        /// <summary>0.05 K steps (building, item) or 0.1 rad steps (radiation).</summary>
        public uint Step;
        /// <summary>Item: the packed rot state (0 = none).</summary>
        public byte State;
        /// <summary>Radiation: consecutive cells with this value (more than 1 only for zeros); 1 otherwise.</summary>
        public int Run;
    }

    /// <summary>
    /// Slice 4b (protocol 39): ThermalSyncPacket body. Header: byte stream, varuint scan sequence (per stream; the client
    /// drops an older scan's packet), varuint record count. Records:
    /// <list type="bullet">
    /// <item>building, ascending keys (layer-major): varuint key gap, varuint temperature (0.05 K steps): ~3.5 B;</item>
    /// <item>item: int32 NetId, varuint (temperature steps &lt;&lt; 1 | has rot state), [byte rot state]: 6-7 B;</item>
    /// <item>radiation, ascending cells: varuint cell gap, varuint rads (0.1 steps), and for 0 a varuint run length - 1:
    /// ~3 B, a run of zeros ~3-4 B.</item>
    /// </list>
    /// Gaps count from the cell after the previous record (the first from 0).
    /// </summary>
    public static class ThermalCodec
    {
        public const int MaxRecords = 4096;
        public const int MaxRun = 1 << 20;

        private static readonly Comparison<ThermalEntry> ByKey = (a, b) => a.Key.CompareTo(b.Key);

        public static int VarintSize(uint v)
        {
            int n = 1;
            while (v >= 0x80) { v >>= 7; n++; }
            return n;
        }

        /// <summary>
        /// Building and radiation entries are sorted by key (duplicates dropped); then the records. Record i covers the next
        /// <see cref="ThermalRecord.Run"/> entries of <paramref name="entries"/>.
        /// </summary>
        public static void ToRecords(ThermalStream stream, List<ThermalEntry> entries, List<ThermalRecord> into)
        {
            into.Clear();
            if (stream != ThermalStream.Item && entries.Count > 1)
            {
                entries.Sort(ByKey);
                int w = 1;
                for (int i = 1; i < entries.Count; i++)
                    if (entries[i].Key != entries[w - 1].Key) entries[w++] = entries[i];
                if (w < entries.Count) entries.RemoveRange(w, entries.Count - w);
            }
            for (int i = 0; i < entries.Count; i++)
            {
                var e = entries[i];
                if (stream == ThermalStream.Radiation)
                {
                    uint step = ThermalSyncRules.QuantizeRadiation(e.Value);
                    if (step == 0 && into.Count > 0)
                    {
                        var last = into[into.Count - 1];
                        if (last.Step == 0 && last.Key + (uint)last.Run == e.Key && last.Run < MaxRun)
                        {
                            last.Run++;
                            into[into.Count - 1] = last;
                            continue;
                        }
                    }
                    into.Add(new ThermalRecord { Key = e.Key, Step = step, Run = 1 });
                }
                else
                {
                    into.Add(new ThermalRecord
                    {
                        Key = e.Key,
                        Step = ThermalSyncRules.QuantizeKelvin(e.Value),
                        State = stream == ThermalStream.Item ? e.State : (byte)0,
                        Run = 1,
                    });
                }
            }
        }

        public static int RecordBytes(ThermalStream stream, in ThermalRecord r, uint next)
        {
            switch (stream)
            {
                case ThermalStream.Item:
                    return 4 + VarintSize((r.Step << 1) | (r.State != 0 ? 1u : 0u)) + (r.State != 0 ? 1 : 0);
                case ThermalStream.Building:
                    return VarintSize(r.Key - next) + VarintSize(r.Step);
                default:
                    return VarintSize(r.Key - next) + VarintSize(r.Step) + (r.Step == 0 ? VarintSize((uint)(Math.Max(1, r.Run) - 1)) : 0);
            }
        }

        private static uint NextKey(ThermalStream stream, in ThermalRecord r) =>
            r.Key + (stream == ThermalStream.Radiation && r.Step == 0 ? (uint)Math.Max(1, r.Run) : 1u);

        /// <summary>How many records from <paramref name="start"/> fit in <paramref name="maxBytes"/> (header included); at least one.</summary>
        public static int TakeRecords(ThermalStream stream, List<ThermalRecord> records, int start, uint scanSeq, int maxBytes)
        {
            int bytes = 1 + VarintSize(scanSeq) + VarintSize(MaxRecords);
            uint next = 0;
            int n = 0;
            for (int i = start; i < records.Count && n < MaxRecords; i++)
            {
                int size = RecordBytes(stream, records[i], next);
                if (n > 0 && bytes + size > maxBytes) break;
                bytes += size;
                n++;
                next = NextKey(stream, records[i]);
            }
            return n;
        }

        /// <summary>How many entries records [start, start + count) cover.</summary>
        public static int EntriesCovered(List<ThermalRecord> records, int start, int count)
        {
            int n = 0;
            for (int i = start; i < start + count && i < records.Count; i++) n += Math.Max(1, records[i].Run);
            return n;
        }

        public static void Write(BinaryWriter w, ThermalStream stream, uint scanSeq, List<ThermalRecord> records, int start, int count)
        {
            w.Write((byte)stream);
            Varint.Write(w, scanSeq);
            Varint.Write(w, (uint)count);
            uint next = 0;
            for (int i = start; i < start + count; i++)
            {
                var r = records[i];
                if (stream == ThermalStream.Item)
                {
                    w.Write(unchecked((int)r.Key));
                    Varint.Write(w, (r.Step << 1) | (r.State != 0 ? 1u : 0u));
                    if (r.State != 0) w.Write(r.State);
                    continue;
                }
                Varint.Write(w, r.Key - next);
                Varint.Write(w, r.Step);
                if (stream == ThermalStream.Radiation && r.Step == 0)
                    Varint.Write(w, (uint)(Math.Max(1, r.Run) - 1));
                next = NextKey(stream, r);
            }
        }

        public static ThermalStream Read(BinaryReader r, out uint scanSeq, List<ThermalRecord> into)
        {
            byte kind = r.ReadByte();
            if (kind > (byte)ThermalStream.Radiation) throw new InvalidDataException("unknown thermal stream " + kind);
            var stream = (ThermalStream)kind;
            scanSeq = Varint.Read(r);
            uint count = Varint.Read(r);
            if (count > MaxRecords) throw new InvalidDataException("too many thermal records");
            uint next = 0;
            for (uint i = 0; i < count; i++)
            {
                var rec = new ThermalRecord { Run = 1 };
                if (stream == ThermalStream.Item)
                {
                    rec.Key = unchecked((uint)r.ReadInt32());
                    uint v = Varint.Read(r);
                    rec.Step = v >> 1;
                    if ((v & 1) != 0) rec.State = r.ReadByte();
                }
                else
                {
                    rec.Key = unchecked(next + Varint.Read(r));
                    rec.Step = Varint.Read(r);
                    if (stream == ThermalStream.Radiation && rec.Step == 0)
                    {
                        uint extra = Varint.Read(r);
                        if (extra >= MaxRun) throw new InvalidDataException("radiation run too long");
                        rec.Run = (int)extra + 1;
                    }
                    next = NextKey(stream, rec);
                }
                into.Add(rec);
            }
            return stream;
        }
    }

    /// <summary>
    /// Slice 4b, client: radiation writes are deltas (SimMessages.ModifyRadiationOnCell) that reach the Grid
    /// <see cref="FramesToGrid"/> native calls later. What each recent write made a cell, so that a second packet before
    /// then does not add the same delta again.
    /// </summary>
    public sealed class RadiationExpectation
    {
        private struct Pending
        {
            public float Value;
            public uint Frame;
        }

        private readonly Dictionary<int, Pending> _pending = new Dictionary<int, Pending>();
        private readonly List<int> _scratch = new List<int>();

        public readonly uint FramesToGrid;
        public long PendingBases;

        /// <param name="framesToGrid">Native calls until a message shows in the Grid (measured 2), plus a margin.</param>
        public RadiationExpectation(uint framesToGrid = 3)
        {
            FramesToGrid = Math.Max(1u, framesToGrid);
        }

        public int Count => _pending.Count;

        /// <summary>What the cell holds once every write so far has landed: a pending write's value, else the Grid's.</summary>
        public float Basis(int cell, float grid, uint frame)
        {
            if (_pending.TryGetValue(cell, out var p) && unchecked(frame - p.Frame) < FramesToGrid)
            {
                PendingBases++;
                return p.Value;
            }
            return grid;
        }

        /// <summary>The delta that takes the cell to <paramref name="target"/>.</summary>
        public float DeltaTo(int cell, float target, float grid, uint frame) => target - Basis(cell, grid, frame);

        public void Applied(int cell, float target, uint frame) => _pending[cell] = new Pending { Value = target, Frame = frame };

        /// <summary>Forgets the writes the Grid shows by now.</summary>
        public int Expire(uint frame) => RemoveWhere((cell, p) => unchecked(frame - p.Frame) >= FramesToGrid);

        public int ForgetWhere(Func<int, bool> cell) => RemoveWhere((c, _) => cell(c));

        public void Clear() => _pending.Clear();

        private int RemoveWhere(Func<int, Pending, bool> match)
        {
            _scratch.Clear();
            foreach (var kv in _pending)
                if (match(kv.Key, kv.Value)) _scratch.Add(kv.Key);
            for (int i = 0; i < _scratch.Count; i++) _pending.Remove(_scratch[i]);
            int n = _scratch.Count;
            _scratch.Clear();
            return n;
        }
    }

    /// <summary>
    /// Slice 4b, client: the host's radiation values of the cells it was told about. 188 (2026-12-19) showed that a native
    /// sim stepped with elapsed 0 never folds SimMessages.ModifyRadiationOnCell into its field (228 deltas, no cell moved),
    /// so the mirror client writes these values into Grid.radiation itself: at once when a packet arrives, and after every
    /// Game.StepTheSim that re-points Grid.radiation at the native buffer (BackwallManager.UpdateFromSim postfix). A cell not
    /// refreshed for <see cref="MaxAgeSeconds"/> leaves (the host refreshes the cells in view every 30 s and forgets the
    /// others after 64 s); a zero the native field also holds is not kept.
    /// </summary>
    public sealed class RadiationOverlay
    {
        public const double MaxAgeSeconds = 90.0;
        public const int MaxCells = 131072;

        private readonly Dictionary<int, int> _index = new Dictionary<int, int>();
        private int[] _cells = new int[1024];
        private float[] _values = new float[1024];
        private double[] _seen = new double[1024];
        private int _count;

        public int Count => _count;
        public long Writes, Refused, Expired, Forgotten;

        public int CellAt(int i) => _cells[i];
        public float ValueAt(int i) => _values[i];

        public bool TryGet(int cell, out float value)
        {
            if (_index.TryGetValue(cell, out int i)) { value = _values[i]; return true; }
            value = 0f;
            return false;
        }

        /// <summary>The host's value for a cell; a zero where the native field is zero too is dropped (nothing to hold).</summary>
        public bool Set(int cell, float value, float native, double now)
        {
            if (_index.TryGetValue(cell, out int i))
            {
                if (value == 0f && native == 0f) { RemoveAt(i); return true; }
                _values[i] = value;
                _seen[i] = now;
                return true;
            }
            if (value == 0f && native == 0f) return true;
            if (_count >= MaxCells) { Refused++; return false; }
            if (_count == _cells.Length)
            {
                Array.Resize(ref _cells, _count * 2);
                Array.Resize(ref _values, _count * 2);
                Array.Resize(ref _seen, _count * 2);
            }
            _cells[_count] = cell;
            _values[_count] = value;
            _seen[_count] = now;
            _index[cell] = _count;
            _count++;
            return true;
        }

        private void RemoveAt(int i)
        {
            _index.Remove(_cells[i]);
            int last = _count - 1;
            if (i != last)
            {
                _cells[i] = _cells[last];
                _values[i] = _values[last];
                _seen[i] = _seen[last];
                _index[_cells[i]] = i;
            }
            _count--;
        }

        /// <summary>Drops the cells not refreshed for <see cref="MaxAgeSeconds"/>.</summary>
        public int Expire(double now)
        {
            int n = 0;
            for (int i = _count - 1; i >= 0; i--)
                if (now - _seen[i] > MaxAgeSeconds) { RemoveAt(i); n++; }
            Expired += n;
            return n;
        }

        /// <summary>Drops the cells that match (a live world swap restored them).</summary>
        public int ForgetWhere(Func<int, bool> cellMatches)
        {
            int n = 0;
            for (int i = _count - 1; i >= 0; i--)
                if (cellMatches(_cells[i])) { RemoveAt(i); n++; }
            Forgotten += n;
            return n;
        }

        public void Clear()
        {
            _index.Clear();
            _count = 0;
        }
    }

    /// <summary>
    /// Slice 4b, host: a globally paused game sends nothing, except the first scan after the game ran (a resume, or the
    /// last moments before a pause): that one still goes out, so the client sees the state it paused in.
    /// </summary>
    public sealed class ThermalPauseGate
    {
        private bool _ranSinceScan = true;

        public void OnFrame(bool globalPaused)
        {
            if (!globalPaused) _ranSinceScan = true;
        }

        /// <summary>At a due scan: false = skip it.</summary>
        public bool Allow(bool globalPaused)
        {
            if (globalPaused && !_ranSinceScan) return false;
            _ranSinceScan = false;
            return true;
        }

        public void Reset() => _ranSinceScan = true;
    }

    /// <summary>Slice 4b, host: the three scans once per period each, staggered (stream s at phase s / 3), one per frame.</summary>
    public sealed class ThermalScanClock
    {
        private readonly double[] _next = new double[ThermalSyncRules.StreamCount];
        private bool _started;

        public double Period { get; }

        public ThermalScanClock(double period = 1.0)
        {
            Period = period > 0 ? period : 1.0;
        }

        public void Reset() => _started = false;

        /// <summary>The stream due now (the most overdue), or -1. A late stream keeps its phase.</summary>
        public int Due(double now)
        {
            if (!_started)
            {
                for (int s = 0; s < _next.Length; s++) _next[s] = now + Period * s / _next.Length;
                _started = true;
            }
            int best = -1;
            for (int s = 0; s < _next.Length; s++)
                if (now >= _next[s] && (best < 0 || _next[s] < _next[best])) best = s;
            if (best >= 0)
                _next[best] += Period * (Math.Floor((now - _next[best]) / Period) + 1.0);
            return best;
        }
    }

    /// <summary>Slice 4b, host: the per-world skip of one client during one scan, looked up once per world.</summary>
    public sealed class ThermalWorldSkips
    {
        private readonly byte[] _state = new byte[256];
        private readonly List<int> _touched = new List<int>(8);

        public void Reset()
        {
            for (int i = 0; i < _touched.Count; i++) _state[_touched[i]] = 0;
            _touched.Clear();
        }

        public bool TryGet(int world, out ThermalSkip skip)
        {
            skip = ThermalSkip.None;
            if ((uint)world > 255u || _state[world] == 0) return false;
            skip = (ThermalSkip)(_state[world] - 1);
            return true;
        }

        public void Set(int world, ThermalSkip skip)
        {
            if ((uint)world > 255u) return;
            if (_state[world] == 0) _touched.Add(world);
            _state[world] = (byte)(1 + (int)skip);
        }
    }
}
