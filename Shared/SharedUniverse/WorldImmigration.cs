using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Shared.SharedUniverse
{
    /// <summary>How the printing pods of a save share immigration (chosen by the host or offline game, saved with the colony).</summary>
    public enum ImmigrationMode
    {
        /// <summary>Vanilla: one <c>Immigration</c> timer, one availability and one set of printables for every pod.</summary>
        Shared = 0,
        /// <summary>Shared universe (plan D4): every tracked home world has its own timer, availability and printables.</summary>
        PerWorld = 1,
    }

    /// <summary>
    /// Vanilla's print schedule: <c>Immigration.spawnInterval</c> (seconds until the next printables, indexed by the number
    /// of prints so far; the last entry repeats) and <c>Immigration.spawnTable</c>. Read from the game at runtime, so every
    /// world follows whatever the game (or another mod) configured; vanilla has no custom-game setting that scales it.
    /// </summary>
    public sealed class ImmigrationSchedule
    {
        /// <summary>Used only for a missing or broken game table (one cycle).</summary>
        public const float FallbackInterval = 600f;

        private readonly float[] _intervals;
        private readonly int[] _prints;

        public ImmigrationSchedule(IReadOnlyList<float>? intervals, IReadOnlyList<int>? prints)
        {
            var list = new List<float>();
            if (intervals != null)
                foreach (float seconds in intervals)
                    list.Add(IsUsableTime(seconds) ? seconds : FallbackInterval);
            if (list.Count == 0)
                list.Add(FallbackInterval);
            _intervals = list.ToArray();

            var table = new List<int>();
            if (prints != null)
                table.AddRange(prints);
            if (table.Count == 0)
                table.Add(1);
            _prints = table.ToArray();
        }

        public int Count => _intervals.Length;

        /// <summary>A fresh colony's first wait (vanilla <c>Immigration.OnPrefabInit</c> with no prints yet).</summary>
        public float InitialInterval => _intervals[0];

        public float IntervalFor(int spawnIdx) => _intervals[Clamp(spawnIdx, _intervals.Length)];

        /// <summary>Vanilla's <c>EndImmigration</c> return value for this print count.</summary>
        public int PrintsFor(int spawnIdx) => _prints[Clamp(spawnIdx, _prints.Length)];

        public string Describe()
        {
            var sb = new StringBuilder();
            for (int i = 0; i < _intervals.Length; i++)
            {
                if (i > 0) sb.Append(',');
                sb.Append(_intervals[i].ToString("0.#", CultureInfo.InvariantCulture));
            }
            return sb.ToString();
        }

        internal static bool IsUsableTime(float seconds) => !float.IsNaN(seconds) && !float.IsInfinity(seconds) && seconds >= 0f;

        private static int Clamp(int index, int length) => index < 0 ? 0 : (index >= length ? length - 1 : index);
    }

    /// <summary>One world's printing pod timer: vanilla's <c>timeBeforeSpawn</c>, <c>bImmigrantAvailable</c> and <c>spawnIdx</c>.</summary>
    public sealed class WorldPrintState
    {
        internal WorldPrintState(int worldId)
        {
            WorldId = worldId;
        }

        public int WorldId { get; }

        /// <summary>Running seconds left until the printables are available (0 while they are).</summary>
        public float TimeRemaining { get; internal set; }

        public bool Available { get; internal set; }

        /// <summary>Prints and rejections so far; picks the next interval.</summary>
        public int SpawnIdx { get; internal set; }

        public override string ToString()
        {
            return $"w{WorldId} t={TimeRemaining.ToString("0.#", CultureInfo.InvariantCulture)} avail={Available} idx={SpawnIdx}";
        }
    }

    /// <summary>
    /// Persisted form of <see cref="WorldImmigrationModel"/> as parallel lists (KSerialization stores them natively).
    /// Index i of <see cref="WorldIds"/>, <see cref="TimeRemaining"/> and <see cref="SpawnIdx"/> describe one world.
    /// </summary>
    public sealed class ImmigrationSaveData
    {
        public const int CurrentVersion = 1;

        /// <summary>0: the save holds no per-world data (made before per-world printing pods, or a brand-new game).</summary>
        public int Version;
        /// <summary>The <see cref="ImmigrationMode"/> the host ran when it saved.</summary>
        public int Mode;
        public List<int> WorldIds = new List<int>();
        public List<float> TimeRemaining = new List<float>();
        public List<int> SpawnIdx = new List<int>();
        public List<int> AvailableWorldIds = new List<int>();

        public bool HasData => Version > 0;
    }

    /// <summary>
    /// Per-world printing pods (pure): vanilla's <c>Immigration</c> timer once per tracked world. The host ticks it
    /// (<see cref="Tick"/> = vanilla <c>Sim200ms</c> with halting per world) and ends it (<see cref="End"/> = vanilla
    /// <c>EndImmigration</c>); clients only copy the host's values in.
    /// </summary>
    public sealed class WorldImmigrationModel
    {
        // Ascending world id; a handful of homes, so a list beats a sorted tree and enumerates without allocating.
        private readonly List<WorldPrintState> _worlds = new List<WorldPrintState>();

        public ImmigrationMode Mode { get; set; } = ImmigrationMode.Shared;

        public int Count => _worlds.Count;

        public IReadOnlyList<WorldPrintState> Worlds => _worlds;

        public WorldPrintState? Find(int worldId)
        {
            for (int i = 0; i < _worlds.Count; i++)
                if (_worlds[i].WorldId == worldId)
                    return _worlds[i];
            return null;
        }

        public bool IsTracked(int worldId) => Find(worldId) != null;

        /// <summary>Starts tracking a world with a fresh timer (vanilla's first interval). False when invalid or already tracked.</summary>
        public bool Track(int worldId, ImmigrationSchedule schedule)
        {
            if (worldId < 0 || IsTracked(worldId))
                return false;
            Fresh(Insert(worldId), schedule);
            return true;
        }

        /// <summary>A fresh timer from now (a home that just got its starting crew), tracking the world if needed.</summary>
        public bool Restart(int worldId, ImmigrationSchedule schedule)
        {
            if (worldId < 0)
                return false;
            Fresh(Find(worldId) ?? Insert(worldId), schedule);
            return true;
        }

        /// <summary>Exact state (vanilla's global timer moving to the start world), tracking the world if needed.</summary>
        public bool Set(int worldId, float timeRemaining, bool available, int spawnIdx)
        {
            if (worldId < 0)
                return false;
            var state = Find(worldId) ?? Insert(worldId);
            state.TimeRemaining = ImmigrationSchedule.IsUsableTime(timeRemaining) ? timeRemaining : 0f;
            state.Available = available;
            state.SpawnIdx = spawnIdx < 0 ? 0 : spawnIdx;
            return true;
        }

        /// <summary>Sets a tracked world's remaining time (host test command, or the host's value on a client).</summary>
        public bool SetTimeRemaining(int worldId, float seconds)
        {
            var state = Find(worldId);
            if (state == null || float.IsNaN(seconds))
                return false;
            state.TimeRemaining = seconds > 0f ? (float.IsInfinity(seconds) ? ImmigrationSchedule.FallbackInterval : seconds) : 0f;
            return true;
        }

        public bool SetAvailable(int worldId, bool available)
        {
            var state = Find(worldId);
            if (state == null)
                return false;
            state.Available = available;
            return true;
        }

        public bool SetSpawnIdx(int worldId, int spawnIdx)
        {
            var state = Find(worldId);
            if (state == null)
                return false;
            state.SpawnIdx = spawnIdx < 0 ? 0 : spawnIdx;
            return true;
        }

        /// <summary>
        /// Vanilla <c>Sim200ms</c> for every tracked world: a world whose timer runs (<paramref name="isRunning"/>: it takes part
        /// and its own pod is operational) and has no printables yet counts down; at zero its printables become available.
        /// Worlds that became available are appended to <paramref name="becameAvailable"/>.
        /// </summary>
        public void Tick(float dt, System.Func<int, bool> isRunning, List<int>? becameAvailable = null)
        {
            if (!(dt > 0f) || isRunning == null)
                return;
            for (int i = 0; i < _worlds.Count; i++)
            {
                var state = _worlds[i];
                if (state.Available || !isRunning(state.WorldId))
                    continue;
                float left = state.TimeRemaining - dt;
                state.TimeRemaining = left > 0f ? left : 0f;
                if (state.TimeRemaining <= 0f)
                {
                    state.Available = true;
                    becameAvailable?.Add(state.WorldId);
                }
            }
        }

        /// <summary>
        /// Vanilla <c>EndImmigration</c> for one world (a print or a rejection): the printables are gone, the print count goes
        /// up and the next interval starts. <paramref name="prints"/> is vanilla's return value. False for an untracked world.
        /// </summary>
        public bool End(int worldId, ImmigrationSchedule schedule, out int prints)
        {
            var state = Find(worldId);
            if (state == null)
            {
                prints = schedule.PrintsFor(0);
                return false;
            }
            state.Available = false;
            if (state.SpawnIdx < int.MaxValue)
                state.SpawnIdx++;
            state.TimeRemaining = schedule.IntervalFor(state.SpawnIdx);
            prints = schedule.PrintsFor(state.SpawnIdx);
            return true;
        }

        public bool IsAvailable(int worldId) => Find(worldId)?.Available ?? false;

        /// <summary>An untracked world reads as a fresh, halted timer.</summary>
        public float TimeRemaining(int worldId, ImmigrationSchedule schedule) => Find(worldId)?.TimeRemaining ?? schedule.InitialInterval;

        /// <summary>Vanilla <c>GetTotalWaitTime</c>: the interval this world is waiting through.</summary>
        public float TotalWaitTime(int worldId, ImmigrationSchedule schedule) => schedule.IntervalFor(Find(worldId)?.SpawnIdx ?? 0);

        public ImmigrationSaveData Capture()
        {
            var data = new ImmigrationSaveData { Version = ImmigrationSaveData.CurrentVersion, Mode = (int)Mode };
            foreach (var state in _worlds)
            {
                data.WorldIds.Add(state.WorldId);
                data.TimeRemaining.Add(state.TimeRemaining);
                data.SpawnIdx.Add(state.SpawnIdx);
                if (state.Available)
                    data.AvailableWorldIds.Add(state.WorldId);
            }
            return data;
        }

        /// <summary>
        /// Replaces the tracked worlds with <paramref name="data"/> (null or version 0: nothing tracked, mode Shared). Tolerates
        /// hand-edited or truncated lists: returns one warning per dropped or repaired entry instead of throwing.
        /// </summary>
        public List<string> Restore(ImmigrationSaveData? data)
        {
            var warnings = new List<string>();
            _worlds.Clear();
            Mode = ImmigrationMode.Shared;
            if (data == null || !data.HasData)
                return warnings;

            if (data.Version > ImmigrationSaveData.CurrentVersion)
                warnings.Add($"printing pod data version {data.Version} is newer than {ImmigrationSaveData.CurrentVersion}; reading known fields only");
            if (data.Mode == (int)ImmigrationMode.PerWorld)
                Mode = ImmigrationMode.PerWorld;
            else if (data.Mode != (int)ImmigrationMode.Shared)
                warnings.Add($"unknown printing pod mode {data.Mode}; using shared");

            var ids = data.WorldIds ?? new List<int>();
            var times = data.TimeRemaining ?? new List<float>();
            var indices = data.SpawnIdx ?? new List<int>();
            if (times.Count != ids.Count || indices.Count != ids.Count)
                warnings.Add($"printing pod lists differ in length (worlds={ids.Count} times={times.Count} prints={indices.Count}); incomplete entries dropped");

            for (int i = 0; i < ids.Count; i++)
            {
                int id = ids[i];
                if (id < 0 || IsTracked(id))
                {
                    warnings.Add($"dropped printing pod entry {id} (negative or repeated)");
                    continue;
                }
                if (i >= times.Count || i >= indices.Count)
                    continue;
                if (!ImmigrationSchedule.IsUsableTime(times[i]))
                {
                    warnings.Add($"dropped printing pod entry {id} (time {times[i].ToString(CultureInfo.InvariantCulture)})");
                    continue;
                }
                if (indices[i] < 0)
                    warnings.Add($"printing pod entry {id}: print count {indices[i]} raised to 0");
                Set(id, times[i], false, indices[i]);
            }

            foreach (int id in data.AvailableWorldIds ?? new List<int>())
                if (!SetAvailable(id, true))
                    warnings.Add($"printables listed for untracked world {id}");
            return warnings;
        }

        private WorldPrintState Insert(int worldId)
        {
            var state = new WorldPrintState(worldId);
            int at = 0;
            while (at < _worlds.Count && _worlds[at].WorldId < worldId)
                at++;
            _worlds.Insert(at, state);
            return state;
        }

        private static void Fresh(WorldPrintState state, ImmigrationSchedule schedule)
        {
            state.Available = false;
            state.SpawnIdx = 0;
            state.TimeRemaining = schedule.InitialInterval;
        }
    }

    /// <summary>What a save load does with per-world printing pod data.</summary>
    public readonly struct ImmigrationLoadPlan
    {
        public ImmigrationLoadPlan(ImmigrationMode mode, bool migrateStartWorld)
        {
            Mode = mode;
            MigrateStartWorld = migrateStartWorld;
        }

        public ImmigrationMode Mode { get; }

        /// <summary>
        /// The start world takes over vanilla's global timer: the save has no per-world data yet (old save, new game) or ran
        /// vanilla's shared timer since it last saved per-world data.
        /// </summary>
        public bool MigrateStartWorld { get; }
    }

    /// <summary>Which worlds get and run their own printing pod timer, and which world a read refers to (pure).</summary>
    public static class ImmigrationRules
    {
        /// <summary>The mode a host or offline game runs: per-world only in a shared universe with the server setting on.</summary>
        public static ImmigrationMode ConfiguredMode(bool sharedUniverse, bool perWorldSetting)
        {
            return sharedUniverse && perWorldSetting ? ImmigrationMode.PerWorld : ImmigrationMode.Shared;
        }

        /// <summary>
        /// Authority (host or offline game): the configured mode; the start world inherits vanilla's global timer when the
        /// save has no per-world data or last ran the shared timer. Client: whatever the host saved (shared without data),
        /// never a migration, because a client only copies the host's values.
        /// </summary>
        public static ImmigrationLoadPlan PlanLoad(bool authority, ImmigrationSaveData? saved, ImmigrationMode configured)
        {
            bool hasData = saved != null && saved.HasData;
            if (!authority)
            {
                var hostMode = hasData && saved!.Mode == (int)ImmigrationMode.PerWorld ? ImmigrationMode.PerWorld : ImmigrationMode.Shared;
                return new ImmigrationLoadPlan(hostMode, false);
            }
            bool migrate = configured == ImmigrationMode.PerWorld && (!hasData || saved!.Mode != (int)ImmigrationMode.PerWorld);
            return new ImmigrationLoadPlan(configured, migrate);
        }

        /// <summary>Homes that get their own timer: claimable homes with a printing pod, ascending.</summary>
        public static List<int> TrackedHomes(IEnumerable<int>? claimableHomes, System.Func<int, bool> hasPod)
        {
            var list = new List<int>();
            if (claimableHomes == null || hasPod == null)
                return list;
            foreach (int id in claimableHomes)
                if (id >= 0 && !list.Contains(id) && hasPod(id))
                    list.Add(id);
            list.Sort();
            return list;
        }

        /// <summary>
        /// A home's timer takes part when someone claimed it, or when it is the start world of a listen server (the host's
        /// home even before the claim is recorded). Unclaimed homes, and the unclaimed start world of a dedicated server, halt.
        /// </summary>
        public static bool Participates(int worldId, HomeWorldClaims? claims, int startWorldId, bool dedicatedServer)
        {
            if (worldId < 0)
                return false;
            if (claims != null && claims.IsClaimed(worldId))
                return true;
            return worldId == startWorldId && !dedicatedServer;
        }

        /// <summary>Vanilla halts while no pod is operational; per world, a taking-part world runs while its own pod is.</summary>
        public static bool IsRunning(bool participates, bool podOperational) => participates && podOperational;

        /// <summary>
        /// The world an <c>Immigration</c> read refers to: the pod whose code is running (<paramref name="scopeWorld"/>), else
        /// (global UI) the active world when it has a timer, else the start world (vanilla <c>GameUtil.GetActiveTelepad</c>).
        /// </summary>
        public static int ResolveWorld(int scopeWorld, int activeWorld, bool activeTracked, int startWorld)
        {
            if (scopeWorld >= 0)
                return scopeWorld;
            if (activeWorld >= 0 && activeTracked)
                return activeWorld;
            return startWorld;
        }

        /// <summary>A claim that printed a new starting crew restarts that home's timer at vanilla's first interval.</summary>
        public static bool RestartsOnClaim(ClaimOutcome outcome, int crewSpawned) => outcome == ClaimOutcome.Claimed && crewSpawned > 0;

        /// <summary>
        /// Owner decision (2026-11-30): the "printables available" notification of a home's pod shows for the home's owner and
        /// for whoever is looking at that world. Outside a multiplayer session (one player) every pod notifies, as in vanilla.
        /// The pod's own status item and its screens stay usable for everyone (co-op players may operate any planet).
        /// </summary>
        public static bool NotifiesLocalPlayer(int podWorld, int localHome, int activeWorld, bool inSession)
        {
            return !inSession || podWorld < 0 || podWorld == localHome || podWorld == activeWorld;
        }
    }
}
