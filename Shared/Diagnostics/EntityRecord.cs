namespace Shared.Diagnostics
{
    /// <summary>
    /// One live networked object as the test harness dump ("entities") sees it. A host dump
    /// and a client dump are compared object by object in <see cref="EntityDiff"/>.
    /// </summary>
    public sealed class EntityRecord
    {
        public int NetId;

        /// <summary>Unity instance id: tells two objects that carry one NetId apart.</summary>
        public int Instance;

        public string Prefab = "";
        public int Cell = -1;
        public int World = -1;

        /// <summary>building, construction, item, stored, carried, plant, creature, minion, dig or other.</summary>
        public string Kind = "";

        /// <summary>1: the NetId registry resolves to this object; 0: no entry; 2: the entry is another object.</summary>
        public int Registered = 1;

        public float Mass;
        public float Temperature;

        /// <summary>NetId of the storage holding a stored or carried item, 0 otherwise.</summary>
        public int Holder;

        public string HolderPrefab = "";

        /// <summary>Index of the holding storage among the holder's Storage components (fabricators have three).</summary>
        public int StorageIndex;

        /// <summary>
        /// The holder's contents are also pushed on every change (StorageSyncer: bins, fridges, ration boxes,
        /// cargo bays, generator fuel). Every other storage is covered by the storage reconciliation only.
        /// </summary>
        public bool HolderMirrored;

        /// <summary>Element of a substance, orientation of a building.</summary>
        public string State = "";
    }

    /// <summary>One entry of the entity journal the test harness keeps on each instance.</summary>
    public sealed class JournalEvent
    {
        public const string Sent = "S";
        public const string Dispatched = "R";
        public const string Dropped = "X";
        public const string Registered = "A";
        public const string Overridden = "O";
        public const string CleanedUp = "D";
        public const string Collision = "C";
        public const string DestroyRequested = "K";
        public const string TileCellWrite = "T";

        public double Time;
        public int Frame;

        /// <summary>
        /// S sent by the host, R dispatched, X dropped before dispatch, A registered, O NetId overridden,
        /// D cleaned up, C the NetId was already taken by another object, K destruction requested (with
        /// the requesting stack), T the cell of a constructed solid tile was written with a non-solid element.
        /// </summary>
        public string Kind = "";

        /// <summary>Packet type for S/R/X; for A/O/D/C the packet being dispatched at the time ("" = none).</summary>
        public string Packet = "";

        public int NetId;
        public int Instance;
        public int Cell = -1;
        public string Prefab = "";

        /// <summary>O: the previous NetId. C: instance id of the object that holds the NetId.</summary>
        public int Other;

        /// <summary>A: short call stack of a registration that happened during the session.</summary>
        public string Stack = "";
    }
}
