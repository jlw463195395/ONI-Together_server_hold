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

        // ---- Scale (Standard 16 / Medium 24 Classic / Large 32) x Start Style presets --------------

        public const int Medium24HomeCount = 8;
        public const int Medium24SharedWorldCount = 16;
        public const int Medium24WorldPlacementCount = Medium24HomeCount + Medium24SharedWorldCount;
        public const string Medium24ClassicClusterFileName = ClusterFileName + "24Classic";
        public const string Medium24ClassicClusterId = "clusters/" + Medium24ClassicClusterFileName;

        public const int LargeHomeCount = 12;
        public const int LargeSharedWorldCount = 20;
        public const int LargeWorldPlacementCount = LargeHomeCount + LargeSharedWorldCount;

        public static readonly IReadOnlyList<(UniverseScale Scale, UniverseStartStyle Style)> AllPresets = new[]
        {
            (UniverseScale.Standard, UniverseStartStyle.Moonlet),
            (UniverseScale.Standard, UniverseStartStyle.Classic),
            (UniverseScale.Standard, UniverseStartStyle.Mixed),
            (UniverseScale.Medium24, UniverseStartStyle.Classic),
            (UniverseScale.Large, UniverseStartStyle.Moonlet),
            (UniverseScale.Large, UniverseStartStyle.Classic),
            (UniverseScale.Large, UniverseStartStyle.Mixed),
        };

        private static readonly Dictionary<string, int> _homeCountsByClusterId = BuildHomeCountsLookup();

        private static Dictionary<string, int> BuildHomeCountsLookup()
        {
            var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (int homes in SupportedHomeCounts)
                map[ClusterIdFor(homes)] = homes;
            foreach (var preset in AllPresets)
                map[ClusterIdFor(preset.Scale, preset.Style)] = HomeCountFor(preset.Scale);
            return map;
        }

        /// <summary>Home count of a shared-universe cluster id (any variant or preset), or 0 for other clusters.</summary>
        public static int HomeCountOf(string? clusterId)
        {
            if (string.IsNullOrEmpty(clusterId))
                return 0;
            if (_homeCountsByClusterId.TryGetValue(clusterId!, out int direct))
                return direct;
            string id = Normalize(clusterId!);
            return _homeCountsByClusterId.TryGetValue(id, out int normalized) ? normalized : 0;
        }

        public static int HomeCountFor(UniverseScale scale) =>
            scale == UniverseScale.Large ? LargeHomeCount : (scale == UniverseScale.Medium24 ? Medium24HomeCount : DefaultHomeCount);
        public static int SharedWorldCountFor(UniverseScale scale) =>
            scale == UniverseScale.Large ? LargeSharedWorldCount : (scale == UniverseScale.Medium24 ? Medium24SharedWorldCount : SharedWorldCount);
        public static int WorldPlacementCountFor(UniverseScale scale) => HomeCountFor(scale) + SharedWorldCountFor(scale);

        public static string ClusterFileNameFor(UniverseScale scale, UniverseStartStyle style)
        {
            if (scale == UniverseScale.Medium24)
                return Medium24ClassicClusterFileName;
            if (scale == UniverseScale.Standard)
            {
                if (style == UniverseStartStyle.Classic) return ClusterFileName + "Classic";
                if (style == UniverseStartStyle.Mixed) return ClusterFileName + "Mixed";
                return ClusterFileName;
            }
            if (style == UniverseStartStyle.Classic) return ClusterFileName + "LargeClassic";
            if (style == UniverseStartStyle.Mixed) return ClusterFileName + "LargeMixed";
            return ClusterFileName + "Large";
        }

        public static string ClusterIdFor(UniverseScale scale, UniverseStartStyle style) => "clusters/" + ClusterFileNameFor(scale, style);

        public static string NameStringKeyFor(UniverseScale scale, UniverseStartStyle style)
        {
            if (scale == UniverseScale.Medium24)
                return "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_24_CLASSIC.NAME";
            if (scale == UniverseScale.Standard)
            {
                if (style == UniverseStartStyle.Classic) return "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_CLASSIC.NAME";
                if (style == UniverseStartStyle.Mixed) return "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_MIXED.NAME";
                return NameStringKey;
            }
            if (style == UniverseStartStyle.Classic) return "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_LARGE_CLASSIC.NAME";
            if (style == UniverseStartStyle.Mixed) return "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_LARGE_MIXED.NAME";
            return "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_LARGE.NAME";
        }

        public static string DescriptionStringKeyFor(UniverseScale scale, UniverseStartStyle style)
        {
            if (scale == UniverseScale.Medium24)
                return "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_24_CLASSIC.DESCRIPTION";
            if (scale == UniverseScale.Standard)
            {
                if (style == UniverseStartStyle.Classic) return "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_CLASSIC.DESCRIPTION";
                if (style == UniverseStartStyle.Mixed) return "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_MIXED.DESCRIPTION";
                return DescriptionStringKey;
            }
            if (style == UniverseStartStyle.Classic) return "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_LARGE_CLASSIC.DESCRIPTION";
            if (style == UniverseStartStyle.Mixed) return "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_LARGE_MIXED.DESCRIPTION";
            return "STRINGS.CLUSTER_NAMES.ONITOGETHER_SHAREDUNIVERSE_LARGE.DESCRIPTION";
        }

        public static bool TryParsePreset(string? clusterId, out UniverseScale scale, out UniverseStartStyle style)
        {
            scale = UniverseScale.Standard;
            style = UniverseStartStyle.Moonlet;
            if (string.IsNullOrWhiteSpace(clusterId))
                return false;
            string id = Normalize(clusterId!);
            foreach (var preset in AllPresets)
            {
                if (string.Equals(id, ClusterIdFor(preset.Scale, preset.Style), StringComparison.OrdinalIgnoreCase))
                {
                    scale = preset.Scale;
                    style = preset.Style;
                    return true;
                }
            }
            return false;
        }

        public static IReadOnlyList<string> HomeWorldsFor(UniverseScale scale, UniverseStartStyle style)
        {
            if (scale == UniverseScale.Medium24)
                return Medium24ClassicHomeWorlds;
            if (style == UniverseStartStyle.Classic)
                return scale == UniverseScale.Large ? LargeClassicHomeWorlds : ClassicHomeWorlds;
            if (style == UniverseStartStyle.Mixed)
                return scale == UniverseScale.Large ? LargeMixedHomeWorlds : StandardMixedHomeWorlds;
            return scale == UniverseScale.Large ? LargeMoonletHomeWorlds : HomeWorlds;
        }

        /// <summary>True when <paramref name="worldName"/> is one of the 12 Classic (240x380) home asteroids.</summary>
        public static bool IsClassicHomeWorld(string? worldName)
        {
            if (string.IsNullOrWhiteSpace(worldName))
                return false;
            string name = Normalize(worldName!);
            foreach (string w in LargeClassicHomeWorlds)
                if (string.Equals(name, w, StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        public static IReadOnlyList<string> RequiredDlcIdsFor(UniverseScale scale, UniverseStartStyle style)
        {
            var needed = new HashSet<string>(StringComparer.Ordinal) { "EXPANSION1_ID" };
            foreach (string home in HomeWorldsFor(scale, style))
                needed.Add(DlcIdOfWorld(home));
            if (scale == UniverseScale.Large || scale == UniverseScale.Medium24)
                needed.Add("DLC2_ID"); // MiniShatteredGeoAsteroid shared world
            var ordered = new List<string>();
            foreach (string dlc in RequiredDlcIds)
                if (needed.Contains(dlc))
                    ordered.Add(dlc);
            return ordered;
        }

        /// <summary>DLC required by any shared-universe preset or H2..H6 variant cluster id.</summary>
        public static IReadOnlyList<string> RequiredDlcIdsFor(string? clusterId)
        {
            if (TryParsePreset(clusterId, out var scale, out var style))
                return RequiredDlcIdsFor(scale, style);
            int homes = HomeCountOf(clusterId);
            if (IsSupportedHomeCount(homes))
                return RequiredDlcIdsFor(homes);
            return RequiredDlcIds;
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

        /// <summary>Twelve claimable Moonlet homes (Large + Moonlet preset); first six match <see cref="HomeWorlds"/>.</summary>
        public static readonly IReadOnlyList<string> LargeMoonletHomeWorlds = new[]
        {
            "expansion1::worlds/TerraMoonlet",
            "expansion1::worlds/ForestMoonlet",
            "expansion1::worlds/SwampMoonlet",
            "dlc4::worlds/PrehistoricSpacedOutAsteroid",
            "dlc5::worlds/AquaticSpacedOutAsteroid",
            "dlc2::worlds/CeresSpacedOutAsteroid",
            "expansion1::worlds/MiniMetallicSwampyStart",
            "expansion1::worlds/MiniBadlandsStart",
            "expansion1::worlds/MiniFlippedStart",
            "expansion1::worlds/MiniForestFrozenStart",
            "expansion1::worlds/MiniRadioactiveOceanStart",
            "dlc2::worlds/MiniShatteredStartAsteroid",
        };

        /// <summary>Six claimable Classic 240x380 homes (Standard + Classic preset).</summary>
        public static readonly IReadOnlyList<string> ClassicHomeWorlds = new[]
        {
            "expansion1::worlds/VanillaSandstoneDefault",
            "expansion1::worlds/VanillaForestDefault",
            "expansion1::worlds/VanillaSwampDefault",
            "dlc4::worlds/PrehistoricClassicAsteroid",
            "dlc5::worlds/AquaticClassicAsteroid",
            "dlc2::worlds/CeresClassicAsteroid",
        };

        /// <summary>Eight claimable Classic 240x380 homes (Medium24 + Classic preset).</summary>
        public static readonly IReadOnlyList<string> Medium24ClassicHomeWorlds = new[]
        {
            "expansion1::worlds/VanillaSandstoneDefault",
            "expansion1::worlds/VanillaForestDefault",
            "expansion1::worlds/VanillaSwampDefault",
            "dlc4::worlds/PrehistoricClassicAsteroid",
            "dlc5::worlds/AquaticClassicAsteroid",
            "dlc2::worlds/CeresClassicAsteroid",
            "expansion1::worlds/VanillaArboria",
            "expansion1::worlds/VanillaAridio",
        };

        /// <summary>Twelve claimable Classic 240x380 homes (Large + Classic preset).</summary>
        public static readonly IReadOnlyList<string> LargeClassicHomeWorlds = new[]
        {
            "expansion1::worlds/VanillaSandstoneDefault",
            "expansion1::worlds/VanillaForestDefault",
            "expansion1::worlds/VanillaSwampDefault",
            "dlc4::worlds/PrehistoricClassicAsteroid",
            "dlc5::worlds/AquaticClassicAsteroid",
            "dlc2::worlds/CeresClassicAsteroid",
            "expansion1::worlds/VanillaArboria",
            "expansion1::worlds/VanillaAridio",
            "expansion1::worlds/VanillaBadlands",
            "expansion1::worlds/VanillaOasis",
            "expansion1::worlds/VanillaOceania",
            "expansion1::worlds/VanillaVolcanic",
        };

        /// <summary>Six mixed homes (3 Classic 240x380 + 3 Moonlet 160x274) for Standard + Mixed.</summary>
        public static readonly IReadOnlyList<string> StandardMixedHomeWorlds = new[]
        {
            "expansion1::worlds/VanillaSandstoneDefault",
            "expansion1::worlds/VanillaForestDefault",
            "expansion1::worlds/SwampMoonlet",
            "dlc4::worlds/PrehistoricSpacedOutAsteroid",
            "dlc5::worlds/AquaticSpacedOutAsteroid",
            "dlc2::worlds/CeresClassicAsteroid",
        };

        /// <summary>Twelve mixed homes (6 Classic 240x380 + 6 Moonlet 160x274) for Large + Mixed.</summary>
        public static readonly IReadOnlyList<string> LargeMixedHomeWorlds = new[]
        {
            "expansion1::worlds/VanillaSandstoneDefault",
            "expansion1::worlds/VanillaForestDefault",
            "expansion1::worlds/VanillaSwampDefault",
            "dlc4::worlds/PrehistoricClassicAsteroid",
            "dlc5::worlds/AquaticClassicAsteroid",
            "dlc2::worlds/CeresClassicAsteroid",
            "expansion1::worlds/TerraMoonlet",
            "expansion1::worlds/ForestMoonlet",
            "expansion1::worlds/SwampMoonlet",
            "dlc4::worlds/PrehistoricSpacedOutAsteroid",
            "dlc5::worlds/AquaticSpacedOutAsteroid",
            "dlc2::worlds/CeresSpacedOutAsteroid",
        };

        /// <summary>Biome and difficulty of each standard Moonlet home, same order as <see cref="HomeWorlds"/>.</summary>
        public static readonly IReadOnlyList<HomeWorldProfile> HomeProfiles = new[]
        {
            new HomeWorldProfile("expansion1::worlds/TerraMoonlet", HomeBiome.Terra, HomeDifficulty.Easy),
            new HomeWorldProfile("expansion1::worlds/ForestMoonlet", HomeBiome.Forest, HomeDifficulty.Easy),
            new HomeWorldProfile("expansion1::worlds/SwampMoonlet", HomeBiome.Swamp, HomeDifficulty.Medium),
            new HomeWorldProfile("dlc4::worlds/PrehistoricSpacedOutAsteroid", HomeBiome.Prehistoric, HomeDifficulty.Medium),
            new HomeWorldProfile("dlc5::worlds/AquaticSpacedOutAsteroid", HomeBiome.Aquatic, HomeDifficulty.Medium),
            new HomeWorldProfile("dlc2::worlds/CeresSpacedOutAsteroid", HomeBiome.Frozen, HomeDifficulty.Hard),
        };

        /// <summary>Profiles for all 24 claimable home worlds across Moonlet, Classic, Standard and Large presets.</summary>
        public static readonly IReadOnlyList<HomeWorldProfile> AllHomeProfiles = new[]
        {
            new HomeWorldProfile("expansion1::worlds/TerraMoonlet", HomeBiome.Terra, HomeDifficulty.Easy),
            new HomeWorldProfile("expansion1::worlds/ForestMoonlet", HomeBiome.Forest, HomeDifficulty.Easy),
            new HomeWorldProfile("expansion1::worlds/SwampMoonlet", HomeBiome.Swamp, HomeDifficulty.Medium),
            new HomeWorldProfile("dlc4::worlds/PrehistoricSpacedOutAsteroid", HomeBiome.Prehistoric, HomeDifficulty.Medium),
            new HomeWorldProfile("dlc5::worlds/AquaticSpacedOutAsteroid", HomeBiome.Aquatic, HomeDifficulty.Medium),
            new HomeWorldProfile("dlc2::worlds/CeresSpacedOutAsteroid", HomeBiome.Frozen, HomeDifficulty.Hard),
            new HomeWorldProfile("expansion1::worlds/MiniMetallicSwampyStart", HomeBiome.MetallicSwamp, HomeDifficulty.Medium),
            new HomeWorldProfile("expansion1::worlds/MiniBadlandsStart", HomeBiome.Badlands, HomeDifficulty.Medium),
            new HomeWorldProfile("expansion1::worlds/MiniFlippedStart", HomeBiome.Flipped, HomeDifficulty.Hard),
            new HomeWorldProfile("expansion1::worlds/MiniForestFrozenStart", HomeBiome.Forest, HomeDifficulty.Medium),
            new HomeWorldProfile("expansion1::worlds/MiniRadioactiveOceanStart", HomeBiome.RadioactiveOcean, HomeDifficulty.Hard),
            new HomeWorldProfile("dlc2::worlds/MiniShatteredStartAsteroid", HomeBiome.Shattered, HomeDifficulty.Hard),
            new HomeWorldProfile("expansion1::worlds/VanillaSandstoneDefault", HomeBiome.Terra, HomeDifficulty.Easy),
            new HomeWorldProfile("expansion1::worlds/VanillaForestDefault", HomeBiome.Forest, HomeDifficulty.Easy),
            new HomeWorldProfile("expansion1::worlds/VanillaSwampDefault", HomeBiome.Swamp, HomeDifficulty.Medium),
            new HomeWorldProfile("dlc4::worlds/PrehistoricClassicAsteroid", HomeBiome.Prehistoric, HomeDifficulty.Medium),
            new HomeWorldProfile("dlc5::worlds/AquaticClassicAsteroid", HomeBiome.Aquatic, HomeDifficulty.Medium),
            new HomeWorldProfile("dlc2::worlds/CeresClassicAsteroid", HomeBiome.Frozen, HomeDifficulty.Hard),
            new HomeWorldProfile("expansion1::worlds/VanillaArboria", HomeBiome.Arboria, HomeDifficulty.Medium),
            new HomeWorldProfile("expansion1::worlds/VanillaAridio", HomeBiome.Aridio, HomeDifficulty.Hard),
            new HomeWorldProfile("expansion1::worlds/VanillaBadlands", HomeBiome.Badlands, HomeDifficulty.Medium),
            new HomeWorldProfile("expansion1::worlds/VanillaOasis", HomeBiome.Oasis, HomeDifficulty.Hard),
            new HomeWorldProfile("expansion1::worlds/VanillaOceania", HomeBiome.Oceania, HomeDifficulty.Easy),
            new HomeWorldProfile("expansion1::worlds/VanillaVolcanic", HomeBiome.Volcanic, HomeDifficulty.Hard),
        };

        /// <summary>DLC ids the cluster requires (homes come from Spaced Out, Frosty, Prehistoric and Aquatic).</summary>
        public static readonly IReadOnlyList<string> RequiredDlcIds = new[] { "EXPANSION1_ID", "DLC2_ID", "DLC4_ID", "DLC5_ID" };

        /// <summary>The profile of a home by its <c>WorldContainer.worldName</c>; an unknown biome and difficulty for other worlds.</summary>
        public static HomeWorldProfile FindHomeProfile(string? worldName)
        {
            if (!string.IsNullOrWhiteSpace(worldName))
            {
                string name = Normalize(worldName!);
                foreach (var profile in AllHomeProfiles)
                    if (string.Equals(name, profile.WorldName, StringComparison.OrdinalIgnoreCase))
                        return profile;
            }
            return new HomeWorldProfile(worldName ?? string.Empty, HomeBiome.Unknown, HomeDifficulty.Unknown);
        }

        /// <summary>Any variant (<see cref="SupportedHomeCounts"/>) or preset (<see cref="AllPresets"/>) of the shared-universe cluster.</summary>
        public static bool IsSharedUniverseCluster(string? clusterId) => HomeCountOf(clusterId) > 0;

        /// <summary>Matches any claimable home world across Moonlet/Classic and Standard/Large presets.</summary>
        public static bool IsHomeWorld(string? worldName)
        {
            if (string.IsNullOrWhiteSpace(worldName))
                return false;
            string name = Normalize(worldName!);
            foreach (var profile in AllHomeProfiles)
                if (string.Equals(name, profile.WorldName, StringComparison.OrdinalIgnoreCase))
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

    public enum UniverseScale : byte
    {
        Standard = 0,
        Large = 1,
        Medium24 = 2,
    }

    public enum UniverseStartStyle : byte
    {
        Moonlet = 0,
        Classic = 1,
        Mixed = 2,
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
        MetallicSwamp,
        Badlands,
        Flipped,
        RadioactiveOcean,
        Shattered,
        Arboria,
        Aridio,
        Oasis,
        Oceania,
        Volcanic,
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
