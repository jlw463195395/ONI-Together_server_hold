import type {
  CatalogCluster,
  CatalogData,
  CatalogDlcInfo,
  CatalogGameSetting,
  CatalogMixingOption,
  CatalogStoryTrait,
  PreviewPlanet,
  PreviewRequest,
  PreviewResponse,
  PreviewTrait,
} from './types.js';

export const DEFAULT_DLCS: CatalogDlcInfo[] = [
  { id: 'EXPANSION1_ID', name: '眼冒金星！(Spaced Out!)', shortName: '眼冒金星', installed: true, enabled: true },
  { id: 'DLC2_ID', name: '寒霜星球包 (Frosty Planet Pack)', shortName: '寒霜', installed: true, enabled: true },
  { id: 'DLC3_ID', name: '仿生增幅包 (Bionic Booster Pack)', shortName: '仿生', installed: true, enabled: true },
  { id: 'DLC4_ID', name: '史前星球包 (Prehistoric Planet Pack)', shortName: '史前', installed: true, enabled: true },
  { id: 'DLC5_ID', name: '水生星球包 (Aquatic Planet Pack)', shortName: '水生', installed: true, enabled: true },
];

export const DEFAULT_CLUSTERS: CatalogCluster[] = [
  // ---- Shared Universe Recommended (16 standard / 24 classic large / 32 large x Classic / Moonlet / Mixed) ----
  {
    id: 'clusters/OniTogetherSharedUniverse',
    prefix: 'ONITSU-C',
    name: '共享宇宙 · 标准 16 星（小卫星）',
    description: '6 颗可认领小卫星母星（160×274）+ 10 颗共享资源外星。推荐 2-6 人联机，生成快、内存友好。',
    category: 'shared_universe',
    difficulty: 2,
    planetCount: 16,
    homeCount: 6,
    startStyle: 'moonlet',
    scale: 'standard',
    requiredDlcs: ['EXPANSION1_ID', 'DLC2_ID', 'DLC4_ID', 'DLC5_ID'],
    memoryHint: '稳态 ~4.7 GB',
    genTimeHint: '约 45 秒',
    worlds: [
      { worldId: 'expansion1::worlds/TerraMoonlet', name: '泰拉小卫星', role: 'start', sizeLabel: '160×274', ringRange: '环 0-2', biome: '温和砂岩', dlcId: 'EXPANSION1_ID' },
      { worldId: 'expansion1::worlds/ForestMoonlet', name: '森林小卫星', role: 'home', sizeLabel: '160×274', ringRange: '环 3-5', biome: '森林乔木', dlcId: 'EXPANSION1_ID' },
      { worldId: 'expansion1::worlds/SwampMoonlet', name: '沼泽小卫星', role: 'home', sizeLabel: '160×274', ringRange: '环 3-5', biome: '泥沼污氧', dlcId: 'EXPANSION1_ID' },
      { worldId: 'dlc4::worlds/PrehistoricSpacedOutAsteroid', name: '雷利卡小卫星', role: 'home', sizeLabel: '160×274', ringRange: '环 3-5', biome: '史前丛林', dlcId: 'DLC4_ID' },
      { worldId: 'dlc5::worlds/AquaticSpacedOutAsteroid', name: '水生小卫星', role: 'home', sizeLabel: '160×274', ringRange: '环 3-5', biome: '潮汐水域', dlcId: 'DLC5_ID' },
      { worldId: 'dlc2::worlds/CeresSpacedOutAsteroid', name: '谷神星小卫星', role: 'home', sizeLabel: '160×274', ringRange: '环 3-5', biome: '极寒冰原', dlcId: 'DLC2_ID' },
      { worldId: 'expansion1::worlds/IdealLandingSite', name: '理想着陆星', role: 'outer', sizeLabel: '128×153', ringRange: '环 6-7', biome: '金属与丛林' },
      { worldId: 'expansion1::worlds/MetalHeavyLandingSite', name: '富金属小行星', role: 'outer', sizeLabel: '128×153', ringRange: '环 6-8', biome: '金属矿脉' },
      { worldId: 'expansion1::worlds/WarpOilySwamp', name: '油沼星', role: 'outer', sizeLabel: '128×153', ringRange: '环 6-8', biome: '原油与沼泽' },
      { worldId: 'expansion1::worlds/MarshyMoonlet', name: '实验体沼泽星', role: 'outer', sizeLabel: '128×153', ringRange: '环 6-9', biome: '异构树脂' },
      { worldId: 'expansion1::worlds/WaterMoonlet', name: '海洋小卫星', role: 'outer', sizeLabel: '128×153', ringRange: '环 7-9', biome: '深海石墨' },
      { worldId: 'expansion1::worlds/MooMoonlet', name: '释气海牛星', role: 'outer', sizeLabel: '128×153', ringRange: '环 7-9', biome: '海牛牧场' },
      { worldId: 'expansion1::worlds/SwampyLandingSite', name: '辐射沼泽星', role: 'outer', sizeLabel: '128×153', ringRange: '环 8-10', biome: '铀矿辐射' },
      { worldId: 'expansion1::worlds/TundraMoonlet', name: '苔原星', role: 'outer', sizeLabel: '128×153', ringRange: '环 9-11', biome: '冰原裂口' },
      { worldId: 'expansion1::worlds/RegolithMoonlet', name: '浮土星', role: 'outer', sizeLabel: '128×153', ringRange: '环 9-12', biome: '浮土流星' },
      { worldId: 'expansion1::worlds/NiobiumMoonlet', name: '超导铌星', role: 'outer', sizeLabel: '128×153', ringRange: '环 11-13', biome: '岩浆铌矿' },
    ],
  },
  {
    id: 'clusters/OniTogetherSharedUniverseClassic',
    prefix: 'ONITSUC-C',
    name: '共享宇宙 · 标准 16 星（经典大星）',
    description: '6 颗 240×380 经典大尺寸母星 + 10 颗共享外星，每位玩家都拥有完整经典规模基地空间。',
    category: 'shared_universe',
    difficulty: 2,
    planetCount: 16,
    homeCount: 6,
    startStyle: 'classic',
    scale: 'standard',
    requiredDlcs: ['EXPANSION1_ID', 'DLC2_ID', 'DLC4_ID', 'DLC5_ID'],
    memoryHint: '峰值 ~10.3 GB',
    genTimeHint: '约 80 秒',
    worlds: [
      { worldId: 'expansion1::worlds/VanillaSandstoneDefault', name: '泰拉经典大星', role: 'start', sizeLabel: '240×380', ringRange: '环 0-2', biome: '经典砂岩', dlcId: 'EXPANSION1_ID' },
      { worldId: 'expansion1::worlds/VanillaForestDefault', name: '森林经典大星', role: 'home', sizeLabel: '240×380', ringRange: '环 3-5', biome: '经典森林', dlcId: 'EXPANSION1_ID' },
      { worldId: 'expansion1::worlds/VanillaSwampDefault', name: '沼泽经典大星', role: 'home', sizeLabel: '240×380', ringRange: '环 3-5', biome: '经典沼泽', dlcId: 'EXPANSION1_ID' },
      { worldId: 'dlc4::worlds/PrehistoricClassicAsteroid', name: '雷利卡经典大星', role: 'home', sizeLabel: '240×380', ringRange: '环 3-5', biome: '史前丛林', dlcId: 'DLC4_ID' },
      { worldId: 'dlc5::worlds/AquaticClassicAsteroid', name: '水生经典大星', role: 'home', sizeLabel: '240×380', ringRange: '环 3-5', biome: '深海水域', dlcId: 'DLC5_ID' },
      { worldId: 'dlc2::worlds/CeresClassicAsteroid', name: '谷神星经典大星', role: 'home', sizeLabel: '240×380', ringRange: '环 3-5', biome: '寒霜冰原', dlcId: 'DLC2_ID' },
      { worldId: 'expansion1::worlds/IdealLandingSite', name: '理想着陆星', role: 'outer', sizeLabel: '128×153', ringRange: '环 6-7', biome: '金属与丛林' },
      { worldId: 'expansion1::worlds/MetalHeavyLandingSite', name: '富金属小行星', role: 'outer', sizeLabel: '128×153', ringRange: '环 6-8', biome: '金属矿脉' },
      { worldId: 'expansion1::worlds/WarpOilySwamp', name: '油沼星', role: 'outer', sizeLabel: '128×153', ringRange: '环 6-8', biome: '原油与沼泽' },
      { worldId: 'expansion1::worlds/MarshyMoonlet', name: '实验体沼泽星', role: 'outer', sizeLabel: '128×153', ringRange: '环 6-9', biome: '异构树脂' },
      { worldId: 'expansion1::worlds/WaterMoonlet', name: '海洋小卫星', role: 'outer', sizeLabel: '128×153', ringRange: '环 7-9', biome: '深海石墨' },
      { worldId: 'expansion1::worlds/MooMoonlet', name: '释气海牛星', role: 'outer', sizeLabel: '128×153', ringRange: '环 7-9', biome: '海牛牧场' },
      { worldId: 'expansion1::worlds/SwampyLandingSite', name: '辐射沼泽星', role: 'outer', sizeLabel: '128×153', ringRange: '环 8-10', biome: '铀矿辐射' },
      { worldId: 'expansion1::worlds/TundraMoonlet', name: '苔原星', role: 'outer', sizeLabel: '128×153', ringRange: '环 9-11', biome: '冰原裂口' },
      { worldId: 'expansion1::worlds/RegolithMoonlet', name: '浮土星', role: 'outer', sizeLabel: '128×153', ringRange: '环 9-12', biome: '浮土流星' },
      { worldId: 'expansion1::worlds/NiobiumMoonlet', name: '超导铌星', role: 'outer', sizeLabel: '128×153', ringRange: '环 11-13', biome: '岩浆铌矿' },
    ],
  },
  {
    id: 'clusters/OniTogetherSharedUniverseMixed',
    prefix: 'ONITSUM-C',
    name: '共享宇宙 · 标准 16 星（混合母星）',
    description: '3 颗经典大星（240×380）+ 3 颗小卫星（160×274）+ 10 颗共享外星，兼顾重度基建与紧凑火箭开局。',
    category: 'shared_universe',
    difficulty: 2,
    planetCount: 16,
    homeCount: 6,
    startStyle: 'mixed',
    scale: 'standard',
    requiredDlcs: ['EXPANSION1_ID', 'DLC2_ID', 'DLC4_ID', 'DLC5_ID'],
    memoryHint: '稳态 ~5.8 GB',
    genTimeHint: '约 55 秒',
    worlds: [
      { worldId: 'expansion1::worlds/VanillaSandstoneDefault', name: '泰拉经典大星', role: 'start', sizeLabel: '240×380', ringRange: '环 0-2', biome: '经典砂岩', dlcId: 'EXPANSION1_ID' },
      { worldId: 'expansion1::worlds/VanillaForestDefault', name: '森林经典大星', role: 'home', sizeLabel: '240×380', ringRange: '环 3-5', biome: '经典森林', dlcId: 'EXPANSION1_ID' },
      { worldId: 'expansion1::worlds/SwampMoonlet', name: '沼泽小卫星', role: 'home', sizeLabel: '160×274', ringRange: '环 3-5', biome: '泥沼污氧', dlcId: 'EXPANSION1_ID' },
      { worldId: 'dlc4::worlds/PrehistoricSpacedOutAsteroid', name: '雷利卡小卫星', role: 'home', sizeLabel: '160×274', ringRange: '环 3-5', biome: '史前丛林', dlcId: 'DLC4_ID' },
      { worldId: 'dlc5::worlds/AquaticSpacedOutAsteroid', name: '水生小卫星', role: 'home', sizeLabel: '160×274', ringRange: '环 3-5', biome: '潮汐水域', dlcId: 'DLC5_ID' },
      { worldId: 'dlc2::worlds/CeresClassicAsteroid', name: '谷神星经典大星', role: 'home', sizeLabel: '240×380', ringRange: '环 3-5', biome: '寒霜冰原', dlcId: 'DLC2_ID' },
      { worldId: 'expansion1::worlds/IdealLandingSite', name: '理想着陆星', role: 'outer', sizeLabel: '128×153', ringRange: '环 6-7', biome: '金属与丛林' },
      { worldId: 'expansion1::worlds/MetalHeavyLandingSite', name: '富金属小行星', role: 'outer', sizeLabel: '128×153', ringRange: '环 6-8', biome: '金属矿脉' },
      { worldId: 'expansion1::worlds/WarpOilySwamp', name: '油沼星', role: 'outer', sizeLabel: '128×153', ringRange: '环 6-8', biome: '原油与沼泽' },
      { worldId: 'expansion1::worlds/MarshyMoonlet', name: '实验体沼泽星', role: 'outer', sizeLabel: '128×153', ringRange: '环 6-9', biome: '异构树脂' },
      { worldId: 'expansion1::worlds/WaterMoonlet', name: '海洋小卫星', role: 'outer', sizeLabel: '128×153', ringRange: '环 7-9', biome: '深海石墨' },
      { worldId: 'expansion1::worlds/MooMoonlet', name: '释气海牛星', role: 'outer', sizeLabel: '128×153', ringRange: '环 7-9', biome: '海牛牧场' },
      { worldId: 'expansion1::worlds/SwampyLandingSite', name: '辐射沼泽星', role: 'outer', sizeLabel: '128×153', ringRange: '环 8-10', biome: '铀矿辐射' },
      { worldId: 'expansion1::worlds/TundraMoonlet', name: '苔原星', role: 'outer', sizeLabel: '128×153', ringRange: '环 9-11', biome: '冰原裂口' },
      { worldId: 'expansion1::worlds/RegolithMoonlet', name: '浮土星', role: 'outer', sizeLabel: '128×153', ringRange: '环 9-12', biome: '浮土流星' },
      { worldId: 'expansion1::worlds/NiobiumMoonlet', name: '超导铌星', role: 'outer', sizeLabel: '128×153', ringRange: '环 11-13', biome: '岩浆铌矿' },
    ],
  },
  {
    id: 'clusters/OniTogetherSharedUniverse24Classic',
    prefix: 'ONITSU24C-C',
    name: '共享宇宙 · 24 星经典大行星',
    description: '8 颗经典大尺寸母星 + 16 颗共享外星，专为 6-8 人长周期开荒设计的平衡经典星群。',
    category: 'shared_universe',
    difficulty: 3,
    planetCount: 24,
    homeCount: 8,
    startStyle: 'classic',
    scale: 'large_classic',
    requiredDlcs: ['EXPANSION1_ID', 'DLC2_ID', 'DLC4_ID', 'DLC5_ID'],
    memoryHint: '峰值 ~12.0 GB',
    genTimeHint: '约 115 秒',
  },
  {
    id: 'clusters/OniTogetherSharedUniverseLarge',
    prefix: 'ONITSUL-C',
    name: '共享宇宙 · 超大 32 星（小卫星）',
    description: '12 颗可认领小卫星母星（6 主题 + 6 迷你特色开局）+ 20 颗共享资源外星。',
    category: 'shared_universe',
    difficulty: 3,
    planetCount: 32,
    homeCount: 12,
    startStyle: 'moonlet',
    scale: 'large',
    requiredDlcs: ['EXPANSION1_ID', 'DLC2_ID', 'DLC4_ID', 'DLC5_ID'],
    memoryHint: '峰值 ~12.1 GB',
    genTimeHint: '约 95 秒',
  },
  {
    id: 'clusters/OniTogetherSharedUniverseLargeClassic',
    prefix: 'ONITSULC-C',
    name: '共享宇宙 · 超大 32 星（经典大星）',
    description: '12 颗 240×380 全经典大尺寸母星 + 20 颗共享外星，史诗级大型联机宇宙（建议 ≥32GB 内存）。',
    category: 'shared_universe',
    difficulty: 4,
    planetCount: 32,
    homeCount: 12,
    startStyle: 'classic',
    scale: 'large',
    requiredDlcs: ['EXPANSION1_ID', 'DLC2_ID', 'DLC4_ID', 'DLC5_ID'],
    memoryHint: '峰值 ~14.6 GB / 稳态 6.2 GB',
    genTimeHint: '约 160 秒',
  },
  {
    id: 'clusters/OniTogetherSharedUniverseLargeMixed',
    prefix: 'ONITSULM-C',
    name: '共享宇宙 · 超大 32 星（混合母星）',
    description: '6 颗经典大星 + 6 颗眼冒金星小卫星 + 20 颗共享外星，自由选择母星规模。',
    category: 'shared_universe',
    difficulty: 3,
    planetCount: 32,
    homeCount: 12,
    startStyle: 'mixed',
    scale: 'large',
    requiredDlcs: ['EXPANSION1_ID', 'DLC2_ID', 'DLC4_ID', 'DLC5_ID'],
    memoryHint: '峰值 ~13.5 GB',
    genTimeHint: '约 130 秒',
  },

  // ---- Spaced Out Vanilla ----
  {
    id: 'expansion1::clusters/SandstoneStartCluster',
    prefix: 'SNDST-C',
    name: '泰拉星群（眼冒金星）',
    description: '眼冒金星标准入门星群，温带砂岩开局，适合多人共建一座主星并向周边火箭扩张。',
    category: 'spaced_out',
    difficulty: 1,
    planetCount: 9,
    homeCount: 1,
    requiredDlcs: ['EXPANSION1_ID'],
  },
  {
    id: 'expansion1::clusters/SwampStartCluster',
    prefix: 'SWMP-C',
    name: '沼泽星群（眼冒金星）',
    description: '富含污染水与泥土的沼泽母星，前期需注重氧气净化与卫生管理。',
    category: 'spaced_out',
    difficulty: 2,
    planetCount: 9,
    homeCount: 1,
    requiredDlcs: ['EXPANSION1_ID'],
  },
  {
    id: 'expansion1::clusters/ForestStartCluster',
    prefix: 'FRST-C',
    name: '森林星群（眼冒金星）',
    description: '乔木与树鼠生态开局，氧气与食物路线不同于传统砂岩。',
    category: 'spaced_out',
    difficulty: 2,
    planetCount: 9,
    homeCount: 1,
    requiredDlcs: ['EXPANSION1_ID'],
  },
  {
    id: 'expansion1::clusters/MiniClusterMetallicSwampyStart',
    prefix: 'M-SWMP-C',
    name: '金属沼泽小行星群',
    description: '迷你尺寸高密度金属沼泽开局，紧密依赖早期火箭殖民。',
    category: 'spaced_out',
    difficulty: 3,
    planetCount: 11,
    homeCount: 1,
    requiredDlcs: ['EXPANSION1_ID'],
  },
  {
    id: 'expansion1::clusters/MiniClusterFlippedStart',
    prefix: 'M-FLIP-C',
    name: '翻转小行星群',
    description: '地表覆盖灼热岩浆层的极端迷你挑战星群。',
    category: 'spaced_out',
    difficulty: 4,
    planetCount: 11,
    homeCount: 1,
    requiredDlcs: ['EXPANSION1_ID'],
  },
  {
    id: 'dlc2::clusters/CeresSpacedOutCluster',
    prefix: 'CER-C',
    name: '谷神星星群（寒霜）',
    description: '寒霜星球包专属星群，零下低温环境与地热供暖机制。',
    category: 'spaced_out',
    difficulty: 3,
    planetCount: 10,
    homeCount: 1,
    requiredDlcs: ['EXPANSION1_ID', 'DLC2_ID'],
  },
  {
    id: 'dlc4::clusters/PrehistoricSpacedOutCluster',
    prefix: 'PRE-C',
    name: '雷利卡星群（史前）',
    description: '史前星球包专属星群，包含巨型史前生态与德米奥斯小行星倒计时挑战。',
    category: 'spaced_out',
    difficulty: 3,
    planetCount: 10,
    homeCount: 1,
    requiredDlcs: ['EXPANSION1_ID', 'DLC4_ID'],
  },

  // ---- Classic Large ----
  {
    id: 'expansion1::clusters/VanillaSandstoneCluster',
    prefix: 'V-SNDST-C',
    name: '泰拉（经典大行星）',
    description: '经典 240×380 完整大地图 + 眼冒金星多星探索机制。',
    category: 'classic',
    difficulty: 1,
    planetCount: 9,
    homeCount: 1,
    requiredDlcs: ['EXPANSION1_ID'],
  },
  {
    id: 'expansion1::clusters/VanillaOceaniaCluster',
    prefix: 'V-OCEA-C',
    name: '海洋（经典大行星）',
    description: '充满盐水海洋的经典大型母星，水资源极其充沛。',
    category: 'classic',
    difficulty: 2,
    planetCount: 9,
    homeCount: 1,
    requiredDlcs: ['EXPANSION1_ID'],
  },
  {
    id: 'expansion1::clusters/VanillaOasisCluster',
    prefix: 'V-OASI-C',
    name: '绿洲（经典大行星）',
    description: '四周被炙热沙漠包围的经典高难度大地图。',
    category: 'classic',
    difficulty: 4,
    planetCount: 9,
    homeCount: 1,
    requiredDlcs: ['EXPANSION1_ID'],
  },
  {
    id: 'expansion1::clusters/VanillaVolcanicCluster',
    prefix: 'V-VOLC-C',
    name: '火山（经典大行星）',
    description: '地壳活跃、岩浆囊遍布的经典大型高温挑战星。',
    category: 'classic',
    difficulty: 4,
    planetCount: 9,
    homeCount: 1,
    requiredDlcs: ['EXPANSION1_ID'],
  },

  // ---- Base / Special ----
  {
    id: 'clusters/SandstoneDefault',
    prefix: 'SNDST-A',
    name: '泰拉（基础版单星）',
    description: '经典单星模式，全部复制人与设施集中于同一张大地图。',
    category: 'base_special',
    difficulty: 1,
    planetCount: 1,
    homeCount: 1,
    requiredDlcs: [],
  },
  {
    id: 'dlc2::clusters/CeresSpacedOutShatteredCluster',
    prefix: 'S-CER-C',
    name: '碎裂谷神星（特殊）',
    description: '碎裂寒霜世界，独特的地热热泵与碎片星群挑战。',
    category: 'base_special',
    difficulty: 5,
    planetCount: 12,
    homeCount: 1,
    requiredDlcs: ['EXPANSION1_ID', 'DLC2_ID'],
  },
];

export const DEFAULT_STORY_TRAITS: CatalogStoryTrait[] = [
  {
    id: 'MegaBrainTank',
    name: '梦境合成仪 (Somnium Synthesizer)',
    description: '收集复制人的睡梦日记，为全殖民地提供强力全局属性增益。',
    defaultState: 'Off',
  },
  {
    id: 'CreatureManipulator',
    name: '小动物通量仪 (Critter Flux-O-Matic)',
    description: '将常规小动物转化为稀有变种形态，拓展养殖与材料链。',
    defaultState: 'Off',
  },
  {
    id: 'LonelyMinion',
    name: '孤独的复制人 · 豪尔赫 (Jorge)',
    description: '在地下集装箱中发现失落已久的神秘复制人，完成供奉后可招募入队。',
    defaultState: 'Off',
  },
  {
    id: 'FossilHunt',
    name: '古代样本 · 化石挖掘',
    description: '发掘四处远古化石遗址，解锁高效石灰采掘点。',
    defaultState: 'Off',
  },
  {
    id: 'MorbRoverMaker',
    name: '生物机器人制造机 (Biobot Builder)',
    description: '利用僵尸孢子制造无需氧气和食物的生物机器人协助搬运与建造。',
    defaultState: 'Off',
  },
  {
    id: 'HijackHeadquarters',
    name: '被劫持的打印舱 · 秘密总部',
    description: '修复神秘打印舱分支，定期兑换特殊物资与稀有蓝图。',
    defaultState: 'Off',
  },
];

export const DEFAULT_MIXING_OPTIONS: CatalogMixingOption[] = [
  {
    id: 'DLC2_ID',
    group: 'dlc',
    name: '寒霜星球包内容混搭',
    description: '在非寒霜星群中允许生成寒霜动植物、生态与科技内容。',
    dlcId: 'DLC2_ID',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'Enabled', label: '开启' },
    ],
    defaultLevel: 'Enabled',
  },
  {
    id: 'DLC3_ID',
    group: 'dlc',
    name: '仿生增幅包内容混搭',
    description: '允许打印仿生复制人、蓄电池与强化芯片系统。',
    dlcId: 'DLC3_ID',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'Enabled', label: '开启' },
    ],
    defaultLevel: 'Enabled',
  },
  {
    id: 'DLC4_ID',
    group: 'dlc',
    name: '史前星球包内容混搭',
    description: '启用史前动植物、泥炭能源与德米奥斯事件支持。',
    dlcId: 'DLC4_ID',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'Enabled', label: '开启' },
    ],
    defaultLevel: 'Enabled',
  },
  {
    id: 'DLC5_ID',
    group: 'dlc',
    name: '水生星球包内容混搭',
    description: '启用水生特色植物、潮汐生物与相关建材。',
    dlcId: 'DLC5_ID',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'Enabled', label: '开启' },
    ],
    defaultLevel: 'Enabled',
  },
  {
    id: 'CeresSubworldMixing',
    group: 'subworld',
    name: '冰原生态混搭 (寒霜)',
    description: '用寒霜雪原/冰洞生态替换部分原有副生态区。',
    dlcId: 'DLC2_ID',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'TryMixing', label: '尝试混搭' },
      { id: 'GuranteeMixing', label: '必定混搭' },
    ],
    defaultLevel: 'Disabled',
    conflictsWith: ['CeresAsteroidMixing'],
  },
  {
    id: 'PrehistoricSubworldMixing',
    group: 'subworld',
    name: '史前湿地生态混搭 (史前)',
    description: '用史前泥炭沼泽与羽毛森林替换部分副生态区。',
    dlcId: 'DLC4_ID',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'TryMixing', label: '尝试混搭' },
      { id: 'GuranteeMixing', label: '必定混搭' },
    ],
    defaultLevel: 'Disabled',
    conflictsWith: ['PrehistoricAsteroidMixing'],
  },
  {
    id: 'AquaticSubworldMixing',
    group: 'subworld',
    name: '潮汐水生生态混搭 (水生)',
    description: '引入水生珊瑚与富氧水域生态。',
    dlcId: 'DLC5_ID',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'TryMixing', label: '尝试混搭' },
      { id: 'GuranteeMixing', label: '必定混搭' },
    ],
    defaultLevel: 'Disabled',
  },
  {
    id: 'CeresAsteroidMixing',
    group: 'world',
    name: '谷神星碎片星球混搭',
    description: '将星群中的一颗外星小行星替换为寒霜谷神星碎片（与寒霜生态混搭互斥）。',
    dlcId: 'DLC2_ID',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'TryMixing', label: '尝试替换' },
      { id: 'GuranteeMixing', label: '必定替换' },
    ],
    defaultLevel: 'Disabled',
    conflictsWith: ['CeresSubworldMixing'],
  },
  {
    id: 'PrehistoricAsteroidMixing',
    group: 'world',
    name: '史前雷利卡星球混搭',
    description: '将一颗外星替换为史前外星（与史前生态混搭互斥）。',
    dlcId: 'DLC4_ID',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'TryMixing', label: '尝试替换' },
      { id: 'GuranteeMixing', label: '必定替换' },
    ],
    defaultLevel: 'Disabled',
    conflictsWith: ['PrehistoricSubworldMixing'],
  },
];

export const DEFAULT_GAME_SETTINGS: CatalogGameSetting[] = [
  {
    id: 'ImmuneSystem',
    name: '免疫系统',
    description: '控制复制人接触病菌后感染疾病的难易度。',
    category: 'survival',
    defaultSurvival: 'Default',
    defaultNoSweat: 'Strong',
    levels: [
      { id: 'Compromised', label: '虚弱' },
      { id: 'Weak', label: '较弱' },
      { id: 'Default', label: '默认' },
      { id: 'Strong', label: '强健' },
      { id: 'Invincible', label: '免疫' },
    ],
  },
  {
    id: 'CalorieBurn',
    name: '饥饿度（卡路里消耗）',
    description: '控制复制人每日消耗的食物热量速率。',
    category: 'survival',
    defaultSurvival: 'Default',
    defaultNoSweat: 'Easy',
    levels: [
      { id: 'Disabled', label: '无饥饿' },
      { id: 'VeryEasy', label: '极低' },
      { id: 'Easy', label: '较低' },
      { id: 'Default', label: '默认' },
      { id: 'Hard', label: '较高' },
    ],
  },
  {
    id: 'Morale',
    name: '士气需求',
    description: '控制学习高级技能所需的士气门槛。',
    category: 'survival',
    defaultSurvival: 'Default',
    defaultNoSweat: 'Easy',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'VeryEasy', label: '极低' },
      { id: 'Easy', label: '较低' },
      { id: 'Default', label: '默认' },
      { id: 'Hard', label: '较高' },
      { id: 'VeryHard', label: '严苛' },
    ],
  },
  {
    id: 'Durability',
    name: '装备耐久',
    description: '气压服与装备在穿着时的磨损速度。',
    category: 'survival',
    defaultSurvival: 'Default',
    defaultNoSweat: 'Indestructible',
    levels: [
      { id: 'Indestructible', label: '永不磨损' },
      { id: 'Reinforced', label: '加固耐用' },
      { id: 'Default', label: '默认' },
      { id: 'Flimsy', label: '易损' },
      { id: 'Threadbare', label: '脆弱' },
    ],
  },
  {
    id: 'MeteorShowers',
    name: '流星雨强度',
    description: '地表流星雨频率与破坏强度。',
    category: 'world',
    defaultSurvival: 'Default',
    defaultNoSweat: 'ClearSkies',
    levels: [
      { id: 'ClearSkies', label: '晴空万里（无）' },
      { id: 'Infrequent', label: '偶发' },
      { id: 'Default', label: '默认' },
      { id: 'Intense', label: '密集' },
      { id: 'Doomed', label: '末日暴雨' },
    ],
  },
  {
    id: 'Radiation',
    name: '辐射强度',
    description: '宇宙与矿石辐射导致复制人辐射病的速率。',
    category: 'world',
    defaultSurvival: 'Default',
    defaultNoSweat: 'Easiest',
    levels: [
      { id: 'Easiest', label: '极低' },
      { id: 'Easier', label: '较低' },
      { id: 'Default', label: '默认' },
      { id: 'Harder', label: '较高' },
      { id: 'Hardest', label: '极高' },
    ],
  },
  {
    id: 'Stress',
    name: '压力累积',
    description: '不良环境下复制人压力上升的速率。',
    category: 'survival',
    defaultSurvival: 'Default',
    defaultNoSweat: 'Pessimistic',
    levels: [
      { id: 'Doomed', label: '极易崩溃' },
      { id: 'Pessimistic', label: '较高' },
      { id: 'Default', label: '默认' },
      { id: 'Optimistic', label: '较低' },
      { id: 'Indomitable', label: '无压力' },
    ],
  },
  {
    id: 'StressBreaks',
    name: '压力反应',
    description: '复制人满压力时是否触发破坏/呕吐/暴食等负面反应。',
    category: 'survival',
    defaultSurvival: 'Default',
    defaultNoSweat: 'Disabled',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'Default', label: '开启（默认）' },
    ],
  },
  {
    id: 'CarePackages',
    name: '补给包裹',
    description: '打印舱刷新时是否提供物资补给包裹选项。',
    category: 'world',
    defaultSurvival: 'Enabled',
    defaultNoSweat: 'Enabled',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'Enabled', label: '开启' },
    ],
  },
  {
    id: 'FastWorkersMode',
    name: '快速工人模式',
    description: '大幅提升建造与挖掘效率（趣味加速选项）。',
    category: 'advanced',
    defaultSurvival: 'Disabled',
    defaultNoSweat: 'Disabled',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'Enabled', label: '开启' },
    ],
  },
  {
    id: 'Teleporters',
    name: '星球传送器',
    description: '允许在星群中生成跨星物资与复制人传送器。',
    category: 'world',
    defaultSurvival: 'Enabled',
    defaultNoSweat: 'Enabled',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'Enabled', label: '开启' },
    ],
  },
  {
    id: 'DemoliorDifficulty',
    name: '德米奥斯小行星撞击',
    description: '史前星球包巨型小行星撞击倒计时难度。',
    category: 'world',
    defaultSurvival: 'Default',
    defaultNoSweat: 'Easy',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'Easy', label: '宽松（300 周期）' },
      { id: 'Default', label: '默认（200 周期）' },
      { id: 'Hard', label: '紧迫（100 周期）' },
    ],
  },
  {
    id: 'SandboxMode',
    name: '沙盒模式',
    description: '允许房主/管理员使用沙盒笔刷工具（会禁用原版成就）。',
    category: 'advanced',
    defaultSurvival: 'Disabled',
    defaultNoSweat: 'Disabled',
    levels: [
      { id: 'Disabled', label: '关闭' },
      { id: 'Enabled', label: '开启' },
    ],
  },
];

export function createBuiltinFallbackCatalog(): CatalogData {
  return {
    source: 'builtin_fallback',
    fetchedAt: new Date().toISOString(),
    gameVersion: 'U60-fallback',
    protocolVersion: 38,
    dlcs: DEFAULT_DLCS,
    clusters: DEFAULT_CLUSTERS,
    storyTraits: DEFAULT_STORY_TRAITS,
    mixingOptions: DEFAULT_MIXING_OPTIONS,
    gameSettings: DEFAULT_GAME_SETTINGS,
  };
}

const SAMPLE_TRAIT_POOL: PreviewTrait[] = [
  { id: 'GeoActive', name: '地质活跃', description: '这颗星球拥有比平时更多的间歇泉与火山。', color: '#22c55e' },
  { id: 'MetalRich', name: '金属丰富', description: '精炼与原始金属矿脉储量显著增加。', color: '#38bdf8' },
  { id: 'LargeGlaciers', name: '巨型冰川', description: '地下分布大片极寒冰原，提供天然冷却源。', color: '#60a5fa' },
  { id: 'LushCore', name: '繁茂核心', description: '星球核心充满温和的森林生态与丰富的木材资源。', color: '#34d399' },
  { id: 'SlimeSplats', name: '菌泥斑块', description: '散布着零星菌泥与金汞齐矿袋。', color: '#a3e635' },
  { id: 'Volcanoes', name: '火山活动', description: '地下散布着多座活火山，可开发地热与火成岩。', color: '#f97316' },
  { id: 'IrregularOil', name: '不规则油田', description: '原油生态并未集中在底部，而是分散于星球各处。', color: '#a855f7' },
  { id: 'BouldersLarge', name: '巨型砾石', description: '地层中嵌有大型难以挖掘但蕴含矿物的巨石。', color: '#f59e0b' },
  { id: 'FrozenCore', name: '冰冻核心', description: '星球底部原本的岩浆海被冰冷坚冰取代。', color: '#38bdf8' },
  { id: 'SubsurfaceOcean', name: '地下海洋', description: '星球底部储存着海量盐水与水生资源。', color: '#06b6d4' },
];

function nextRand(state: { s: number }): number {
  state.s = (Math.imul(state.s, 1664525) + 1013904223) >>> 0;
  return state.s / 0x100000000;
}

export function resolveMixingConflicts(
  mixing: Record<string, string> | undefined,
  catalog: CatalogData,
): { cleaned: Record<string, string>; conflictsCleared: Array<{ optionId: string; reason: string }> } {
  const cleaned: Record<string, string> = { ...(mixing || {}) };
  const conflictsCleared: Array<{ optionId: string; reason: string }> = [];
  const byId = new Map(catalog.mixingOptions.map((m) => [m.id, m]));

  for (const optId of Object.keys(cleaned)) {
    const level = cleaned[optId];
    if (!level || level === 'Disabled') continue;
    const def = byId.get(optId);
    if (!def?.conflictsWith) continue;
    for (const conflictId of def.conflictsWith) {
      if (cleaned[conflictId] && cleaned[conflictId] !== 'Disabled') {
        const conflictDef = byId.get(conflictId);
        cleaned[conflictId] = 'Disabled';
        conflictsCleared.push({
          optionId: conflictId,
          reason: `「${conflictDef?.name || conflictId}」与「${def.name}」互斥，已自动关闭`,
        });
      }
    }
  }
  return { cleaned, conflictsCleared };
}

export function buildOfflinePreview(req: PreviewRequest, catalog: CatalogData): PreviewResponse {
  let cluster = catalog.clusters.find((c) => c.id === req.clusterId) || catalog.clusters[0];
  let seed = typeof req.seed === 'number' && Number.isFinite(req.seed) && req.seed >= 0
    ? Math.floor(req.seed)
    : Math.floor(Math.random() * 2_000_000_000);

  // Support parsing ONI coordinate strings like PREFIX-SEED-0-0-0
  if (req.coordinate && req.coordinate.trim()) {
    const parts = req.coordinate.trim().split('-');
    // Find the first numeric segment >= 4 digits (or any integer segment after prefix)
    const numericIdx = parts.findIndex((p, idx) => idx > 0 && /^\d+$/.test(p));
    if (numericIdx > 0) {
      const prefixCandidate = parts.slice(0, numericIdx).join('-').toUpperCase();
      const matched = catalog.clusters.find((c) => c.prefix.toUpperCase() === prefixCandidate);
      if (matched) cluster = matched;
      const parsedSeed = Number(parts[numericIdx]);
      if (Number.isSafeInteger(parsedSeed) && parsedSeed >= 0) {
        seed = parsedSeed;
      }
    }
  }

  const { cleaned, conflictsCleared } = resolveMixingConflicts(req.mixing, catalog);
  const rng = { s: (seed ^ 0x9e3779b9) >>> 0 };

  const activeMixingLabels = Object.entries(cleaned)
    .filter(([, val]) => val && val !== 'Disabled')
    .map(([id]) => catalog.mixingOptions.find((m) => m.id === id)?.name || id);

  const worldDefs = cluster.worlds && cluster.worlds.length > 0
    ? cluster.worlds
    : Array.from({ length: Math.min(cluster.planetCount, 32) }, (_, idx) => {
        const role: 'start' | 'home' | 'outer' =
          idx === 0 ? 'start' : idx < cluster.homeCount ? 'home' : 'outer';
        const isClassic = cluster.startStyle === 'classic' || cluster.category === 'classic';
        const sizeLabel =
          role === 'outer'
            ? '128×153'
            : isClassic
              ? '240×380'
              : cluster.startStyle === 'mixed' && idx % 2 === 0
                ? '240×380'
                : '160×274';
        return {
          worldId: `${cluster.id}/world_${idx}`,
          name: role === 'start' ? '主星 · 起始世界' : role === 'home' ? `可认领母星 #${idx + 1}` : `外星资源星 #${idx + 1 - cluster.homeCount}`,
          role,
          sizeLabel,
          ringRange: role === 'start' ? '环 0-2' : role === 'home' ? '环 3-5' : `环 ${6 + (idx % 6)}-${8 + (idx % 6)}`,
          biome: role === 'outer' ? '外星资源生态' : '宜居混合生态',
          dlcId: undefined as string | undefined,
        };
      });

  const planets: PreviewPlanet[] = worldDefs.map((w, index) => {
    const [wStr, hStr] = w.sizeLabel.split(/[×x]/);
    const width = Number(wStr) || 160;
    const height = Number(hStr) || 274;
    const ringMatch = w.ringRange.match(/(\d+)\s*-\s*(\d+)/);
    const ringMin = ringMatch ? Number(ringMatch[1]) : index === 0 ? 0 : 3;
    const ringMax = ringMatch ? Number(ringMatch[2]) : ringMin + 2;

    const traitCount = w.role === 'outer' ? (nextRand(rng) > 0.55 ? 1 : 0) : 1 + Math.floor(nextRand(rng) * 3);
    const traits: PreviewTrait[] = [];
    const used = new Set<string>();
    for (let t = 0; t < traitCount; t++) {
      const pick = SAMPLE_TRAIT_POOL[Math.floor(nextRand(rng) * SAMPLE_TRAIT_POOL.length)];
      if (!used.has(pick.id)) {
        used.add(pick.id);
        traits.push(pick);
      }
    }

    const meteorSeasons =
      w.role === 'start'
        ? ['温和尘埃流星']
        : w.worldId.includes('Regolith')
          ? ['铁陨石雨', '金汞齐陨石雨', '铜陨石雨']
          : w.worldId.includes('Tundra') || w.worldId.includes('Ceres')
            ? ['冰雪流星雨']
            : ['标准太空流星'];

    return {
      index,
      worldId: w.worldId,
      name: w.name,
      role: w.role,
      sizeLabel: w.sizeLabel,
      width,
      height,
      ringMin,
      ringMax,
      traits,
      meteorSeasons,
      biomes: [w.biome || '综合生态', w.role === 'outer' ? '太空表层' : '地下矿脉'],
      mixingApplied: index === 0 ? activeMixingLabels.slice(0, 3) : [],
      dlcId: w.dlcId,
    };
  });

  const coordinate = `${cluster.prefix}-${seed}-0-0-0`;

  return {
    source: 'offline_estimate',
    clusterId: cluster.id,
    clusterName: cluster.name,
    seed,
    coordinate,
    appliedMixingSettings: cleaned,
    conflictsCleared,
    planets,
    warnings: [
      '当前游戏引擎桥接未在线，显示离线预估星图；连接 188 引擎或点击「刷新游戏目录」后可获取 100% 游戏引擎原生特质预览。',
    ],
  };
}
