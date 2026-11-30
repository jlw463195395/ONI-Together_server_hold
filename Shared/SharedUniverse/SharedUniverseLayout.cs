using System;
using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Constants for the mod's own cluster layout "ONI Together Shared Universe" (pure).
    /// The YAML ships in <c>ONI_Together/ModAssets/worldgen/clusters/</c>; core tests check the two stay in sync.
    /// </summary>
    public static class SharedUniverseLayout
    {
        public const string ClusterFileName = "OniTogetherSharedUniverse";

        /// <summary>
        /// Key ONI gives a cluster file from a mod's top-level <c>worldgen/clusters</c> folder:
        /// <c>ClusterLayout.GetName(path, "")</c> = "clusters/" + file name without extension (base-game scope, no "::" prefix).
        /// </summary>
        public const string ClusterId = "clusters/" + ClusterFileName;

        /// <summary>2: shared worlds Klei leaves unused replaced (OilyMoonlet failed worldgen on every seed); homes unchanged.</summary>
        public const int LayoutVersion = 2;

        /// <summary>
        /// World files the game ships but no vanilla cluster uses ("# unused" in U60-764961); their worldgen is untested
        /// (OilyMoonlet's guaranteed oil geysers never fit), so the layout must not place them. Checked by core tests.
        /// </summary>
        public static readonly IReadOnlyList<string> UnusedVanillaWorlds = new[]
        {
            "expansion1::worlds/OilyMoonlet",
            "expansion1::worlds/SmallRadioactiveLandingSite",
        };

        /// <summary>STRINGS keys used by the YAML's name/description (registered at Db.Initialize).</summary>
        public const string NameStringKey = "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE.NAME";
        public const string DescriptionStringKey = "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE.DESCRIPTION";

        /// <summary>Six homes plus ten shared worlds.</summary>
        public const int WorldPlacementCount = 16;

        /// <summary>Shared (unclaimable) worlds of every variant.</summary>
        public const int SharedWorldCount = 10;

        /// <summary>Homes of the default layout (<see cref="ClusterId"/>, the one every save before the variants used).</summary>
        public const int DefaultHomeCount = 6;

        /// <summary>
        /// Home counts with a shipped cluster file (<c>tools/worldgen/gen_shared_universe_layouts.py</c> writes them all):
        /// the first N of <see cref="HomeWorlds"/>. The plan allows up to 8; 7 and 8 need two more starting moonlets whose
        /// world files have not been checked on a machine with the game's worldgen files yet.
        /// </summary>
        public static readonly IReadOnlyList<int> SupportedHomeCounts = new[] { 2, 3, 4, 5, 6 };

        public const int MinHomeCount = 2;
        public const int MaxHomeCount = 6;

        public static bool IsSupportedHomeCount(int homes) => homes >= MinHomeCount && homes <= MaxHomeCount;

        /// <summary>Cluster file name of a variant: the default for six homes, <c>OniTogetherSharedUniverseH{N}</c> otherwise.</summary>
        public static string ClusterFileNameFor(int homes)
        {
            if (!IsSupportedHomeCount(homes))
                throw new ArgumentOutOfRangeException(nameof(homes), homes, $"supported: {MinHomeCount}-{MaxHomeCount}");
            return homes == DefaultHomeCount ? ClusterFileName : ClusterFileName + "H" + homes.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        public static string ClusterIdFor(int homes) => "clusters/" + ClusterFileNameFor(homes);

        /// <summary>Home count of a shared-universe cluster id (any variant), or 0 for other clusters.</summary>
        public static int HomeCountOf(string? clusterId)
        {
            if (clusterId == null)
                return 0;
            string id = Normalize(clusterId);
            foreach (int homes in SupportedHomeCounts)
                if (string.Equals(id, ClusterIdFor(homes), StringComparison.OrdinalIgnoreCase))
                    return homes;
            return 0;
        }

        /// <summary>The homes of a variant, in placement order (the first is the start world).</summary>
        public static IReadOnlyList<string> HomeWorldsFor(int homes)
        {
            ClusterFileNameFor(homes); // range check
            var list = new List<string>(homes);
            for (int i = 0; i < homes; i++)
                list.Add(HomeWorlds[i]);
            return list;
        }

        public static int WorldPlacementCountFor(int homes) => HomeWorldsFor(homes).Count + SharedWorldCount;

        /// <summary>DLC a home world comes from, by its worldgen prefix.</summary>
        public static string DlcIdOfWorld(string worldName)
        {
            string name = Normalize(worldName ?? string.Empty);
            if (name.StartsWith("dlc2::", StringComparison.OrdinalIgnoreCase)) return "DLC2_ID";
            if (name.StartsWith("dlc4::", StringComparison.OrdinalIgnoreCase)) return "DLC4_ID";
            if (name.StartsWith("dlc5::", StringComparison.OrdinalIgnoreCase)) return "DLC5_ID";
            return "EXPANSION1_ID";
        }

        /// <summary>
        /// DLC a variant needs: Spaced Out for the moonlets and every shared world, plus the pack of each home it includes
        /// (two or three homes run with Spaced Out alone). Same order as <see cref="RequiredDlcIds"/>.
        /// </summary>
        public static IReadOnlyList<string> RequiredDlcIdsFor(int homes)
        {
            var needed = new HashSet<string>(StringComparer.Ordinal) { "EXPANSION1_ID" };
            foreach (string home in HomeWorldsFor(homes))
                needed.Add(DlcIdOfWorld(home));
            var ordered = new List<string>();
            foreach (string dlc in RequiredDlcIds)
                if (needed.Contains(dlc))
                    ordered.Add(dlc);
            return ordered;
        }

        /// <summary>Name / description keys of a variant (the default keeps its original keys).</summary>
        public static string NameStringKeyFor(int homes) => homes == DefaultHomeCount ? NameStringKey : $"STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_H{homes}.NAME";

        public static string DescriptionStringKeyFor(int homes) => homes == DefaultHomeCount ? DescriptionStringKey : $"STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_H{homes}.DESCRIPTION";

        /// <summary>The six claimable homes, in placement order; the first is the cluster's start world.</summary>
        public static readonly IReadOnlyList<string> HomeWorlds = new[]
        {
            "expansion1::worlds/TerraMoonlet",
            "expansion1::worlds/ForestMoonlet",
            "expansion1::worlds/SwampMoonlet",
            "dlc4::worlds/PrehistoricSpacedOutAsteroid",
            "dlc5::worlds/AquaticSpacedOutAsteroid",
            "dlc2::worlds/CeresSpacedOutAsteroid",
        };

        /// <summary>Biome and difficulty of each home (plan §2.5), same order as <see cref="HomeWorlds"/>; shown by the home picker.</summary>
        public static readonly IReadOnlyList<HomeWorldProfile> HomeProfiles = new[]
        {
            new HomeWorldProfile("expansion1::worlds/TerraMoonlet", HomeBiome.Terra, HomeDifficulty.Easy),
            new HomeWorldProfile("expansion1::worlds/ForestMoonlet", HomeBiome.Forest, HomeDifficulty.Easy),
            new HomeWorldProfile("expansion1::worlds/SwampMoonlet", HomeBiome.Swamp, HomeDifficulty.Medium),
            new HomeWorldProfile("dlc4::worlds/PrehistoricSpacedOutAsteroid", HomeBiome.Prehistoric, HomeDifficulty.Medium),
            new HomeWorldProfile("dlc5::worlds/AquaticSpacedOutAsteroid", HomeBiome.Aquatic, HomeDifficulty.Medium),
            new HomeWorldProfile("dlc2::worlds/CeresSpacedOutAsteroid", HomeBiome.Frozen, HomeDifficulty.Hard),
        };

        /// <summary>DLC ids the cluster requires (homes come from Spaced Out, Frosty, Prehistoric and Aquatic).</summary>
        public static readonly IReadOnlyList<string> RequiredDlcIds = new[] { "EXPANSION1_ID", "DLC2_ID", "DLC4_ID", "DLC5_ID" };

        /// <summary>The profile of a home by its <c>WorldContainer.worldName</c>; an unknown biome and difficulty for other worlds.</summary>
        public static HomeWorldProfile FindHomeProfile(string? worldName)
        {
            if (!string.IsNullOrWhiteSpace(worldName))
            {
                string name = Normalize(worldName!);
                foreach (var profile in HomeProfiles)
                    if (string.Equals(name, profile.WorldName, StringComparison.OrdinalIgnoreCase))
                        return profile;
            }
            return new HomeWorldProfile(worldName ?? string.Empty, HomeBiome.Unknown, HomeDifficulty.Unknown);
        }

        /// <summary>Any variant (<see cref="SupportedHomeCounts"/>) of the shared-universe cluster.</summary>
        public static bool IsSharedUniverseCluster(string? clusterId) => HomeCountOf(clusterId) > 0;

        /// <summary>Matches a <c>WorldContainer.worldName</c> (the worldgen file path, e.g. "expansion1::worlds/TerraMoonlet").</summary>
        public static bool IsHomeWorld(string? worldName)
        {
            if (string.IsNullOrWhiteSpace(worldName))
                return false;
            string name = Normalize(worldName!);
            foreach (string home in HomeWorlds)
                if (string.Equals(name, home, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        /// <summary>World ids (ascending) whose worldgen names are homes; rocket interiors must be filtered by the caller.</summary>
        public static List<int> SelectClaimableWorlds(IEnumerable<KeyValuePair<int, string>> worldNamesById)
        {
            var ids = new SortedSet<int>();
            if (worldNamesById != null)
                foreach (var world in worldNamesById)
                    if (world.Key >= 0 && IsHomeWorld(world.Value))
                        ids.Add(world.Key);
            return new List<int>(ids);
        }

        private static string Normalize(string path) => path.Trim().Replace('\\', '/');
    }

    public enum HomeBiome : byte
    {
        Unknown = 0,
        Terra,
        Forest,
        Swamp,
        Prehistoric,
        Aquatic,
        /// <summary>Ceres (Frosty Planet Pack).</summary>
        Frozen,
    }

    public enum HomeDifficulty : byte
    {
        Unknown = 0,
        Easy,
        Medium,
        Hard,
    }

    public readonly struct HomeWorldProfile
    {
        public HomeWorldProfile(string worldName, HomeBiome biome, HomeDifficulty difficulty)
        {
            WorldName = worldName ?? string.Empty;
            Biome = biome;
            Difficulty = difficulty;
        }

        public string WorldName { get; }
        public HomeBiome Biome { get; }
        public HomeDifficulty Difficulty { get; }
    }
}
