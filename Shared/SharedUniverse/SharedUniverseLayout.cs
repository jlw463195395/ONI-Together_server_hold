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

        public static bool IsSharedUniverseCluster(string? clusterId)
        {
            return clusterId != null && string.Equals(Normalize(clusterId), ClusterId, StringComparison.OrdinalIgnoreCase);
        }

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
