using System;
using System.Collections.Generic;
using System.Linq;

namespace Shared.SharedUniverse
{
    /// <summary>Why a printing-pod mail action did not happen (<see cref="None"/>: it did).</summary>
    public enum PodMailRefusal
    {
        None,
        /// <summary>The host setting is off, or this is not a shared universe.</summary>
        Disabled,
        /// <summary>The sending pod's world is not a claimed home.</summary>
        NotClaimed,
        NoDestination,
        /// <summary>The destination is not another claimed home with a printing pod.</summary>
        BadDestination,
        /// <summary>Nothing in the outbox that may leave (empty, or every item is reserved by an errand).</summary>
        Empty,
        NoPod,
    }

    /// <summary>What an object in an outbox is; only <see cref="Item"/> may be mailed.</summary>
    public enum MailObjectKind
    {
        Item,
        Duplicant,
        Critter,
        Other,
    }

    /// <summary>
    /// Printing-pod mail rules (pure). Every claimed home's pod has an outbox that duplicants fill like a storage locker; a
    /// shipment moves the outbox's item objects into a hidden transit storage on the sending pod and drops them next to the
    /// destination pod when it arrives. Times are game seconds (<c>GameClock.GetTime</c>), so a paused game holds the mail.
    /// </summary>
    public static class PodMailRules
    {
        public const float SecondsPerCycle = 600f;
        public const float DefaultTransitCycles = 0.5f;
        public const float MaxTransitCycles = 10f;
        public const float DefaultCapacityKg = 1000f;
        /// <summary>A storage locker's capacity.</summary>
        public const float MaxCapacityKg = 20000f;
        public const int NoDestination = -1;

        /// <summary>Storage categories an outbox never offers: live critters and eggs (eggs incubate/crack inside sealed Transit storage).</summary>
        public static readonly string[] ExcludedCategories = { "BagableCreature", "SwimmingCreature", "Egg" };

        /// <summary>Host setting in cycles: NaN or negative = the default, 0 = instant, at most <see cref="MaxTransitCycles"/>.</summary>
        public static float ClampTransitCycles(float cycles)
        {
            if (float.IsNaN(cycles) || cycles < 0f)
                return DefaultTransitCycles;
            return Math.Min(cycles, MaxTransitCycles);
        }

        public static float TransitSeconds(float cycles) => ClampTransitCycles(cycles) * SecondsPerCycle;

        public static float ArrivalTime(float now, float transitSeconds)
        {
            if (float.IsNaN(transitSeconds) || transitSeconds < 0f)
                transitSeconds = 0f;
            return now + Math.Min(transitSeconds, MaxTransitCycles * SecondsPerCycle);
        }

        public static float Remaining(float arriveAt, float now) => Math.Max(0f, arriveAt - now);

        public static bool HasArrived(float arriveAt, float now) => now >= arriveAt;

        /// <summary>A capacity the player may set: 0 .. min(storage, <see cref="MaxCapacityKg"/>); NaN = the default.</summary>
        public static float ClampCapacity(float requested, float storageCapacity)
        {
            float max = float.IsNaN(storageCapacity) || storageCapacity <= 0f ? MaxCapacityKg : Math.Min(storageCapacity, MaxCapacityKg);
            if (float.IsNaN(requested))
                return Math.Min(DefaultCapacityKg, max);
            return Math.Max(0f, Math.Min(requested, max));
        }

        /// <summary>What the outbox may hold right now: nothing while its mailbox is inactive (so no errand fills it).</summary>
        public static float EffectiveCapacity(bool active, float userCapacity, float storageCapacity) =>
            active ? ClampCapacity(userCapacity, storageCapacity) : 0f;

        /// <summary>Auto-send trigger: as full as a storage locker counts as full (capacity minus its margin).</summary>
        public static bool IsFull(float stored, float capacity, float margin)
        {
            if (float.IsNaN(stored) || float.IsNaN(capacity) || capacity <= 0f || stored <= 0f)
                return false;
            return stored >= capacity - Math.Max(0f, float.IsNaN(margin) ? 0f : margin);
        }

        /// <summary>The storage-locker categories an outbox offers: distinct, in order, without critters.</summary>
        public static List<string> OutboxCategories(IEnumerable<string?>? candidates)
        {
            var list = new List<string>();
            if (candidates == null)
                return list;
            foreach (string? name in candidates)
            {
                if (string.IsNullOrEmpty(name) || list.Contains(name!) || Array.IndexOf(ExcludedCategories, name) >= 0)
                    continue;
                list.Add(name!);
            }
            return list;
        }

        public static bool IsMailable(MailObjectKind kind) => kind == MailObjectKind.Item;

        /// <summary>Every other claimed home with a pod, ascending.</summary>
        public static List<int> Destinations(int fromWorld, IEnumerable<int>? claimedHomesWithPod)
        {
            var list = new List<int>();
            if (claimedHomesWithPod == null)
                return list;
            foreach (int world in claimedHomesWithPod)
                if (world >= 0 && world != fromWorld && !list.Contains(world))
                    list.Add(world);
            list.Sort();
            return list;
        }

        public static bool IsValidDestination(int fromWorld, int destination, IEnumerable<int>? claimedHomesWithPod) =>
            destination >= 0 && Destinations(fromWorld, claimedHomesWithPod).Contains(destination);

        /// <summary>The destination button: the next destination after <paramref name="current"/>, wrapping; none without any.</summary>
        public static int NextDestination(int current, IReadOnlyList<int>? destinations)
        {
            if (destinations == null || destinations.Count == 0)
                return NoDestination;
            int index = -1;
            for (int i = 0; i < destinations.Count; i++)
                if (destinations[i] == current)
                    index = i;
            return destinations[(index + 1) % destinations.Count];
        }

        /// <summary>Whether a pod may send now (manual or automatic), checked in the order a player would fix them.</summary>
        public static PodMailRefusal CheckSend(bool enabled, bool senderClaimed, int fromWorld, int destination, IEnumerable<int>? claimedHomesWithPod, int sendableItems)
        {
            if (!enabled)
                return PodMailRefusal.Disabled;
            if (!senderClaimed)
                return PodMailRefusal.NotClaimed;
            if (destination < 0)
                return PodMailRefusal.NoDestination;
            if (!IsValidDestination(fromWorld, destination, claimedHomesWithPod))
                return PodMailRefusal.BadDestination;
            if (sendableItems <= 0)
                return PodMailRefusal.Empty;
            return PodMailRefusal.None;
        }

        /// <summary>Where a shipment goes when it is due: its destination's pod, else back to the sender's, else it waits.</summary>
        public static int DeliveryWorld(int fromWorld, int toWorld, Func<int, bool> hasPod)
        {
            if (toWorld >= 0 && hasPod(toWorld))
                return toWorld;
            if (fromWorld >= 0 && hasPod(fromWorld))
                return fromWorld;
            return -1;
        }
    }

    /// <summary>One display line of a shipment: an item kind and how much of it.</summary>
    public sealed class MailLine
    {
        public string Tag = string.Empty;
        public float Mass;
        public float Units;
    }

    public sealed class MailShipment
    {
        public int Id;
        public int FromWorld = -1;
        public int ToWorld = -1;
        public float DispatchedAt;
        public float ArriveAt;
        /// <summary>KPrefabID instance ids of the item objects in the sending pod's transit storage.</summary>
        public List<int> ItemIds = new List<int>();

        // Not saved: the host fills them from the transit storage for the screens.
        public float Mass;
        public List<MailLine> Lines = new List<MailLine>();

        public override string ToString() => $"#{Id} w{FromWorld}->w{ToWorld} items={ItemIds.Count} arrive={ArriveAt:0.#}";
    }

    public sealed class MailSaveData
    {
        public const int CurrentVersion = 1;

        /// <summary>0: no mail data (a save made before pod mail, or a new game).</summary>
        public int Version;
        public int NextId;
        public List<int> Ids = new List<int>();
        public List<int> FromWorlds = new List<int>();
        public List<int> ToWorlds = new List<int>();
        public List<float> DispatchedAt = new List<float>();
        public List<float> ArriveAt = new List<float>();
        /// <summary>How many of <see cref="ItemIds"/> belong to each shipment, in order.</summary>
        public List<int> ItemCounts = new List<int>();
        public List<int> ItemIds = new List<int>();

        public bool HasData => Version > 0;
    }

    /// <summary>The host's reconciliation of the saved shipments with the transit storages after a load.</summary>
    public sealed class MailReconcile
    {
        /// <summary>Transit items no shipment owns, per sending world (returned to that pod).</summary>
        public Dictionary<int, List<int>> Orphans = new Dictionary<int, List<int>>();
        public List<int> RemovedShipments = new List<int>();
        public List<string> Warnings = new List<string>();
    }
}
