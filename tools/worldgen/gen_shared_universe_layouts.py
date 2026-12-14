#!/usr/bin/env python3
"""Writes the shared-universe cluster files for ONI Together.

    python3 -I tools/worldgen/gen_shared_universe_layouts.py          # write ONI_Together/ModAssets/worldgen/clusters/*.yaml
    python3 -I tools/worldgen/gen_shared_universe_layouts.py --check  # exit 1 if a file differs from what would be written

Shipped layouts:
- Legacy / standard moonlet 2-6 homes (OniTogetherSharedUniverse.yaml for 6 homes, OniTogetherSharedUniverseH2..H5.yaml
  for 2-5 homes, kept for existing saves and tests).
- Standard Classic (OniTogetherSharedUniverseClassic.yaml): 6 Classic 240x380 homes + 10 shared worlds = 16 worlds.
- 24-World Classic (OniTogetherSharedUniverse24Classic.yaml): 8 Classic 240x380 homes + 16 shared worlds = 24 worlds.
- Large Moonlet (OniTogetherSharedUniverseLarge.yaml): 12 Moonlet homes + 20 shared worlds = 32 worlds.
- Large Classic (OniTogetherSharedUniverseLargeClassic.yaml): 12 Classic 240x380 homes + 20 shared worlds = 32 worlds.

Only vanilla-used game world and POI ids are written; no game file content.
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

# Six additional Spaced Out / Frosty moonlet start worlds (128x153, all vanilla-used with startingBaseTemplate)
# used by the Large Moonlet preset (12 homes total).
EXTRA_MOONLET_HOMES = [
    ("expansion1::worlds/MiniMetallicSwampyStart", "EXPANSION1_ID", "HarvestableSpacePOI_SwampyOreField"),
    ("expansion1::worlds/MiniBadlandsStart", "EXPANSION1_ID", "HarvestableSpacePOI_SandyOreField"),
    ("expansion1::worlds/MiniFlippedStart", "EXPANSION1_ID", "HarvestableSpacePOI_SandyOreField"),
    ("expansion1::worlds/MiniForestFrozenStart", "EXPANSION1_ID", "HarvestableSpacePOI_ForestyOreField"),
    ("expansion1::worlds/MiniRadioactiveOceanStart", "EXPANSION1_ID", "HarvestableSpacePOI_ForestyOreField"),
    ("dlc2::worlds/MiniShatteredStartAsteroid", "DLC2_ID", "HarvestableSpacePOI_DLC2CeresOreField"),
]

# Six Classic 240x380 start worlds matching the six core themes (Standard Classic preset).
CLASSIC_HOMES = [
    ("expansion1::worlds/VanillaSandstoneDefault", "EXPANSION1_ID", "HarvestableSpacePOI_SandyOreField"),
    ("expansion1::worlds/VanillaForestDefault", "EXPANSION1_ID", "HarvestableSpacePOI_ForestyOreField"),
    ("expansion1::worlds/VanillaSwampDefault", "EXPANSION1_ID", "HarvestableSpacePOI_SwampyOreField"),
    ("dlc4::worlds/PrehistoricClassicAsteroid", "DLC4_ID", "HarvestableSpacePOI_DLC4PrehistoricOreField"),
    ("dlc5::worlds/AquaticClassicAsteroid", "DLC5_ID", "HarvestableSpacePOI_DLC5AquaticOreField"),
    ("dlc2::worlds/CeresClassicAsteroid", "DLC2_ID", "HarvestableSpacePOI_DLC2CeresOreField"),
]

# Six additional Classic 240x380 start worlds (all vanilla-used with startingBaseTemplate) for Large Classic (12 homes).
EXTRA_CLASSIC_HOMES = [
    ("expansion1::worlds/VanillaArboria", "EXPANSION1_ID", "HarvestableSpacePOI_ForestyOreField"),
    ("expansion1::worlds/VanillaAridio", "EXPANSION1_ID", "HarvestableSpacePOI_ForestyOreField"),
    ("expansion1::worlds/VanillaBadlands", "EXPANSION1_ID", "HarvestableSpacePOI_SandyOreField"),
    ("expansion1::worlds/VanillaOasis", "EXPANSION1_ID", "HarvestableSpacePOI_SandyOreField"),
    ("expansion1::worlds/VanillaOceania", "EXPANSION1_ID", "HarvestableSpacePOI_SandyOreField"),
    ("expansion1::worlds/VanillaVolcanic", "EXPANSION1_ID", "HarvestableSpacePOI_SandyOreField"),
]

# Standard Mixed (6 homes): 3 Classic 240x380 + 3 Spaced Out 160x274 moonlets (one per core theme).
STANDARD_MIXED_HOMES = [
    CLASSIC_HOMES[0],  # VanillaSandstoneDefault (Classic)
    CLASSIC_HOMES[1],  # VanillaForestDefault (Classic)
    HOMES[2],          # SwampMoonlet (Moonlet)
    HOMES[3],          # PrehistoricSpacedOutAsteroid (Moonlet)
    HOMES[4],          # AquaticSpacedOutAsteroid (Moonlet)
    CLASSIC_HOMES[5],  # CeresClassicAsteroid (Classic)
]

# Medium 24-World Classic (8 homes): 6 core Classic 240x380 themes + 2 extra Classic 240x380 homes.
MEDIUM24_CLASSIC_HOMES = CLASSIC_HOMES + EXTRA_CLASSIC_HOMES[:2]

# Large Mixed (12 homes): all 6 Classic 240x380 themes + all 6 Spaced Out 160x274 moonlet themes.
LARGE_MIXED_HOMES = CLASSIC_HOMES + HOMES

DLC_ORDER = ["EXPANSION1_ID", "DLC2_ID", "DLC4_ID", "DLC5_ID"]  # SharedUniverseLayout.RequiredDlcIds
DEFAULT_HOMES = 6
COUNTS = [2, 3, 4, 5, 6]  # SharedUniverseLayout.SupportedHomeCounts
WORDS = {2: "Two", 3: "Three", 4: "Four", 5: "Five", 6: "Six", 8: "Eight", 12: "Twelve"}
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

# Sixteen vanilla-used non-home worlds for Medium 24-World (8 homes + 16 shared) universes, spaced across rings 6-14 (numRings: 15).
MEDIUM24_SHARED = """# --- Shared worlds between the homes (early/mid rockets, 13 inner/mid) -------------------------
- world: expansion1::worlds/IdealLandingSite # first rocket destination
  buffer: 2
  allowedRings:
    min: 6
    max: 8
- world: expansion1::worlds/MetalHeavyLandingSite # metal-rich
  buffer: 2
  allowedRings:
    min: 6
    max: 8
- world: expansion1::worlds/WarpOilySwamp # oil
  buffer: 2
  allowedRings:
    min: 6
    max: 9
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
    max: 10
- world: expansion1::worlds/SwampyLandingSite # uranium, metal
  buffer: 2
  allowedRings:
    min: 7
    max: 10
- world: expansion1::worlds/MiniBadlands # iron, granite, oil
  buffer: 2
  allowedRings:
    min: 8
    max: 10
- world: expansion1::worlds/MiniFlipped # inverted magma-capped resource asteroid
  buffer: 2
  allowedRings:
    min: 8
    max: 11
- world: expansion1::worlds/MiniForestFrozen # frozen forest resources
  buffer: 2
  allowedRings:
    min: 8
    max: 11
- world: expansion1::worlds/MiniMetallicSwampy # cobalt, gold, polluted water
  buffer: 2
  allowedRings:
    min: 9
    max: 11
- world: expansion1::worlds/MiniRadioactiveOcean # uranium, salt water
  buffer: 2
  allowedRings:
    min: 9
    max: 12
- world: dlc2::worlds/MiniShatteredGeoAsteroid # geothermal / Frosty resources
  buffer: 2
  allowedRings:
    min: 9
    max: 12
# --- Outer worlds (late rockets) ---------------------------------------------------------------
- world: expansion1::worlds/TundraMoonlet # ice; temporal tear opener
  buffer: 3
  allowedRings:
    min: 10
    max: 13
- world: expansion1::worlds/RegolithMoonlet # regolith, meteors
  buffer: 3
  allowedRings:
    min: 10
    max: 13
- world: expansion1::worlds/NiobiumMoonlet # rarest metal, farthest out
  buffer: 3
  allowedRings:
    min: 12
    max: 14

# POIs keep 3 free hexes around each other; one that finds no room is skipped with a warning
# unless `guarantee` is set (then only worlds and their 2-hex surroundings are avoided).
poiPlacements:
- pois:
    - TemporalTear
  numToSpawn: 1
  avoidClumping: false
  guarantee: true
  allowedRings:
    min: 12
    max: 14
"""

# Twenty vanilla-used non-home worlds for Large (32-world) universes, spaced across rings 7-17 (numRings: 18).
LARGE_SHARED = """# --- Shared worlds between the homes (early/mid rockets, 10 inner + 7 mid) ---------------------
- world: expansion1::worlds/IdealLandingSite # first rocket destination
  buffer: 2
  allowedRings:
    min: 7
    max: 9
- world: expansion1::worlds/MetalHeavyLandingSite # metal-rich
  buffer: 2
  allowedRings:
    min: 7
    max: 10
- world: expansion1::worlds/WarpOilySwamp # oil
  buffer: 2
  allowedRings:
    min: 7
    max: 10
- world: expansion1::worlds/MarshyMoonlet # isoresin
  buffer: 2
  allowedRings:
    min: 7
    max: 11
- world: expansion1::worlds/WaterMoonlet # water, graphite
  buffer: 2
  allowedRings:
    min: 8
    max: 11
- world: expansion1::worlds/MooMoonlet # gassy moos
  buffer: 2
  allowedRings:
    min: 8
    max: 11
- world: expansion1::worlds/SwampyLandingSite # uranium, metal
  buffer: 2
  allowedRings:
    min: 8
    max: 12
- world: expansion1::worlds/MiniBadlands # iron, granite, oil
  buffer: 2
  allowedRings:
    min: 8
    max: 12
- world: expansion1::worlds/MiniFlipped # inverted magma-capped resource asteroid
  buffer: 2
  allowedRings:
    min: 9
    max: 12
- world: expansion1::worlds/MiniForestFrozen # frozen forest resources
  buffer: 2
  allowedRings:
    min: 9
    max: 13
- world: expansion1::worlds/MiniMetallicSwampy # cobalt, gold, polluted water
  buffer: 2
  allowedRings:
    min: 10
    max: 13
- world: expansion1::worlds/MiniRadioactiveOcean # uranium, salt water
  buffer: 2
  allowedRings:
    min: 10
    max: 14
- world: dlc2::worlds/MiniShatteredGeoAsteroid # geothermal / Frosty resources
  buffer: 2
  allowedRings:
    min: 10
    max: 14
- world: expansion1::worlds/MiniRegolithMoonlet # regolith, meteors
  buffer: 2
  allowedRings:
    min: 11
    max: 14
- world: expansion1::worlds/WarpOilySandySwamp # secondary oil + swamp
  buffer: 2
  allowedRings:
    min: 11
    max: 15
- world: expansion1::worlds/OilRichWarpTarget # oil-rich secondary world
  buffer: 2
  allowedRings:
    min: 11
    max: 15
- world: expansion1::worlds/MediumForestyWasteland # medium resource asteroid
  buffer: 2
  allowedRings:
    min: 12
    max: 15
# --- Outer worlds (late rockets) ---------------------------------------------------------------
- world: expansion1::worlds/TundraMoonlet # ice; temporal tear opener
  buffer: 3
  allowedRings:
    min: 13
    max: 16
- world: expansion1::worlds/RegolithMoonlet # regolith, meteors
  buffer: 3
  allowedRings:
    min: 13
    max: 16
- world: expansion1::worlds/NiobiumMoonlet # rarest metal, farthest out
  buffer: 3
  allowedRings:
    min: 15
    max: 17

# POIs keep 3 free hexes around each other; one that finds no room is skipped with a warning
# unless `guarantee` is set (then only worlds and their 2-hex surroundings are avoided).
poiPlacements:
- pois:
    - TemporalTear
  numToSpawn: 1
  avoidClumping: false
  guarantee: true
  allowedRings:
    min: 15
    max: 17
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

MEDIUM24_OUTER_POIS = """- pois:
    - HarvestableSpacePOI_OrganicMassField
  numToSpawn: 3
  canSpawnDuplicates: true
  allowedRings:
    min: 3
    max: 9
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
  numToSpawn: 9
  canSpawnDuplicates: true
  allowedRings:
    min: 6
    max: 11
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
    min: 10
    max: 14
- pois:
    - ArtifactSpacePOI_GravitasSpaceStation1
    - ArtifactSpacePOI_GravitasSpaceStation4
    - ArtifactSpacePOI_GravitasSpaceStation6
  numToSpawn: 2
  avoidClumping: true
  allowedRings:
    min: 3
    max: 8
- pois:
    - ArtifactSpacePOI_GravitasSpaceStation2
    - ArtifactSpacePOI_GravitasSpaceStation3
    - ArtifactSpacePOI_GravitasSpaceStation5
    - ArtifactSpacePOI_GravitasSpaceStation7
    - ArtifactSpacePOI_GravitasSpaceStation8
  numToSpawn: 4
  avoidClumping: true
  allowedRings:
    min: 8
    max: 14
- pois:
    - ArtifactSpacePOI_RussellsTeapot
  numToSpawn: 1
  avoidClumping: true
  allowedRings:
    min: 12
    max: 14
"""

LARGE_OUTER_POIS = """- pois:
    - HarvestableSpacePOI_OrganicMassField
  numToSpawn: 4
  canSpawnDuplicates: true
  allowedRings:
    min: 3
    max: 10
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
  numToSpawn: 10
  canSpawnDuplicates: true
  allowedRings:
    min: 7
    max: 13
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
    min: 12
    max: 17
- pois:
    - ArtifactSpacePOI_GravitasSpaceStation1
    - ArtifactSpacePOI_GravitasSpaceStation4
    - ArtifactSpacePOI_GravitasSpaceStation6
  numToSpawn: 3
  avoidClumping: true
  allowedRings:
    min: 3
    max: 9
- pois:
    - ArtifactSpacePOI_GravitasSpaceStation2
    - ArtifactSpacePOI_GravitasSpaceStation3
    - ArtifactSpacePOI_GravitasSpaceStation5
    - ArtifactSpacePOI_GravitasSpaceStation7
    - ArtifactSpacePOI_GravitasSpaceStation8
  numToSpawn: 5
  avoidClumping: true
  allowedRings:
    min: 9
    max: 17
- pois:
    - ArtifactSpacePOI_RussellsTeapot
  numToSpawn: 1
  avoidClumping: true
  allowedRings:
    min: 15
    max: 17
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


def render_preset(fname, str_key, coord_prefix, menu_order, title, style_desc, homes, tier):
    n = len(homes)
    large = tier == "large"
    medium24 = tier == "medium24"
    dlcs = [d for d in DLC_ORDER if d == "EXPANSION1_ID" or any(h[1] == d for h in homes) or ((large or medium24) and d == "DLC2_ID")]
    num_rings = 18 if large else (15 if medium24 else 14)
    home_buffer = 2 if (large or medium24) else 3
    home_max_ring = 6 if large else 5
    shared_block = LARGE_SHARED if large else (MEDIUM24_SHARED if medium24 else SHARED)
    outer_pois = LARGE_OUTER_POIS if large else (MEDIUM24_OUTER_POIS if medium24 else OUTER_POIS)
    shared_count_label = "20" if large else ("16" if medium24 else "10")
    ore_pois = []
    for (_w, _d, poi) in homes:
        if poi not in ore_pois:
            ore_pois.append(poi)

    out = []
    out.append(f"# ONI Together Shared Universe ({title}) - authored for the ONI Together mod.")
    out.append("# Generated by tools/worldgen/gen_shared_universe_layouts.py: edit the script, not this file.")
    out.append(f"# {WORDS[n]} claimable {style_desc} around a shared starmap of {shared_count_label} resource worlds.")
    out.append("# Worlds and POIs are referenced by their game ids only; no game file content is copied here.")
    out.append(f"# Cluster id: \"clusters/{fname}\". Keep in sync with Shared/SharedUniverse/SharedUniverseLayout.cs.")
    out.append(f"name: STRINGS.CLUSTER_NAMES.{str_key}.NAME")
    out.append(f"description: STRINGS.CLUSTER_NAMES.{str_key}.DESCRIPTION")
    out.append(f"requiredDlcIds: [{', '.join(dlcs)}]")
    out.append(f"coordinatePrefix: {coord_prefix}")
    out.append(f"menuOrder: {menu_order}")
    out.append("clusterCategory: SpacedOutStyle")
    out.append("difficulty: 3")
    out.append("")
    out.append("startWorldIndex: 0")
    out.append(f"numRings: {num_rings}")
    out.append("worldPlacements:")
    out.append(f"# --- Claimable homes ({style_desc}) ----------------------------------------------------------")
    for i, (world, _dlc, _poi) in enumerate(homes):
        out.append(f"- world: {world}")
        out.append("  locationType: StartWorld" if i == 0 else "  locationType: InnerCluster")
        out.append(f"  buffer: {home_buffer}")
        out.append("  allowedRings:")
        out.append("    min: 0" if i == 0 else "    min: 3")
        out.append("    max: 0" if i == 0 else f"    max: {home_max_ring}")
    text = "\n".join(out) + "\n" + shared_block
    ore = ["# Biome ore fields near the homes.", "- pois:"]
    ore += [f"    - {poi}" for poi in ore_pois]
    ore += [f"  numToSpawn: {min(n, len(ore_pois), 6)}", "  allowedRings:", "    min: 3", f"    max: {8 if large else 7}"]
    return text + "\n".join(ore) + "\n" + outer_pois


EXTRA_PRESETS = [
    (
        "OniTogetherSharedUniverseClassic",
        "ONITOGETHER_SHAREDUNIVERSE_CLASSIC",
        "ONITSUC-C",
        91,
        "Standard Classic, 16 worlds",
        "classic 240x380 start asteroids",
        CLASSIC_HOMES,
        "standard",
    ),
    (
        "OniTogetherSharedUniverseMixed",
        "ONITOGETHER_SHAREDUNIVERSE_MIXED",
        "ONITSUM-C",
        92,
        "Standard Mixed, 16 worlds",
        "mixed classic 240x380 and Spaced Out 160x274 start asteroids",
        STANDARD_MIXED_HOMES,
        "standard",
    ),
    (
        "OniTogetherSharedUniverseLarge",
        "ONITOGETHER_SHAREDUNIVERSE_LARGE",
        "ONITSUL-C",
        93,
        "Large Moonlet, 32 worlds",
        "Spaced Out starting moonlets",
        HOMES + EXTRA_MOONLET_HOMES,
        "large",
    ),
    (
        "OniTogetherSharedUniverseLargeClassic",
        "ONITOGETHER_SHAREDUNIVERSE_LARGE_CLASSIC",
        "ONITSULC-C",
        94,
        "Large Classic, 32 worlds",
        "classic 240x380 start asteroids",
        CLASSIC_HOMES + EXTRA_CLASSIC_HOMES,
        "large",
    ),
    (
        "OniTogetherSharedUniverseLargeMixed",
        "ONITOGETHER_SHAREDUNIVERSE_LARGE_MIXED",
        "ONITSULM-C",
        95,
        "Large Mixed, 32 worlds",
        "mixed classic 240x380 and Spaced Out 160x274 start asteroids",
        LARGE_MIXED_HOMES,
        "large",
    ),
    (
        "OniTogetherSharedUniverse24Classic",
        "ONITOGETHER_SHAREDUNIVERSE_24_CLASSIC",
        "ONITSU24C-C",
        96,
        "Medium 24-World Classic, 24 worlds",
        "classic 240x380 start asteroids",
        MEDIUM24_CLASSIC_HOMES,
        "medium24",
    ),
]


def main():
    check = "--check" in sys.argv[1:]
    root = os.path.normpath(os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", ".."))
    folder = os.path.join(root, "ONI_Together", "ModAssets", "worldgen", "clusters")
    targets = [(file_name(n) + ".yaml", render(n)) for n in COUNTS]
    for preset in EXTRA_PRESETS:
        targets.append((preset[0] + ".yaml", render_preset(*preset)))
    stale = []
    for fname, text in targets:
        path = os.path.join(folder, fname)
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
