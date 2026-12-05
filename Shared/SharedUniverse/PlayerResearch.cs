using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Shared.SharedUniverse
{
    /// <summary>Global: vanilla's one research queue for everybody. PerPlayer: every player has their own target.</summary>
    public enum ResearchMode
    {
        Global = 0,
        PerPlayer = 1,
    }

    /// <summary>The game's tech tree as the pure research logic needs it (adapter over <c>Db.Techs</c> + <c>Research</c>).</summary>
    public interface ITechTree
    {
        bool Exists(string techId);
        int Tier(string techId);
        /// <summary>Direct prerequisites (vanilla <c>Tech.requiredTech</c>).</summary>
        IReadOnlyList<string> Prerequisites(string techId);
        bool IsComplete(string techId);
    }

    /// <summary>
    /// Vanilla's queue, derived from a target: <c>Research.AddTechToQueue</c> adds the target and, depth first, every
    /// prerequisite that is not complete; <c>SetActiveResearch</c> sorts by tier and researches the first. Vanilla saves only
    /// the target and rebuilds the queue the same way on load, so one target per player is the whole per-player state.
    /// </summary>
    public static class ResearchQueues
    {
        public const int MaxDepth = 64;

        /// <summary>Incomplete techs of the target's prerequisite closure, lowest tier first (stable: discovery order).</summary>
        public static List<string> Build(string? target, ITechTree tree)
        {
            var found = new List<string>();
            if (string.IsNullOrEmpty(target) || tree == null || !tree.Exists(target!))
                return found;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            Visit(target!, tree, seen, found, 0);
            var order = new Dictionary<string, int>(StringComparer.Ordinal);
            for (int i = 0; i < found.Count; i++)
                order[found[i]] = i;
            found.Sort((a, b) =>
            {
                int byTier = tree.Tier(a).CompareTo(tree.Tier(b));
                return byTier != 0 ? byTier : order[a].CompareTo(order[b]);
            });
            return found;
        }

        /// <summary>The tech the target's queue researches now (vanilla <c>activeResearch</c>), or null.</summary>
        public static string? Active(string? target, ITechTree tree)
        {
            var queue = Build(target, tree);
            return queue.Count > 0 ? queue[0] : null;
        }

        private static void Visit(string id, ITechTree tree, HashSet<string> seen, List<string> found, int depth)
        {
            if (depth > MaxDepth || !seen.Add(id) || !tree.Exists(id))
                return;
            if (!tree.IsComplete(id))
                found.Add(id);
            var prerequisites = tree.Prerequisites(id);
            if (prerequisites == null)
                return;
            foreach (string pre in prerequisites)
                if (!string.IsNullOrEmpty(pre))
                    Visit(pre, tree, seen, found, depth + 1);
        }
    }

    /// <summary>Where research points go: the queue of the owner of the station's world, else the default owner.</summary>
    public static class ResearchRouting
    {
        /// <summary>Owner slot of research nobody owns yet (a dedicated server before anyone claimed a home).</summary>
        public const string Unowned = "";

        /// <param name="ownerOfWorld">World id -> owner key, or null when unclaimed.</param>
        public static string RouteOwner(int worldId, Func<int, string?>? ownerOfWorld, string? defaultOwner)
        {
            string? owner = worldId >= 0 && ownerOfWorld != null ? ownerOfWorld(worldId) : null;
            if (!string.IsNullOrEmpty(owner))
                return owner!;
            return defaultOwner ?? Unowned;
        }

        /// <summary>
        /// Receiver of points from unclaimed worlds (and the queue a dedicated server mirrors into vanilla): a listen
        /// server's host; on a dedicated server the earliest-seen player who owns a home; else <see cref="Unowned"/>.
        /// </summary>
        public static string DefaultOwner(bool dedicatedServer, string? hostKey, IEnumerable<string>? homeOwnersInFirstSeenOrder)
        {
            if (!dedicatedServer && PlayerKey.TryNormalize(hostKey, out string? host))
                return host;
            if (homeOwnersInFirstSeenOrder != null)
                foreach (string key in homeOwnersInFirstSeenOrder)
                    if (PlayerKey.TryNormalize(key, out string? owner))
                        return owner;
            return Unowned;
        }

        /// <summary>Owner that inherits vanilla's global queue when a save switches to per-player research.</summary>
        public static string MigrationOwner(bool dedicatedServer, string? startWorldOwner, string? hostKey)
        {
            if (PlayerKey.TryNormalize(startWorldOwner, out string? owner))
                return owner;
            if (!dedicatedServer && PlayerKey.TryNormalize(hostKey, out string? host))
                return host;
            return Unowned;
        }
    }

    public sealed class ResearchSaveData
    {
        public const int CurrentVersion = 1;

        /// <summary>0: no per-player data (a save made before per-player research, or a new game).</summary>
        public int Version;
        public int Mode;
        public List<string> OwnerKeys = new List<string>();
        public List<string> TargetTechIds = new List<string>();

        public bool HasData => Version > 0;
    }

    public readonly struct ResearchLoadPlan
    {
        public ResearchLoadPlan(ResearchMode mode, bool migrate)
        {
            Mode = mode;
            Migrate = migrate;
        }

        public ResearchMode Mode { get; }
        /// <summary>Hand vanilla's current target to <see cref="ResearchRouting.MigrationOwner"/>.</summary>
        public bool Migrate { get; }
    }

    public static class ResearchRules
    {
        public static ResearchMode ConfiguredMode(bool sharedUniverse, bool perPlayerSetting)
        {
            return sharedUniverse && perPlayerSetting ? ResearchMode.PerPlayer : ResearchMode.Global;
        }

        /// <summary>Authority: the configured mode, migrating vanilla's queue when the save has no per-player data or ran
        /// global. Client: the host's saved mode (global without data), never a migration.</summary>
        public static ResearchLoadPlan PlanLoad(bool authority, ResearchSaveData? saved, ResearchMode configured)
        {
            bool hasData = saved != null && saved.HasData;
            if (!authority)
                return new ResearchLoadPlan(hasData && saved!.Mode == (int)ResearchMode.PerPlayer ? ResearchMode.PerPlayer : ResearchMode.Global, false);
            bool migrate = configured == ResearchMode.PerPlayer && (!hasData || saved!.Mode != (int)ResearchMode.PerPlayer);
            return new ResearchLoadPlan(configured, migrate);
        }
    }

    /// <summary>
    /// Per-player research (pure): one target tech per owner key (<see cref="ResearchRouting.Unowned"/> allowed). Progress
    /// stays per tech in the game, so two players with the same tech in their queues both add to it.
    /// </summary>
    public sealed class PlayerResearchModel
    {
        public const int MaxOwners = 64;

        private readonly Dictionary<string, string> _targets = new Dictionary<string, string>(StringComparer.Ordinal);

        public ResearchMode Mode { get; set; } = ResearchMode.Global;

        public int Count => _targets.Count;

        /// <summary>Normalizes a key for this model: a player key, or "" for the unowned slot; false for anything else.</summary>
        public static bool TryOwner(string? raw, out string owner)
        {
            if (string.IsNullOrEmpty(raw))
            {
                owner = ResearchRouting.Unowned;
                return true;
            }
            if (PlayerKey.TryNormalize(raw, out string? key))
            {
                owner = key;
                return true;
            }
            owner = ResearchRouting.Unowned;
            return false;
        }

        public string? TargetOf(string? owner)
        {
            return TryOwner(owner, out string key) && _targets.TryGetValue(key, out string? target) ? target : null;
        }

        /// <summary>Sets (or with a null/empty tech clears) the owner's target. False when nothing changed or the key is bad.</summary>
        public bool SetTarget(string? owner, string? techId)
        {
            if (!TryOwner(owner, out string key))
                return false;
            if (string.IsNullOrEmpty(techId))
                return _targets.Remove(key);
            if (_targets.TryGetValue(key, out string? old) && old == techId)
                return false;
            if (!_targets.ContainsKey(key) && _targets.Count >= MaxOwners)
                return false;
            _targets[key] = techId!;
            return true;
        }

        public List<string> Queue(string? owner, ITechTree tree) => ResearchQueues.Build(TargetOf(owner), tree);

        public string? Active(string? owner, ITechTree tree) => ResearchQueues.Active(TargetOf(owner), tree);

        /// <summary>Clears targets that are complete (their queue is empty); returns the owners concerned.</summary>
        public List<string> PruneCompleted(ITechTree tree)
        {
            var done = new List<string>();
            foreach (var pair in _targets)
                if (!tree.Exists(pair.Value) || ResearchQueues.Build(pair.Value, tree).Count == 0)
                    done.Add(pair.Key);
            foreach (string key in done)
                _targets.Remove(key);
            return done;
        }

        /// <summary>A player took the start world: they get the unowned queue unless they already research something.</summary>
        public bool InheritUnowned(string? newOwner)
        {
            if (!PlayerKey.TryNormalize(newOwner, out string? key) || !_targets.TryGetValue(ResearchRouting.Unowned, out string? target))
                return false;
            if (_targets.ContainsKey(key))
                return false;
            _targets.Remove(ResearchRouting.Unowned);
            _targets[key] = target;
            return true;
        }

        /// <summary>Owners with a target, ordinal order (stable for logs, packets and the harness).</summary>
        public List<KeyValuePair<string, string>> Entries()
        {
            var list = new List<KeyValuePair<string, string>>(_targets);
            list.Sort((a, b) => string.CompareOrdinal(a.Key, b.Key));
            return list;
        }

        /// <summary>Owners whose queue currently contains <paramref name="techId"/>.</summary>
        public List<string> OwnersResearching(string techId, ITechTree tree)
        {
            var list = new List<string>();
            foreach (var pair in Entries())
                if (ResearchQueues.Build(pair.Value, tree).Contains(techId))
                    list.Add(pair.Key);
            return list;
        }

        public void ReplaceAll(IEnumerable<KeyValuePair<string, string>> entries)
        {
            _targets.Clear();
            if (entries == null)
                return;
            foreach (var e in entries)
                SetTarget(e.Key, e.Value);
        }

        public ResearchSaveData Capture()
        {
            var data = new ResearchSaveData { Version = ResearchSaveData.CurrentVersion, Mode = (int)Mode };
            foreach (var e in Entries())
            {
                data.OwnerKeys.Add(e.Key);
                data.TargetTechIds.Add(e.Value);
            }
            return data;
        }

        /// <summary>Loads saved targets (not the mode: <see cref="ResearchRules.PlanLoad"/> decides it); returns warnings.</summary>
        public List<string> Restore(ResearchSaveData? data)
        {
            var warnings = new List<string>();
            _targets.Clear();
            if (data == null || !data.HasData)
                return warnings;
            int count = Math.Min(data.OwnerKeys?.Count ?? 0, data.TargetTechIds?.Count ?? 0);
            if ((data.OwnerKeys?.Count ?? 0) != (data.TargetTechIds?.Count ?? 0))
                warnings.Add($"{data.OwnerKeys?.Count ?? 0} owners but {data.TargetTechIds?.Count ?? 0} targets; using {count}");
            for (int i = 0; i < count; i++)
            {
                string? owner = data.OwnerKeys![i];
                string? tech = data.TargetTechIds![i];
                if (string.IsNullOrEmpty(tech) || !SetTarget(owner, tech))
                    warnings.Add($"dropped entry {i} ({PlayerKey.Abbreviate(owner)} -> '{tech}')");
            }
            return warnings;
        }

        public string Describe(ITechTree? tree)
        {
            var sb = new StringBuilder();
            sb.Append("mode=").Append(Mode).Append(" [");
            bool first = true;
            foreach (var e in Entries())
            {
                if (!first) sb.Append("; ");
                first = false;
                sb.Append(e.Key.Length == 0 ? "unowned" : PlayerKey.Abbreviate(e.Key)).Append(" -> ").Append(e.Value);
                if (tree != null)
                    sb.Append(" active=").Append(ResearchQueues.Active(e.Value, tree) ?? "-");
            }
            return sb.Append(']').ToString();
        }
    }
}

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Host -> clients: the research mode, every owner's target and the exact points of the techs being researched
    /// (pure payload of <c>PlayerResearchStatePacket</c>). Clients derive queues from the targets themselves.
    /// </summary>
    public sealed class PlayerResearchSnapshot
    {
        public const byte FormatVersion = 2;
        public const int MaxEntries = 64;
        public const int MaxProgress = 512;

        public sealed class Entry
        {
            public string OwnerKey = string.Empty;
            public string OwnerName = string.Empty;
            public string TargetTechId = string.Empty;
        }

        public sealed class Progress
        {
            public string TechId = string.Empty;
            public string TypeId = string.Empty;
            public float Points;
        }

        /// <summary>Protocol 20 monotonic snapshot sequence so clients discard stale out-of-order unreliable progress snapshots.</summary>
        public int Version;
        public ResearchMode Mode = ResearchMode.Global;
        /// <summary>Receiver of points from unclaimed worlds (clients cannot work it out: they lack the player order).</summary>
        public string DefaultOwner = string.Empty;
        public List<Entry> Entries = new List<Entry>();
        public List<Progress> Points = new List<Progress>();

        public List<KeyValuePair<string, string>> Targets()
        {
            var list = new List<KeyValuePair<string, string>>();
            foreach (var e in Entries)
                if (e.TargetTechId.Length > 0)
                    list.Add(new KeyValuePair<string, string>(e.OwnerKey, e.TargetTechId));
            return list;
        }

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write(Version);
            writer.Write((int)Mode);
            writer.Write(DefaultOwner ?? string.Empty);
            int entries = Math.Min(Entries.Count, MaxEntries);
            writer.Write(entries);
            for (int i = 0; i < entries; i++)
            {
                writer.Write(Entries[i].OwnerKey ?? string.Empty);
                writer.Write(UniverseInfo.Clip(Entries[i].OwnerName));
                writer.Write(Entries[i].TargetTechId ?? string.Empty);
            }
            int points = Math.Min(Points.Count, MaxProgress);
            writer.Write(points);
            for (int i = 0; i < points; i++)
            {
                writer.Write(Points[i].TechId ?? string.Empty);
                writer.Write(Points[i].TypeId ?? string.Empty);
                writer.Write(Points[i].Points);
            }
        }

        /// <summary>Throws <see cref="InvalidDataException"/> on a malformed block.</summary>
        public static PlayerResearchSnapshot Read(BinaryReader reader)
        {
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"research snapshot format {version}, expected {FormatVersion}");
            var s = new PlayerResearchSnapshot();
            s.Version = reader.ReadInt32();
            int mode = reader.ReadInt32();
            s.Mode = mode == (int)ResearchMode.PerPlayer ? ResearchMode.PerPlayer : ResearchMode.Global;
            s.DefaultOwner = PlayerResearchModel.TryOwner(reader.ReadString(), out string def) ? def : ResearchRouting.Unowned;
            int entries = reader.ReadInt32();
            if (entries < 0 || entries > MaxEntries)
                throw new InvalidDataException($"research snapshot lists {entries} owners (max {MaxEntries})");
            for (int i = 0; i < entries; i++)
            {
                string owner = reader.ReadString();
                string name = UniverseInfo.Clip(reader.ReadString());
                string target = reader.ReadString();
                if (PlayerResearchModel.TryOwner(owner, out string key))
                    s.Entries.Add(new Entry { OwnerKey = key, OwnerName = name, TargetTechId = target ?? string.Empty });
            }
            int points = reader.ReadInt32();
            if (points < 0 || points > MaxProgress)
                throw new InvalidDataException($"research snapshot lists {points} progress values (max {MaxProgress})");
            for (int i = 0; i < points; i++)
            {
                var p = new Progress { TechId = reader.ReadString(), TypeId = reader.ReadString(), Points = reader.ReadSingle() };
                if (p.TechId.Length > 0 && p.TypeId.Length > 0 && !float.IsNaN(p.Points) && !float.IsInfinity(p.Points))
                    s.Points.Add(p);
            }
            return s;
        }
    }
}
