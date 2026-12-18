using System;
using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.States;
using ONI_Together.SharedUniverse;
using Shared.OxySync;
using Shared.Sync;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Host (M5 high-tick sync, CellInterestSync=true): gas / liquid / element cell deltas per player, replacing
    /// the legacy 1.5 s scan that broadcast every change in any viewport to everyone.
    /// <para>
    /// Each ready player has its own shadow copy of what it was last sent (element, mass, temperature) and its own
    /// chunk schedule (<see cref="CellChunkScheduler"/>, the 16x16 chunks of the interest groups): the chunks in its
    /// viewport every CellViewportIntervalMs, the rest of the world it views every CellViewedWorldIntervalMs, every
    /// other world every CellOtherWorldIntervalMs, under CellBudgetBytesPerSecond per player; when the lower tiers
    /// fall behind their intervals stretch (back-off). A scanned cell is sent when its element changed (reliable),
    /// its mass moved past the threshold (the 10 g floor or CellMassRelativeThreshold of the cell), or its
    /// temperature alone moved more than CellTemperatureThresholdK (unreliable; never sent before M5).
    /// </para>
    /// <para>
    /// A shadow starts from the grid as it was when the player's save was written (the join or hard-sync save,
    /// <see cref="OnTransferSaveTaken"/>), so what changed while the player loaded goes out first; without a
    /// baseline (older than 10 min, other grid) from the grid at ready time, as the legacy scan did.
    /// </para>
    /// </summary>
    internal static partial class CellDeltaSyncer
    {
        private const double TickSeconds = 0.05;
        private const int MaxChunksPerTick = 64;
        private const double BurstSeconds = 0.5;
        /// <summary>perf/net M5: first guess of the wire bytes per queued update (compact + deflate, headers included);
        /// each client then learns its real cost from the packets it was sent (the old fixed 14 B was twice the real
        /// cost of the old layout, so the budget allowed half of what it said).</summary>
        private const double InitialBytesPerUpdate = 6.0;
        private const double BaselineMaxAgeSeconds = 600.0;
        private const double SharedBaselineMaxAgeSeconds = 180.0;
        private const int ViewportMargin = 2;

        private sealed class Client
        {
            public MultiplayerPlayer Player;
            public ushort[] Element;
            public float[] Mass;
            public float[] Temperature;
            public byte[] DiseaseIdx;
            public int[] DiseaseCount;
            public CellChunkScheduler Scheduler;
            public ByteBudget Budget;
            public readonly AdaptiveBandwidthGovernor Governor = new AdaptiveBandwidthGovernor();
            public readonly Shared.Perf.BytesPerItemEstimator Cost = new Shared.Perf.BytesPerItemEstimator(InitialBytesPerUpdate, 2.0, 24.0);
            public bool FromBaseline;
            /// <summary>
            /// Paused-world chunks that still need a one-shot baseline diff scan for a newly hot-joined client
            /// (handles worlds that ran after T_snap and paused before the joiner reached Ready).
            /// </summary>
            public HashSet<int> PendingBaselinePausedChunks;
            /// <summary>The viewport's chunk rectangle (inclusive; ViewX1 &lt; ViewX0 for none), for the resync planner.</summary>
            public int ViewX0, ViewY0, ViewX1 = -1, ViewY1 = -1;
            /// <summary>Chunk resync state (CellResyncHost.cs); null while CellResync is off.</summary>
            public ResyncState Resync;
            /// <summary>Protocol 38: bounded delayed vacuum re-confirmation queue to break client SimDLL backflow deadlocks.</summary>
            public readonly VacuumEchoQueue VacuumEcho = new VacuumEchoQueue();
            /// <summary>Worlds that just transitioned to paused and get one immediate echo flush before going silent.</summary>
            public HashSet<int> PendingEchoFlushWorlds;
            /// <summary>Protocol 39: sequence numbers, sent cell lists and acknowledgements of this client's cell stream
            /// (reliable latest; WorldUpdatePacket.Seq).</summary>
            public ReliableLatestTracker Rl;
            /// <summary>Cells of a packet whose ring slot was reused while unacknowledged: resent on the next tick.</summary>
            public readonly List<int> PendingResend = new List<int>();
            /// <summary>Reliable-ordered queue depth of LiteNetLib channel 0, sampled every tick (P95 in netstats).</summary>
            public readonly byte[] Ch0Depth = new byte[256];
            public int Ch0DepthNext, Ch0DepthCount;
            /// <summary>Slice 3: the same for the event lane (LiteNetLib channel 3, reliable ordered).</summary>
            public readonly byte[] Ch3Depth = new byte[256];
            public int Ch3DepthNext, Ch3DepthCount;
            public long ResentUpdates, ResendSkippedSwap, ResendDeferred;
            /// <summary>The RTO used on the last tick (seconds).</summary>
            public double LastRto;
            public readonly List<WorldUpdatePacket.CellUpdate> Reliable = new List<WorldUpdatePacket.CellUpdate>();
            public readonly List<WorldUpdatePacket.CellUpdate> Unreliable = new List<WorldUpdatePacket.CellUpdate>();
            public long Chunks0, Chunks1, Chunks2, Cells, ReliableUpdates, UnreliableUpdates, TemperatureOnly, DiseaseOnly, VacuumEchoUpdates, Packets, EstimatedBytes, StarvedTicks, StarvedViewportTicks, Ticks;
            /// <summary>Slice 3a: the hot lane's quarter of this client's cell budget.</summary>
            public HotLaneBudget HotBudget;
            /// <summary>Slice 3a: hot-lane runs, hot cells it compared and queued, runs that hit the 25 % cap; viewport cells
            /// queued under a finer class (event-hot or state-Fine) by either scan.</summary>
            public long HotLaneRuns, HotLaneCells, HotLaneUpdates, HotLaneCapped, HotLaneBytes, ClassUpdates, FineStateUpdates;
            public int HotLaneCursor;

            public void ResetCounters()
            {
                Chunks0 = Chunks1 = Chunks2 = Cells = ReliableUpdates = UnreliableUpdates = TemperatureOnly = DiseaseOnly = VacuumEchoUpdates = Packets = EstimatedBytes = StarvedTicks = StarvedViewportTicks = Ticks = 0;
                HotLaneRuns = HotLaneCells = HotLaneUpdates = HotLaneCapped = HotLaneBytes = ClassUpdates = FineStateUpdates = 0;
                VacuumEcho.ResetCounters();
                ResentUpdates = ResendSkippedSwap = ResendDeferred = 0;
                Ch0DepthNext = Ch0DepthCount = 0;
                Ch3DepthNext = Ch3DepthCount = 0;
                Rl?.ResetCounters();
            }
        }

        private static readonly Dictionary<ulong, Client> Clients = new Dictionary<ulong, Client>();
        private static readonly List<ulong> Gone = new List<ulong>();
        private static readonly double[] Intervals = new double[3];
        private const double MapRefreshSeconds = 30.0;
        private static ChunkWorldMap _map;
        private static int _mapWorlds = -1;
        private static double _mapFilledAt;
        private static double _nextTick;
        private sealed class TransferBaseline
        {
            public ulong PlayerId;
            public string PlayerKey;
            public bool SharedArrays;
            public ushort[] Element;
            public float[] Mass;
            public float[] Temperature;
            public byte[] DiseaseIdx;
            public int[] DiseaseCount;
            public double CapturedAt;
        }

        private const int MaxTransferBaselines = 16;
        private static readonly List<TransferBaseline> Baselines = new List<TransferBaseline>(MaxTransferBaselines);
        private static long _errors;
        private static string _lastError = "";
        private static Client _scanClient;
        private static CellDeltaThresholds _scanThresholds;
        private static double _scanNow;
        private static ushort _scanVacuumIdx = ushort.MaxValue;
        private static CellPhase[] _scanPhases;
        private static ushort _cachedVacuumIdx = ushort.MaxValue;
        private static int _cachedVacuumElementCount = -1;
        private static readonly List<int> _echoScratch = new List<int>(VacuumEchoQueue.DefaultMaxDrainPerTick);
        private static readonly Func<int, int> ScanChunkCallback = ScanActiveChunk;
        private static readonly Func<int, bool> IsChunkFrozenCallback = IsChunkFrozen;
        // ---- Slice 3a: hot cells ----
        /// <summary>The scan's thresholds per HotClass (index 0 = the normal ones), refreshed every tick.</summary>
        private static readonly CellDeltaThresholds[] ClassThresholds = new CellDeltaThresholds[4];
        /// <summary>The hot set while the hot lane is on this tick (null = off: the scan behaves as before Slice 3a).</summary>
        private static HotCellSet _scanHot;
        private static uint _scanStep;
        private static float[] _elemLowTemp = Array.Empty<float>(), _elemHighTemp = Array.Empty<float>();
        private static int _elemTempCount = -1;

        private static ushort GetVacuumIdx()
        {
            int count = ElementLoader.elements?.Count ?? 0;
            if (count <= 0) return ushort.MaxValue;
            if (_cachedVacuumElementCount != count || _cachedVacuumIdx == ushort.MaxValue)
            {
                _cachedVacuumIdx = ElementLoader.GetElementIndex(SimHashes.Vacuum);
                _cachedVacuumElementCount = count;
            }
            return _cachedVacuumIdx;
        }

        private static int ScanActiveChunk(int chunk) => ScanChunk(_scanClient, chunk, _scanThresholds);

        public static bool Enabled => HighTickSettings.CellInterestSync;

        /// <summary>WorldStateSyncer.Update on the host, after the post-load grace period, while CellInterestSync is on.</summary>
        public static void Tick()
        {
            double now = MonotonicClock.Seconds;
            _lastTickCall = now;
            if (now < _nextTick) return;
            _nextTick = now + TickSeconds;
            try
            {
                TickPlayers(now);
            }
            catch (Exception ex)
            {
                RecordTickError(ex);
            }
        }

        private static void RecordTickError(Exception ex)
        {
            _errors++;
            _lastError = ex.Message;
            if (_errors <= 5 || _errors % 100 == 0)
                DebugConsole.LogError($"[CellDeltaSyncer] tick failed (#{_errors}): {ex}");
        }

        // ---- Phase 1 Sim-Edge (2026-12-18) ----
        // The Grid only changes when Game.UnsafeSim200ms rebinds it after PrepareGameData, so the viewport tier is scanned
        // on the frame of each native step (5/10/15 Hz at 1x/2x/3x) instead of on a 100-250 ms timer that missed half of
        // the steps at 3x and added up to one timer period of detection delay. The timer stays the fallback (pause,
        // placements between steps) at EdgeFallbackViewportSeconds while edges arrive; tiers 1 and 2 keep their timers.
        private const int MaxChunksPerEdge = 192;
        /// <summary>WorldStateSyncer calls <see cref="Tick"/> every frame while cell sync runs (session, remote players,
        /// post-load grace over); an edge only scans when that happened recently.</summary>
        private const double SimEdgeGateSeconds = 0.5;
        private const double SimEdgeActiveWindowSeconds = 1.0;
        private const double EdgeFallbackViewportSeconds = 0.25;
        private static double _lastTickCall = double.NegativeInfinity;
        private static double _lastEdge = double.NegativeInfinity;
        private static bool _edgeTick;
        private static long _edgeTicks, _edgeGateClosed;

        /// <summary>Host: Game.UnsafeSim200ms(dt &gt; 0) just returned (<see cref="SimEdge"/>), Grid holds the new native frame.</summary>
        internal static void OnSimEdge()
        {
            HotCells.OnSimEdge();
            if (!Enabled || !HighTickSettings.CellSimEdge)
                return;
            double now = MonotonicClock.Seconds;
            if (now - _lastTickCall > SimEdgeGateSeconds)
            {
                _edgeGateClosed++;
                return;
            }
            _lastEdge = now;
            _edgeTick = true;
            try
            {
                TickPlayers(now);
                _edgeTicks++;
            }
            catch (Exception ex)
            {
                RecordTickError(ex);
            }
            finally
            {
                _edgeTick = false;
            }
            // The edge did this frame's work: the timer path waits a full tick again.
            _nextTick = now + TickSeconds;
        }

        /// <summary>
        /// Called when a running planet transitions to paused: grants connected clients ONE final scan
        /// of that world's chunks so cells changed in the last ~250ms before pause (e.g. magma entering
        /// an automated airlock right as the player presses Space) flush cleanly before the frozen world goes silent.
        /// </summary>
        internal static void OnWorldFrozen(int worldId)
        {
            if (Clients.Count == 0 || _map == null || worldId < 0)
                return;
            int totalChunks = EntityDigest.ChunkCount(_map.GridWidth, _map.GridHeight);
            List<int> worldChunks = null;
            for (int c = 0; c < totalChunks; c++)
            {
                if (_map.PrimaryWorld(c) == worldId || _map.SecondaryWorld(c) == worldId)
                {
                    worldChunks ??= new List<int>();
                    worldChunks.Add(c);
                }
            }
            if (worldChunks == null || worldChunks.Count == 0)
                return;

            double now = MonotonicClock.Seconds;
            _nextTick = 0.0;
            foreach (var client in Clients.Values)
            {
                if (client.PendingBaselinePausedChunks == null)
                    client.PendingBaselinePausedChunks = new HashSet<int>(worldChunks);
                else
                {
                    for (int i = 0; i < worldChunks.Count; i++)
                        client.PendingBaselinePausedChunks.Add(worldChunks[i]);
                }
                client.Scheduler?.MarkWorldDueNow(worldId, now);
                client.Scheduler?.InvalidateView();
                if (client.VacuumEcho.Count > 0)
                {
                    int marked = client.VacuumEcho.MarkDueWhere(c => c >= 0 && c < Grid.CellCount && Grid.WorldIdx[c] == worldId, now);
                    if (marked > 0)
                    {
                        client.PendingEchoFlushWorlds ??= new HashSet<int>();
                        client.PendingEchoFlushWorlds.Add(worldId);
                    }
                }
            }
        }

        /// <summary>Called when a frozen planet resumes so viewport/world chunks catch up immediately.</summary>
        internal static void OnWorldUnfrozen(int worldId)
        {
            if (Clients.Count == 0) return;
            double now = MonotonicClock.Seconds;
            foreach (var client in Clients.Values)
            {
                client.Scheduler?.MarkWorldDueNow(worldId, now);
                client.Scheduler?.InvalidateView();
                client.Resync?.Planner.InvalidateMap();
            }
        }

        /// <summary>
        /// Called after a live in-place world swap on Host: refreshes every connected client's shadow for
        /// <paramref name="worldId"/> from the swapped grid (clients apply the exact same swap payload locally)
        /// and invalidates chunk resync digests for that world.
        /// </summary>
        internal static void OnWorldLiveSwapped(int worldId)
        {
            if (Clients.Count == 0 || Grid.WidthInCells <= 0 || Grid.HeightInCells <= 0)
                return;
            var world = ClusterManager.Instance?.GetWorld(worldId);
            if (world == null)
                return;

            int minX = Math.Max(0, world.WorldOffset.x);
            int maxX = Math.Min(Grid.WidthInCells, world.WorldOffset.x + world.WorldSize.x);
            int minY = Math.Max(0, world.WorldOffset.y);
            int maxY = Math.Min(Grid.HeightInCells, world.WorldOffset.y + world.WorldSize.y);
            int width = Grid.WidthInCells;
            double now = MonotonicClock.Seconds;

            foreach (var client in Clients.Values)
            {
                if (client.Element == null || client.Element.Length != Grid.CellCount)
                    continue;
                for (int y = minY; y < maxY; y++)
                {
                    int row = y * width;
                    for (int x = minX; x < maxX; x++)
                    {
                        int cell = row + x;
                        client.Element[cell] = Grid.ElementIdx[cell];
                        client.Mass[cell] = Grid.Mass[cell];
                        client.Temperature[cell] = Grid.Temperature[cell];
                        client.DiseaseIdx[cell] = Grid.DiseaseIdx[cell];
                        client.DiseaseCount[cell] = Grid.DiseaseCount[cell];
                    }
                }
                client.Scheduler?.MarkWorldDueNow(worldId, now);
                client.Scheduler?.InvalidateView();
                client.Resync?.Planner.InvalidateMap();
                client.Resync?.LastHostLiquidHash.Clear();
                client.Resync?.LastHostVacuumHash.Clear();
                if (client.VacuumEcho.Count > 0)
                    client.VacuumEcho.CancelWhere(c => c >= 0 && c < Grid.CellCount && Grid.WorldIdx[c] == worldId);
                client.PendingEchoFlushWorlds?.Remove(worldId);
            }
        }

        /// <summary>Hot-join / targeted resync helper: wakes viewport &amp; resync scheduling for one client immediately.</summary>
        internal static void ForceViewportCatchUpForPlayer(ulong playerId)
        {
            if (!MultiplayerSession.IsHost)
                return;
            _nextTick = 0.0;
            if (Clients.TryGetValue(playerId, out var client) && client != null)
            {
                client.Scheduler?.InvalidateView();
                client.Resync?.Planner.InvalidateMap();
            }
        }

        /// <summary>The legacy scan is active: drop the per-player shadows (a later switch back starts fresh).</summary>
        public static void Release()
        {
            if (Clients.Count == 0 && Baselines.Count == 0) return;
            Clients.Clear();
            Baselines.Clear();
        }

        public static void ResetOnLevelLoad()
        {
            Release();
            _map = null;
            _mapWorlds = -1;
            _mapFilledAt = 0.0;
            _nextTick = 0.0;
            HotCells.ResetOnLevelLoad();
        }

        /// <summary>SaveHelper.GetWorldSave / CaptureJoinSnapshotAsync: the save a joining or hard-synced player is going to load was just written.</summary>
        public static void OnTransferSaveTaken(ulong playerId = 0, string playerKey = null)
        {
            try
            {
                if (!Enabled || !MultiplayerSession.IsHost) return;
                int count = Grid.CellCount;
                if (count <= 0) return;
                double now = MonotonicClock.Seconds;
                PruneBaselines(now, count);

                if (string.IsNullOrEmpty(playerKey) && playerId != 0)
                    PlayerIdentityService.TryGetPlayerKey(playerId, out playerKey);

                TransferBaseline slot = null;
                for (int i = 0; i < Baselines.Count; i++)
                {
                    bool idMatch = Baselines[i].PlayerId == playerId && (playerId != 0 || string.IsNullOrEmpty(Baselines[i].PlayerKey));
                    bool keyMatch = !string.IsNullOrEmpty(playerKey) && string.Equals(Baselines[i].PlayerKey, playerKey, StringComparison.Ordinal);
                    if (idMatch || keyMatch)
                    {
                        slot = Baselines[i];
                        break;
                    }
                }
                if (slot != null && slot.SharedArrays)
                {
                    // Do not overwrite arrays shared with another coalesced joiner; allocate a fresh slot.
                    Baselines.Remove(slot);
                    slot = null;
                }
                if (slot == null)
                {
                    if (Baselines.Count >= MaxTransferBaselines)
                    {
                        var oldest = Baselines[0];
                        Baselines.RemoveAt(0);
                        slot = oldest.SharedArrays ? null : oldest;
                    }
                    if (slot == null)
                    {
                        slot = new TransferBaseline
                        {
                            Element = new ushort[count],
                            Mass = new float[count],
                            Temperature = new float[count],
                            DiseaseIdx = new byte[count],
                            DiseaseCount = new int[count],
                        };
                    }
                    Baselines.Add(slot);
                }
                if (slot.Element == null || slot.Element.Length != count
                    || slot.DiseaseIdx == null || slot.DiseaseIdx.Length != count
                    || slot.DiseaseCount == null || slot.DiseaseCount.Length != count)
                {
                    slot.Element = new ushort[count];
                    slot.Mass = new float[count];
                    slot.Temperature = new float[count];
                    slot.DiseaseIdx = new byte[count];
                    slot.DiseaseCount = new int[count];
                }
                slot.PlayerId = playerId;
                slot.PlayerKey = playerKey ?? string.Empty;
                slot.SharedArrays = playerId == 0;
                CopyGrid(slot.Element, slot.Mass, slot.Temperature, slot.DiseaseIdx, slot.DiseaseCount);
                slot.CapturedAt = now;
            }
            catch (Exception ex)
            {
                _errors++;
                _lastError = ex.Message;
            }
        }

        /// <summary>Shares an already-captured snapshot baseline with a coalesced concurrent joiner (zero extra LOH copy).</summary>
        public static void ShareTransferBaseline(ulong sourcePlayerId, string sourcePlayerKey, ulong targetPlayerId, string targetPlayerKey)
        {
            try
            {
                if (!Enabled || !MultiplayerSession.IsHost) return;
                if (string.IsNullOrEmpty(targetPlayerKey) && targetPlayerId != 0)
                    PlayerIdentityService.TryGetPlayerKey(targetPlayerId, out targetPlayerKey);

                TransferBaseline source = null;
                for (int i = Baselines.Count - 1; i >= 0; i--)
                {
                    var b = Baselines[i];
                    if ((sourcePlayerId != 0 && b.PlayerId == sourcePlayerId)
                        || (!string.IsNullOrEmpty(sourcePlayerKey) && string.Equals(b.PlayerKey, sourcePlayerKey, StringComparison.Ordinal)))
                    {
                        source = b;
                        break;
                    }
                }
                if (source == null)
                    return;

                source.SharedArrays = true;

                for (int i = Baselines.Count - 1; i >= 0; i--)
                {
                    var b = Baselines[i];
                    if ((targetPlayerId != 0 && b.PlayerId == targetPlayerId)
                        || (!string.IsNullOrEmpty(targetPlayerKey) && string.Equals(b.PlayerKey, targetPlayerKey, StringComparison.Ordinal)))
                    {
                        Baselines.RemoveAt(i);
                    }
                }

                if (Baselines.Count >= MaxTransferBaselines)
                    Baselines.RemoveAt(0);

                Baselines.Add(new TransferBaseline
                {
                    PlayerId = targetPlayerId,
                    PlayerKey = targetPlayerKey ?? string.Empty,
                    SharedArrays = true,
                    Element = source.Element,
                    Mass = source.Mass,
                    Temperature = source.Temperature,
                    DiseaseIdx = source.DiseaseIdx,
                    DiseaseCount = source.DiseaseCount,
                    CapturedAt = source.CapturedAt,
                });
            }
            catch (Exception ex)
            {
                _errors++;
                _lastError = ex.Message;
            }
        }

        private static void PruneBaselines(double now, int expectedCount)
        {
            for (int i = Baselines.Count - 1; i >= 0; i--)
            {
                var b = Baselines[i];
                double maxAge = b.PlayerId == 0 ? SharedBaselineMaxAgeSeconds : BaselineMaxAgeSeconds;
                if (b.Element == null || b.Element.Length != expectedCount || now - b.CapturedAt > maxAge)
                    Baselines.RemoveAt(i);
            }
        }

        internal static void ForgetPlayer(ulong playerId)
        {
            Clients.Remove(playerId);
            for (int i = Baselines.Count - 1; i >= 0; i--)
            {
                // Preserve PlayerKey-tagged baselines across the LAN save-load disconnect/reconnect
                // cycle where the client reconnects with a brand-new connection id.
                if (Baselines[i].PlayerId == playerId && string.IsNullOrEmpty(Baselines[i].PlayerKey))
                    Baselines.RemoveAt(i);
            }
        }

        private static TransferBaseline TakeBaselineFor(ulong playerId, double now, int count)
        {
            PruneBaselines(now, count);
            // Match persistent PlayerKey FIRST so LiteNetLib peer ID reuse after a loading disconnect
            // can never steal another joiner's cell baseline.
            string playerKey = null;
            bool hasKey = PlayerIdentityService.TryGetPlayerKey(playerId, out playerKey) && !string.IsNullOrEmpty(playerKey);
            if (hasKey)
            {
                for (int i = Baselines.Count - 1; i >= 0; i--)
                {
                    if (!string.IsNullOrEmpty(Baselines[i].PlayerKey)
                        && string.Equals(Baselines[i].PlayerKey, playerKey, StringComparison.Ordinal))
                    {
                        var match = Baselines[i];
                        Baselines.RemoveAt(i);
                        return match;
                    }
                }
            }
            for (int i = Baselines.Count - 1; i >= 0; i--)
            {
                if (Baselines[i].PlayerId == playerId
                    && (!hasKey || string.IsNullOrEmpty(Baselines[i].PlayerKey)))
                {
                    var match = Baselines[i];
                    Baselines.RemoveAt(i);
                    return match;
                }
            }
            // Fallback for shared HardSync saves (PlayerId == 0): keep it so every reloaded client
            // can copy the same baseline, and never steal another player's tagged baseline.
            for (int i = Baselines.Count - 1; i >= 0; i--)
            {
                if (Baselines[i].PlayerId == 0)
                    return Baselines[i];
            }
            return null;
        }

        private static bool IsReady(MultiplayerPlayer player) =>
            player != null && player.PlayerId != MultiplayerSession.HostUserID && player.Connection != null
            && player.ProtocolVerified && player.readyState == ClientReadyState.Ready;

        private static void TickPlayers(double now)
        {
            int width = Grid.WidthInCells, height = Grid.HeightInCells;
            if (width <= 0 || height <= 0 || Grid.CellCount != width * height) return;
            int worlds = ClusterManager.Instance?.WorldContainers?.Count ?? 0;
            if (_map == null || _map.GridWidth != width || _map.GridHeight != height)
            {
                _map = new ChunkWorldMap(width, height);
                FillMap(worlds, now);
                Clients.Clear();
            }
            else if (worlds != _mapWorlds || now - _mapFilledAt > MapRefreshSeconds)
            {
                // Rocket interiors are created and removed inside the same grid: re-read which world owns each cell.
                _map.Clear();
                FillMap(worlds, now);
                foreach (var client in Clients.Values)
                {
                    client.Scheduler.InvalidateView();
                    client.Resync?.Planner.InvalidateMap();
                }
            }

            Gone.Clear();
            foreach (var kv in Clients)
            {
                var player = MultiplayerSession.GetPlayer(kv.Key);
                if (!ReferenceEquals(player, kv.Value.Player) || !IsReady(player))
                    Gone.Add(kv.Key);
            }
            foreach (ulong id in Gone)
                Clients.Remove(id);
            foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
                if (IsReady(player) && !Clients.ContainsKey(player.PlayerId))
                    Clients[player.PlayerId] = CreateClient(player, now);
            if (Clients.Count == 0) return;

            long startTicks = System.Diagnostics.Stopwatch.GetTimestamp();
            int tickChunks = 0, tickBytes = 0;
            HighTickSettings.CellIntervals(Intervals);
            bool edgeActive = HighTickSettings.CellSimEdge && SimEdgeRules.EdgeActive(now, _lastEdge, SimEdgeActiveWindowSeconds);
            Intervals[0] = SimEdgeRules.ViewportInterval(Intervals[0], edgeActive, EdgeFallbackViewportSeconds);
            int maxChunks = _edgeTick ? MaxChunksPerEdge : MaxChunksPerTick;
            _scanThresholds = HighTickSettings.CellThresholds;
            if (_scanThresholds.DiseaseMinCount <= 0)
                _scanThresholds.DiseaseMinCount = CellDeltaThresholds.DefaultDiseaseMinCount;
            if (_scanThresholds.DiseaseRelative <= 0f)
                _scanThresholds.DiseaseRelative = CellDeltaThresholds.DefaultDiseaseRelative;
            _scanHot = HotCells.Enabled ? HotCells.Set : null;
            _scanStep = HotCells.Step;
            if (_scanHot != null)
            {
                HotCellThresholds.FillAll(_scanThresholds, ClassThresholds);
                EnsureElementTemps();
            }
            // The Grid only changes on native steps: the hot lane runs on each edge (or on the timer while no edges come).
            bool hotLaneTick = _scanHot != null && (_edgeTick || !edgeActive);
            int baseBudget = HighTickSettings.CellBudgetForSpeed(HighTickSettings.CurrentSpeedIndex);
            int totalUploadCap = HighTickSettings.TotalServerUploadCapBytesPerSecond;
            int activePlayers = Math.Max(1, Clients.Count);
            var transportServer = NetworkConfig.TransportServer;
            bool lan = NetworkConfig.IsLanConfig();
            ushort vacuumIdx = GetVacuumIdx();
            var phases = CellResyncGrid.Phases();
            foreach (var client in Clients.Values)
            {
                int peerRttMs = 0;
                int reliableQueueDepth = 0;
                transportServer?.TryGetPeerMetrics(client.Player.PlayerId, out peerRttMs, out reliableQueueDepth);
                // Protocol 39: the bulk (2) and event (3) lanes share the uplink too, and the measured cell loss caps the scale.
                if (transportServer != null)
                {
                    if (transportServer.TryGetChannelQueueDepth(client.Player.PlayerId, 2, out int bulkDepth)) reliableQueueDepth += bulkDepth;
                    if (transportServer.TryGetChannelQueueDepth(client.Player.PlayerId, 3, out int eventDepth))
                    {
                        reliableQueueDepth += eventDepth;
                        if (!_edgeTick) Sample(client.Ch3Depth, ref client.Ch3DepthNext, ref client.Ch3DepthCount, eventDepth);
                    }
                }
                int effectiveBudget = client.Governor.ComputeBudget(
                    baseBudget,
                    activePlayers,
                    totalUploadCap,
                    peerRttMs,
                    reliableQueueDepth,
                    now,
                    client.Rl != null ? client.Rl.LossRate : 0.0);
                if (Math.Abs(client.Budget.RatePerSecond - effectiveBudget) > 0.5)
                    client.Budget.SetRate(effectiveBudget, BurstSeconds);
                if (!_edgeTick)
                    SampleCh0Depth(client, transportServer);
                // Protocol 39: lost packets first (reliable latest), so a resend never waits behind new scans.
                ResendLost(client, now, peerRttMs);
                UpdateView(client, now);
                if (_edgeTick)
                    client.Scheduler.MarkTierDueNow(CellTier.Viewport, now);
                ResyncTick(client, now);
                _scanClient = client;
                _scanNow = now;
                _scanVacuumIdx = vacuumIdx;
                _scanPhases = phases;
                if (hotLaneTick)
                    tickBytes += ScanHotLane(client, now);
                var pausedFilter = WorldTimelineService.HasAnyPausedWorld ? IsChunkFrozenCallback : null;
                var result = client.Scheduler.Run(now, Intervals, client.Budget, maxChunks, ScanChunkCallback, pausedFilter);
                _scanClient = null;
                _scanPhases = null;
                FlushVacuumEchoes(client, now, vacuumIdx, ref tickBytes);
                client.Ticks++;
                client.Chunks0 += result.Tier0;
                client.Chunks1 += result.Tier1;
                client.Chunks2 += result.Tier2;
                if (result.Starved0 || result.Starved1 || result.Starved2) client.StarvedTicks++;
                if (result.Starved0) client.StarvedViewportTicks++; // the viewport tier itself ran out of budget or chunk cap
                tickChunks += result.Chunks;
                tickBytes += result.Bytes;
                Flush(client, lan, now);
            }
            if (tickChunks > 0) // the dev menu's Gas/Liquid row: cells scanned and estimated bytes of this tick
            {
                float elapsedMs = (float)((System.Diagnostics.Stopwatch.GetTimestamp() - startTicks) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
                SyncStats.RecordSync(SyncStats.Gas, tickChunks * EntityDigest.ChunkSize * EntityDigest.ChunkSize, tickBytes, elapsedMs);
            }
        }

        private static void FillMap(int worlds, double now)
        {
            int count = _map.GridWidth * _map.GridHeight;
            for (int cell = 0; cell < count; cell++)
            {
                int world = Grid.WorldIdx[cell];
                if (world != byte.MaxValue) _map.AddCell(cell, world);
            }
            _mapWorlds = worlds;
            _mapFilledAt = now;
        }

        private static Client CreateClient(MultiplayerPlayer player, double now)
        {
            int count = Grid.CellCount;
            var baseline = TakeBaselineFor(player.PlayerId, now, count);
            var client = new Client
            {
                Player = player,
            };
            if (baseline != null && baseline.PlayerId != 0 && !baseline.SharedArrays
                && baseline.Element != null && baseline.Element.Length == count
                && baseline.Mass != null && baseline.Mass.Length == count
                && baseline.Temperature != null && baseline.Temperature.Length == count
                && baseline.DiseaseIdx != null && baseline.DiseaseIdx.Length == count
                && baseline.DiseaseCount != null && baseline.DiseaseCount.Length == count)
            {
                // Player-tagged baseline was removed from Baselines: adopt its LOH arrays zero-copy.
                client.Element = baseline.Element;
                client.Mass = baseline.Mass;
                client.Temperature = baseline.Temperature;
                client.DiseaseIdx = baseline.DiseaseIdx;
                client.DiseaseCount = baseline.DiseaseCount;
                client.FromBaseline = true;
            }
            else
            {
                client.Element = new ushort[count];
                client.Mass = new float[count];
                client.Temperature = new float[count];
                client.DiseaseIdx = new byte[count];
                client.DiseaseCount = new int[count];
                if (baseline != null && baseline.DiseaseIdx != null && baseline.DiseaseCount != null)
                {
                    Array.Copy(baseline.Element, client.Element, count);
                    Array.Copy(baseline.Mass, client.Mass, count);
                    Array.Copy(baseline.Temperature, client.Temperature, count);
                    Array.Copy(baseline.DiseaseIdx, client.DiseaseIdx, count);
                    Array.Copy(baseline.DiseaseCount, client.DiseaseCount, count);
                    client.FromBaseline = true;
                }
                else
                {
                    CopyGrid(client.Element, client.Mass, client.Temperature, client.DiseaseIdx, client.DiseaseCount);
                }
            }
            client.Scheduler = new CellChunkScheduler(_map, now);
            client.Budget = new ByteBudget(HighTickSettings.CellBudgetBytesPerSecond, BurstSeconds, now);
            client.HotBudget = new HotLaneBudget(client.Budget.RatePerSecond, BurstSeconds, now);
            client.Rl = new ReliableLatestTracker(count);
            if (client.FromBaseline && WorldTimelineService.HasAnyPausedWorld && _map != null)
            {
                // Allow a one-shot baseline diff scan on paused worlds in case a world ran after T_snap
                // and paused before this joiner reached Ready.
                var pending = new HashSet<int>();
                int totalChunks = EntityDigest.ChunkCount(_map.GridWidth, _map.GridHeight);
                for (int c = 0; c < totalChunks; c++)
                {
                    if (IsChunkFrozen(c))
                        pending.Add(c);
                }
                if (pending.Count > 0)
                    client.PendingBaselinePausedChunks = pending;
            }
            DebugConsole.Log($"[CellDeltaSyncer] player {player.PlayerId} ready: shadow from "
                + (client.FromBaseline ? $"the save baseline ({now - baseline.CapturedAt:F0} s old)" : "the current grid"));
            return client;
        }

        private static void CopyGrid(ushort[] element, float[] mass, float[] temperature, byte[] diseaseIdx, int[] diseaseCount)
        {
            int count = Math.Min(element.Length, Grid.CellCount);
            for (int cell = 0; cell < count; cell++)
            {
                element[cell] = Grid.ElementIdx[cell];
                mass[cell] = Grid.Mass[cell];
                temperature[cell] = Grid.Temperature[cell];
                diseaseIdx[cell] = Grid.DiseaseIdx[cell];
                diseaseCount[cell] = Grid.DiseaseCount[cell];
            }
        }

        private static void UpdateView(Client client, double now)
        {
            ulong id = client.Player.PlayerId;
            int x0 = 0, y0 = 0, x1 = -1, y1 = -1;
            var syncer = WorldStateSyncer.Instance;
            if (syncer != null && syncer.ClientViewports.TryGetValue(id, out var rect) && rect.width > 0 && rect.height > 0)
            {
                x0 = InterestGroupIds.ChunkOf(rect.xMin - ViewportMargin, EntityDigest.ChunkSize);
                y0 = InterestGroupIds.ChunkOf(rect.yMin - ViewportMargin, EntityDigest.ChunkSize);
                x1 = InterestGroupIds.ChunkOf(rect.xMax + ViewportMargin - 1, EntityDigest.ChunkSize);
                y1 = InterestGroupIds.ChunkOf(rect.yMax + ViewportMargin - 1, EntityDigest.ChunkSize);
            }
            client.ViewX0 = x0; client.ViewY0 = y0; client.ViewX1 = x1; client.ViewY1 = y1;
            client.Scheduler.SetView(x0, y0, x1, y1, WorldViewRegistry.GetActiveWorld(id), now);
        }

        private static bool IsChunkFrozen(int chunk)
        {
            if (_scanClient?.PendingBaselinePausedChunks != null && _scanClient.PendingBaselinePausedChunks.Contains(chunk))
                return false;
            int wA = _map.PrimaryWorld(chunk);
            if (wA < 0 || !WorldTimelineService.IsWorldPaused(wA))
                return false;
            int wB = _map.SecondaryWorld(chunk);
            return wB < 0 || WorldTimelineService.IsWorldPaused(wB);
        }

        private static bool IsChunkPendingSwapForClient(Client client, int chunk)
        {
            if (!LiveWorldSwapService.HasAnyPendingClientAcks || client == null)
                return false;
            ulong playerId = client.Player.PlayerId;
            int wA = _map.PrimaryWorld(chunk);
            if (wA >= 0 && LiveWorldSwapService.IsClientPendingSwapForWorld(playerId, wA))
                return true;
            int wB = _map.SecondaryWorld(chunk);
            return wB >= 0 && LiveWorldSwapService.IsClientPendingSwapForWorld(playerId, wB);
        }

        private static void ScheduleVacuumEcho(Client client, int cell, int width, int height, ushort vacuumIdx, CellPhase[] phases, double now)
        {
            int world = Grid.WorldIdx[cell];
            int cx = cell % width;
            int cy = cell / width;
            bool hasFluidNeighbor = false;

            void CheckNeighbor(int nCell)
            {
                if (Grid.WorldIdx[nCell] != world) return;
                ushort nElem = Grid.ElementIdx[nCell];
                if (nElem == vacuumIdx)
                {
                    if (client.Element[nCell] == vacuumIdx)
                        client.VacuumEcho.Schedule(nCell, now, echoCount: 1);
                }
                else if (phases != null && nElem < phases.Length && (phases[nElem] == CellPhase.Gas || phases[nElem] == CellPhase.Liquid))
                {
                    hasFluidNeighbor = true;
                }
            }

            if (cx > 0) CheckNeighbor(cell - 1);
            if (cx + 1 < width) CheckNeighbor(cell + 1);
            if (cy > 0) CheckNeighbor(cell - width);
            if (cy + 1 < height) CheckNeighbor(cell + width);

            client.VacuumEcho.Schedule(cell, now, echoCount: hasFluidNeighbor ? 2 : 1);
        }

        private static void FlushVacuumEchoes(Client client, double now, ushort vacuumIdx, ref int tickBytes)
        {
            if (vacuumIdx == ushort.MaxValue || client.VacuumEcho.Count == 0 || !client.Budget.CanSpend)
            {
                if (client.VacuumEcho.Count == 0)
                    client.PendingEchoFlushWorlds?.Clear();
                return;
            }
            _echoScratch.Clear();
            bool hasPaused = WorldTimelineService.HasAnyPausedWorld;
            bool hasPendingSwap = LiveWorldSwapService.HasAnyPendingClientAcks;
            ulong playerId = client.Player.PlayerId;
            var flushWorlds = client.PendingEchoFlushWorlds;
            int drained = client.VacuumEcho.DrainDue(
                now,
                VacuumEchoQueue.DefaultMaxDrainPerTick,
                _echoScratch,
                c => c >= 0 && c < Grid.CellCount && Grid.ElementIdx[c] == vacuumIdx,
                c =>
                {
                    if (c < 0 || c >= Grid.CellCount) return false;
                    int w = Grid.WorldIdx[c];
                    if (w == byte.MaxValue) return false;
                    if (hasPendingSwap && LiveWorldSwapService.IsClientPendingSwapForWorld(playerId, w)) return true;
                    if (hasPaused && WorldTimelineService.IsWorldPaused(w))
                        return flushWorlds == null || !flushWorlds.Contains(w);
                    return false;
                });
            if (drained > 0)
            {
                for (int i = 0; i < _echoScratch.Count; i++)
                {
                    int cell = _echoScratch[i];
                    (HighTickSettings.CellReliableLatest ? client.Unreliable : client.Reliable).Add(new WorldUpdatePacket.CellUpdate
                    {
                        Cell = cell,
                        ElementIdx = vacuumIdx,
                        Mass = 0f,
                        Temperature = 0f,
                        DiseaseIdx = byte.MaxValue,
                        DiseaseCount = 0,
                    });
                    client.ReliableUpdates++;
                    client.VacuumEchoUpdates++;
                }
                int estBytes = client.Cost.Estimate(drained);
                client.Budget.Spend(estBytes);
                tickBytes += estBytes;
                _echoScratch.Clear();
            }
            if (flushWorlds != null && flushWorlds.Count > 0 && drained < VacuumEchoQueue.DefaultMaxDrainPerTick)
                flushWorlds.Clear();
        }

        /// <summary>Scans one chunk against the player's shadow, queues its updates and returns their estimated bytes.</summary>
        private static int ScanChunk(Client client, int chunk, CellDeltaThresholds t)
        {
            if (IsChunkPendingSwapForClient(client, chunk))
                return 0;

            bool oneShotPausedBaseline = client.PendingBaselinePausedChunks != null && client.PendingBaselinePausedChunks.Remove(chunk);
            if (oneShotPausedBaseline && client.PendingBaselinePausedChunks.Count == 0)
                client.PendingBaselinePausedChunks = null;
            if (!oneShotPausedBaseline && WorldTimelineService.HasAnyPausedWorld && IsChunkFrozen(chunk))
                return 0;

            _map.CellRect(chunk, out int x0, out int y0, out int x1, out int y1);
            int width = _map.GridWidth;
            bool probe = SyncLatencyProbe.Enabled;
            CellTier tier = client.Scheduler.TierOf(chunk);
            byte probeTier = probe ? (byte)tier : (byte)0;
            // Slice 3a: the normal scan keeps the normal thresholds everywhere (the hot lane, capped at a quarter of the budget,
            // applies the finer ones); in the viewport it reports state-Fine cells and phase jumps to the hot set.
            bool promote = _scanHot != null && tier == CellTier.Viewport;
            int queued = 0;
            for (int y = y0; y < y1; y++)
            {
                int row = y * width;
                for (int x = x0; x < x1; x++)
                    if (QueueCell(client, row + x, t, HotClass.Normal, promote, probe, probeTier))
                        queued++;
            }
            client.Cells += (long)(x1 - x0) * (y1 - y0);
            return client.Cost.Estimate(queued);
        }

        /// <summary>
        /// Compares one cell with the client's shadow under the thresholds of <paramref name="cls"/> (Normal: the scan's own);
        /// when it changed enough, updates the shadow and queues it (element changes on the tracked unreliable stream under
        /// reliable latest, else ch0; the rest unreliable). With <paramref name="promote"/> (viewport, hot lane on) a cell in
        /// the Fine state (thin fluid, within 3 K of a phase change) is promoted Fine for the hot lane, and a phase jump (phase
        /// change, vacuum, dug through) makes the cell and its ring Hot.
        /// </summary>
        private static bool QueueCell(Client client, int cell, in CellDeltaThresholds normal, HotClass cls, bool promote, bool probe, byte probeTier)
        {
            ushort element = Grid.ElementIdx[cell];
            float mass = Grid.Mass[cell];
            float temperature = Grid.Temperature[cell];
            byte diseaseIdx = Grid.DiseaseIdx[cell];
            int diseaseCount = Grid.DiseaseCount[cell];
            ushort oldElement = client.Element[cell];
            float oldMass = client.Mass[cell];
            float oldTemp = client.Temperature[cell];
            var phases = _scanPhases;
            // Phase 1.6: thin liquids and gases use the low-mass floor (an element change is reliable regardless of phase).
            CellPhase phase = phases != null && element < phases.Length ? phases[element] : CellPhase.Solid;
            bool stateFine = false;
            if (promote && element < _elemLowTemp.Length
                && HotCellThresholds.StateClass(phase, mass, oldMass, temperature, _elemLowTemp[element], _elemHighTemp[element]) == HotClass.Fine)
            {
                stateFine = true;
                HotCells.PromoteState(cell);
                if (cls == HotClass.Hot) cls = HotClass.Fine; // in the hot lane the finer class applies at once
            }
            CellDelta delta = cls == HotClass.Normal
                ? CellDeltaRules.Classify(oldElement, oldMass, oldTemp, client.DiseaseIdx[cell], client.DiseaseCount[cell],
                    element, mass, temperature, diseaseIdx, diseaseCount, phase, normal)
                : CellDeltaRules.Classify(oldElement, oldMass, oldTemp, client.DiseaseIdx[cell], client.DiseaseCount[cell],
                    element, mass, temperature, diseaseIdx, diseaseCount, phase, ClassThresholds[(int)cls]);
            if (delta == CellDelta.None) return false;
            if (probe)
                SyncLatencyProbe.OnHostQueued(cell, element, mass, probeTier);
            if (cls != HotClass.Normal)
            {
                client.ClassUpdates++;
                if (stateFine) client.FineStateUpdates++;
            }
            CellPhase oldPhase = phases != null && oldElement < phases.Length ? phases[oldElement] : CellPhase.Solid;

            client.Element[cell] = element;
            client.Mass[cell] = mass;
            client.Temperature[cell] = temperature;
            client.DiseaseIdx[cell] = diseaseIdx;
            client.DiseaseCount[cell] = diseaseCount;
            ushort vacuumIdx = _scanVacuumIdx;
            if (vacuumIdx != ushort.MaxValue)
            {
                if (element == vacuumIdx && oldElement != vacuumIdx)
                    ScheduleVacuumEcho(client, cell, _map.GridWidth, _map.GridHeight, vacuumIdx, phases, _scanNow);
                else if (element != vacuumIdx && client.VacuumEcho.Count > 0)
                    client.VacuumEcho.Cancel(cell);
            }
            var update = new WorldUpdatePacket.CellUpdate
            {
                Cell = cell,
                ElementIdx = element,
                Mass = mass,
                Temperature = temperature,
                DiseaseIdx = diseaseIdx,
                DiseaseCount = diseaseCount,
            };
            if (delta == CellDelta.Reliable)
            {
                // Protocol 39: element changes ride the tracked unreliable stream (reliable latest) instead of
                // the reliable ch0, whose head-of-line blocking held every later cell packet behind one loss.
                (HighTickSettings.CellReliableLatest ? client.Unreliable : client.Reliable).Add(update);
                client.ReliableUpdates++;
                // Slice 3a: a phase change, a dug-through or vacuumed cell (not a gas or liquid swapping for another of the
                // same phase): what flows in next is followed closely.
                if (promote && oldPhase != phase)
                    HotCells.Promote(cell, 1, HotClass.Hot, HotCellThresholds.HotSteps, HotSource.ElementJump);
            }
            else
            {
                client.Unreliable.Add(update);
                client.UnreliableUpdates++;
                if (cls == HotClass.Normal)
                    CountUnreliableKind(client, normal, phase, mass, oldMass, temperature, oldTemp);
                else
                    CountUnreliableKind(client, ClassThresholds[(int)cls], phase, mass, oldMass, temperature, oldTemp);
            }
            return true;
        }

        /// <summary>netstats: an unreliable update that moved temperature (or germs) only, under the thresholds it was judged by.</summary>
        private static void CountUnreliableKind(Client client, in CellDeltaThresholds t, CellPhase phase, float mass, float oldMass, float temperature, float oldTemp)
        {
            float massLimit = CellDeltaRules.MassLimit(CellDeltaRules.MassFloor(t, phase, mass, oldMass), t, mass, oldMass);
            if (Math.Abs(mass - oldMass) > massLimit)
                return;
            if (t.TemperatureK > 0f && mass > 0f && Math.Abs(temperature - oldTemp) > t.TemperatureK)
                client.TemperatureOnly++;
            else
                client.DiseaseOnly++;
        }

        /// <summary>
        /// Slice 3a hot lane, before the chunk scheduler: the hot cells of the client's viewport chunks (its tier 0, so only
        /// its active world; frozen and swap-pending chunks skipped; off-screen hot cells never go to a non-viewer) under
        /// their class thresholds, within the client's hot budget (a quarter of its cell budget), also charged to the cell
        /// budget. Returns the estimated bytes queued.
        /// </summary>
        private static int ScanHotLane(Client client, double now)
        {
            var hot = _scanHot;
            if (hot == null || hot.Count == 0 || client.ViewX1 < client.ViewX0 || client.HotBudget == null)
                return 0;
            client.HotBudget.Sync(client.Budget.RatePerSecond, now);
            client.HotLaneRuns++;
            if (!client.HotBudget.CanSpend)
            {
                client.HotLaneCapped++;
                return 0;
            }
            int perRow = _map.ChunksPerRow, rows = _map.ChunkRows, width = _map.GridWidth;
            bool probe = SyncLatencyProbe.Enabled;
            bool anyPaused = WorldTimelineService.HasAnyPausedWorld;
            uint step = _scanStep;
            int totalBytes = 0;
            int cy0 = Math.Max(0, client.ViewY0), cy1 = Math.Min(rows - 1, client.ViewY1);
            int cx0 = Math.Max(0, client.ViewX0), cx1 = Math.Min(perRow - 1, client.ViewX1);
            int spanX = cx1 - cx0 + 1, spanY = cy1 - cy0 + 1;
            if (spanX <= 0 || spanY <= 0) return 0;
            int total = spanX * spanY;
            // Round robin: a run cut by the cap resumes at the chunk it stopped at, so no part of the view starves.
            int start = client.HotLaneCursor % total;
            for (int k = 0; k < total; k++)
            {
                int idx = (start + k) % total;
                int chunk = (cy0 + idx / spanX) * perRow + cx0 + idx % spanX;
                if (hot.ChunkCount(chunk) == 0 || client.Scheduler.TierOf(chunk) != CellTier.Viewport)
                    continue;
                if (IsChunkPendingSwapForClient(client, chunk) || (anyPaused && IsChunkFrozen(chunk)))
                    continue;
                _map.CellRect(chunk, out int x0, out int y0, out int x1, out int y1);
                int queued = 0;
                for (int y = y0; y < y1; y++)
                {
                    int row = y * width;
                    for (int x = x0; x < x1; x++)
                    {
                        int cell = row + x;
                        HotClass cls = hot.ClassOf(cell, step);
                        if (cls == HotClass.Normal) continue;
                        client.HotLaneCells++;
                        if (QueueCell(client, cell, _scanThresholds, cls, true, probe, 0))
                            queued++;
                    }
                }
                if (queued == 0) continue;
                int bytes = client.Cost.Estimate(queued);
                client.HotBudget.Spend(bytes);
                client.Budget.Spend(bytes);
                client.HotLaneUpdates += queued;
                client.HotLaneBytes += bytes;
                totalBytes += bytes;
                if (!client.HotBudget.CanSpend)
                {
                    client.HotLaneCapped++;
                    client.HotLaneCursor = (idx + 1) % total;
                    return totalBytes;
                }
            }
            return totalBytes;
        }

        /// <summary>Per element index: its low and high transition temperatures (infinity where it has none), for the Fine test.</summary>
        private static void EnsureElementTemps()
        {
            var elements = ElementLoader.elements;
            int count = elements?.Count ?? 0;
            if (count == _elemTempCount) return;
            var low = new float[count];
            var high = new float[count];
            for (int i = 0; i < count; i++)
            {
                var e = elements[i];
                low[i] = e != null && e.lowTempTransition != null ? e.lowTemp : float.NegativeInfinity;
                high[i] = e != null && e.highTempTransition != null ? e.highTemp : float.PositiveInfinity;
            }
            _elemLowTemp = low;
            _elemHighTemp = high;
            _elemTempCount = count;
        }

        /// <summary>Unreliable cell packets stay under TransportPacketSender's 1000 B chunking line (a chunked unreliable
        /// packet is lost whole when one fragment is lost), with room for the packet id.</summary>
        private const int UnreliableMaxSerializedBytes = 960;
        private static long _unreliableSplits;

        /// <summary>Sends the queued updates in MTU-safe packet sizes.</summary>
        private static void Flush(Client client, bool lan, double now)
        {
            // Phase 1.5: LAN/Tailscale used 32 per packet for both channels (about 3x the packets of Steam for the same
            // cells). Reliable packets may be chunked safely; unreliable ones start at 80 (LAN) / 96 (Steam) and shrink
            // when germs or scattered cells make them serialize over UnreliableMaxSerializedBytes.
            SendBatches(client, client.Reliable, 128, PacketSendMode.Reliable, allowElementChange: true, now, tracked: false);
            // Protocol 39: the unreliable stream may carry element changes now and is tracked (reliable latest).
            bool rl = HighTickSettings.CellReliableLatest;
            SendBatches(client, client.Unreliable, lan ? 80 : 96, PacketSendMode.Unreliable, allowElementChange: rl, now, tracked: rl);
        }

        // ---- Protocol 39 reliable latest (Slice 2) ----
        private static readonly int[] SentCells = new int[ReliableLatestTracker.MaxCellsPerPacket];
        private static readonly List<int> LostCells = new List<int>(256);
        private static long _acksFromUnknownPlayers, _injectedDrops;
        private static readonly System.Random DropRng = new System.Random(0x5EED);

        /// <summary>
        /// Host: the client's cell stream acknowledgement arrived (PlayerCursorPacket, 30 Hz): newest Seq and the 64
        /// before it (bit i = latest - 1 - i).
        /// </summary>
        internal static void OnClientAck(ulong playerId, ushort latest, ulong bits)
        {
            if (Clients.TryGetValue(playerId, out var client) && client?.Rl != null)
                client.Rl.OnAck(latest, bits, MonotonicClock.Seconds);
            else
                _acksFromUnknownPlayers++;
        }

        /// <summary>At most this many lost cells are resent per tick and client; the rest wait for the next tick.</summary>
        private const int MaxResendCellsPerTick = 2048;

        /// <summary>
        /// Packets the client did not acknowledge within the RTO (max(2 RTT, 100 ms, SRTT + 4 RTTVAR) of the measured
        /// acknowledgement delay, ReliableLatestTracker.Rto) are lost; their cells whose newest send was that packet go
        /// out again with the grid's current value, ahead of this tick's scans. Paused worlds drain the same way: no new
        /// scans there, but their unacknowledged cells keep being resent until acknowledged.
        /// </summary>
        private static void ResendLost(Client client, double now, int peerRttMs)
        {
            var rl = client.Rl;
            if (rl == null) return;
            LostCells.Clear();
            if (client.PendingResend.Count > 0)
            {
                LostCells.AddRange(client.PendingResend);
                client.PendingResend.Clear();
            }
            client.LastRto = rl.Rto(peerRttMs / 1000.0);
            rl.CollectLost(now, client.LastRto, LostCells);
            if (LostCells.Count == 0 || !HighTickSettings.CellReliableLatest)
                return;
            if (LostCells.Count > MaxResendCellsPerTick)
            {
                // A burst (a stall on either side): the oldest losses first, the rest next tick.
                for (int i = MaxResendCellsPerTick; i < LostCells.Count; i++)
                    client.PendingResend.Add(LostCells[i]);
                client.ResendDeferred += LostCells.Count - MaxResendCellsPerTick;
                LostCells.RemoveRange(MaxResendCellsPerTick, LostCells.Count - MaxResendCellsPerTick);
            }
            bool pendingSwap = LiveWorldSwapService.HasAnyPendingClientAcks;
            ulong playerId = client.Player.PlayerId;
            int count = Grid.CellCount, queued = 0;
            for (int i = 0; i < LostCells.Count; i++)
            {
                int cell = LostCells[i];
                if (cell < 0 || cell >= count || client.Element.Length != count)
                    continue;
                if (pendingSwap && LiveWorldSwapService.IsClientPendingSwapForCell(playerId, cell))
                {
                    client.ResendSkippedSwap++; // the swap refreshes this client's shadow of that world
                    continue;
                }
                ushort element = Grid.ElementIdx[cell];
                float mass = Grid.Mass[cell], temperature = Grid.Temperature[cell];
                byte diseaseIdx = Grid.DiseaseIdx[cell];
                int diseaseCount = Grid.DiseaseCount[cell];
                client.Element[cell] = element;
                client.Mass[cell] = mass;
                client.Temperature[cell] = temperature;
                client.DiseaseIdx[cell] = diseaseIdx;
                client.DiseaseCount[cell] = diseaseCount;
                client.Unreliable.Add(new WorldUpdatePacket.CellUpdate
                {
                    Cell = cell,
                    ElementIdx = element,
                    Mass = mass,
                    Temperature = temperature,
                    DiseaseIdx = diseaseIdx,
                    DiseaseCount = diseaseCount,
                });
                queued++;
            }
            if (queued == 0) return;
            client.ResentUpdates += queued;
            client.Budget.Spend(client.Cost.Estimate(queued));
        }

        private static void SampleCh0Depth(Client client, Transport.TransportServer transportServer)
        {
            if (transportServer == null || !transportServer.TryGetChannelQueueDepth(client.Player.PlayerId, 0, out int depth))
                return;
            Sample(client.Ch0Depth, ref client.Ch0DepthNext, ref client.Ch0DepthCount, depth);
        }

        private static void Sample(byte[] ring, ref int next, ref int count, int depth)
        {
            ring[next] = (byte)Math.Min(depth, byte.MaxValue);
            next = (next + 1) % ring.Length;
            if (count < ring.Length) count++;
        }

        private static int Ch0DepthPercentile(Client client, double p) => DepthPercentile(client.Ch0Depth, client.Ch0DepthCount, p);

        private static int DepthPercentile(byte[] ring, int n, double p)
        {
            if (n == 0) return -1;
            var copy = new byte[n];
            Array.Copy(ring, copy, n);
            Array.Sort(copy);
            return copy[Math.Max(0, Math.Min(n - 1, (int)Math.Ceiling(p * n) - 1))];
        }

        private static Dictionary<string, object> DescribeReliableLatest(Client c)
        {
            var rl = c.Rl;
            if (rl == null) return null;
            double p50 = rl.RecoveryPercentile(0.5), p95 = rl.RecoveryPercentile(0.95), max = rl.RecoveryPercentile(1.0);
            return new Dictionary<string, object>
            {
                ["sent"] = rl.Sent,
                ["trackedSent"] = rl.TrackedSent,
                ["acked"] = rl.Acked,
                ["lost"] = rl.Lost,
                ["lostCells"] = rl.LostCells,
                ["supersededCells"] = rl.SupersededCells,
                ["resentCells"] = rl.ResentCells,
                ["resentUpdates"] = c.ResentUpdates,
                ["resendSkippedSwap"] = c.ResendSkippedSwap,
                ["reusedUnacked"] = rl.ReusedUnacked,
                ["spuriousLosses"] = rl.SpuriousLosses,
                ["acksReceived"] = rl.AcksReceived,
                ["ackLatestAgeMs"] = double.IsNaN(rl.AckLatestAgeSeconds) ? -1 : Math.Round(rl.AckLatestAgeSeconds * 1000.0, 1),
                ["resendDeferred"] = c.ResendDeferred,
                ["ackRttMs"] = double.IsNaN(rl.AckRttSeconds) ? -1 : Math.Round(rl.AckRttSeconds * 1000.0, 1),
                ["rtoMs"] = Math.Round(c.LastRto * 1000.0, 1),
                ["staleAcks"] = rl.StaleAcks,
                ["inFlight"] = rl.InFlight,
                ["awaitingResend"] = rl.AwaitingResend,
                ["lossRate"] = Math.Round(rl.LossRate, 4),
                ["recoveries"] = rl.RecoveryCount,
                ["recoveryMsP50"] = double.IsNaN(p50) ? -1 : Math.Round(p50 * 1000.0, 1),
                ["recoveryMsP95"] = double.IsNaN(p95) ? -1 : Math.Round(p95 * 1000.0, 1),
                ["recoveryMsMax"] = double.IsNaN(max) ? -1 : Math.Round(max * 1000.0, 1),
                ["ch0DepthP50"] = Ch0DepthPercentile(c, 0.5),
                ["ch0DepthP95"] = Ch0DepthPercentile(c, 0.95),
                ["ch0DepthMax"] = Ch0DepthPercentile(c, 1.0),
                ["ch3DepthP50"] = DepthPercentile(c.Ch3Depth, c.Ch3DepthCount, 0.5),
                ["ch3DepthP95"] = DepthPercentile(c.Ch3Depth, c.Ch3DepthCount, 0.95),
                ["ch3DepthMax"] = DepthPercentile(c.Ch3Depth, c.Ch3DepthCount, 1.0),
            };
        }

        /// <summary>Protocol 39: one world per packet (the client filters by world epoch), cells ascending inside it.</summary>
        private static readonly Comparison<WorldUpdatePacket.CellUpdate> ByWorldThenCell = (a, b) =>
        {
            int wa = Grid.WorldIdx[a.Cell], wb = Grid.WorldIdx[b.Cell];
            return wa != wb ? wa.CompareTo(wb) : a.Cell.CompareTo(b.Cell);
        };

        private static void SendBatches(Client client, List<WorldUpdatePacket.CellUpdate> updates, int perPacket, PacketSendMode mode, bool allowElementChange, double now, bool tracked)
        {
            if (updates.Count == 0) return;
            int packets = 0;
            long bytes = 0;
            bool sizeCapped = (mode & PacketSendMode.Reliable) == 0;
            // Everything queued this tick was read from the same host Grid: one native frame number for all of it.
            uint hostFrame = SimEdge.HostFrame;
            updates.Sort(ByWorldThenCell);
            for (int i = 0; i < updates.Count;)
            {
                int world = Grid.WorldIdx[updates[i].Cell];
                int runEnd = i + 1;
                while (runEnd < updates.Count && Grid.WorldIdx[updates[runEnd].Cell] == world)
                    runEnd++;
                int count = Math.Min(perPacket, runEnd - i);
                WorldUpdatePacket packet;
                byte[] serialized;
                while (true)
                {
                    packet = new WorldUpdatePacket
                    {
                        AllowElementChange = allowElementChange,
                        Ordered = true,
                        HostFrame = hostFrame,
                        Seq = client.Rl.NextSeq,
                        WorldId = (byte)world,
                        WorldEpoch = CellOrder.HostEpoch(world),
                    };
                    for (int j = 0; j < count; j++)
                        packet.Updates.Add(updates[i + j]);
                    // Serialized here once: the size teaches the budget its real per-update cost.
                    serialized = PacketSender.SerializePacketForSending(packet);
                    int next = sizeCapped ? PacketSizeSplitter.Shrink(count, serialized.Length, UnreliableMaxSerializedBytes) : 0;
                    if (next <= 0 || next >= count)
                        break;
                    count = next;
                    _unreliableSplits++;
                }
                // synccfg droppct (test only): an unreliable cell packet is recorded as sent but never leaves, like a loss on
                // the wire (with rl=0 too, the control without resends).
                if ((mode & PacketSendMode.Reliable) == 0 && HighTickSettings.CellDropPercent > 0 && DropRng.Next(100) < HighTickSettings.CellDropPercent)
                    _injectedDrops++;
                else
                    PacketSender.SendPreSerializedToPlayer(client.Player, packet, ref serialized, mode);
                for (int j = 0; j < count; j++)
                    SentCells[j] = updates[i + j].Cell;
                client.Rl.OnSent(packet.Seq, SentCells, count, tracked, now, client.PendingResend);
                bytes += serialized.Length;
                packets++;
                i += count;
            }
            client.Cost.Observe(bytes, updates.Count);
            client.Packets += packets;
            client.EstimatedBytes += bytes;
            updates.Clear();
        }

        public static void ResetCounters()
        {
            foreach (var client in Clients.Values) client.ResetCounters();
            HotCells.ResetCounters();
            ResetResync(false);
            _errors = 0;
            _edgeTicks = _edgeGateClosed = _unreliableSplits = _acksFromUnknownPlayers = _injectedDrops = 0;
        }

        public static Dictionary<string, object> Describe()
        {
            var clients = new List<object>();
            foreach (var kv in Clients)
            {
                var c = kv.Value;
                var s = c.Scheduler;
                clients.Add(new Dictionary<string, object>
                {
                    ["peer"] = kv.Key.ToString(),
                    ["fromBaseline"] = c.FromBaseline,
                    ["activeWorld"] = WorldViewRegistry.GetActiveWorld(kv.Key),
                    ["tierChunks"] = new[] { s.CountInTier(CellTier.Viewport), s.CountInTier(CellTier.ViewedWorld), s.CountInTier(CellTier.OtherWorld) },
                    ["scannedChunks"] = new[] { c.Chunks0, c.Chunks1, c.Chunks2 },
                    ["cells"] = c.Cells,
                    ["reliableUpdates"] = c.ReliableUpdates,
                    ["unreliableUpdates"] = c.UnreliableUpdates,
                    ["temperatureOnly"] = c.TemperatureOnly,
                    ["diseaseOnly"] = c.DiseaseOnly,
                    ["vacuumEchoUpdates"] = c.VacuumEchoUpdates,
                    ["vacuumEchoPending"] = c.VacuumEcho.Count,
                    ["packets"] = c.Packets,
                    ["estimatedBytes"] = c.EstimatedBytes,
                    ["bytesPerUpdate"] = Math.Round(c.Cost.Value, 2),
                    ["ticks"] = c.Ticks,
                    ["starvedTicks"] = c.StarvedTicks,
                    ["starvedViewportTicks"] = c.StarvedViewportTicks,
                    ["backoff"] = Math.Round(s.LowerTierMultiplier, 3),
                    ["budgetAvailable"] = Math.Round(c.Budget.Available),
                    ["governedBudgetBps"] = c.Governor.LastComputedBudget,
                    ["governorScale"] = Math.Round(c.Governor.CurrentScale, 3),
                    ["reliableLatest"] = DescribeReliableLatest(c),
                    ["hotLane"] = new Dictionary<string, object>
                    {
                        ["runs"] = c.HotLaneRuns,
                        ["cells"] = c.HotLaneCells,
                        ["updates"] = c.HotLaneUpdates,
                        ["bytes"] = c.HotLaneBytes,
                        ["capped"] = c.HotLaneCapped,
                        ["budgetBps"] = c.HotBudget != null ? Math.Round(c.HotBudget.RatePerSecond) : 0.0,
                        ["classUpdates"] = c.ClassUpdates,
                        ["fineStateUpdates"] = c.FineStateUpdates,
                    },
                });
            }
            return new Dictionary<string, object>
            {
                ["mode"] = Enabled ? "interest" : "legacy",
                ["chunks"] = _map?.Count ?? 0,
                ["clients"] = clients,
                ["baselineAgeS"] = Baselines.Count > 0 ? Math.Round(MonotonicClock.Seconds - Baselines[Baselines.Count - 1].CapturedAt, 1) : -1.0,
                ["errors"] = _errors,
                ["lastError"] = _lastError,
                ["reliableLatest"] = HighTickSettings.CellReliableLatest,
                ["acksFromUnknownPlayers"] = _acksFromUnknownPlayers,
                ["injectedDrops"] = _injectedDrops,
                ["hotCells"] = HotCells.Describe(), // Slice 3a
                ["simEdge"] = new Dictionary<string, object>
                {
                    ["enabled"] = HighTickSettings.CellSimEdge,
                    ["edgeTicks"] = _edgeTicks,
                    ["gateClosed"] = _edgeGateClosed,
                    ["lastEdgeAgeS"] = double.IsNegativeInfinity(_lastEdge) ? -1.0 : Math.Round(MonotonicClock.Seconds - _lastEdge, 3),
                    ["hostStep"] = SimEdge.HostStep,
                    ["unreliableSplits"] = _unreliableSplits,
                    ["lowMassFloor"] = HighTickSettings.CellLowMassFloor,
                },
                // SyncStats.Gas: the legacy scan's last run, or this syncer's last tick (all players)
                ["lastScan"] = new Dictionary<string, object>
                {
                    ["cells"] = SyncStats.Gas.LastItemCount,
                    ["estimatedBytes"] = SyncStats.Gas.LastPacketBytes,
                    ["ms"] = Math.Round(SyncStats.Gas.LastDurationMs, 2),
                },
            };
        }
    }
}
