# 合并 M4 选母星界面到 `liweijin`（2026-11-30）

- 来源：`origin/m4/claim-ui` @ `28043e29`（内容见 `docs/progress/2026-11-30-m4-claim-ui.md`）；目标：`liweijin` @ `ca37b898`（认领流程合并后，协议 5）；合并基 `dfcae368`（`m4/claim-flow`）。
- 提交（临时分支 `merge/m4-claim-ui`，验证后快进 `liweijin`）：`102a3a83`（合并 + 协议 6）、`d5f2da8b`（树枝丢失的根因修复 + 核心测试）、`dd8f658b`（场景：监听/专用两种规则、界面的 Esc / 改名 / 重进）、`3971c963` + `b64ec70d`（`stories` 命令）、`67ffa277`（监听主机先切传输层再认领）、`4d530f6b`（客户端树枝计数、README）、`372cfee8` + `9a037097`（仿生打印舱奖励只在主机生成）、`d8da1675` + `16a8b446`（选人卡片的布局；`dialogs` / `resolution` 命令）、`85ac30f1`（TestHarness 不重放旧命令、递归清理）、`05955ce6` + `cb20dd4b`（屏幕设置保存恢复）、`653bd497`（`System.DateTime`），以及本文档与基线文档。
- 结果：8ka 0 错误、警告不变（265）、核心测试 **145/145**（最终代码 `653bd497`）；188 上最终代码：监听模式端到端 **63/63**、专用服务器端到端 **76/76**（每次认领后、读档重进后、3 倍速 3 分钟后逐对象 diff 全部为 0），选母星界面三种组合 **38/38、32/32、30/30**，回归冒烟两轮逐对象差异 0（census −7 / −5）、`scenario_pause.ps1 -Server` 11/11、`scenario_identity.ps1` 12/12。认领流程合并遗留的 17 根树枝的根因不在读档，而在树枝的同步方式（§2），已按根因修复；验证中又发现并修了 3 个产品问题（监听主机用错玩家键、仿生奖励在客户端重放、小屏幕上选人卡片溢出）和几个测试工具问题（§2.3、§3.4）。

## 1. 合并决定

文本冲突 4 个文件；任务里预计会冲突的 `StartingCrewSpawner`、`HomeClaimService`、`SharedUniverseLayout` 实际自动合并：

| 文件 | 处理 |
| :--- | :--- |
| `ONI_Together/Networking/ProtocolCompatibility.cs` | 没有文本冲突（`claim-ui` 没改它，仍是 4）。**`CurrentProtocolVersion = 6`**：线格式与 5 相同（`claim-ui` 没有新包），但行为不同——监听主机开服前自己认领起始世界、没有母星的客户端会弹出选星界面，所以只装 5（认领流程合并）或只装 `claim-ui`（4）的对端都在版本校验处被拒。注释补一段说明。之后 `d5f2da8b` 又给 `PlantLifecycleSyncer` 加了两个 RPC（`RpcSpawnBranch` / `RpcRemoveBranch`），也在 6 里。 |
| `ONI_Together/SharedUniverse/NewUniverseFlow.cs` | 只有类注释冲突。代码自动合并成了想要的样子：`claim-ui` 的 `ApplyStoryTraits(settings, seed, …)` 落在本分支换种子循环调用的 `ApplySettings(request, seed, report, out fixedSeed)` 里，`seed` 就是这一次尝试的种子（有固定坐标的星团用 `fixedCoordinate`），所以**每次重试都按新种子重新选故事特质**，结果行 `auto new: settings … seed=… stories=N[…]` 每次尝试打印一行，最后一行就是世界生成真正用的种子和故事；`host home` 一步在循环之外（首存之后、开服之前）。注释合成一段，写明这两点。 |
| `ONI_Together/SharedUniverse/HomeClaimClient.cs` | `RequestClaim` 两边各加了参数：本分支 `force`（测主机拒绝），`claim-ui` 是 `chosen` + `fromPicker` 的重载。合成 `RequestClaim(world, randomCrew, force = false)` → `RequestClaim(world, randomCrew, chosen, fromPicker, force = false)`，正文本来就同时用了 `force` 和 `fromPicker`；`HomePickerScreen` 里的 cref 跟着改。 |
| `ONI_Together/SharedUniverse/SharedUniverseCommands.cs` | 本分支的 `worlds` 和 `claim-ui` 的 `picker` 都保留。 |
| `ONI_Together/DebugTools/TestHarness.cs` | 只有命令注释冲突：`entities` / `entdiff`、`claim … [force]`、`worlds` 和 `picker` 都保留。 |
| `HomeClaimService.cs`、`StartingCrewSpawner.cs`、`SharedUniverseLayout.cs`、`Program.cs`、`SharedUniverseTests.cs` | 自动合并：`Finish` 里本分支的 `NoteArrivals` 与 `claim-ui` 的 STRINGS 聊天文本、`EnsureListenHostHome`、`ClaimForLocalHost` 重载互不重叠；`MarkDiscovered` 末尾本分支的揭开圆圈与 `claim-ui` 的 `WorldTagsOf` / `EnsureSwimming` 不在一块；布局 v2（`LayoutVersion = 2`、`UnusedVanillaWorlds`）与 `HomeProfiles` 并存，六颗母星没变，`HomePickerTests` 的"档案与布局一致"照样成立；`56fff584` 与 `eac75e43` 内容相同，git 视为已应用。 |

保留的认领流程合并修复（逐项核对过合并结果）：换种子重试（`MaxSeedAttempts = 10`）、布局 v2、`HomeBaseSpawner` 开服前打开每颗母星的基地、世界生成实体只由主机生成（`WorldGenSpawnSyncPatch`）、认领快照计入新复制人（`NoteArrivals`）。`claim-ui` 的规则原样保留：监听主机自动认领起始世界（新建宇宙首存后 + 每个客户端就绪时）、专用服务器（`Host.Server.DedicatedServer` 或 `ONI_TOGETHER_SERVER=1`）不认领、起始世界第一个认领者接手世界生成的复制人不打印、故事特质设置 `Host.Server.SharedUniverseStoryTraits` / `ONI_TOGETHER_STORY_TRAITS`。

`scenario_universe.ps1` 按新规则改写（`dd8f658b`，§3.2/§3.3）：监听模式第 1 步检查起始世界已属于主机（`claimed=1`、结果行 `host home w0 ClaimedExistingColony`），主机自己的 `claim first random` 改为预期 `AlreadyHasHome`；`-Server` 时起始世界空闲，客户端（玩家 A）用 `ONI_TOGETHER_AUTO_CLAIM=<起始世界>` 接手，再以玩家 B（`ONI_TOGETHER_PLAYER_KEY`，同一个客户端实例换键重进）认领第一颗新星。专用服务器上主机的 `claim` 测试命令仍然可用（`ClaimForLocalHost` 不看专用服务器标志，界面不给专用主机入口），场景只用它测"别人的星被拒"。

## 2. 树枝丢失：根因与修复（`d5f2da8b`）

### 2.1 根因

认领流程合并文档 §5 第 1 条的说法（"客户端第一次读主机的加入存档时，树枝在 `StartSM` 里自毁"）**不对**：警告文字说的是读档，但那 17 根树枝根本不在存档里。证据（188 `D:\oni-test\runs\20261130-065249-universe`，认领流程合并时最后一轮）：

1. 客户端 `p1-client-Player.log`：22:55:05–08 读完加入存档，没有任何警告；22:55:17.83 主机处理完客户端对 w1 的认领；22:55:18.28–.30 客户端连续 23 次 `[PlantLifecycle] Spawned wild plant 'ForestTreeBranch' at cell …`，每次前面都是 `[NetEntityRegistry] Registered overridden NetId …`（注册表里原本没有这个 NetId，即存档里没有这根枝）；紧接着 22:55:18.31 起 23 次 `Tree Branch loaded with missing trunk reference. Destroying...`（17 次在同一批里，6 次稍后）。`KPID … Conflict!` 0 次，`SetOccupyGridSpace already occupied` 0 次。重进后的会话（`final-client-Player.log`）同样 5 次生成、5 次自毁。
2. 主机实体日志（`p1-host-harness\entities_hclaim.json`）：w1 的 7 棵 `ForestTree` 在游戏时间 147.55（第 3547 帧）诞生，调用栈 `Spawnable.OnReveal → WorldGenSpawner.Spawnable.TrySpawn → TemplateLoader.PlaceOtherEntities → Scenario.SpawnPrefab`，离 w1 打印舱 (242,129) 19–27 格，在 `HomeBaseSpawner` 打开的 18 格基地之外；被揭开是因为认领刚打印的 3 名复制人自带视野（`BaseMinionConfig`：`GridVisibility.radius = 30`、`innerRadius = 20`）。丢失的树枝（例如 NetId 50138549、格子 177875）在第 3548 帧诞生，栈 `PlantBranchGrower.WorldGenUpdate → SpawnRandomBranch → SpawnBranchAtIndex → Util.KInstantiate`。
3. 游戏代码（U60-764961，只在 8ka 的 `/tmp` 里只读反编译，未进仓库，结束时已删）：
   - `PlantBranchGrower.Instance.OnNewGameSpawn`（事件 1119167081，`Spawnable.Spawn` 生成后触发）：九成世界生成的树进入 `worldgen` 状态，`worldgen.Update(WorldGenUpdate, RENDER_EVERY_TICK)` 每个渲染帧长一根随机位置的枝，长满为止；平时 `growingBranches` 状态每 4 s（`SIM_4000ms`）长一根。
   - 一根枝只能由树干长出来：`SpawnBranchAtIndex(idx)` 实例化 `BRANCH_PREFAB_NAME`，`sMI.SetTrunk(this)` 设置 `PlantBranch` 的 `Trunk` 目标参数，再记进树干的 `branches[idx]`（ForestTree 7 个槽 `BRANCH_OFFSETS`，最多 5 根）。读档时 `Trunk` 由 `TargetParameter.Context.Deserialize` 按树干的 `KPrefabID.InstanceID` 找回。
   - `PlantBranch.Instance.StartSM`：`trunk = GetTrunk(); if (!HasTrunk) { LogWarning("Tree Branch loaded with missing trunk reference. Destroying..."); KDestroyGameObject }`——任何没有树干的枝都打这句，不只是读档。
4. Mod：`PlantLifecyclePatches.Growing_OnSpawn_Patch` 把主机上每个野生的 `Growing`（树枝也有）用 `PlantLifecycleSyncer.RpcSpawnPlant` 当成独立植物发给客户端；客户端 `SpawnOrUpdatePlant` 按 NetId 找不到，就 `Util.KInstantiate` 一根孤零零的枝——没有 `SetTrunk`，`StartSM` 立刻把它销毁。与此同时客户端上那几棵树的副本也在跑 `PlantBranchGrower`，按自己的随机槽位、自己的节奏、用客户端 NetId 长枝：第一次会话里 23 个槽有 6 个恰好被客户端自己长的枝占了（diff 里 `IdMismatch=6`），17 个空着（`HostOnly=17`）；重进后的 5 根也被客户端自己长满了同样的槽，所以只算 internal。
5. 顺带发现两处同类隐患：种在花盆/农场砖里的树，枝不是"野生"，主机根本不发（客户端全靠自己长）；通用的移除包按 NetId 找不到时退回"容器里的作物"，对种植的树来说那就是**树干**。

### 2.2 修复

- 主机：`PlantLifecycleSyncer.BroadcastSpawn` / `BroadcastRemove` 遇到树枝（有 `PlantBranch.Instance`）改发 `RpcSpawnBranch(枝 NetId, 树干 NetId, 树干格, 枝格, 槽位, 预制体, 成熟度)` / `RpcRemoveBranch(…)`；种植的树的枝也发（`Growing_OnSpawn_Patch` 先判断是不是枝）。
- 客户端：`PlantBranchSync.TrySpawn` 按 NetId（否则按树干格上的分枝植物）找到树干，核对枝预制体、槽位、槽位偏移与枝格（纯逻辑 `Shared/Sync/PlantBranchSlots.cs`：`SlotOf`、`Decide`、`ShouldRetry`）；槽里已有存档读来的枝 → 换成主机的 NetId（Adopt）；空槽 → 照 `SpawnRandomBranch` 的后半段在**这个槽**长枝（`SpawnBranchAtIndex` + 成熟度 + `StartSM` + `TreeBranchCountChanged`，不调 `onBranchSpawned`：森林树的种子概率留给主机），再给主机的 NetId；树干还没到（生成包可能晚几帧）→ 每 0.1 s 重试，最多 50 次，期间收到移除就取消。移除按 NetId，否则按树干 + 槽位，绝不碰容器里的作物。
- 客户端不再自己长枝：`PlantBranchGrowerClientPatch`（`SpawnRandomBranch` 在客户端返回 false，`GrowBranchUpdate` 和 `WorldGenUpdate` 都走它；返回 false 也让客户端的树立即离开 worldgen 状态）。
- 核心测试 8 项（`tests/…/PlantBranchTests.cs`）：槽位换算（ForestTree 的 7 个偏移、树干自身的两格不是槽、无偏移表）、已知 NetId 只更新、缺树干等待并在 50 次后放弃、空槽生长、存档里的枝被收养、预制体/槽位/格子不符一律不生成、只有主机长枝。
- 线格式：两个新 RPC，包含在协议 6 里。客户端每长一根枝打一行 `[PlantBranch] Grew …`，`scenario_universe.ps1` 每次 diff 后统计 grown / adopted / gave up / refused / missing trunk，并要求 missing trunk = 0。

### 2.3 验证中又发现并修复的两个问题

1. **监听主机用错了玩家键**（`67ffa277`）。第一轮监听模式端到端（`b64ec70d`，`runs\20261130-090346-universe`）里起始世界的主人是 `steam:76561198298679964`，而主机开服后的键是 `guid:2b9761af…`：`NewUniverseFlow` 在 `StartHosting` 切到 LiteNetLib **之前**替主机认领起始世界，那时传输层还是 Steam，`LocalPlayerKey` 给出 Steam 键；开服后主机按 LAN 键算是没有母星的玩家，它自己的 `claim first random` 又打印了一批（`claims=3`，7 项失败都源于此）。改为先选传输层（新步骤 `transport`，切完仍是 Steam 就报错），再认领，最后开服。
2. **仿生复制人的打印舱奖励在客户端重放**（`372cfee8`）。第二轮（`4d530f6b`，`runs\20261130-091229-universe`）世界生成的初始三人里有一名仿生复制人，认领后 diff `divergent=4`：客户端多出 3 个 `DisposableElectrobank_RawMetal` 和 1 个 `LubricationStick`，诞生栈 `Telepad.StatesInstance.SpawnExtraPowerBanks`（客户端第 100 帧，开始运行后约 1 s）；主机自己的 5 + 1 个在同一时刻由同一函数生成并经 `SpawnPrefabPacket` 发给了客户端。原因：无点击新建宇宙在着陆几秒后开服并暂停，正赶上起始打印舱的奖励发放（`bonusDelivery` 状态）；打印舱的状态机连同当前状态一起存档（`SerializeType.Both_DEPRECATED`），客户端读加入存档后恢复到 `bonusDelivery`，第一次恢复运行 1 s 后（`ScheduleAction("SpawnBonusDelivery", 1f)`）自己又生成了一遍。客户端现在跳过这次生成（`TelepadBonusDeliveryClientPatch`；读档时 `ScheduleNewBaseEvents` 恢复的待发 `ExtraPowerBanks` 也到这里为止），物品只来自主机。场景在每次 diff 后统计两边实体日志里来自 `SpawnExtraPowerBanks` 的诞生数，客户端必须为 0。

## 3. 验证

### 3.1 8ka 构建与核心测试

脚本 `data/oni-together/oni_build_test_8ka_br.sh <bundle> merge/m4-claim-ui <警告正则>`（控制机上，不在仓库里）；8ka 工作区开始时停在 `9f448434`，bundle 依次为 `9f448434..102a3a83`、`102a3a83..dd8f658b`、……、`05955ce6..653bd497`，现在停在 `653bd497` 之后的文档提交（本地分支 `merge/m4-claim-ui`）。只有编译和核心测试都过时才打包 Mod 输出。

| 提交 | 编译 | 警告（去重） | 核心测试 | `ONI_Together.dll` SHA-256 | 188 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `102a3a83` 合并 | 0 错误 | 530（265） | **137/137**（124 + `HomePickerTests` 13） | `87e69fe6…dd19187` | — |
| `dd8f658b`（树枝修复 + 场景） | 0 错误 | 530（265） | **145/145**（+ `PlantBranchTests` 8） | `81e0029d…3812e37c` | — |
| `b64ec70d` | 0 错误 | 530（265） | 145/145 | `c95c88a4…51bc537a` | 监听端到端第 1 轮（§2.3-1） |
| `4d530f6b` | 0 错误 | 530（265） | 145/145 | `c2131b05…63f87c32` | 监听端到端第 2 轮（§2.3-2） |
| `372cfee8` | 0 错误 | 530（265） | 145/145 | `44b1b19f…95634407b` | 监听、专用端到端各 0 失败 |
| `d8da1675` / `16a8b446` | 0 错误 | 530（265） | 145/145 | `60bd075a…57b2a53` / `aeb2b416…ca5a276d` | 选母星界面（§3.4） |
| `05955ce6` | **2 错误**（`DateTime` 被全局类型遮蔽） | — | — | — | — |
| **`653bd497`**（最终代码） | 0 错误 | 530（265） | **145/145** | `9f60dbed2d75227245c68daf0b4dae8144110275b040ed7b6a7a73bd5a8b376c` | §3.2–§3.5 全部 |

```text
head=653bd497 fix(harness): System.DateTime (Assembly-CSharp's global DateTime widget shadows it)
warnings=530 unique=265
changed-file warnings (/SharedUniverse|ClaimFlow|TestHarness|ProtocolCompatibility|HomePicker|HomeCrew|StoryTrait|Configuration|STRINGS|PlantBranch|PlantLifecycle|Telepad/):
BUILD_EXIT=0
9f60dbed2d75227245c68daf0b4dae8144110275b040ed7b6a7a73bd5a8b376c  /home/jlw/oni-build/mod-output/ONI_Together_dev/ONI_Together.dll
minimumSupportedBuild: 764025
version: 0.8.1-alpha
APIVersion: 2
worldgen/clusters/OniTogetherSharedUniverse.yaml
RESULT 145 passed, 0 failed
TESTS_EXIT=0
```

- 警告数与基线相同，改动和新增文件没有警告；Mod 输出里有 `translations/de.po`、`pl.po`、`zh.po`。`653bd497` 之后只改了测试脚本和文档（`git diff --stat 653bd497..a87d7421`：`AGENTS.md`、计划、本文档、`screen_prefs.ps1`），推送前对分支头 `a87d7421` 又构建一次：0 错误、警告 530（265）、核心测试 145/145，DLL `e07896f0ed5d1638a6eec9676ca4fda195d9e3064313bda56ffe3e318b7a45df`（每次构建的程序集不逐字节相同，源码与 188 上验证的 `653bd497` 一致）。

### 3.2 共享宇宙端到端，监听模式（`scenario_universe.ps1 -Seed 424244`）

最终代码 `653bd497`：**63/63 PASS，`failures=0 aborted=False`**，`restored identical=True`（188 `D:\oni-test\runs\20261130-103111-universe`，控制机 `data/oni-together/runtime/188/m4u/final-universe-listen.log`）。用 424244 是因为它就是认领流程合并时出问题的那个宇宙（当时 424242、424243 失败后落在 424244）；换种子重试在 §3.4 的故事特质那轮又走了一遍。

- 新建宇宙：世界生成 40 s，`host home w0 ClaimedExistingColony`，开服 51 s；`worlds` 16 颗星、6 个打印舱各在一颗母星上、`pendingPods` 全 0、第一批 3 人只在起始世界；`claimed=1`，起始世界的主人就是主机开服后的键 `guid:2b9761af…`。
- 客户端（`ONI_TOGETHER_AUTO_CLAIM=first`）加入 16 s 后进入游戏，认领 w1 ForestMoonlet：主客两边 w1 的 3 人 NetId 相同、在打印舱 (242,129) 右侧 (243..245,129)，总人数 6 = 6，已发现 `0,1`，`claims` 逐项一致。**认领后（暂停 8 s）逐对象 diff：`divergent=0 internal=0`，466 / 466**；客户端照主机的报告长了 24 根枝（`grown=24`，`missingTrunk=0`、`occupied=0`），奖励物品来自 `SpawnExtraPowerBanks` 的诞生：主机 0、客户端 0。
- 拒绝：主机 `claim first random` → `AlreadyHasHome`；客户端本地拒绝认领 w0 和第二颗（`not sent: already own home w1`）；`claim 0 force` → 主机 `TakenByOther`，`claim first force` → `AlreadyHasHome`，客户端都回到 `HasHome home=1`；主机认领 w1 → `TakenByOther`、`claim first` → `AlreadyHasHome`；`Claim refused` 1 → 5 条；拒绝后两边仍是 6 人，`claimed=2`。
- 存档 `claims=2` → 两边退出 → 主机读档（启动到开服 33 s）：w1（客户端）和 w0（主机）的主人、已发现、各 3 人都在，6 名复制人 NetId 与存档前相同；客户端重进 16 s，`HasHome home=1`，主机没有处理任何认领、客户端没有自动认领，已发现 `0,1`，`claims` 一致。**读档 + 重进后逐对象 diff：`divergent=0 internal=0`，477 / 477**；这时主机把起始打印舱未发完的仿生奖励发了出来（主机诞生 6 个，客户端 0 个，diff 仍为 0）。
- 3 倍速 3 分钟（w0、w1 两颗母星上都有复制人）：主机 184 s 走了 550.6 游戏秒（2.99 倍），进程 CPU 主机 368 s / 客户端 315 s，内存 2743 / 3555 MB；暂停后时钟 631.7 / 631.7；census 587 / 592，唯一差别是客户端本地的 SleepLocator 0 / 5；**逐对象 diff（全部星球）`divergent=0`**，`internal=5`（SleepLocator），客户端又照主机的报告长了 5 根枝；两颗星上的复制人两边一致；主客各两次 `toggle`，4/4 都在 +1.2–1.7 s 内两边一致。
- 对照修复前（认领流程合并的最后一轮）：认领后 `divergent=17`（17 根 `ForestTreeBranch` 只在主机上）；修复后三次 diff 里没有任何 `ForestTreeBranch` 条目。

### 3.3 共享宇宙端到端，专用服务器（`scenario_universe.ps1 -Seed 424244 -Server`）

最终代码 `653bd497`：**76/76 PASS，`failures=0 aborted=False`**，`restored identical=True`（`runs\20261130-103843-universe`，`final-universe-server.log`）。主机带 `ONI_TOGETHER_SERVER=1`（专用服务器 + M2 暂停策略：空服暂停、全员就绪后恢复）。

- 新建宇宙：世界生成 40 s，`host home none (dedicated server)`，开服 51 s，`claimed=0`，起始世界空闲、有世界生成时的 3 人。
- **起始世界可认领，第一个认领者接手**：玩家 A（`ONI_TOGETHER_AUTO_CLAIM=0`）加入 15 s 后认领 w0 → `ClaimedExistingColony`，主机日志 `Claim … ClaimedExistingColony crew=0`；w0 上还是那 3 人（NetId 892611007、1374330350、1814523456 与认领前相同），总人数 3 = 3，**没有打印任何人**。认领后 diff `divergent=0 internal=0`，360 / 360；这时主机发出了起始打印舱的仿生奖励（主机诞生 6 个，客户端 0 个）——这正是 §2.3-2 会在客户端重放的情形，修复后两边一致。
- **第二名玩家认领另一颗**：A 退出，同一客户端实例以玩家 B（新的 `guid:c112466a…`）重进（16 s），看到 w0 属于 A，自动认领第一颗空母星 w1 → `Claimed`，3 人打印在打印舱 (242,129) 旁，主客 NetId 相同；A 的 3 人不变；总人数 6 = 6；`claims` 一致。认领后 diff `divergent=0 internal=0`，456 / 456，客户端长了 19 根枝（`missingTrunk=0`）。
- 拒绝（以 B 的身份）：本地拒绝认领 w0 和第二颗；`claim 0 force` → `TakenByOther`、`claim first force` → `AlreadyHasHome`；主机认领 w1 → `TakenByOther`；拒绝后仍 6 人、`claimed=2`。
- 存档 → 退出 → 主机读档（启动到开服 32 s，`hold=Starting+Empty`）：w0 属于 A、w1 属于 B，各 3 人，NetId 不变；A 重进 15 s，`HasHome home=0`，没有任何认领被重新处理；**读档 + 重进后 diff `divergent=0`**，517 / 516（`internal=1`：配给箱里重建的口粮）。
- 3 倍速 3 分钟（w0 与 w1 上都有复制人）：2.99 倍（184 s 走 549.9 游戏秒），CPU 主机 356 s / 客户端 313 s，内存 2877 / 3746 MB，时钟 642.8 / 642.8，census 569 / 574（SleepLocator 0 / 5），**逐对象 diff `divergent=0`**（`internal=5`），客户端又长了 4 根枝；主客各两次 `toggle` 4/4（+1.6–1.7 s）。

### 3.4 选母星界面（`scenario_claim_ui.ps1`，真实按钮）

最终代码 `653bd497` 三种组合全部通过（188 上游戏语言是简体中文，界面文字全部来自 `zh.po`）：

| 组合 | 结果 | 要点 | 产物 |
| :--- | :--- | :--- | :--- |
| 监听 + 卡片（`-Seed 424244`） | **38/38**，`failures=0` | 新建宇宙 51 s；客户端加入 15 s 后进入游戏，界面 2 s 后自己打开（`autoOpened`），6 行与客户端 `claims` 一致（起始世界 `Taken`、其余 `Free`、人数一致）；主客 `stories=0 []`；起始世界（主机的母星）的行按钮置灰，`picker select 0` → `button disabled`；"稍后"关闭、暂停菜单"母星"打开、**Esc 关闭列表且不弹暂停菜单**（`consumed=True by=PDialogComp pauseMenu=False`）、菜单再打开；卡片：三张、重掷 0 号、"返回"回列表、再打开后 **Esc 回到列表**（`by=HomeCrewScreen`）、再打开、**改名**（1 号卡的铅笔按钮 → 输入 `OT Renamed` → 回车）、确认 → 认领被接受，界面关闭，相机切到母星（`activeWorld=1`）；打印出的三人名字与卡片一致（含 `OT Renamed`），主客 NetId 一致，总人数 3 → 6；再打开只剩"关闭"、`picker claim` → `no such button`；客户端退出重进（16 s）：有母星的玩家不弹界面（`open=False autoOpened=False`），菜单仍能打开并显示"你的母星是 …"，Esc 关闭 | `runs\20261130-102202` |
| 监听 + 随机 + 故事特质（`-Seed 424242 -Crew random -StoryTraits random`） | **32/32** | 424242、424243 带故事特质也生成失败，第 3 个种子 424244 成功（共 80 s，开服 91 s）；每次尝试的结果行按该种子重新选了 5 个故事（424242：LonelyMinion、MegaBrainTank、FossilHunt、MorbRoverMaker、HijackHeadquarters；424243：FossilHunt、CreatureManipulator、HijackHeadquarters、MorbRoverMaker、MegaBrainTank；**424244：CreatureManipulator、LonelyMinion、MegaBrainTank、HijackHeadquarters、MorbRoverMaker**）；主机和客户端 `stories` 都是这 5 个、都在 w0、`NOT_STARTED`；"随机复制人并认领" → 主机掷出 3 人，3 → 6 | `runs\20261130-102547` |
| 专用服务器（`-Seed 424244 -Server`） | **30/30** | 结果行 `dedicated=True`、`host home none (dedicated server)`、`claimed=0`；界面里起始世界 `Free / TakeOverColony`、3 人、按钮是"设为我的母星"且没有选人按钮；认领后人数 3 → 3（没有打印），主客 NetId 一致；重进不弹界面 | `runs\20261130-103110` |

截图（`picker shot`，`ScreenCapture`，客户端 1024×576 窗口；在 `screens/final-cards/`，控制机 `data/oni-together/runtime/188/m4u/`，不在仓库里）：

- `shot_homes`：列表对话框完整显示在 1024×576 里，标题、两行说明、6 行（星球 / 生态与难度 / 状态）、后果说明、三个按钮都在屏幕内，右上角 HUD 按钮条与对话框不重叠；左侧聊天窗口里有中文提示"共享宇宙：有 5 颗母星空闲，你还没有母星。可在暂停菜单（母星）里选择。"
- `shot_crew`：修复前（`d8da1675`）三张卡片比屏幕高，标题、说明和"返回 / 用这批复制人认领"都在屏幕外，右上角 HUD 盖在卡片上；2560×1440 下每张卡上方的重掷 / 兴趣 / 模型条盖住说明行。修复后（`d8da1675` 给卡片自带的控件留位置，`16a8b446` 缩放到 HUD 条之间）：卡片行按卡片伸出的部分留了上下边距（日志 `controls outside the cards 44 above, 48 below`），面板 960×813 按 0.66 缩放放进 HUD 条之间（`fit=scale 0.66 for 960x813 in 1191x670`），标题、说明、三张卡和两个按钮都完整可见。
- `shot_home`：认领后相机对准母星的打印舱，三名新复制人刚出来，世界列表选中这颗星，聊天里"Player 3 认领了 … 作为母星（打印了 3 名复制人）"。
- `shot_hashome`：已有母星时的列表（"你的母星（3 名复制人）"、其余行置灰、只剩"关闭"）。

验证中顺带修好的测试问题：188 的游戏语言是中文，暂停菜单项不是 "Home World"，改为按按下动作判断；新部署的开发版第一次读档会弹出"模组情况"确认框，它在所有界面之上、先吃掉 Esc（第一轮 4 项失败都源于这两点），新增 `dialogs close` 像玩家一样按"好的"；游戏开机时按自己的设置恢复 2560×1440，`launch_instance.ps1` 的 `-screen-width/-height` 无效，新增 `resolution 1024 576`；它会被游戏写进**本机共用**的屏幕设置（Unity 注册表 `HKCU\Software\Klei\Oxygen Not Included` 和 `Documents\Klei\OxygenNotIncluded\kplayerprefs.yaml` 的 `ResolutionWidth/Height/FullScreen`），所以新增 `screen_prefs.ps1`，场景开头保存、结束恢复，188 已手动恢复为 2560×1440 全屏窗口。场景把第一个会话的产物放进过 `client\harness` 的子目录，下一轮的 `Clear-OniHarness`（不带 `-Recurse`）因此删不掉 `commands.txt`，新客户端把上一轮最后几条命令（含 `quit`）重放了一遍（188 看门狗报告）：`85ac30f1` 让 TestHarness 不再执行本进程启动前写入的命令，`Clear-OniHarness` 改为递归删除，第一个会话的产物改放进运行目录；`picker esc` 在主菜单上不再抛异常。

### 3.5 回归（仓库存档，最终代码 `653bd497`）

开始和结束都用 `restore_save_m4.ps1` 把 `warehouse.sav` 恢复成 M4 之前的备份（两次 `restored identical=True`）；每轮 `restored identical=True`；最后 `mods.json identical to backup=True`，188 上没有 ONI 进程，开发版 DLL 是 `9f60dbed…376c`。

| 场景 | 结果 | 细节 | 认领流程合并（`9f448434`）对照 | 产物 |
| :--- | :--- | :--- | :--- | :--- |
| 冒烟 1（`-RunSeconds 45`） | divergent **0**，inFlight 1，internal 11 | census 4171 / 4164（−7），时钟 22725.9 / 22726.0，`UNPAUSE` 0，主机读档到开服 19 s、客户端加入 23 s，对账（客户端）`d0/33-mm11-req6-st0/11-built0-removed1-spawned0-moved2` | divergent 0，census −8 | `runs\20261130-104946` |
| 冒烟 2 | divergent **0**，inFlight 0，internal 12 | census 4169 / 4164（−5），时钟 22725.5 / 22725.6，`UNPAUSE` 0 | 同上 | `runs\20261130-105218` |
| `scenario_pause.ps1 -Server -RunSeconds 20` | **11/11 PASS** | 主机 15 s 就绪、客户端 19 s，加入后 +0.4 s 恢复，toggle 跟随，时钟 22635.8 / 22635.9，census 4170 / 4157，客户端退出后 `hold=Empty` | 11/11 | — |
| `scenario_identity.ps1` | **12/12 PASS**，`save restored identical=True` | 两个 `guid:` 键不变，重进映射回同一条（`@3 → @3`，`Reconnected` 2 → 4），主机重新读档后两键都在，`Reconnected=2 NewPlayer=0` | 12/12 | `runs\20261130-105417-identity` |

## 4. 仍未验证

1. **树枝**：188 上只出现了野生的乔木（ForestTree）；种在花盆/农场砖里的树、糖心树（SpaceTree，DLC2）、树枝的移除（收获、树干被拔、被小动物啃食后的销毁）走的是同一套代码（`RpcRemoveBranch` 按 NetId 或槽位），但没有在实机上发生过；`Adopt`（存档里已有的枝换成主机 NetId）和"树干晚到、等待重试"两条路径的计数在所有运行里都是 0。客户端不再自己长枝以后，树干的成熟度、枯萎等状态仍由原来的 `PlantSyncer` / `RpcSpawnPlant` 同步，本次没改。
2. **专用服务器的第二名玩家**是同一个客户端实例换键（`ONI_TOGETHER_PLAYER_KEY`）重进，不是两个客户端同时在线；三实例同时在线、两人同时抢同一颗星（后到者看到界面重开并显示原因）、加入过程中被暂存的认领（`Holding claim`）都没有跑。专用服务器的主机仍能用测试命令 `claim` 替自己认领（界面不给入口），产品上是否要禁止留给 owner。
3. **仿生奖励**：客户端跳过 `SpawnExtraPowerBanks` 后，奖励物品只来自主机（两轮里主机分别生成 1 / 6 个、客户端 0 个，diff 为 0）；客户端看到的打印舱动画照放，但"+额外电源"的飘字和音效不再在客户端出现。"新的希望"效果（`ScheduleNewBaseEvents` 的另一半）客户端读档时仍会本地再加一次，属于效果而不是实体，没有处理。
4. **界面**：只测了简体中文（英文文本只在 8ka 编译和核心测试里核对过）；1024×576 与 2560×1440 两种窗口；卡片打开时改变窗口大小会重新缩放（`ScreenResize.OnResize`），没有实机触发过；水生母星的游泳特质卡片、仿生卡片的电池奖励在非起始母星（主机侧 `ScheduleBonusDelivery`）都没在界面里专门检查。
5. **故事特质**：只跑了 `random`（5 个，全部落在起始世界 w0）；`all`、显式 ID 列表、写错的 ID（应报 `auto new FAILED at settings: story traits …`）没在 188 上跑；故事内容（无头总部、孤独复制人等）在多人里的同步没有专门测。
6. 没有在实机上验证：Steam 传输（全部是 LAN；主机用 Steam 时键是 `steam:`，开服前后一致，不受 §2.3-1 影响）、v5 对端连 v6 主机被拒、不带本 Mod 的原版读这份存档。
7. 188 的屏幕设置（Unity 注册表和 `kplayerprefs.yaml` 的分辨率键）被前几轮界面测试改成过 1024×576 窗口，已手动改回 2560×1440 全屏窗口；最终那轮的卡片场景是在 1024×576 下启动的（结果相同），之后的场景都在 2560×1440 下跑。

## 5. 合并 `m4/immigration` 的说明（协议 7）

按 `m4/immigration` @ `1f8b3022`（基于 `m4/claim-ui` @ `28043e29`；只读查看了 git 元数据和它的进度文档 §7）预估：

- **协议**：该分支没改 `ProtocolCompatibility`（仍是 4），线格式变化是打印舱同步组件多两个 SyncVar。合并进 `liweijin`（本次为 6）时升到 **7**，注释补一段。
- **会冲突的地方**（两边都改了同一块）：
  - `TestHarness.cs`：命令注释块（本分支加了 `stories`、`dialogs`、`resolution` 一行和 `picker` 的 `rename` / `esc`）和 case 列表（本分支在 `save` 后加 `stories` / `dialogs` / `resolution`；它在 `picker` 后加 `immigration`）：全部保留。
  - `tests/…/Program.cs` 同一行：`….Concat(HomePickerTests.All).Concat(PlantBranchTests.All)` 后面接 `.Concat(ImmigrationTests.All)`。
  - `tools/runtime-harness/README.md` 场景表和命令说明：全部保留（本分支加了 `scenario_claim_ui.ps1`、`screen_prefs.ps1` 两行和界面命令说明）。
  - `HomeClaimService.cs`：本次合并没有改 `claim-ui` 之外的内容，它的两行挂钩（`OnClientReady` 里发送宇宙信息之后、`Process` 里 `MarkDiscovered` 之后）按它 §7 原样放回。`SharedUniverseSettings.cs`、`Configuration.cs` 本次没改，它的新增应能自动合并。
- **与本次修复的交互**：
  - `TelepadBonusDeliveryClientPatch`：客户端不再执行 `Telepad.StatesInstance.SpawnExtraPowerBanks`；它给 `Telepad` 打的补丁（`OnSpawn`、`Update`、`GetTimeRemaining`、`OnAcceptDelivery`、`RejectAll`、`UpdateMeter`、侧边栏）不碰这个函数，但按星球的打印舱如果以后也在客户端触发 `BonusTelepadDelivery`，奖励物品仍只由主机生成。非起始母星的仿生奖励由主机的 `StartingCrewSpawner.ScheduleBonusDelivery` 触发。
  - `NewUniverseFlow` 现在先切传输层再认领起始世界（§2.3-1）：它的场景新建宇宙时监听主机的键与开服后一致。
  - 场景脚本：`Clear-OniHarness` 要带 `-Recurse`（TestHarness 现在也不会重放启动前的命令）；驱动游戏界面前先 `dialogs close`；如果要截图或改窗口大小，用 `resolution` 并在场景首尾调用 `screen_prefs.ps1 -Mode save / restore`。
- 合并后在 8ka 重跑编译和核心测试（本次 145 项 + `ImmigrationTests`），188 上至少重跑 `scenario_universe.ps1`（监听和 `-Server`）、`scenario_claim_ui.ps1` 三种组合、它的 `scenario_immigration.ps1`，以及冒烟两轮、`scenario_pause.ps1 -Server`、`scenario_identity.ps1`。
