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

        /// <summary>DLC ids the cluster requires (homes come from Spaced Out, Frosty, Prehistoric and Aquatic).</summary>
        public static readonly IReadOnlyList<string> RequiredDlcIds = new[] { "EXPANSION1_ID", "DLC2_ID", "DLC4_ID", "DLC5_ID" };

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
}
