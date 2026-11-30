#!/usr/bin/env python3
"""Writes the shared-universe cluster files (2-6 claimable homes) for ONI Together.

    python3 -I tools/worldgen/gen_shared_universe_layouts.py          # write ONI_Together/ModAssets/worldgen/clusters/*.yaml
    python3 -I tools/worldgen/gen_shared_universe_layouts.py --check  # exit 1 if a file differs from what would be written

Variant N uses the first N homes of HOMES (same order as Shared/SharedUniverse/SharedUniverseLayout.HomeWorlds) and the
same ten shared worlds and POIs; only the biome ore fields follow the homes. Six homes is the original file
(clusters/OniTogetherSharedUniverse, which every earlier save uses); the others are OniTogetherSharedUniverseH<N>.
The plan allows 7-8 homes: add two more starting moonlets to HOMES once their world files are checked on a machine
with the game's worldgen folder, then raise SharedUniverseLayout.MaxHomeCount / SupportedHomeCounts.
Only game ids are written; no game file content.
"""
import os
import sys

# (world, DLC id, biome ore-field POI); order = SharedUniverseLayout.HomeWorlds.
HOMES = [
    ("expansion1::worlds/TerraMoonlet", "EXPANSION1_ID", "HarvestableSpacePOI_SandyOreField"),
    ("expansion1::worlds/ForestMoonlet", "EXPANSION1_ID", "HarvestableSpacePOI_ForestyOreField"),
    ("expansion1::worlds/SwampMoonlet", "EXPANSION1_ID", "HarvestableSpacePOI_SwampyOreField"),
    ("dlc4::worlds/PrehistoricSpacedOutAsteroid", "DLC4_ID", "HarvestableSpacePOI_DLC4PrehistoricOreField"),
    ("dlc5::worlds/AquaticSpacedOutAsteroid", "DLC5_ID", "HarvestableSpacePOI_DLC5AquaticOreField"),
    ("dlc2::worlds/CeresSpacedOutAsteroid", "DLC2_ID", "HarvestableSpacePOI_DLC2CeresOreField"),
]
DLC_ORDER = ["EXPANSION1_ID", "DLC2_ID", "DLC4_ID", "DLC5_ID"]  # SharedUniverseLayout.RequiredDlcIds
DEFAULT_HOMES = 6
COUNTS = [2, 3, 4, 5, 6]  # SharedUniverseLayout.SupportedHomeCounts
WORDS = {2: "Two", 3: "Three", 4: "Four", 5: "Five", 6: "Six"}
BASE = "OniTogetherSharedUniverse"

SHARED = """# --- Shared worlds between the homes (early/mid rockets) ---------------------------------------
- world: expansion1::worlds/IdealLandingSite # first rocket destination
  buffer: 2
  allowedRings:
    min: 6
    max: 7
- world: expansion1::worlds/MetalHeavyLandingSite # metal-rich
  buffer: 2
  allowedRings:
    min: 6
    max: 8
- world: expansion1::worlds/WarpOilySwamp # oil (vanilla: the Terra cluster's warp world, other end of its teleporters)
  buffer: 2
  allowedRings:
    min: 6
    max: 8
- world: expansion1::worlds/MarshyMoonlet # isoresin
  buffer: 2
  allowedRings:
    min: 6
    max: 9
- world: expansion1::worlds/WaterMoonlet # water, graphite
  buffer: 2
  allowedRings:
    min: 7
    max: 9
- world: expansion1::worlds/MooMoonlet # gassy moos
  buffer: 2
  allowedRings:
    min: 7
    max: 9
- world: expansion1::worlds/SwampyLandingSite # uranium (radioactive biome), metal; the Forest cluster's rocket world
  buffer: 2
  allowedRings:
    min: 8
    max: 10
# --- Outer worlds (late rockets) ---------------------------------------------------------------
- world: expansion1::worlds/TundraMoonlet # ice; its own rules hold the temporal tear opener
  buffer: 3
  allowedRings:
    min: 9
    max: 11
- world: expansion1::worlds/RegolithMoonlet # regolith, meteors
  buffer: 3
  allowedRings:
    min: 9
    max: 12
- world: expansion1::worlds/NiobiumMoonlet # rarest metal, farthest out
  buffer: 3
  allowedRings:
    min: 11
    max: 13

# POIs keep 3 free hexes around each other; one that finds no room is skipped with a warning
# unless `guarantee` is set (then only worlds and their 2-hex surroundings are avoided).
poiPlacements:
- pois:
    - TemporalTear
  numToSpawn: 1
  avoidClumping: false
  guarantee: true
  allowedRings:
    min: 11
    max: 13
"""

OUTER_POIS = """- pois:
    - HarvestableSpacePOI_OrganicMassField
  numToSpawn: 3
  canSpawnDuplicates: true
  allowedRings:
    min: 3
    max: 8
- pois:
    - HarvestableSpacePOI_RockyAsteroidField
    - HarvestableSpacePOI_InterstellarIceField
    - HarvestableSpacePOI_InterstellarOcean
    - HarvestableSpacePOI_CarbonAsteroidField
    - HarvestableSpacePOI_MetallicAsteroidField
    - HarvestableSpacePOI_SatelliteField
    - HarvestableSpacePOI_IceAsteroidField
    - HarvestableSpacePOI_OxidizedAsteroidField
    - HarvestableSpacePOI_SaltyAsteroidField
    - HarvestableSpacePOI_OxygenRichAsteroidField
  numToSpawn: 8
  canSpawnDuplicates: true
  allowedRings:
    min: 6
    max: 10
- pois:
    - HarvestableSpacePOI_GildedAsteroidField
    - HarvestableSpacePOI_GlimmeringAsteroidField
    - HarvestableSpacePOI_HeliumCloud
    - HarvestableSpacePOI_OilyAsteroidField
    - HarvestableSpacePOI_FrozenOreField
    - HarvestableSpacePOI_GasGiantCloud
    - HarvestableSpacePOI_ChlorineCloud
    - HarvestableSpacePOI_RadioactiveGasCloud
    - HarvestableSpacePOI_RadioactiveAsteroidField
  numToSpawn: 9
  allowedRings:
    min: 9
    max: 13
- pois:
    - ArtifactSpacePOI_GravitasSpaceStation1
    - ArtifactSpacePOI_GravitasSpaceStation4
    - ArtifactSpacePOI_GravitasSpaceStation6
  numToSpawn: 2
  avoidClumping: true
  allowedRings:
    min: 3
    max: 7
- pois:
    - ArtifactSpacePOI_GravitasSpaceStation2
    - ArtifactSpacePOI_GravitasSpaceStation3
    - ArtifactSpacePOI_GravitasSpaceStation5
    - ArtifactSpacePOI_GravitasSpaceStation7
    - ArtifactSpacePOI_GravitasSpaceStation8
  numToSpawn: 4
  avoidClumping: true
  allowedRings:
    min: 7
    max: 13
- pois:
    - ArtifactSpacePOI_RussellsTeapot
  numToSpawn: 1
  avoidClumping: true
  allowedRings:
    min: 11
    max: 13
"""


def file_name(n):
    return BASE if n == DEFAULT_HOMES else f"{BASE}H{n}"


def key(n):
    return "ONITOGETHER_SHAREDUNIVERSE" if n == DEFAULT_HOMES else f"ONITOGETHER_SHAREDUNIVERSE_H{n}"


def render(n):
    homes = HOMES[:n]
    dlcs = [d for d in DLC_ORDER if d == "EXPANSION1_ID" or any(h[1] == d for h in homes)]
    title = "" if n == DEFAULT_HOMES else f", {n} homes"
    out = []
    out.append(f"# ONI Together Shared Universe{title} (layout v2; v1 from m4/foundations) - authored for the ONI Together mod.")
    out.append("# Generated by tools/worldgen/gen_shared_universe_layouts.py (2-6 home variants): edit the script, not this file.")
    out.append(f"# {WORDS[n]} claimable starting moonlets (one per player) around a shared starmap of resource worlds.")
    out.append("# Worlds and POIs are referenced by their game ids only; no game file content is copied here.")
    out.append("#")
    out.append("# Loaded from the mod's top-level worldgen/ folder (KMod layers it over StreamingAssets), so the")
    out.append(f"# cluster id is \"clusters/{file_name(n)}\". Keep the home list and order in sync with")
    out.append("# Shared/SharedUniverse/SharedUniverseLayout.cs; tests/ONI_Together.Core.Tests checks both.")
    out.append("#")
    out.append("# Placement notes (ProcGenGame.Cluster.AssignClusterLocations, U60-764961):")
    out.append("# - worlds are placed in file order on a random free hex of allowedRings, keeping `buffer` hexes")
    out.append("#   to every placed world (falls back to buffer 2, fails worldgen only if that fails too);")
    out.append("# - startWorldIndex picks the start world, which ONI centres at ring 0;")
    out.append("# - every world with a startingBaseTemplate gets that template stamped by worldgen, start world or not.")
    out.append("# Layout v2 (2026-11-30, first runs on 188): only worlds some vanilla cluster uses. v1 had OilyMoonlet and")
    out.append("# SmallRadioactiveLandingSite, which the game files mark \"# unused\"; OilyMoonlet failed worldgen on every seed it")
    out.append("# was reached with (\"Guaranteed placement failure ... poi/oil/small_oilpockets_geyser_*\").")
    out.append(f"name: STRINGS.CLUSTER_NAMES.{key(n)}.NAME")
    out.append(f"description: STRINGS.CLUSTER_NAMES.{key(n)}.DESCRIPTION")
    out.append(f"requiredDlcIds: [{', '.join(dlcs)}]")
    out.append("coordinatePrefix: ONITSU-C" if n == DEFAULT_HOMES else f"coordinatePrefix: ONITSU{n}-C")
    out.append(f"menuOrder: {84 + n}")
    out.append("clusterCategory: SpacedOutStyle")
    out.append("difficulty: 3")
    out.append("")
    out.append("startWorldIndex: 0")
    out.append("numRings: 14")
    out.append("worldPlacements:")
    out.append("# --- Claimable homes (160x274 moonlets) ------------------------------------------------------")
    out.append("# Home 1 is the start world: vanilla starting base and starting duplicants.")
    for i, (world, _dlc, _poi) in enumerate(homes):
        if i == 1:
            if n == 2:
                out.append("# Home 2 sits on rings 4-5 (the centre's buffer keeps ring 3 free).")
            else:
                out.append(f"# Homes 2-{n} sit on rings 4-5 (the centre's buffer keeps ring 3 free), 4+ hexes apart.")
        out.append(f"- world: {world}")
        out.append("  locationType: StartWorld" if i == 0 else "  locationType: InnerCluster")
        out.append("  buffer: 3")
        out.append("  allowedRings:")
        out.append("    min: 0" if i == 0 else "    min: 3")
        out.append("    max: 0" if i == 0 else "    max: 5")
    text = "\n".join(out) + "\n" + SHARED
    ore = ["# One ore field matching each home's biome, near the homes.", "- pois:"]
    ore += [f"    - {poi}" for (_w, _d, poi) in homes]
    ore += [f"  numToSpawn: {n}", "  allowedRings:", "    min: 3", "    max: 7"]
    return text + "\n".join(ore) + "\n" + OUTER_POIS


def main():
    check = "--check" in sys.argv[1:]
    root = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
    folder = os.path.join(root, "ONI_Together", "ModAssets", "worldgen", "clusters")
    stale = []
    for n in COUNTS:
        path = os.path.join(folder, file_name(n) + ".yaml")
        text = render(n)
        old = None
        if os.path.exists(path):
            with open(path, "r", encoding="utf-8", newline="") as f:
                old = f.read()
        if old != text:
            stale.append(os.path.basename(path))
            if not check:
                with open(path, "w", encoding="utf-8", newline="\n") as f:
                    f.write(text)
    if check:
        print("layouts up to date" if not stale else "stale: " + ", ".join(stale))
        return 1 if stale else 0
    print("wrote " + (", ".join(stale) if stale else "nothing (up to date)"))
    return 0


if __name__ == "__main__":
    sys.exit(main())
