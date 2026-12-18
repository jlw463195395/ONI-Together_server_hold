using System;
using System.Collections.Generic;

namespace Shared.OxySync
{
    /// <summary>
    /// Protocol 39, client: SyncVar packets (single fields and batches) whose entity is not registered yet wait here,
    /// because spawns ride the event lane (channel 3) while SyncVars stay on channel 0 and can overtake them. Pure logic of
    /// ONI_Together's SyncVarHold, generic so the core tests drive it.
    /// <list type="bullet">
    /// <item>Only packets of an unknown entity are held (<see cref="TryHold"/>); a known entity whose behaviour is missing
    /// is not a lane race and would never resolve.</item>
    /// <item><see cref="Tick"/> asks the quiet "is the entity registered" test first and only then resolves, so a held
    /// packet never runs the counting lookup (the registry's failure counter and its warning) while its entity is
    /// still on the way.</item>
    /// <item>Arrival order per entity: <see cref="FlushFor"/> applies the held packets of an entity before a newer one.</item>
    /// <item>Bounded: at most <see cref="MaxHeld"/> packets, each at most <see cref="HoldSeconds"/>.</item>
    /// </list>
    /// </summary>
    public sealed class SyncVarHoldQueue<T> where T : class
    {
        private struct Entry
        {
            public T Item;
            public int NetId;
            public double Since;
        }

        private readonly List<Entry> _held;

        public int MaxHeld { get; }
        public double HoldSeconds { get; }
        public long HeldTotal, AppliedLate, Expired, Overflow;
        /// <summary>Tick passes over a held packet whose entity is still unknown (no lookup, no failure counted).</summary>
        public long QuietWaits;

        public SyncVarHoldQueue(int maxHeld, double holdSeconds)
        {
            MaxHeld = Math.Max(1, maxHeld);
            HoldSeconds = holdSeconds;
            _held = new List<Entry>(Math.Min(MaxHeld, 64));
        }

        public int Count => _held.Count;

        /// <summary>Holds <paramref name="item"/> unless its entity is known (then it is not a lane race) or the queue is full.</summary>
        public bool TryHold(T item, int netId, bool entityKnown, double now)
        {
            if (item == null || entityKnown)
                return false;
            if (_held.Count >= MaxHeld)
            {
                Overflow++;
                return false;
            }
            _held.Add(new Entry { Item = item, NetId = netId, Since = now });
            HeldTotal++;
            return true;
        }

        /// <summary>
        /// The entity resolved for a newer packet: its held packets go first, in arrival order. <paramref name="tryApply"/>
        /// resolves and applies one (false = could not resolve: dropped, it would be older than the packet now applied).
        /// </summary>
        public int FlushFor(int netId, Func<T, bool> tryApply)
        {
            int applied = 0;
            for (int i = 0; i < _held.Count;)
            {
                var e = _held[i];
                if (e.NetId != netId) { i++; continue; }
                _held.RemoveAt(i);
                if (tryApply(e.Item))
                {
                    applied++;
                    AppliedLate++;
                }
            }
            return applied;
        }

        /// <summary>
        /// Every client frame before new packets: a held packet whose entity is registered now
        /// (<paramref name="isEntityKnown"/>, the quiet lookup) is resolved and applied; one that waited longer than
        /// <see cref="HoldSeconds"/> is dropped. The resolver never runs for an entity that is still unknown.
        /// </summary>
        public void Tick(double now, Func<int, bool> isEntityKnown, Func<T, bool> tryApply)
        {
            for (int i = 0; i < _held.Count;)
            {
                var e = _held[i];
                if (isEntityKnown(e.NetId))
                {
                    if (tryApply(e.Item))
                    {
                        _held.RemoveAt(i);
                        AppliedLate++;
                        continue;
                    }
                }
                else
                {
                    QuietWaits++;
                }
                if (now - e.Since > HoldSeconds)
                {
                    _held.RemoveAt(i);
                    Expired++;
                    continue;
                }
                i++;
            }
        }

        public void Clear() => _held.Clear();

        public void ResetCounters() => HeldTotal = AppliedLate = Expired = Overflow = QuietWaits = 0;
    }
}
