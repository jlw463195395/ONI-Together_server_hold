#nullable enable
using System;

namespace Shared.Sync
{
    /// <summary>
    /// Phase 1 Sim-Edge (2026-12-18): the pure rules behind sending each stream on the clock that actually moves it
    /// (cells: the native step, conduits: the 1 s conduit tick, automation: the 0.1 s logic tick) instead of on timers
    /// unrelated to the simulation. Shared by the host syncers and the core tests; no game types here.
    /// </summary>
    public static class SimEdgeRules
    {
        /// <summary>Vanilla ConduitFlow / SolidConduitFlow.Sim200ms: contents move when elapsedTime + dt reaches 1 s.</summary>
        public static bool ConduitWillTick(float elapsedTime, float dt) => dt > 0f && elapsedTime + dt >= 1f;

        /// <summary>An edge was seen within <paramref name="window"/> seconds (false before the first edge or after a clock jump back).</summary>
        public static bool EdgeActive(double now, double lastEdge, double window)
        {
            if (double.IsNegativeInfinity(lastEdge) || double.IsNaN(lastEdge)) return false;
            double age = now - lastEdge;
            return age >= 0.0 && age <= window;
        }

        /// <summary>
        /// The viewport tier's timer interval: while native-step edges drive the viewport, the timer is only the fallback for
        /// changes made between steps (pause, placements), so it is raised to <paramref name="fallback"/>.
        /// </summary>
        public static double ViewportInterval(double configured, bool edgeActive, double fallback)
            => edgeActive ? Math.Max(configured, fallback) : configured;

        /// <summary>
        /// Per-client cell budget at a game speed index (0 = 1x, 1 = 2x, 2 = 3x): 1, 1.5 and 2 times the base, i.e.
        /// 48 / 72 / 96 KiB/s for the 48 KiB/s default. At 3x the viewport alone outgrew 48 KiB/s on 188 and the owner's PC
        /// (P95 up to 112 ms) while the off-screen tiers were already at their 8x backoff. The result is only the governor's
        /// base: the fair share of the total upload cap and the congestion backoff still apply on top of it.
        /// </summary>
        public static int SpeedScaledCellBudget(int baseBytesPerSecond, int speedIndex)
        {
            int speed = speedIndex < 0 ? 0 : speedIndex > 2 ? 2 : speedIndex;
            long scaled = (long)baseBytesPerSecond * (2 + speed) / 2;
            return scaled > int.MaxValue ? int.MaxValue : (int)scaled;
        }
    }

    /// <summary>
    /// A send timer that keeps the remainder, so a 30 Hz report at 31 fps fires about every frame instead of every other
    /// frame (clearing the timer to 0 halved the rate whenever the frame time was just under the interval). At most one
    /// interval is carried, so a long frame never causes a burst.
    /// </summary>
    public struct RemainderTimer
    {
        public float Elapsed;

        public bool Tick(float dt, float interval)
        {
            if (dt > 0f) Elapsed += dt;
            if (interval <= 0f) { Elapsed = 0f; return true; }
            if (Elapsed < interval) return false;
            Elapsed -= interval;
            if (Elapsed > interval) Elapsed = interval;
            return true;
        }
    }

    /// <summary>
    /// OxySync's tick accumulator: how many whole tick intervals passed this frame. The wheel of periodic behaviours
    /// advances that many slots, so its intervals are real seconds even when the frame rate is below the tick rate
    /// (one slot per frame made a 0.2 s interval last 0.42 s at 31 fps).
    /// </summary>
    public static class TickAccumulator
    {
        public static int Consume(ref double accumulator, double dt, double interval, int maxSteps)
        {
            if (interval <= 0.0 || maxSteps <= 0) return 0;
            if (dt > 0.0) accumulator += dt;
            double cap = interval * maxSteps;
            if (accumulator > cap) accumulator = cap;
            int steps = 0;
            while (steps < maxSteps && accumulator >= interval)
            {
                accumulator -= interval;
                steps++;
            }
            return steps;
        }
    }

    /// <summary>
    /// Client 0 s flush decision. Native frames are double-buffered (Phase 0 gate G1 on 188, 2026-12-18): a SimMessage sent
    /// before native call N is processed by the frame that call starts and reaches the Grid with the data call N+1 returns
    /// (<see cref="NativeCallsToGrid"/>). Host cells applied after the last native call of a frame therefore need two more
    /// calls; the end-of-frame flush makes them (cheap 0 s frames), unless the frame just started a native step.
    /// </summary>
    public sealed class ClientFlushState
    {
        /// <summary>Native calls between handing a message to SimMessages and seeing it in the Grid (measured: 2).</summary>
        public const int NativeCallsToGrid = 2;

        private int _callsNeeded;
        private int _appliedCells;

        public bool Pending => _callsNeeded > 0;
        public int PendingCells => _appliedCells;
        /// <summary>0 s calls that would bring every applied cell into the Grid now (0..<see cref="NativeCallsToGrid"/>).</summary>
        public int CallsNeeded => _callsNeeded;
        public long Flushes { get; private set; }
        public long Skipped { get; private set; }
        public long Consumed { get; private set; }

        /// <summary>Host cells were handed to SimMessages: they need <see cref="NativeCallsToGrid"/> more native calls.</summary>
        public void MarkApplied(int cells)
        {
            if (cells <= 0) return;
            _callsNeeded = NativeCallsToGrid;
            _appliedCells += cells;
        }

        /// <summary>A native call (step or 0 s frame) ran; after <see cref="NativeCallsToGrid"/> of them the cells are in the Grid.</summary>
        public void OnNativeCall()
        {
            if (_callsNeeded <= 0) return;
            if (--_callsNeeded == 0)
            {
                Consumed++;
                _appliedCells = 0;
            }
        }

        /// <summary>End of frame: true when an extra 0 s call should run now (the caller then runs it, which calls <see cref="OnNativeCall"/>).</summary>
        public bool ShouldFlush(bool enabled, bool simReady)
        {
            if (_callsNeeded <= 0) return false;
            if (!enabled || !simReady)
            {
                Skipped++;
                return false;
            }
            Flushes++;
            return true;
        }

        public void Reset()
        {
            _callsNeeded = 0;
            _appliedCells = 0;
            Flushes = Skipped = Consumed = 0;
        }
    }

    /// <summary>
    /// Cheap order-sensitive digest of a building's discrete automation state (switch, gate outputs, counters, ...), so
    /// the host can check every tracked building on every logic tick without the dictionary work of a full sample.
    /// </summary>
    public static class LogicDigest
    {
        public const ulong Seed = 14695981039346656037UL;

        public static ulong Mix(ulong h, int v)
        {
            unchecked
            {
                h ^= (uint)v;
                h *= 1099511628211UL;
                h ^= h >> 29;
                return h;
            }
        }

        public static ulong Mix(ulong h, bool v) => Mix(h, v ? 1 : 0);
    }

    /// <summary>
    /// Unreliable packets must stay under the transport's 1000 B chunking line: a chunked unreliable packet is lost
    /// whole when any fragment is lost. Batches start at a count and shrink when the serialized size is over the limit.
    /// </summary>
    public static class PacketSizeSplitter
    {
        public const int MinCount = 4;

        /// <summary>The next count to try after <paramref name="count"/> items serialized to <paramref name="bytes"/> (0 = send as is).</summary>
        public static int Shrink(int count, int bytes, int limit)
        {
            if (bytes <= limit || count <= MinCount) return 0;
            // Scale by the overshoot with 10 % headroom, and always shrink by at least a quarter.
            int scaled = (int)Math.Floor(count * (limit * 0.9 / bytes));
            int quarter = count - Math.Max(1, count / 4);
            int next = Math.Min(scaled, quarter);
            return Math.Max(MinCount, next);
        }
    }
}
