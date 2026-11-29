# 合并 M4 认领流程到 `liweijin`（2026-11-30）

- 来源：`origin/m4/claim-flow` @ `dfcae368`（内容见 `docs/progress/2026-11-30-m4-claim-flow.md`）；目标：`liweijin` @ `183592aa`（M4 基础合并后）；合并基 `d6778885`（`m4/foundations`）。
- 提交（临时分支 `merge/m4-claim-flow`，验证后快进 `liweijin`）：`68d91238`（合并 + 协议 5）、`72ed2895`（换种子重试世界生成、`worlds` / `claim … force`、端到端场景）、`98beccd7`（星团布局 v2）、`7de16bc7`（主机打开每颗母星的起始基地、实体日志、UTF-8 JSON）、`9f448434`（客户端不生成世界生成实体、母星基地的树枝、认领快照）、本文档与基线文档。
- 结果：8ka 0 错误、警告不变（265）、核心测试 124/124（`9f448434`）；188 回归与 M4 基础合并一致（冒烟两轮逐对象差异 0、census −8，`scenario_pause.ps1 -Server` 11/11，`scenario_identity.ps1` 12/12）；共享宇宙端到端 57/58 PASS：新建宇宙（16 颗星、6 个打印舱）、客户端和主机认领、拒绝路径、存档读档重进、3 倍速 3 分钟后全部星球逐对象差异 0，唯一未过的是首个会话认领后 diff 里客户端丢掉的 17 根树枝（§5 第 1 条）。实机跑出 8 个问题并修复（§4）。

## 1. 合并决定

文本冲突 4 个文件，加上任务里预计会冲突、实际自动合并的几处：

| 文件 | 处理 |
| :--- | :--- |
| `ONI_Together/Networking/ProtocolCompatibility.cs` | 两边都是 4、线格式不同（`liweijin` = M3 + 基础；`claim-flow` = 基础 + 三个认领包）。合并后 **`CurrentProtocolVersion = 5`**，两段注释合成一段，任一个 v4 分支单独构建的对端都在版本校验处被拒。 |
| `ONI_Together/DebugTools/TestHarness.cs` | 只有命令说明注释冲突：`entities` / `entdiff` 和 `claims` / `claim` / `save` 两行都保留；两边新增的 `case`、`AutoFlow` 的 `new` 分支、`EntityJournal.Install` / `Tick` 自动合并。 |
| `tools/runtime-harness/scenario_universe.ps1`（add/add） | 两边各写了一个同名脚本。`liweijin` 的玩家身份场景（仓库存档，12 项）改名 **`scenario_identity.ps1`**（运行目录后缀 `-identity`，内容不变）；`scenario_universe.ps1` 保留 `claim-flow` 的认领场景原样（合并提交里与 `dfcae368` 逐字节相同，`m4/claim-ui` 以后合并时这个文件只有本分支的改动），之后在 `72ed2895` / `7de16bc7` 扩展成端到端场景（§3.2）。 |
| `tools/runtime-harness/README.md` | 两个脚本都列出，命令示例各一行。 |
| `Shared/SharedUniverse/HomeWorldClaims.cs`、`tests/…/SharedUniverseTests.cs` | **没有冲突**：`claim-flow` 把 `TryClaim` 拆成 `Evaluate` + `CheckClaim`，`liweijin` 的 `eac75e43` 改的是 `TryGetHome` / `Release`，不在同一块。合并结果保留 `eac75e43`（没找到时报 -1）和它的测试；`SharedUniverseTests.cs` 只有 `liweijin` 改过。`m4/claim-ui` 已把同一修复摘成 `56fff584`，以后合并是同样的改动。 |
| `launch_instance.ps1`、`oni_ctl.ps1`、`scenario_smoke.ps1` | 没有冲突：`launch_instance.ps1` 只有 `claim-flow` 改（`env.txt` 一次性环境变量），`oni_ctl.ps1`（`Save-OniArtifacts`）和 `scenario_smoke.ps1`（逐对象 diff）只有 `liweijin` 改。 |
| `Program.cs`、`.csproj`、`ClientReadyStatusPacket.cs`、`PlayerIdentityService.cs`、`SharedUniverseState.cs`、`UniverseState.cs` | 自动合并：`tests = tests.Concat(SharedUniverseTests.All).Concat(ClaimFlowTests.All)` 与 `liweijin` 的 `}.Concat(EntityDiffTests.All)…` 各在一行；`.csproj` 的 `Shared/SharedUniverse/*.cs` 通配已包含新文件。 |

语义检查：

- M3 实体对账（`EntityReconciler.Counts`）对散物排除了 `MinionIdentity`、`CreatureBrain` 和 `Health`，建筑只看 `BuildingComplete`，所以认领时打印的复制人不进对账，只走 `MinionDeliverPatch` → `TelepadEntitySpawnPacket`；逐对象导出（`EntityDump`）照样包含它们。
- 认领流程只在共享宇宙存档里生效（`IsSharedUniverse`），仓库存档上的冒烟、暂停、身份场景不受影响（§3.1）。

## 2. 8ka 构建与核心测试

脚本 `data/oni-together/oni_build_test_8ka_br.sh <bundle> [分支] [警告正则]`（`oni_build_test_8ka.sh` 加分支参数、去重警告数、改动文件的警告、Mod 输出里的 worldgen 文件；控制机上，不在仓库里）。8ka 工作区开始时停在 `eac75e43`，bundle 依次为 `eac75e43..68d91238`、`68d91238..72ed2895`、`72ed2895..98beccd7`、`98beccd7..7de16bc7`、`7de16bc7..9f448434`；8ka 工作区现在停在 `9f448434`（本地分支 `merge/m4-claim-flow`），下一个 bundle 从这里起算。

| 提交 | 编译 | 警告（去重） | 核心测试 | `ONI_Together.dll` SHA-256 |
| :--- | :--- | :--- | :--- | :--- |
| `68d91238` 合并 | `BUILD_EXIT=0`，0 错误 | 530（265） | **120/120**（`liweijin` 92 + `ClaimFlowTests` 28） | `98d573c3…e5da077` |
| `72ed2895` | 0 错误 | 530（265） | 122/122（+ 强制请求、下一个种子） | `eb9f85a1…5f1b0e` |
| `98beccd7` | 0 错误 | 530（265） | 122/122（布局测试多一条断言） | `232930a1…39ebba` |
| `7de16bc7` | 0 错误 | 530（265） | 123/123（+ 母星基地圈） | `0fd5bfd1…55ebdc22` |
| **`9f448434`**（最终代码） | 0 错误 | 530（265） | **124/124**（+ 快照计入新复制人） | `c2e0be5c…1d42161` |

```text
head=9f448434 fix(sync): worldgen entities are spawned by the host only; claim snapshots count the new crew
warnings=530 unique=265
changed-file warnings (/SharedUniverse|ClaimFlow|TestHarness|ClientReadyStatusPacket|ProtocolCompatibility|EntityJournal|HomeBase|WorldGenSpawn|UniverseInfo/):
BUILD_EXIT=0
c2e0be5c790fe23f72fddd867765cca0929df75617f17d47cca45bfea1d42161  /home/jlw/oni-build/mod-output/ONI_Together_dev/ONI_Together.dll
minimumSupportedBuild: 764025
version: 0.8.1-alpha
APIVersion: 2
worldgen/clusters/OniTogetherSharedUniverse.yaml
RESULT 124 passed, 0 failed
TESTS_EXIT=0
```

- 警告数与基线（530 / 去重 265）相同，改动和新增的文件没有警告，测试工程 0 警告。

## 3. 188 验证

每轮都按 README 的护栏：开头 `Clear-OniTest`，每次启动前 `oni_mods.ps1 enable`，结束 `restored identical=True`，结束时 188 上没有 ONI / `Restarter` 进程；`deploy_mod.ps1` 每次核对 DLL 哈希。

### 3.1 回归（最终构建 `9f448434`，仓库存档，与 M4 基础合并对比）

开始前用 `restore_save_m4.ps1` 把测试存档恢复成 M4 之前的备份，结束后再恢复一次（`warehouse.sav restored identical=True`）。

| 场景 | 结果 | 细节 | M4 基础合并（`eac75e43`）对照 | 产物 |
| :--- | :--- | :--- | :--- | :--- |
| 冒烟 1（`-RunSeconds 45`） | divergent **0**，inFlight 2，internal 11 | census 4172 / 4164（−8），时钟 22744.1 / 22744.2，`UNPAUSE` 0，主机读档到开服 18 s、客户端加入 19 s，对账（客户端）`d0/37-mm17-req10-st0/13-built3-removed1-spawned1-moved8` | divergent 0，census −7 / −8 | `runs\20261130-070459` |
| 冒烟 2 | divergent **0**，inFlight 1，internal 14 | census 4171 / 4163（−8），时钟 22742.4 / 22742.5，`UNPAUSE` 0，对账 `d0/36-mm18-req11-st0/15-built3-removed1-spawned1-moved9` | 同上 | `runs\20261130-070727` |
| `scenario_pause.ps1 -Server -RunSeconds 20` | **11/11 PASS**，`failures=0` | 主机 16 s 就绪、客户端 19 s，加入后 +0.4 s 恢复，toggle 均 +0.4 s 跟随，时钟 22636.8 / 22636.8，census 4167 / 4157，客户端退出后 `hold=Empty` | 11/11 | — |
| `scenario_identity.ps1` | **12/12 PASS**，`failures=0`，`save restored identical=True` | 两个 `guid:` 键不变，再加入映射回同一条（`@3 → @3`，`Reconnected` 2 → 4），主机重新读档后两键都在，`Reconnected=2 NewPlayer=0` | 12/12 | `runs\20261130-070925-identity` |

- 实体日志现在挂上了全部包（§4 第 7 条），所以 `journal=` 比 M4 基础合并时多（主机 1219、客户端 1336，之前 1067 / 1185），diff 结论不变。
- 每轮结束 `restored identical=True`；最后 `mods.json identical to backup=True`，188 上没有 ONI 进程，开发版 DLL 是 `c2e0be5c…1d42161`。
- 188 看门狗在 06:5x 标记过 pid 1320（路径读不到、3 分钟没有 `results.txt`）：那是最终端到端那一轮第一阶段的主机（场景输出 `running pid=1320 session=2 path=D:\oni-test\host\OxygenNotIncluded.exe`），它在 `save` 后按脚本退出，之后的 pid 12428 / 28128 是读档和重进的两个实例，结果可信。

### 3.2 共享宇宙端到端（`scenario_universe.ps1`，监听服务器，LAN，主机 + 客户端）

`claim-flow` 自带的场景在 `68d91238` 上第一步就失败（种子 424242 世界生成失败），之后每个修复各跑一轮：

| 构建 | 结果 | 发现 |
| :--- | :--- | :--- |
| `68d91238`（合并，原场景） | 世界生成 FAILED，`aborted=True` | 坏种子即停（§4 第 1 条） |
| `72ed2895` | 5 个种子全部失败，`aborted=True` | 424244–424246 都败在 OilyMoonlet（§4 第 2 条） |
| `98beccd7` | 424244 生成成功、开服；`worlds` 解析失败中止 | 只有 w0 有打印舱（§4 第 3 条）；中文 JSON（§4 第 8 条） |
| `7de16bc7`（`-Seed 424244`） | `failures=3` | 认领后 diff 54、跑完 diff 27（§4 第 4、5 条）；快照少算（§4 第 6 条） |
| **`9f448434`**（`-Seed 424242`，最终） | **`failures=1 aborted=False`**，`restored identical=True` | 只剩认领后那次 diff 的 17 个树枝（§5 第 1 条） |

最终一轮（188 `D:\oni-test\runs\20261130-065249-universe`，控制机 `data/oni-together/runtime/188/universe-e2e-9f448434-1.log`）：

- **世界生成与读档时间**（游戏结果行，UTC）：22:53:08 设置 424242 → 22:53:22 失败（13 s）→ 22:53:28 设置 424243 → 22:53:42 失败（15 s；每次失败后回主菜单约 6 s）→ 22:53:48 设置 424244 → 39 s 生成完 16 颗星（22:54:27，`worldgen done after 79 s … attempt 3`）→ 22:54:32 选人界面自动出发 → 22:54:38 首存（3203 KB）→ 22:54:39 `auto new: hosting … after 90 s; seedAttempts=3 … seed=424244 coordinate=ONITSU-C-424244-0-0-T0K2T grid=1708x304 worlds=16 dupes=3`。直接用好种子（`7de16bc7` 那轮 `-Seed 424244`）从开始到开服 53 s。Player.log：失败的两个种子各 1 条 `Worldgen Failure`，成功的那次没有 `[ERROR]` 和异常，`There is no room for a Space POI` 0 条。
- **新宇宙**：`worlds` 16 颗星；6 个打印舱，每颗母星（w0–w5）各 1 个，其他 10 颗 0 个，`pendingPods` 全部为 0；第一批 3 名复制人只在起始世界 w0；开局只有 w0 已发现（其他母星和外围星都未发现）。`HomeBaseSpawner` 在开服前打开了 w1–w5 的基地（45 / 25 / 37 / 47 / 41 个实体），并补长了 4 棵树的 8 根枝。
- **客户端认领**（自动认领 `first`）：加入 15 s 后进入游戏，收到宇宙信息后约 0.1 s 发出请求并被接受，认领 w1 ForestMoonlet；主机和客户端上 w1 的 3 名复制人 NetId 一致，位置在打印舱 (242,129) 右侧 (243..245,129)；两边已发现的星都是 `0,1`；`claims` 主客逐项一致（主人、已发现、打印舱、已开拓、殖民地）；总人数 6 = 6。主机 `claim first random` 认领 w2 SwampMoonlet，客户端从广播得知（快照里 3 人），3 人 NetId 一致、在打印舱旁，两边已发现 `0,1,2`。
- **拒绝路径**：客户端本地拒绝认领主机的星和第二颗（`not sent: already own home w1`）；`claim 2 force` → 主机 `TakenByOther`、`claim first force` → 主机 `AlreadyHasHome`，客户端两次都回到 `HasHome home=1`；主机认领 w1 → `TakenByOther`，主机 `claim first` → `AlreadyHasHome`；主机日志 `Claim refused` 0 → 4 条；拒绝后两边仍是 9 人，`claims` 一致。
- **持久化**：`save`（`claims=2`）→ 两边退出 → 主机读档（启动到开服 32 s）：`Loaded 2 known players, 2/6 homes claimed.`，w1 / w2 主人、已发现、已开拓、各 3 人，9 名复制人 NetId 与存档前相同；客户端重进（17 s，自动认领仍开着）：`HasHome home=1`，两边 9 人 NetId 相同，主机没有处理任何认领（`Claim` 行 0 条），客户端没有自动认领，已发现的星和 `claims` 一致。
- **3 倍速运行 3 分钟**（三颗星上都有复制人）：主机 184 s 里走了 548.9 游戏秒（2.99 倍）；进程 CPU 主机 396 s / 客户端 347 s，内存 2995 / 3863 MB。暂停 8 s 后时钟 634.9 / 634.9（第 1 周期）；census 687 / 696，唯一差别 SleepLocator 0 / 9（客户端本地的睡觉定位器，仓库存档冒烟里也有）；**逐对象 diff（全部星球）`divergent=0`**，`internal=9`（同一位置的树枝 5 个、Oxyfern 里的二氧化碳 3 份、配给箱里的口粮 1 份 id 不同），客户端对账 `built89-removed5`（客户端不再自己生成世界生成实体后，主机揭开的 POI 建筑由对账补建）；三颗星上的复制人两边一致。
- **暂停 / 恢复**：主机、客户端各两次 `toggle`，4/4 都在 +1.7–2.1 s 内两边一致。
- **未通过的一项**：认领后（首个会话、暂停后）的逐对象 diff `divergent=17`，全部是 `ForestTreeBranch` 主机有、客户端没有：客户端读主机的加入存档时，这些树枝在 `PlantBranch.StartSM` 里报 `Tree Branch loaded with missing trunk reference. Destroying...` 并自毁（之后客户端又按自己的节奏长出一部分，即 `IdMismatch=6`）。主机读档后没有这条警告；读档 + 重进之后的会话 `divergent=0`。见 §5。

## 4. 发现并修复的问题

全部是共享宇宙第一次在实机上跑出来的（`claim-flow` 自己只做过编译和纯逻辑测试）：

1. **无点击新建宇宙遇到坏种子就停下**（`72ed2895`）。424242 在 `dlc4::worlds/PrehistoricSpacedOutAsteroid` 上 `TemplateSpawning: Guaranteed placement failure … poi/poi_ocean_geyser_saltwater`（特质 BouldersMixed + Volcanoes），424243 在 `dlc5::worlds/AquaticSpacedOutAsteroid` 上 `Could not guarantee minCount of Subworld subworlds/rust/Rust`，也就是游戏自己的"并非所有种子都能生根发芽"。现在 `NewUniverseFlow` 像玩家一样点掉错误对话框（`ConfirmDialogScreen.OnSelect_OK` → `OfflineWorldGen.OnConfirmExit` 回 frontend），等新的主菜单出现后换下一个种子，最多 10 个（星团有固定坐标时不换）；结果行带 `seedAttempts=`。纯逻辑 `NewUniverseRequest.NextSeed`（`int.MaxValue` 回到 0）+ 核心测试。
2. **布局 v1 用了两颗原版不用的星球**（`98beccd7`）。重试以后 424244–424246 全部失败在 `expansion1::worlds/OilyMoonlet`（8 个 `poi/oil/small_oilpockets_geyser_*` 一个都放不下，没有特质）；它的 YAML 第一行就是 `# unused`，`SmallRadioactiveLandingSite.yaml` 是 `# Unused - Was used for VanillaSandstoneCluster`，188 上逐个查了所有原版星团，没有一个用它们。换成 `WarpOilySwamp`（石油；原版类地星团的跃迁星，带传送器的另一端）和 `SwampyLandingSite`（放射性生态有铀；原版森林星团的火箭星），`SharedUniverseLayout.LayoutVersion = 2`，新增 `UnusedVanillaWorlds`，布局一致性测试拒绝这两颗。网格 1708×304（v1 预估 1850×306）。之后 424244 第一次就生成成功。
3. **五颗非起始母星没有打印舱**（`7de16bc7`，最关键）。第一份共享宇宙存档里 `worlds` 显示只有 w0 有打印舱（`pods=1`），其他母星 `pods=0`，所有认领都会被 `NoPrintingPod` 拒绝。世界生成确实给每颗母星盖了起始基地，但 `WorldGenSpawner` 把模板里的实体都留成 `Spawnable`，等格子被揭开、所在星球已发现才生成（`Spawnable.TrySpawn`），而 `WorldGenSpawner.DoReveal` 只揭开起始世界的基地（半径 18）。修复：`HomeBaseSpawner`（`WorldGenSpawner.OnSpawn` 的后缀，只在主机或单机、只在共享宇宙星团）对每颗还有待生成 `Headquarters` 的母星，按 `Spawnable.Spawn` 的做法生成打印舱周围起始世界同款圆圈（半径 18）里的待生成实体，不揭开迷雾、不标记已发现；新游戏在选人和首存之前，读档在开服之前，所以客户端拿到的存档里已经有它们（带主机的 NetId）。188：`Opened the base of w1 … 45 entities`、w2 25、w3 36、w4 47、w5 41；认领时（主机和客户端）在 `SetDiscovered` 后揭开该圆圈，和起始世界开局一样。纯逻辑 `HomeBaseRules`（圆圈、被埋物品留给挖掘）+ 核心测试。
4. **客户端自己生成世界生成实体**（`9f448434`）。认领后逐对象 diff 有 54 个分叉，其中 51 个是客户端独有的植物、小动物和道具（Oxyfern、LeafyPlant、ForestTree、Squirrel、LightBug……），都在新母星打印舱外 18–33 格：两边各自用自己的复制人副本揭开迷雾，客户端先揭开了那一圈，就在本地生成了（客户端 NetId）；主机以后揭开同样的格子时，它的副本会再发过来。现在客户端不再执行 `WorldGenSpawner.Spawnable.TrySpawn`；主机的生成本来就会到达客户端（植物/小动物/道具走 `ScenarioSpawnPrefabPatch`，物品和矿石走 `Pickupable.OnSpawn` 通告，建筑走 `EntityReconciler`）。这条对所有存档都生效，不只共享宇宙。
5. **树枝两边各长一份**（`9f448434`）。同一次 diff 里另有 24 个 `ForestTreeBranch` 位置相同、NetId 不同：母星基地里的树进入 `PlantBranchGrower` 的 worldgen 状态，按渲染帧长枝；主机为第一次加入暂停时还没长，写出的存档里就没有树枝，之后两边各长各的。`HomeBaseSpawner` 现在在生成两帧后（实时协程，不受暂停影响）按 `WorldGenUpdate` 的做法把这些树的枝一次长完。
6. **认领结果里的快照少算新复制人**（`9f448434`）。客户端收到的快照里新母星 `dupes=0`、没有殖民地（复制人下一帧才登记进 `LiveMinionIdentities`），主机之后的信息是 3 人；`UniverseInfo.NoteArrivals` 把该星的人数提到本次打印的人数（只升不降）+ 核心测试。
7. **实体日志只挂了一部分包**（`7de16bc7`，M3 起就有）。`EntityJournal.Install` 给每个包的 `OnDispatched` 打补丁，遇到开放泛型 `ModApiPacket<T>` 时 Harmony 抛异常，之后的包类型都没挂上；188 上 M3 以来每一轮都有 `entity journal not installed`。跳过开放泛型。
8. **场景脚本读不了中文 JSON**（`7de16bc7`）。`oni_ctl.ps1` 的 `Get-OniJson` 用 Windows PowerShell 5.1 的 `Get-Content` 按 ANSI 代码页读无 BOM 的 UTF-8，世界名和复制人名是中文时 `ConvertFrom-Json` 报错；改为按 UTF-8 读。

## 5. 仍未验证

1. **首个会话里的树枝**：客户端第一次读主机的加入存档时，新长的 `ForestTreeBranch` 有一部分（这一轮 17 个，`7de16bc7` 那轮的客户端日志 15 次 + `SetOccupyGridSpace already occupied` 14 次）在 `PlantBranch.StartSM` 里因为 `sm.Trunk` 为空而自毁；主机读同类存档时没有，读档 + 重进之后也没有。存档走的是同一个 `SaveLoader.Save`（`SaveHelper.GetWorldSave`），所以问题在客户端读档的哪一步还不清楚。下一步：在主机存档前和客户端 `PlantBranch.StartSM` 时打印树枝的 `Trunk` 目标和 `KPrefabID` 实例号，看是引用没写进去还是客户端读档时树干还没登记。正常游戏里树每 4 s 长枝（`GrowBranchUpdate`）两边也各长各的，这是 M3 尚未覆盖的一类（植物分枝没有主机权威），与认领流程无关。
2. **专用服务器模式**（`scenario_universe.ps1 -Server`）没有跑；暂停策略的 `-Server` 只在仓库存档上跑了（§3.1）。起始世界的规则（监听主机自动认领起始世界、专用服务器让起始世界可认领）在 `m4/claim-ui`。
3. 没有在实机上验证：第二个客户端、加入过程中被暂存的认领（`Holding claim #n`）；v4 对端连 v5 主机被拒；Steam 路径；不带本 Mod 的原版读这份存档；仿生成员在非起始母星的电池奖励、水生母星的游泳特质（这一轮掷出的都是标准复制人，母星是森林和沼泽）；"新的希望"等效果只在主机上加（claim-flow §2 已知）。
4. 共享宇宙的玩法细节：六颗起始型母星各带一套 Gravitas 传送器（发送端、接收端、传送门），外加 `WarpOilySwamp` 的一端，原版只配一对，多套时怎么配对没看；史前母星自带 `LargeImpactor` 季节（大型撞击物）没观察；火箭互访、星图迷雾没有同步（计划 §1.2）。
5. 客户端不再生成世界生成实体以后，POI 建筑完全靠对账补建（这一轮客户端 `built89`）：数量和位置都对上了（`divergent=0`），但 POI 建筑的元素和温度是否与主机一致、对账补建的延迟有多长没有单独测。
6. 性能只有两实例同机、第 1 周期的数字（2.99 倍速）；整套 16 颗星在玩到后期的负载没测。

## 6. 合并 `m4/claim-ui` 的说明

按 `origin/m4/claim-ui` @ `28043e29`（基于 `dfcae368`，只读查看了 git 元数据和它的进度文档）预估：

- **协议**：`claim-ui` 没有改线格式、没有新包，仍是 4；`liweijin` 现在是 5。合并后升到 **6**，让只装了本次合并（5）或只装了 `claim-ui`（4）的对端都被拒。
- **会冲突的文件**（两边都改了同一段）：
  - `NewUniverseFlow.cs`：本分支把 `Run` 的世界生成部分改成换种子的循环，`ApplySettings(request, requestedSeed, report, out fixedSeed)` 多了两个参数，`MaxSeedAttempts = 10`；`claim-ui` 在 `ApplySettings` 里把 `DisableAllStories` 换成 `ApplyStoryTraits(settings, seed, …)`、改了 `auto new: settings` 结果行，在首存之后加了 `host home` 一步。两边都保留：`ApplyStoryTraits` 用每次尝试的 `seed`（故事特质按种子确定地选，换种子后故事也跟着换，结果行照样能复现）；`host home` 一步不在循环里。
  - `HomeClaimClient.cs`：`RequestClaim(worldId, randomCrew, force)` 与 `claim-ui` 的界面调用；`SharedUniverseCommands.cs`：`claim` 的选项解析、新命令 `worlds` 与 `claim-ui` 的 `picker`；`StartingCrewSpawner.cs`：`MarkDiscovered` 末尾的揭开圆圈；`HomeClaimService.cs`：`Finish` 里的 `NoteArrivals` 与 `EnsureListenHostHome` 等改动；`SharedUniverseLayout.cs`：`LayoutVersion = 2` + `UnusedVanillaWorlds` 与 `HomeProfiles`（位置不同，大概率自动合并）。
  - `HomeWorldClaims.cs` / `SharedUniverseTests.cs`：`claim-ui` 的 `56fff584` 就是 `eac75e43`，内容相同。`Program.cs`：`claim-ui` 在 `ClaimFlowTests` 那一行追加 `.Concat(HomePickerTests.All)`，本分支没有改那一行。
- **场景**：`claim-ui` 的监听服务器主机在新建宇宙后自动认领起始世界（`ClaimedExistingColony`）。合并后 `scenario_universe.ps1` 的监听模式要跟着改：`nothing claimed yet` 变成 `claimed=1`、主机的 `claim first random` 会得到 `AlreadyHasHome`。可以让 `scenario_universe.ps1` 默认带 `-Server`（专用服务器：起始世界空闲），监听模式的规则交给 `scenario_claim_ui.ps1`；要先确认 `claim-ui` 在专用服务器上是否还允许主机用 `claim` 替自己认领，否则把第 3 阶段的主机认领改成预期被拒。`claim-ui` 自己没有在 188 上跑过；它会直接受益于 §4 的修复（种子重试、布局 v2、母星打印舱、客户端不生成世界生成实体、UTF-8 JSON）。
- 合并后在 8ka 重跑编译和测试（本次 124 项 + `claim-ui` 新增 13 项），188 上至少重跑本文 §3 的五个场景（冒烟两轮、暂停、身份、共享宇宙）和 `scenario_claim_ui.ps1`。
