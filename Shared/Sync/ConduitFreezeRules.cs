#nullable enable
using System;
using System.IO;

namespace Shared.Sync
{
    /// <summary>One gas or liquid pipe cell as the host last sent it to a client (or as it reads now).</summary>
    public struct ConduitSlotState
    {
        public int Element;
        public float Mass;
        public float Temperature;
        public byte Direction;
        public float FlowMass;
    }

    /// <summary>Why a pipe cell goes out on a regular (not forced) scan.</summary>
    public enum ConduitSlotChange : byte
    {
        None = 0,
        /// <summary>Changed beyond the 0.5 K / 10 g thresholds (or element, direction).</summary>
        Coarse = 1,
        /// <summary>Only the temperature moved, by more than 0.1 K and at most 0.5 K: sent because the cell is a fine cell.</summary>
        FineOnly = 2,
    }

    /// <summary>
    /// Slice 3b (2026-12-18): gas and liquid pipes are frozen on clients. ConduitFlow.Sim200ms no longer moves contents
    /// there; it only advances elapsedTime (and runs the conduit updaters, with pipe writes turned into dry runs), while
    /// the host's tick-edge ConduitContentsPacket sets the visual phase: lastUpdateTime = the arrival time, elapsedTime =
    /// the host's remainder. A homogeneous moving loop (no cell changes) still gets a tick-edge pulse every tick, so the
    /// client re-phases on every host tick. Pipe cells next to pipe thermo sensors and thermo regulators / aquatuners use a
    /// 0.1 K temperature threshold. Pure rules shared by the mod and ONI_Together.Core.Tests; no game types here.
    /// </summary>
    public static class ConduitFreezeRules
    {
        /// <summary>ConduitFlow.WaitTime: contents move once per second of game time.</summary>
        public const float TickSeconds = 1f;
        public const float MassThresholdKg = 0.01f;
        public const float TemperatureThresholdK = 0.5f;
        public const float FineTemperatureThresholdK = 0.1f;
        /// <summary>A client cell whose mass differs from the host value it was given by more than this was changed locally.</summary>
        public const float LocalChangeEpsilonKg = 1e-4f;
        /// <summary>
        /// A re-phase runs the frozen conduit updaters itself when the client's own tick was still ahead (elapsedTime at or
        /// past half a tick): the re-phase pulls elapsedTime back to the host's small remainder, which would otherwise push
        /// that tick out by a whole second, every second, whenever the host's packet arrives just before it.
        /// </summary>
        public const float RunUpdatersAtRephaseFrom = 0.5f;

        public static float TemperatureThreshold(bool fine) => fine ? FineTemperatureThresholdK : TemperatureThresholdK;

        /// <summary>The visualizer moves a ball out of a cell when something left it in the last tick.</summary>
        public static bool IsMoving(byte flowDirection, float flowMass) => flowDirection != 0 && flowMass > 0f;

        /// <summary>
        /// Whether a client applying a conduit cell update should overwrite <c>soaInfo.initialContents</c> immediately.
        /// ConduitFlowVisualizer renders the stationary blob from <c>initialContents.mass - lastFlowInfo.contents.mass</c>.
        /// On a frozen client, normal tick-edge arrivals (<c>initialMass == 0</c> or increasing same-element mass) keep
        /// <c>initialContents</c> at the pre-tick value so an arriving ball from a neighbour does not double-render, and
        /// normal outflows (<c>flowDirection != 0</c>) keep <c>initialContents</c> so the moving ball interpolates out.
        /// However, an out-of-tick update (paused empty, immediate emit, or periodic force refresh) or an in-place drain/empty
        /// /element-swap with no outgoing flow (<c>flowDirection == 0</c>) MUST update <c>initialContents</c> immediately —
        /// otherwise emptying a stationary pipe leaves a permanent ghost liquid/gas ball until something flows again.
        /// </summary>
        public static bool ShouldSyncInitialContents(
            bool frozen,
            bool tracked,
            bool isTickEdge,
            byte flowDirection,
            int newElement,
            float newMass,
            int initialElement,
            float initialMass)
        {
            if (!(frozen && tracked))
                return true;
            if (!isTickEdge)
                return true;
            if (flowDirection != 0)
                return false;
            if (!(initialMass > LocalChangeEpsilonKg))
                return false;
            return !(newMass > LocalChangeEpsilonKg)
                || newMass < initialMass - LocalChangeEpsilonKg
                || newElement != initialElement;
        }

        /// <summary>Regular-scan change test (element, 10 g of mass or flow mass, direction, temperature at 0.5 K or 0.1 K on fine cells).</summary>
        public static ConduitSlotChange Compare(in ConduitSlotState shown, in ConduitSlotState now, bool fine)
        {
            if (shown.Element != now.Element
                || Math.Abs(now.Mass - shown.Mass) > MassThresholdKg
                || shown.Direction != now.Direction
                || Math.Abs(now.FlowMass - shown.FlowMass) > MassThresholdKg)
                return ConduitSlotChange.Coarse;
            float dt = Math.Abs(now.Temperature - shown.Temperature);
            if (dt > TemperatureThresholdK)
                return ConduitSlotChange.Coarse;
            if (fine && dt > FineTemperatureThresholdK)
                return ConduitSlotChange.FineOnly;
            return ConduitSlotChange.None;
        }

        /// <summary>
        /// Host, after a tick-edge scan: a client viewing a moving pipe that got no packet this tick (a homogeneous loop in
        /// steady flow: 0 deltas) gets a header-only packet, so it still re-phases. Never while frozen clients are off,
        /// outside a tick, or with nothing moving in view (paused world, idle pipes).
        /// </summary>
        public static bool ShouldSendPulse(bool isTickEdge, bool hostFreezeOn, bool anyVisibleMoving, bool anyPacketSentThisTick)
            => isTickEdge && hostFreezeOn && anyVisibleMoving && !anyPacketSentThisTick;

        /// <summary>A frozen client's ConduitFlow.Sim200ms clock (vanilla's, minus the move): true when a 1 s tick is crossed.</summary>
        public static bool AdvanceFrozen(ref float elapsed, float dt)
        {
            if (!(dt > 0f)) return false;
            elapsed += dt;
            if (elapsed < TickSeconds) return false;
            elapsed -= TickSeconds;
            return true;
        }

        public static bool RunUpdatersAtRephase(float elapsedBefore) => elapsedBefore >= RunUpdatersAtRephaseFrom;

        /// <summary>elapsedTime after a re-phase: the host's remainder after its tick, kept inside [0, 1).</summary>
        public static float RephaseElapsed(float hostRemainder)
        {
            if (float.IsNaN(hostRemainder) || hostRemainder <= 0f) return 0f;
            return hostRemainder >= TickSeconds ? TickSeconds - 1f / 256f : hostRemainder;
        }

        /// <summary>The host's elapsedTime remainder in 1/256 s steps (one byte on the wire).</summary>
        public static byte QuantizeRemainder(float remainder)
        {
            if (float.IsNaN(remainder) || remainder <= 0f) return 0;
            int q = (int)Math.Round(remainder * 256f);
            return (byte)(q > 255 ? 255 : q);
        }

        public static float DequantizeRemainder(byte q) => q / 256f;

        /// <summary>Ticks from <paramref name="last"/> to <paramref name="seq"/> (wrapping byte): positive is newer.</summary>
        public static int TickDelta(byte last, byte seq) => unchecked((sbyte)(byte)(seq - last));

        /// <summary>How far a re-phase came from the expected one tick per second of game time (+ late, - early).</summary>
        public static float PhaseError(float intervalSeconds, int tickDelta) => intervalSeconds - tickDelta * TickSeconds;

        /// <summary>ConduitFlow.AddElement's accepted mass without the write (a frozen client's dry run).</summary>
        public static float DryAddMass(int contentsElement, float contentsMass, int vacuumElement, int element, float mass, float maxMass)
        {
            if (contentsElement != element && contentsElement != vacuumElement && mass > 0f) return 0f;
            float accepted = Math.Min(mass, maxMass - contentsMass);
            return accepted > 0f ? accepted : 0f;
        }

        /// <summary>ConduitFlow.RemoveElement's removed mass without the write: what stays is contentsMass minus this.</summary>
        public static float DryRemoveMass(float contentsMass, float delta) => Math.Min(contentsMass, delta);

        /// <summary>The client's cell no longer holds what the host last gave it: something on the client changed it.</summary>
        public static bool IsLocalChange(int shownElement, float shownMass, int currentElement, float currentMass)
        {
            bool shownEmpty = !(shownMass > LocalChangeEpsilonKg);
            bool currentEmpty = !(currentMass > LocalChangeEpsilonKg);
            if (shownEmpty && currentEmpty) return false;
            if (shownEmpty != currentEmpty || shownElement != currentElement) return true;
            return Math.Abs(currentMass - shownMass) > LocalChangeEpsilonKg;
        }

        /// <summary>
        /// The fine-threshold cells of one device cell: itself and its four neighbours inside the grid (no wrap across a
        /// row). <paramref name="into"/> needs 5 slots; returns how many were written.
        /// </summary>
        public static int FineNeighborhood(int cell, int width, int height, int[] into)
        {
            if (width <= 0 || height <= 0 || cell < 0 || cell >= width * height || into.Length < 5) return 0;
            int x = cell % width, y = cell / width, n = 0;
            into[n++] = cell;
            if (x > 0) into[n++] = cell - 1;
            if (x < width - 1) into[n++] = cell + 1;
            if (y > 0) into[n++] = cell - width;
            if (y < height - 1) into[n++] = cell + width;
            return n;
        }
    }

    /// <summary>
    /// Slice 3b: ConduitContentsPacket header, written before the ConduitEntryCodec body. Flags: bit 0 tick edge (the scan
    /// ran on the host frame the flow ticked; every packet of that scan carries it), bit 1 the ticked flow is liquid, bit
    /// 2 the host wants frozen client pipes (conduitfreeze=1 and conduitedge=1). A tick edge adds the per-flow tick
    /// sequence (byte) and the host's elapsedTime remainder (1/256 s). 1 or 3 bytes; a pulse is this plus an empty body.
    /// </summary>
    public struct ConduitTickHeader
    {
        private const byte FlagTickEdge = 1, FlagLiquid = 2, FlagHostFreeze = 4;

        public bool TickEdge;
        public bool Liquid;
        public bool HostFreeze;
        public byte Seq;
        public byte RemainderQ;

        public int Size => TickEdge ? 3 : 1;

        public void Write(BinaryWriter w)
        {
            byte flags = (byte)((TickEdge ? FlagTickEdge : 0) | (TickEdge && Liquid ? FlagLiquid : 0) | (HostFreeze ? FlagHostFreeze : 0));
            w.Write(flags);
            if (!TickEdge) return;
            w.Write(Seq);
            w.Write(RemainderQ);
        }

        public static ConduitTickHeader Read(BinaryReader r)
        {
            byte flags = r.ReadByte();
            var h = new ConduitTickHeader
            {
                TickEdge = (flags & FlagTickEdge) != 0,
                Liquid = (flags & FlagLiquid) != 0,
                HostFreeze = (flags & FlagHostFreeze) != 0,
            };
            if (h.TickEdge)
            {
                h.Seq = r.ReadByte();
                h.RemainderQ = r.ReadByte();
            }
            else h.Liquid = false;
            return h;
        }
    }

    /// <summary>
    /// Client: is pipe freezing in effect (a client in a session, the local switch and the host's flag all on)? The host's
    /// flag comes with every conduit packet and starts on; Update reports the transitions once, and every switch-on starts
    /// a new baseline epoch (local changes made while unfrozen are not counted as phase fights after it).
    /// </summary>
    public sealed class ConduitFreezeSwitch
    {
        public bool HostFlag = true;
        public bool Active { get; private set; }
        public int Epoch { get; private set; }
        public long TurnedOn { get; private set; }
        public long TurnedOff { get; private set; }

        /// <summary>+1 when freezing just started, -1 when it just stopped, 0 otherwise.</summary>
        public int Update(bool inClientSession, bool localSwitch)
        {
            bool next = inClientSession && localSwitch && HostFlag;
            if (next == Active) return 0;
            Active = next;
            if (next)
            {
                Epoch++;
                TurnedOn++;
                return 1;
            }
            TurnedOff++;
            return -1;
        }

        /// <summary>A new game or session: the host's flag back to its default; Active follows at the next Update.</summary>
        public void ResetHostFlag() => HostFlag = true;
    }

    /// <summary>Client, per flow: which host tick the visual phase was last aligned to, and when.</summary>
    public struct ConduitPhaseTracker
    {
        public bool HasTick;
        public byte LastSeq;
        public float LastRephaseTime;

        public bool IsNewTick(byte seq) => !HasTick || ConduitFreezeRules.TickDelta(LastSeq, seq) > 0;

        /// <summary>Takes tick <paramref name="seq"/> at <paramref name="now"/>; returns the game time since the last one (NaN for the first).</summary>
        public float Accept(byte seq, float now, out int tickDelta)
        {
            float interval = float.NaN;
            tickDelta = 0;
            if (HasTick)
            {
                tickDelta = ConduitFreezeRules.TickDelta(LastSeq, seq);
                interval = now - LastRephaseTime;
            }
            HasTick = true;
            LastSeq = seq;
            LastRephaseTime = now;
            return interval;
        }

        public void Reset()
        {
            HasTick = false;
            LastSeq = 0;
            LastRephaseTime = 0f;
        }
    }

    /// <summary>Re-phase timing errors (game seconds): count, mean and max of |error|, late/early beyond 0.1 s, past 0.25 s.</summary>
    public sealed class ConduitPhaseErrorStats
    {
        public const float Tolerance = 0.1f;
        public const float Large = 0.25f;

        public long Count { get; private set; }
        public double SumAbs { get; private set; }
        public double MaxAbs { get; private set; }
        public long Late { get; private set; }
        public long Early { get; private set; }
        public long OverLarge { get; private set; }
        /// <summary>Total lateness: time the balls sat at their destination waiting for the next tick.</summary>
        public double StalledSeconds { get; private set; }

        public double MeanAbs => Count > 0 ? SumAbs / Count : 0.0;

        public void Add(float error)
        {
            if (float.IsNaN(error) || float.IsInfinity(error)) return;
            double a = Math.Abs(error);
            Count++;
            SumAbs += a;
            if (a > MaxAbs) MaxAbs = a;
            if (error > Tolerance) Late++;
            else if (error < -Tolerance) Early++;
            if (a > Large) OverLarge++;
            if (error > 0f) StalledSeconds += error;
        }

        public void Reset()
        {
            Count = Late = Early = OverLarge = 0;
            SumAbs = MaxAbs = StalledSeconds = 0.0;
        }
    }
}
