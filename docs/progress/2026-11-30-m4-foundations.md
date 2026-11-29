# M4 基础：兴趣组 ID、稳定玩家身份、认领规则、宇宙布局 v1（2026-11-30）

- 分支：`m4/foundations`（基于 `liweijin` @ `ce948922`），只推送到 fork，由 owner 实机验证后合并。
- 计划：`docs/plans/2026-11-30-server-mode-shared-universe.md` §1.3、§1.4、§2.4、§2.5。
- 状态：8ka 编译 0 错误、警告去重 265（与基线相同，改动文件没有新警告），核心测试 69/69（原 35 + 新 34）。**未做任何实机运行**（188 被占用），§5 列出需要在 188 上确认的项目。

## 1. 改动

### 1.1 兴趣组 ID 不再串号（`c85298b4`）

- 旧公式 `(worldId+1)*10000 + cy*100 + cx`：任一轴的区块号超过 99（全局网格 1600 格）就和别的区块、别的世界串号。ONI 把所有星球并排放进一张全局网格（`BestFit.BestFitWorlds`：按高度降序、每列高度上限为最高星球 +32，Spaced Out 再加 136 格火箭内舱区），共享宇宙估计约 1850×306 格，必然越界。
- 新公式在 `Shared/OxySync/InterestGroupIds.cs`（纯逻辑，核心测试覆盖）：bit 30 = 1（区块标记）、bit 28–29 = 0（保留）、bit 20–27 = 世界 ID（0–255，`Grid.WorldIdx` 是 byte）、bit 10–19 = 区块 y、bit 0–9 = 区块 x（每轴 1024 块 × 16 格 = 16384 格）。ID 恒为正，`-1`（广播）和 API Mod 通过 `[InterestGroup]` / `[SyncVar(InterestGroup = n)]` 自选的小整数组永远不会撞上区块组。
- `WorldChunkHelper` 只做格子到区块的换算并委托给 `InterestGroupIds`；视口矩形先裁到网格范围，越界区块坐标钳到 0–1023（只有网格外才会发生）。
- 调用点：`OxySyncManager`（2 处）、`PlayerCursorPacket.UpdateChunkSubscriptions`、`NetworkingOverlayMode` 都只调用 `WorldChunkHelper`，签名不变；没有任何地方解码过组 ID。叠加层标签和 DevTool 改为显示 `wN chunk x,y`。`InterestGroupSubscribePacket` 线格式不变（自身标注为未使用）。

### 1.2 稳定玩家身份（`cb801e2e`、`e9f6a187`）

- **玩家键**（`Shared/SharedUniverse/PlayerKey.cs`）：`steam:<SteamID64>`、`guid:<32 位小写 hex>`、`conn:<id>`（对方没发键时的会话内兜底，不持久化、不能认领星球）。规范化后只有一种写法（去空白、小写、拒绝前导零/空 GUID/超长）。
- **本机键**（`ONI_Together/SharedUniverse/LocalPlayerKey.cs`）：Steam 传输用 SteamID；LAN/自定义传输首次使用时生成 GUID，写到 Mod 共享配置目录的 `player_key.txt`（与 `config.json` 同目录：`POptions.GetConfigFilePath(typeof(Configuration))` → `mods/config/<staticID>/`，Mod 更新不会清掉）。写不进去时只在本次运行内存里用一个 GUID（日志警告）。环境变量 `ONI_TOGETHER_PLAYER_KEY` 可覆盖（测试用）。
- **握手**：`GameStateRequestPacket` 末尾追加 `PlayerKey`、`PlayerName` 两个字符串（客户端请求和主机回包都带，回包里是主机自己的键）。主机在协议校验通过后调用 `PlayerIdentityService.OnClientHandshake`。
- **主机注册表**（`Shared/SharedUniverse/PlayerRegistry.cs`，纯逻辑）：键 ↔ 当前连接 ID ↔ 显示名。结果分 `NewPlayer` / `Reconnected`（LAN 重连换了 `peer.Id + 2` 仍是同一个键）/ `Refreshed`（加载存档后同一连接的第二次握手）/ `Moved`（旧连接还没断，键已经出现在新连接上，旧绑定作废）/ `Rejected`；连接 ID 被回收给另一个键时，旧键标为离线（`DisplacedKey`）。离线玩家保留（名字、母星都在），名字去控制字符、截到 48 字符且不切断代理对。
- **钩子**：`MultiplayerSession.RemoveConnectedPlayer`（三种传输的断线都走这里）→ 解绑；`MultiplayerSession.Clear()` → 全部离线；监听服务器的主机自己在第一次握手时补登记。Steam 下以 SteamID 为准（客户端自报的键不一致只记日志，不是认证）。
- **TestHarness**：新命令 `universe`，输出 `localKey= cluster= sharedUniverse= saved= players= online= [键=名字@连接 home=…] claimable=[…] unclaimed=[…]`。

### 1.3 认领规则与存档组件（`cb801e2e`）

- `HomeWorldClaims`（纯逻辑）：每个持久键最多一颗母星；只能认领可认领列表里且无人认领的星球；`Release`（放弃，星球连同殖民地重新开放）、`Transfer`（转给还没有母星的玩家）、`ReleaseWorld`（主机/管理员按星球释放）；`Import` 按同样规则恢复，被拒的逐条返回供日志。
- `UniverseState` / `UniverseSaveData`（纯逻辑）：玩家键、名字、母星（-1 = 无）三条平行列表 + 可认领星球 ID + "已解析"标志。`Capture` 跳过 `conn:` 键，母星主人不在名单里时也会保存；`Restore` 容忍长度不一致、坏键、重复认领和更高的数据版本（逐条警告，不抛异常）。
- `SharedUniverseState`（`ONI_Together/SharedUniverse/`）：`[SerializationConfig(MemberSerialization.OptIn)]` 的 `KMonoBehaviour`，`[Serialize]` 字段就是上述列表，`[OnDeserialized]` / `[OnSerializing]` 与纯模型互转。由 `SaveGame.OnPrefabInit` 后缀 `AddOrGet` 挂到存档对象上（与原版在同一方法里加 `EntombedItemManager`、`WorldGenSpawner` 的方式相同）。仅在星团 ID 为 `clusters/OniTogetherSharedUniverse` 时，按 `WorldContainer.worldName`（世界生成文件路径，如 `expansion1::worlds/TerraMoonlet`）找出 6 颗母星记为可认领；解析是惰性的（`OnSpawn`、首次握手、存档前、`universe` 命令），因为 SaveGame 生成时世界容器可能还不存在。
- 本切片**没有**认领命令、UI 和起始基地/复制人生成（M4 认领流程）；纯逻辑和存档已就绪。

### 1.4 宇宙布局 v1（`f14106de`）

- 文件：`ONI_Together/ModAssets/worldgen/clusters/OniTogetherSharedUniverse.yaml`（自己编写，只按 ID 引用游戏的世界和 POI，没有复制游戏文件）。`Directory.Build.targets` 会把 `ModAssets/**` 原样复制到 Mod 目录，8ka 输出里确认有 `worldgen/clusters/OniTogetherSharedUniverse.yaml`。
- 星团 ID：`clusters/OniTogetherSharedUniverse`（Mod 顶层 `worldgen/` 被 KMod 叠加到 `StreamingAssets/`，基础作用域，没有 `::` 前缀）。名字/描述字符串在 `Db.Initialize` 后缀里 `Strings.Add`，避免改 `STRINGS.cs` 热点文件。
- `requiredDlcIds: [EXPANSION1_ID, DLC2_ID, DLC4_ID, DLC5_ID]`，`clusterCategory: SpacedOutStyle`，`coordinatePrefix: ONITSU-C`，`numRings: 14`，`startWorldIndex: 0`，不设 `worldMixing`、`clusterTags`、`startingMinions`。
- 世界（16 颗，按放置顺序）：

| 环 | 世界 | 说明 |
| :--- | :--- | :--- |
| 0 | `expansion1::worlds/TerraMoonlet` | 母星 1，起始世界（原版起始基地 + 初始复制人），buffer 3 |
| 3–5（实际 4–5） | `ForestMoonlet`、`SwampMoonlet`、`dlc4::PrehistoricSpacedOutAsteroid`、`dlc5::AquaticSpacedOutAsteroid`、`dlc2::CeresSpacedOutAsteroid` | 母星 2–6，buffer 3：中心 buffer 3 让第 3 环空出，相邻母星至少隔 4 格 |
| 6–10 | `IdealLandingSite`、`MetalHeavyLandingSite`、`OilyMoonlet`、`MarshyMoonlet`、`WaterMoonlet`、`MooMoonlet`、`SmallRadioactiveLandingSite` | 共享，早中期火箭 |
| 9–13 | `TundraMoonlet`（自带时空裂缝开启器）、`RegolithMoonlet`、`NiobiumMoonlet`（最外圈） | 共享，后期火箭 |

- POI：时空裂缝（11–13 环，`guarantee: true`）；6 种与母星生态对应的矿区（3–7 环）；有机质 ×3；中圈/外圈可采集 POI；遗物 POI。放不下的 POI 只记警告（`There is no room for a Space POI`），不会让世界生成失败。
- 与计划 §2.5 的差异：起始世界必须在第 0 环（`startWorldIndex` 的放置规则是 0–0，代码先把起始世界放在 `AxialI.ZERO`），所以"最稀有资源放中心"改成放最外圈；中心的 Terra 母星离其他母星最近。
- 世界格子估计：6×160×274 + 共享星球约 11.5 万 ≈ 37.8 万格有效格；全局网格约 1850×306 ≈ 57 万格（含空隙和火箭内舱区），与计划的 46 万同量级。

### 1.5 协议版本 3

`ProtocolCompatibility.CurrentProtocolVersion` 2 → 3，一次覆盖本切片全部线格式变化：握手包新增两个字段；兴趣组 ID 公式（不上线，但主机和客户端的 DevTool/叠加层要一致）。v2 对端在版本校验处被拒；`Deserialize` 对缺少新字段的旧包读成空字符串（只在 `BypassProtocolCompatibilityChecks` 时可能用到：Steam 仍按 SteamID 得到键，LAN/自定义得到会话内的 `conn:` 兜底键）。

### 1.6 测试（`2abead65`）

`tests/ONI_Together.Core.Tests/SharedUniverseTests.cs`（34 项，`Program.cs` 只加一行 `Concat`，`.csproj` 链接 `Shared/OxySync/InterestGroupIds.cs` 和 `Shared/SharedUniverse/*.cs`）：7 个世界 × 全部 1024×1024 区块往返、256 个世界的边界往返、1850×306 网格 16 个世界无重复、旧公式串号的反例、正数/标记位、越界拒绝与钳位、矩形收集与裁剪、描述文本；键的规范化/拒绝/会话键；注册表新玩家、LAN 换 ID 重连、二次握手、旧连接作废、ID 回收、会话结束、名字清洗、遗忘、坏键；认领一次、各类拒绝、会话键不能认领、释放、转让、管理员释放、导入；存档往返、容错恢复、过滤会话键与孤立认领、可认领列表更新；布局匹配，以及 YAML 与 `SharedUniverseLayout` 一致（名字键、DLC、16 颗、母星顺序、唯一起始世界在第 0 环、所有环 < numRings）。

## 2. 设计决定

1. **LAN 用 GUID 而不是 SteamID**：ONI 必须登录 Steam 才能启动，LAN 玩家其实也有 SteamID；但 188 上主机和客户端两个实例用同一个 Steam 账号，SteamID 会相同。GUID 文件放在 Klei 根目录下的 Mod 配置目录，TestHarness 的 `ONI_TOGETHER_KLEI_ROOT` 重定向（`Util.GetKleiRootPath` 补丁，`KMod.Manager.GetDirectory()` 由它推出）让每个实例各有一份。
2. **键带前缀**：`steam:` / `guid:` / `conn:` 互不相交，日后混用传输也不会撞号；只有前两种能拥有母星。
3. **注册表在存档组件里**：`SharedUniverseState.Instance.Model.Players`；连接绑定只在会话内有效，名字和母星随存档。客户端也会从存档读到这些数据（键不是秘密，见 `AGENTS.md`：身份不是安全边界）。
4. **每个存档都挂组件**：普通殖民地里只多出已知玩家名单；不带本 Mod 读档时 `SaveLoadRoot.LoadInternal` 对找不到的组件直接 `SkipBytes`，不报错。
5. **平行列表而不是嵌套类型**：KSerialization 原生支持 `List<string>` / `List<int>`，模板按字段名匹配，以后加字段向后兼容；校验逻辑全部在纯代码里测试。
6. **兴趣组保留标记位**：bit 30 让区块组和自定义组（以及旧公式的 ID）可区分，`Describe` 和以后的诊断都能直接解码。
7. **只碰热点文件的最小行数**：`GameStateRequestPacket`（字段 + 读写 + 1 行钩子）、`MultiplayerSession`（2 行）、`ProtocolCompatibility`（常量 + 注释）、`TestHarness`（1 个 case）、`DevToolMultiplayer`（5 处显示）、`NetworkingOverlayMode`（1 行）；新代码都在 `ONI_Together/SharedUniverse/` 和 `Shared/SharedUniverse/`。

## 3. ONI API 核查（8ka 只读反编译 U60-764961，ilspycmd 8.2，输出只在 8ka 的 `/tmp/m4-decomp`，未进仓库）

- `SaveGame.OnPrefabInit`（protected override）里原版就 `AddComponent<EntombedItemManager>()` / `WorldGenSpawner`；`SaveManager.Save` 先写 `SaveGame.Instance` 的 `SaveLoadRoot`；`SaveLoadRoot` 对每个没有 `[SkipSaveFileSerialization]` 的 `KMonoBehaviour` 以 `GetType().ToString()` 为名写入；读档时找不到组件就跳过数据。
- `KSerialization.DeserializationTemplate` 收集 `System.Runtime.Serialization.OnDeserializing/OnDeserialized`（`SaveGame` 自己用 `[OnSerializing]`）。
- `KMod.Mod.AddDirectory`：顶层 `strings`/`codex`/`elements`/`templates`/`worldgen` 目录标记 `Content.LayerableFiles`；`KMod.Directory` 用 `new AliasDirectory(root, root, Application.streamingAssetsPath, isModded: true)` 叠加到 StreamingAssets。
- `ProcGen.SettingsCache.LoadFiles`：对每个已订阅的 `RELEASED_VERSION` 读 `StreamingAssets/worldgen/`（作用域 `""`）或 `dlc/<目录>/worldgen/`（作用域 `<目录>::`）；`ClusterLayout.GetName(path, prefix)` = `prefix + "clusters/" + 文件名`；`IsCorrectDlcSubscribed` 按 `requiredDlcIds` 过滤；`Worlds.LoadReferencedWorlds` 按带作用域的名字从对应 DLC 目录加载世界，所以基础作用域的星团可以引用 `dlc2::`/`dlc4::`/`dlc5::` 世界。
- `ProcGenGame.Cluster`：`InitializeWorlds` 把 `startWorldIndex` 的放置标为 `startWorld`（→ `isStartingWorld`）；`AssignClusterLocations` 按文件顺序在 `allowedRings`（上限 `numRings-1`）里随机选空格，`buffer` 失败时降到 2 再试，再失败才让世界生成失败；`worldMixing.additionalWorldTemplateRules` 只在实际发生混合时生效（所以不写 `worldMixing` 也不会丢时空裂缝开启器，它在 `TundraMoonlet.yaml` 自己的规则里）。
- `TemplateSpawning.SpawnStartingTemplate` 只看 `world.startingBaseTemplate` 是否为空，**不看是不是起始世界**（原版的跃迁世界 `WarpOilySwamp` 也是这样拿到 `warpworldSwampBase`）。因此 6 颗母星在世界生成时都会盖上各自的起始基地（`bases/sandstoneBase` 里有 `Headquarters` 打印舱和 `RationBox`）。
- `Immigration` 遍历 `Components.Telepads`；`GameUtil.GetTelepad(worldId)` 按世界找打印舱；`NewBaseScreen` 只在 `ClusterManager.GetStartWorld()` 的打印舱生成初始复制人；`Telepad` 有一处只触发起始世界打印舱的事件。
- `WorldContainer.worldName = world.Settings.world.filePath`；`ClusterManager.INVALID_WORLD_IDX = 255`；`CustomGameSettings` 读档时找不到星团 ID 会回退到默认星团（所以所有对端都必须装本 Mod，本来也必须）。
- PLib `POptions.GetConfigFilePath`：`SharedConfigLocation` 时为 `Manager.GetDirectory()/config/<staticID>/config.json`。

## 4. 验证（8ka，`~/oni-build/wt-m4`，独立于 liweijin 工作区）

工作区：`git clone` 全量 bundle 到 `~/oni-build/wt-m4/Oxygen_Not_Included_Together`，`Directory.Build.props.user` 复制自主工作区、只把 `ModFolder` 改成 `~/oni-build/mod-output-m4`；脚本 `oni_build_test_8ka_m4.sh`（`oni_build_test_8ka.sh` 的副本，换了路径和分支名，额外打印输出目录里的 worldgen 文件）。命令：`git bundle create m4-N.bundle ce948922..m4/foundations` → `scp` 到 `8ka:/tmp/` → `bash /tmp/oni_build_test_8ka_m4.sh /tmp/m4-N.bundle`。

基线（`ce948922`，未改动）：

```text
head=ce948922 docs+harness: M2 pause-policy progress, guarded 188 scenarios
warnings=530 unique=265
BUILD_EXIT=0
9c3fe1c4e2b3bfd204f9782512ae2d790b2b536aaa3acd49fbd4d5a5666599a3  /home/jlw/oni-build/mod-output-m4/ONI_Together_dev/ONI_Together.dll
RESULT 35 passed, 0 failed
TESTS_EXIT=0
```

最后一个代码提交（`e9f6a187`；之后只有本文档）：

```text
head=e9f6a187 fix(universe): resolve claimable homes before the first handshake binds players
warnings=530 unique=265
BUILD_EXIT=0
9c27a568868143665fd1f97bb3f6fdf08408405e08d292d2f7388372e622d51b  /home/jlw/oni-build/mod-output-m4/ONI_Together_dev/ONI_Together.dll
minimumSupportedBuild: 764025
version: 0.8.1-alpha
APIVersion: 2
worldgen/clusters/OniTogetherSharedUniverse.yaml
RESULT 69 passed, 0 failed
TESTS_EXIT=0
```

- 构建日志里改动文件（`SharedUniverse`、`InterestGroupIds`、`WorldChunkHelper`、`GameStateRequestPacket`、`MultiplayerSession`、`TestHarness`、`DevToolMultiplayer`、`NetworkingOverlayMode`、`ProtocolCompatibility`）没有任何警告；测试工程没有警告。
- 合并后的 `ONI_Together.dll` 里有 `ONI_Together.SharedUniverse.*`（含两个 Harmony 补丁类）和 `Shared.SharedUniverse.*`、`Shared.OxySync.InterestGroupIds`（`ilspycmd -l c`）。
- 这只是编译和纯逻辑测试，**不是**运行时验证。

## 5. 需要在 188 上实机验证

身份与握手（LAN 双实例即可）：

1. 主机、客户端日志各有一行 `[SharedUniverse] Created player key guid:…… at <路径>`，路径在各自重定向的 Klei 根下的 `mods/config/<staticID>/player_key.txt`；第二次启动变成 `Loaded player key`，键不变。
2. 客户端加入后主机 `universe`：两名玩家，客户端 `@2`（或当时的 LAN ID），主机 `@1`；日志 `NewPlayer: guid:……`。加载存档后的第二次握手不应再出现 `NewPlayer`（应为静默的 `Refreshed`，或换了连接时的 `Moved`/`Reconnected`）。
3. 客户端退出再加入（LAN ID 变化）：`went offline` → `Reconnected`，键和名字不变；`universe` 里玩家数不增加。
4. 主机存档、重开读档：`universe` 里之前的玩家以 `@offline` 出现（`Loaded N known players` 日志）。不带本 Mod 的原版读同一存档应无报错（组件数据被跳过）。
5. 协议：旧版本（v2）客户端连 v3 主机应显示 `PROTOCOL_MISMATCH`。
6. Steam 路径（需要两台机器/两个账号）：键为 `steam:<id>`，日志无 `sent key … using its SteamID` 警告。

兴趣组：

7. 普通存档（如"仓库"）冒烟与基线一致（`scenario_smoke.ps1`）：census 差异不变大，叠加层标签显示 `wN chunk x,y`，DevTool 订阅列表可读。
8. 共享宇宙存档里，到全局网格 x > 1600 的星球（`seed` 命令打印 `grid=W×H`）建造/开关建筑，客户端能收到更新（旧公式在那里串号）。

宇宙布局（开放问题）：

9. 新游戏界面的 Spaced Out 风格页签里出现"ONI Together Shared Universe"，名字/描述不是 `MISSING.STRINGS…`；需要四个 DLC 都启用，少一个时不应出现。
10. 世界生成成功：日志没有 `Could not find a spot in the cluster`（有也只能是降 buffer 后成功）；记录 `There is no room for a Space POI` 的条数；记录实际网格大小、生成耗时、存档大小。
11. **起始型星球作为非起始星球**：按反编译，5 颗非起始母星在世界生成时就会盖上起始基地（打印舱 `Headquarters` + 配给箱）。要确认：是否真的生成了 6 个打印舱；非起始母星是否默认未发现；`Immigration` 的"可打印"提示是否出现在所有打印舱；原版在非起始世界上的打印舱是否有异常（例如只对起始世界打印舱触发的事件）；`universe` 的 `claimable=` 是否正好 6 个 ID。如果这条成立，计划 §2.4 的"认领时 `TemplateLoader.Stamp` 起始基地"应改为"认领时在 `GameUtil.GetTelepad(homeWorldId)` 生成初始复制人并 `SetDiscovered`"。
12. DLC ID：`DLC2_ID` / `DLC4_ID` / `DLC5_ID` 取自原版星团文件，需确认缺 DLC 时星团被隐藏、全部启用时可选。
13. 没有设置星团标签（`CeresCluster`、`PrehistoricCluster`/`DemoliorImperative`、`AquaticCluster` 等）：DLC 的星团级剧情（例如史前包的大型撞击）、音乐和图鉴解锁预计不会触发；确认各 DLC 母星的动植物、生态仍正常生成，并请 owner 决定要不要加回某些标签。
14. 火箭距离：母星在 4–5 环、彼此至少 4 格，共享星球 6–13 环；按实际星图看早期火箭能否互访，必要时调 `allowedRings`。

## 6. 合并到 `liweijin` 的说明

- 合并前在 8ka 上对合并结果重跑编译和核心测试。预期冲突点：
  - `ProtocolCompatibility.cs`：若 `liweijin` 同时提升了版本号，取两者最大值 + 1，保留两段注释。
  - `GameStateRequestPacket.cs`：两个新字段追加在包尾；若 `liweijin` 也在包尾加字段，两边顺序必须一致（建议把本分支的两个字段放在最后）。
  - `WorldChunkHelper.cs`：整体改写；`liweijin` 对它的任何修改都要在 `InterestGroupIds` 之上重做。
  - `MultiplayerSession.cs`（`Clear` 与 `RemoveConnectedPlayer` 各 1 行）、`TestHarness.cs`（1 个 case + 注释行）、`DevToolMultiplayer.cs`（5 处显示）、`NetworkingOverlayMode.cs`（1 行）、`tests/ONI_Together.Core.Tests/Program.cs`（数组后 1 行）、`.csproj`（2 行）：都是小块，冲突时手工合并即可。
- 合并后同步文档：`AGENTS.md` 基线里的 `CurrentProtocolVersion = 2` 改为 3；计划 §1.4 兴趣组公式一条标为已修；§2.4 起始基地的说法按 §5 第 11 条的结果修改；§2.5 的"前提：兴趣组公式"标为完成；根目录 `PROGRESS.md` 记一条。
- 所有客户端和主机必须同时升级到 v3（协议版本已提升）。

## 7. 下一步（M4 认领流程）

- `ClaimHomeWorld` 命令包（客户端 → 主机），主机用 `HomeWorldClaims.TryClaim` 判定后广播结果；客户端首次进入共享宇宙且没有母星时弹出选择界面（未认领列表来自 `GetUnclaimedWorlds`）。
- 认领后：`SetDiscovered`、在该星球打印舱生成初始复制人（参照 `NewBaseScreen.SpawnMinions`），按 D4 做每星球独立的打印计时。
- 监听服务器的主机是否自动认领起始世界 Terra（需要 owner 决定）。
- 把认领结果同步给已在线的客户端（目前客户端只在读档时从存档拿到）。
