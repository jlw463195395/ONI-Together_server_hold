# M4 认领流程：无点击新建共享宇宙、认领母星、初始复制人（2026-11-30）

- 分支：`m4/claim-flow`（基于 `origin/m4/foundations` @ `d6778885`），只推送到 fork，由 owner 实机验证后合并。
- 计划：`docs/plans/2026-11-30-server-mode-shared-universe.md` §1.3、§2.4、§2.5；前置：`docs/progress/2026-11-30-m4-foundations.md`。
- 状态：8ka 编译 0 错误、警告 530 条/去重 265（与基线相同，改动文件没有新警告），核心测试 97/97（foundations 69 + 新增 28）。**没有做任何实机运行**（188 由另一个任务占用），§5 列出要在 188 上确认的项目；`tools/runtime-harness/scenario_universe.ps1` 已备好。

## 1. 改动

### 1.1 无点击新建宇宙（`fa002549`）

`ONI_TOGETHER_AUTO=new|<种子>|<ip>|<端口>[|<殖民地名>[|<星团 ID>]]`（解析在纯逻辑 `NewUniverseRequest`，默认星团 `clusters/OniTogetherSharedUniverse`）。流程在 `ONI_Together/SharedUniverse/NewUniverseFlow.cs`，以后服务器模式的"新建宇宙"设置可以直接调用；协程跑在一个 `DontDestroyOnLoad` 的 `SharedUniverseRunner` 上，因为它要跨过 frontend → backend 场景切换（ONI 的 `CoroutineRunner.RunOne` 会随场景销毁）。每一步都是新游戏界面自己的调用：

1. `WorldGen.WaitForPendingLoadSettings` → `CustomGameSettings.LoadClusters`（找不到星团时按 `SaveLoaderPatch` 的做法同步 `WorldGen.LoadSettings` 再试一次，仍然没有就报出四个 DLC 的订阅状态）→ `SetSurvivalDefaults` → `DestinationSelectPanel.ChosenClusterCategorySetting` → `SetQualitySetting(ClusterLayout)`、`SetQualitySetting(WorldgenSeed)`（星团有 `fixedCoordinate` 时用它）→ `SaveToCloud = Disabled`（存档留在重定向的本地存档目录）→ `DisableAllStories` → `RemoveInvalidMixingSettings`，然后回读星团和种子做校验，结果行带上 `GetSettingsCoordinate()`（在游戏界面里输入这个坐标就能复现同一个宇宙）。
2. `Util.KInstantiateUI(ScreenPrefabs.Instance.WorldGenScreen, MainMenu)`：与 `MainMenu.OnSpawn` 自带的无人值守世界生成相同，但不设 `devAutoWorldGenActive`（那个调试开关会在首存前揭开全图、发现所有星球）。`WorldGenScreen` 清空当前存档路径、删掉旧的 `WorldGenDataSave.worldgen`，`OfflineWorldGen` 从 `CustomGameSettings` 读星团和种子并在后台线程生成，完成后加载 backend。每 30 s 报一次进度；`OfflineWorldGen.errors` 非空即失败。
3. 等 `MinionSelectScreen` 的三张卡（`SetDefaultMinionsRoutine` 掷出的默认初始复制人）都就绪，停 2 s，按需用 `BaseNaming.OnEndEdit` 设殖民地名（同名存档目录已存在时自动加后缀；没给名字且 ONI 随机名被拒时用 `Shared Universe <种子>`），然后调用 `OnProceed()`（"出发"按钮）。`NewBaseScreen` 在起始世界的打印舱生成复制人。
4. 等 `Game.baseAlreadyCreated`、`WattsonMessage.initialSaveStarted`（欢迎面板展开后自己发起首存：`Game.StartDelayedInitialSave` → `SaveLoader.InitialSave`）和存档文件落盘，再 `Deactivate()` 欢迎面板（等同按 Esc；关闭时游戏恢复运行并 `SetGameStarted`）。
5. 设好 LAN 配置后 `NetworkConfig.StartServer()`（Mod 自己在游戏内开服的路径）。没有用 `ShouldHostAfterLoad`：那条路径在 `LoadFromWorldGen` 时就开服，早于选人和首存。

结果写进 `results.txt`：`auto new: settings ...`、`worldgen NN%`、`embarked with <三人>`、`initial save <路径>`、最后一行 `auto new: hosting <ip>:<端口> after N s; save=<路径> seed= coordinate= grid=WxH worlds= dupes= universe: <各母星>`。任何一步不可用或超时（设置、世界生成 30 min、加载到选人界面 10 min、其余每步 3 min、开服 60 s）都会写 `auto new FAILED at <步骤>: <原因>` 并停下，实例保持运行以便排查。

### 1.2 认领协议与主机流程（`023df255`）

三个新包（都在 `ONI_Together/SharedUniverse/SharedUniversePackets.cs`，载荷是纯逻辑类型）：

| 包 | 方向 | 内容 |
| :--- | :--- | :--- |
| `SharedUniverseInfoPacket` | 主机 → 刚就绪的客户端 | `UniverseInfo`：每颗可认领母星的世界 ID、世界生成名、显示名、主人键和名字、是否起始世界、有无打印舱、在世复制人数、是否已发现、是否已开拓 |
| `HomeClaimRequestPacket` | 客户端 → 主机 | 发送者连接 ID、自报的玩家键（只用于回信寻址）、请求序号、世界 ID、`RandomCrew`，或 1–3 个 `ImmigrantOptionEntry`（客户端自己掷的初始复制人） |
| `HomeClaimResultPacket` | 主机 → 所有客户端 | `ClaimResultData`：序号、玩家键/名字、世界、结果、打印人数、被重掷人数、说明，外加认领后的完整 `UniverseInfo` 快照 |

- **发送时机**：`ClientReadyStatusPacket` 主机分支末尾加 1 行，客户端每次报告 Ready（加入、读档后重连、硬同步后）都会收到一份最新的宇宙信息。只在共享宇宙存档里发送。
- **校验**（纯逻辑 `HomeClaimRules.Evaluate`，不改状态）：不是共享宇宙 → 连接没有绑定键 → 键不能持久（`conn:`）→ `HomeWorldClaims.CheckClaim`（新增的只读版 `TryClaim`：不可认领 / 已被别人认领 / 已是你的 / 你已有母星）→ 没有打印舱 → 已开拓且有人住（接手现有殖民地，不再打印）→ 选的人数不在 1–3 → 通过。
- **打印初始复制人**（`StartingCrewSpawner`）：在该世界的打印舱（`GameUtil.GetTelepad(worldId)`）上，用打印舱自己的调用 `MinionStartingStats.Deliver`（不走 `Telepad.OnAcceptDelivery`，所以不会结束当前这一轮移民）。Mod 已有的 `MinionDeliverPatch` 给复制人分配 NetId 并广播 `TelepadEntitySpawnPacket`，各客户端按同一份数据生成同一个复制人。位置照 `NewBaseScreen.SpawnMinions`：(打印舱 x + i + 1, 打印舱 y)，格子不可用就落在打印舱上。随机组按 `CharacterContainer.GenerateCharacter` 的规则掷（起始型人格、标准或仿生、最多 20 次、同组不重复、非仿生人格不能与宇宙里在世的复制人重复、人格要求的 DLC 必须启用）；客户端选的人里未知人格、重复人格会被主机重掷（`replaced=` 计数），不拒绝整个认领。水生母星照 `MinionSelectScreen.EnsureSwimmingSkill` 给非仿生成员加 `GrantSkill_Swimming`（主机和客户端掷人时都做，幂等）。每人 `ForceAddSkillPoint` 一次（客户端收到 `TelepadEntitySpawnPacket` 时本来就会加这一点，主机补上保持一致）。`Telepad.AddNewBaseMinion` + `ScheduleNewBaseEvents` 给"新的希望"效果；原版的仿生电池奖励只在起始世界的打印舱触发，所以非起始母星改为在本星打印舱上触发 `GameHashes.BonusTelepadDelivery`。
- **其余步骤**：`WorldContainer.SetDiscovered()` + `SetDupeVisited()`（与起始世界一样不揭开地表，由复制人的视野揭开周围）；认领写进 `SharedUniverseState`（随存档保存）；成功打印的世界记为"已开拓"；`Players.Remember` 记住名字；聊天框发系统消息；广播结果。打印失败（异常或一个都没生成）时回滚认领，结果为 `SpawnFailed`。
- **有人正在加入时先不处理**：客户端还在主菜单/加载时会丢掉非 `IAllowedWithoutWorldPacket` 的包（`PacketHandler.ShouldDispatchWithoutWorld`），而它加载的存档又是认领前的，这样会永久少掉新复制人。所以 `ReadyManager.IsEveryoneReady()` 为假时请求进 `PendingClaimQueue`（每个键只留最新一条，最多 16 条，FIFO），在下一个 Ready 或 1 Hz 的 tick 时处理；300 s 还没处理的回 `Expired`；断线的连接的请求直接丢弃。
- **监听服务器的主机自己认领**：TestHarness `claim` 在主机上直接走同一条流程（键是主机的 `LocalPlayerKey`），不发包；不在会话中（单机）也能认领，只是不广播。

### 1.3 客户端状态机与自动认领（`023df255`）

- 纯逻辑 `ClaimClientState`：`WaitingForInfo` → `NotSharedUniverse` / `Choosing`（没有母星且有可选）/ `NothingOffered` → `Requested`（带客户端自增序号，180 s 超时）→ `HasHome`。每次收到信息或结果都用里面的快照重算阶段；结果只有在键和序号都对上时才算回答了本机的请求（别人的结果只刷新快照，迟到的回答也能从快照里得到母星）。本地先挡掉主机一定会拒绝的请求（未知世界、已有主人、没有打印舱、已有母星、请求未完成）。
- `HomeClaimClient`：收到信息/结果时更新状态、在世界选择器里标记新母星已发现、发聊天系统消息；`RequestClaim` 掷三名起始复制人（或 `random`）后发请求。
- 测试开关 `ONI_TOGETHER_AUTO_CLAIM=first|<世界 ID>[,random]`（只在 TestHarness 启用时读取）：`first` = ID 最小的、可认领且没有殖民地的母星（起始世界有主机的第一批复制人，不会被选中）；被拒后最多再试两次。

### 1.4 纯逻辑与存档（`04236802`）

`Shared/SharedUniverse/` 新增 `UniverseInfo.cs`（`HomeWorldFacts`、`HomeWorldInfo`、`UniverseInfo`：构建、查找、可选列表、有界二进制格式、文本裁剪）、`HomeClaimRules.cs`（`ClaimOutcome` 线上取值固定、`ClaimDecision`、`HomeClaimRules`、`StartingCrewRules`、`ClaimResultData`）、`ClaimClientState.cs`（状态机、`AutoClaimSpec`）、`PendingClaimQueue.cs`、`NewUniverseRequest.cs`；`HomeWorldClaims` 加 `CheckClaim`；`UniverseState` 加"已开拓"集合（`MarkFounded` / `IsFounded`），`UniverseSaveData.CurrentVersion` 1 → 2，`SharedUniverseState` 多一个 `[Serialize] foundedWorldIds`（旧存档没有这个字段，读成空表；不带本 Mod 读档时整个组件照旧被跳过）。

"已开拓"的意义：别人的复制人坐火箭到一颗还没人认领的母星上作客时，认领者仍然拿到自己的初始复制人；释放后重新认领一颗仍有人住的母星时接手那个殖民地，而不是再打印三个；已开拓但人都死光了的母星，下一位认领者重新拿到初始复制人。

### 1.5 TestHarness（`fa002549`）

- `claims [NAME]`：主机输出权威信息（`host shared=True homes=6 claimed=N offered=M [w<ID> <世界> start pod dupes=3 colony seen owner=...; ...] pending=0`），客户端输出状态机（`client phase=HasHome home=<ID> last=Claimed ... localKey=... auto=first attempts=1`）；带 NAME 时另写 `claims_NAME.json`（含完整键、每颗母星的 pod/dupes/discovered/founded/colony/owner）。
- `claim <世界 ID>|first [random]`：客户端发请求，主机替自己认领。
- `save [路径]`：`SaveLoader.Instance.Save` 到当前存档（或指定路径），回显 `claims=N`。
- `dupes NAME` 的每条记录多了 `world`。
- `ONI_TOGETHER_AUTO` 新增 `new|...`（§1.1）。TestHarness 本身只多了分派代码，逻辑都在 `SharedUniverseCommands` / `NewUniverseFlow`。

### 1.6 协议版本 4

`ProtocolCompatibility.CurrentProtocolVersion` 3 → 4（新增三种包；包注册指纹也会变）。v3（foundations）对端在版本校验处被拒。

### 1.7 测试（`80e4ad83`）

`tests/ONI_Together.Core.Tests/ClaimFlowTests.cs`，28 项，`Program.cs` 只在 foundations 那一行后面多一个 `.Concat(ClaimFlowTests.All)`（`.csproj` 的 `Shared/SharedUniverse/*.cs` 通配已包含新文件）：`CheckClaim` 不改状态；信息构建（主人名、缺事实时视为无打印舱）、可选/殖民地标志、按键找母星、描述文本；线格式往返（含 Unicode 名字和全部标志）与畸形块拒绝（版本、数量越界、负数）、文本裁剪不切断代理对；非共享宇宙；规则的每一种拒绝、随机/1–3 人通过、接手殖民地、作客不阻止打印、已开拓但无人时重新打印、规则不改状态；结果码映射/描述/线上取值固定；结果往返与未知结果码拒绝；重掷规则（未知、组内重复不分大小写、在世非仿生、仿生可同名）、游泳条件；客户端状态机（等待信息、本地拒绝、只认自己的回答、被拒后换序号重试、超时后迟到的回答、非共享与无可选）；自动认领值解析与选择；队列顺序、同键替换、容量、过期、按连接删除；新建宇宙参数的默认值与各类拒绝；纯逻辑端到端（信息 → 选择 → 规则 → 提交 → 广播 → 存档往返 → 重进仍是 HasHome、再认领被拒）。

### 1.8 188 场景脚本（`5a42be5a`）

`tools/runtime-harness/scenario_universe.ps1 [-Seed 424242] [-Colony OTUniverseTest] [-WorldGenTimeoutSec 1800] [-Server] [-SkipReload]`：清理残留实例和旧殖民地目录 → 主机 `new|...` 新建宇宙并开服（检查 6 颗母星、全部有打印舱、起始世界有第一批人且已发现、其他母星无人、尚无认领；其他母星是否已被星图视野"发现"只打印 INFO）→ 客户端带 `ONI_TOGETHER_AUTO_CLAIM=first` 加入，等 `HasHome` → 主机 `claims` 核对主人、已发现、3 人；两边 `dupes` 核对该世界上的 3 人 NetId 一致、总人数一致 → 主机 `claim first random`，客户端从广播得知并收到 3 人；客户端再认领被本地拒绝 → `save` → 双方退出 → 主机读档开服：两条认领、已发现、各 3 人仍在 → 客户端重进仍是 `HasHome` 且键不变 → 退出、恢复 `mods.json`、有 `Save-OniArtifacts`（liweijin 新增）时保存产物。护栏同 README：开头 `Clear-OniTest`，每次启动前清空 `harness\`、`Start-OniInstance` 重新 `enable`，失败走 `Stop-OniTest`，`Assert-OniSingle` 贯穿轮询。

一次性环境变量：`launch_instance.ps1` 读取 `D:\oni-test\<实例>\env.txt`（`名字=值`，仅 10 分钟内写的有效），用后改名 `env.used.txt`；不影响其他场景。

## 2. 设计决定

1. **走打印舱的交付路径，而不是 `NewBaseScreen` 的生成方式**：`NewBaseScreen.SpawnMinions` 直接实例化，Mod 不会同步给客户端；`Deliver` 已有 `MinionDeliverPatch` → `TelepadEntitySpawnPacket` 的同步链路，NetId 一致。差别（原版新基地的复制人没有这一点技能点、"新的希望"效果只在主机上加）记录在 §5。
2. **技能点主客一致优先**：客户端的 `TelepadEntitySpawnPacket` 无条件加 1 点（为打印舱的 `startingSkillPoints = 1`），所以主机也加 1 点；后加入宇宙的玩家因此比起始世界多 1 点技能点。若 owner 不想要，需要给生成包加一个"新基地"标志（又一次协议变更）。
3. **认领在有人加入时排队**：理由见 §1.2；代价是加入过程中发出的认领要等几十秒。
4. **故事特质默认关闭**：目的地界面每次随机选 5 个；关掉以后同一个种子总是同一个宇宙。需要时可以在界面里用结果行里的坐标重开并自选故事。混合设置保持界面默认值再 `RemoveInvalidMixingSettings`，和"在界面里选这个星团并输入种子"一致。
5. **开服放在首存之后**：客户端加入时拿到的是已经有起始基地和复制人的正常存档。
6. **起始世界也可认领**：它有打印舱和主机的第一批复制人，认领它 = 接手这个殖民地（`ClaimedExistingColony`），不再打印。`first` 永远不会选它。监听服务器的主机是否在新建宇宙时自动认领它仍待 owner 决定（计划 §7）。
7. **客户端自报键只用于回信寻址**：主机按握手时绑定的键认领（Steam 下就是 SteamID），自报的键不一致只记日志——身份不是安全边界。
8. **新代码都在 `ONI_Together/SharedUniverse/` 和 `Shared/SharedUniverse/`**；上游热点文件只改了 `ClientReadyStatusPacket`（2 行）、`ProtocolCompatibility`（常量+注释）、`TestHarness`（分派与注释，dupes 多一个字段）。

## 3. ONI API 及核查方式

8ka 只读反编译 U60-764961（`~/.dotnet/tools/ilspycmd` 8.2，`DOTNET_ROLL_FORWARD=Major`；单类型输出在 `/tmp/m4-decomp`，整库 `-p` 输出在 `/tmp/m4b-full/{acs,fp}`，均未进仓库），逐个读源码确认；Mod 侧的调用全部在 8ka 对公开化后的程序集编译通过。

- `MainMenu.NewGame`：`WorldGen.WaitForPendingLoadSettings()` + `NewGameFlow.BeginFlow()`；`NewGameFlow` 按列表依次 `KInstantiateUI` 各 `NewGameFlowScreen`，靠 `OnNavigateForward` 前进。`Global` 启动时 `WorldGen.LoadSettings(in_async_thread: true)`。
- `ModeSelectScreen`：生成时 `CustomGameSettings.LoadClusters()`；生存模式按钮 `SetSurvivalDefaults()`（把所有质量设置重置为默认，所以星团和种子必须在它之后设）。`ClusterCategorySelectionScreen.OnClickOption` 只设 `DestinationSelectPanel.ChosenClusterCategorySetting`。
- `ColonyDestinationSelectScreen`：`newGameSettingsPanel.SetSetting(ClusterLayout / WorldgenSeed)`；`OnSpawn` 里 `SelectRandomStories(5, 5, useBias: true)`；`RefreshCloudSavePref` 设 `SaveToCloud`；`LaunchClicked` = `RemoveInvalidMixingSettings()` + `NavigateForward()`。
- `CustomGameSettings`（全局命名空间）：`SetQualitySetting` 会重算游戏模式；生存模式下带 `triggers_custom_game` 的设置读到的是默认值（所以设完回读校验）；`DisableAllStories`、`RemoveInvalidMixingSettings`、`GetCurrentWorldgenSeed`（`int.Parse` 等级 ID）、`LoadClusters`（用 `SettingsCache.clusterLayouts.clusterCache` 重建星团等级）。`ClusterLayouts.GetClusterData` 找不到返回 null；`ClusterLayout.fixedCoordinate`、`clusterCategory`。
- `MainMenu.OnSpawn`：`devAutoWorldGen` 时 `Util.KInstantiateUI(ScreenPrefabs.Instance.WorldGenScreen.gameObject, base.gameObject, force_active: true)` 并置 `devAutoWorldGenActive`；后者在 `Game.DelayedInitialSave` 里让所有星球 `SetDiscovered(true)`、`SpawnEverything`、揭开全图——所以只借用前半部分。
- `WorldGenScreen.OnSpawn`：`SetActiveSaveFilePath(null)`、删除 `WorldGenDataSave.worldgen`、`OfflineWorldGen.Generate()`；`OfflineWorldGen` 只有一种尺寸时直接开始，`DoWorldGenInitialize` 从 `CustomGameSettings` 读星团、种子和故事，`Cluster.Generate` 在线程里跑，`Update` 完成时 `App.LoadScene("backend")`，出错时 `DoExitFlow` + 对话框 → 回 frontend；错误存在私有 `errors` 列表。
- `MinionSelectScreen`：`IsStarterMinion = true`；`SetDefaultMinionsRoutine` 下一帧给三张卡掷人（星团的 `startingMinions` 或 `GenerateCharacter(is_starter: true)`；水生起始世界 `EnsureSwimmingSkill`）；`OnProceed` 实例化 `NewBaseScreen` 并 `Init(SaveLoader.Instance.Cluster, 选中的人)`。`CharacterContainer.GenerateCharacter`：`new MinionStartingStats(permittedModels = {Standard, Bionic}, is_starter)`，`IsCharacterInvalid`（同屏重复、人格 DLC 未启用、非仿生人格已有在世者）时最多重掷 20 次。
- `BaseNaming`：生成时随机名；`OnEndEdit` → `SaveGame.SetBaseName` + `SetActiveSaveFilePath(<前缀>/<名>/<名>.sav)`，目录已存在时拒绝。
- `NewBaseScreen.Final`：只在 `GameUtil.GetTelepad(GetStartWorld().id)` 生成；`SpawnMinions` 位置 (x + i % 宽 + 1, y)，`Telepad.AddNewBaseMinion(go, 是否仿生)`，最后 `ScheduleNewBaseEvents()`；置 `Game.baseAlreadyCreated`。
- `Telepad`：`OnAcceptDelivery` = `Immigration.EndImmigration()` + `delivery.Deliver(CellToPosCBC(本格, Move))` + `startingSkillPoints`（`HeadquartersConfig` / `ExobaseHeadquartersConfig` 都是 1）+ "新船员"效果 + 仿生 5 s 后 `BonusTelepadDelivery`；`ScheduleNewBaseEvents`："新的希望"在 3 + 0.5i s 后加上，仿生电池奖励触发的是**起始世界**打印舱的 `1982288670`（= `GameHashes.BonusTelepadDelivery`）。`GameUtil.GetTelepad(worldId)` 按 `GetMyWorldId()` 查 `Components.Telepads`。
- `MinionStartingStats.Deliver`：实例化 `personality.model` 预制体、定位、`Apply`、`ApplyDefaultPersonalPriorities`、传送门出生表情——没有移民相关副作用。构造函数 `(List<Tag> models, bool is_starter_minion, ...)`。
- `WattsonMessage`：展开面板结束时 `StartInitialSave()` → `Game.StartDelayedInitialSave()` → 一帧后 `SaveLoader.InitialSave()`（写当前存档路径）；Esc = `Deactivate()`；`OnDeactivate` 恢复运行、`SetGameStarted()`。`SaveLoader.Save(filename, isAutoSave, updateSavePointer)` 同步写盘。
- `WorldContainer`：创建时 `isDiscovered = isStartingWorld`（`[Serialize]`，随存档）；`SetDiscovered(reveal_surface)` 触发 `-521212405`；`SetDupeVisited` 触发 `-434755240`；复制人的 `GridVisibility.OnSpawn` 也会 `SetDiscovered()`。
- Mod 侧：`MinionDeliverPatch`（`MinionStartingStats.Deliver` 后缀，仅主机、会话中）、`TelepadEntitySpawnPacket`（客户端 `Deliver` + `ForceAddSkillPoint` + NetId 覆盖）、`PacketHandler.ShouldDispatchWithoutWorld`、`ReadyManager.IsEveryoneReady`（含 LAN 正在加载的客户端）、`SaveLoaderPatch.Postfix_LoadFromWorldGen`（`ShouldHostAfterLoad`）、`NetworkConfig.StartServer`（游戏内开服）。

## 4. 验证（8ka，`~/oni-build/wt-m4`，独立于 liweijin 工作区）

脚本 `oni_build_test_8ka_m4b.sh`（`oni_build_test_8ka_m4.sh` 的副本，多一个分支参数，另列出改动文件的警告；放在控制机 `colab/data/oni-worktrees/m4-bundles/`，不在仓库里）。命令：`git bundle create m4b-N.bundle origin/m4/foundations..m4/claim-flow` → `scp` 到 `8ka:/tmp/` → `bash /tmp/oni_build_test_8ka_m4b.sh /tmp/m4b-N.bundle m4/claim-flow`。

最后一个代码提交（`5a42be5a`；之后只有本文档）：

```text
head=5a42be5a harness: scenario_universe.ps1 and one-shot env overrides for launches
warnings=530 unique=265
new-file warnings:
BUILD_EXIT=0
5882e457cf2305e52a56901d52a15a757eba06e28c982c85e968c983487c4efb  /home/jlw/oni-build/mod-output-m4/ONI_Together_dev/ONI_Together.dll
minimumSupportedBuild: 764025
version: 0.8.1-alpha
APIVersion: 2
worldgen/clusters/OniTogetherSharedUniverse.yaml
RESULT 97 passed, 0 failed
TESTS_EXIT=0
```

- 警告数与 foundations 基线（530 / 去重 265）相同；`SharedUniverse`、`ClaimFlow`、`TestHarness`、`ClientReadyStatusPacket`、`ProtocolCompatibility` 没有任何警告；测试工程没有警告。
- 合并后的 `ONI_Together.dll`（`ilspycmd -l c`）里有 `ONI_Together.SharedUniverse.{SharedUniverseInfoPacket, HomeClaimRequestPacket, HomeClaimResultPacket, HomeClaimService, HomeClaimClient, StartingCrewSpawner, NewUniverseFlow, SharedUniverseCommands, SharedUniverseRunner}` 和 `Shared.SharedUniverse.{UniverseInfo, HomeWorldInfo, HomeClaimRules, ClaimOutcomes, ClaimResultData, StartingCrewRules, ClaimClientState, PendingClaimQueue, NewUniverseRequest}`。
- 两个 PowerShell 脚本在控制机上只做了语法解析（`Parser.ParseFile`，0 错误），没有执行。
- 这只是编译和纯逻辑测试，**不是**运行时验证。

## 5. 需要在 188 上实机验证

先跑 `scenario_universe.ps1`（README 里有命令）；它覆盖下面大部分条目，失败时看 `results.txt` 的 `auto new` 行和 `Player.log`。

新建宇宙：

1. 主菜单 2 s 后开始，无点击完成：`auto new: settings`（坐标、`worlds=16`）→ 世界生成（记录耗时和 `There is no room for a Space POI` 条数）→ 选人界面自动出发 → 欢迎面板首存后关闭 → `auto new: hosting`。确认没有因直接调用 `OnProceed` / `Deactivate` 留下的界面残留（被隐藏的 HUD 恢复、游戏在运行、摄像机可控）。
2. `claims h0`：6 颗母星**都有打印舱**（foundations §5 第 11 条：起始型星球在非起始位置也盖起始基地）；起始世界 3 人且已发现；其他母星无人。记录其他母星开局是否已"发现"（INFO 行）。
3. 生成的存档用原版界面能正常读取；`seed` 命令的网格大小与 foundations 估计（约 1850×306）对比。

认领：

4. 客户端加入后日志有 `Sent universe info to <id>`；客户端 `claims` 进入 `Choosing` 后自动认领，`HasHome`。
5. 主机和客户端 `dupes` 里该世界上 3 人、NetId 一致；复制人出现在打印舱右侧，有传送门出生动画；主机上 3 s 后有"新的希望"效果（客户端预计没有，属已知差异）；两边技能点各多 1 点。
6. 客户端世界选择器里出现新母星（已发现），镜头切过去能看到复制人周围被揭开。
7. 主机 `claim first random`：3 人随机，客户端收到 3 人和广播；仿生成员时电池奖励出现在**本星**打印舱；认领水生母星时非仿生成员有游泳技能。
8. 加入过程中发出的认领被暂存（日志 `Holding claim #n`），等所有人就绪后处理，加入者也看到新复制人。需要第二个客户端：188 现在只有 `host`/`client` 两个实例目录，可以在 `setup_188.ps1` 里加一个 `client2`，或留到双机测试。
9. 拒绝路径：认领别人的星、认领第二颗、断线后重连再认领，提示合理。

持久化：

10. `save` → 双方退出 → 主机读档：`claims` 两条认领、已发现、各 3 人；`universe` 两名已知玩家；客户端重进后直接 `HasHome`。
11. 用不带本 Mod 的原版读这份存档：没有报错（组件数据被跳过）。

## 6. 合并到 `liweijin` 的说明

合并前在 8ka 上对合并结果重跑编译和核心测试。按控制机上能看到的本地 `liweijin`（`b7a2ffdd`，尚未推送）预估：

- `ProtocolCompatibility.cs`：`liweijin` 也把版本改成了 3（实体对账包），与 foundations 的 3 含义不同；本分支是 4。合并结果应为 **5**，保留三段注释。
- `TestHarness.cs`：`liweijin` 在 `Init` 加 `EntityJournal.Install`、在 `Tick` 加 `EntityJournal.Tick`、在命令注释"log TEXT … quit"一行后加两行、在 `census` 后加 `recon`/`entities`/`entdiff`；本分支改了类注释（`new|...`、`ONI_TOGETHER_AUTO_CLAIM`）、`AutoFlow` 多一个分支、`universe` 后加 `claims`/`claim`/`save`、命令注释多一行、`dupes` 多 `world` 字段。预计冲突在命令注释那几行（foundations 已经改过同一行），全部保留即可。
- `tests/ONI_Together.Core.Tests/Program.cs`：`liweijin` 把 `};` 改成 `}.Concat(EntityDiffTests.All)…ToArray();`，本分支在下一行 `tests = tests.Concat(SharedUniverseTests.All).Concat(ClaimFlowTests.All).ToArray();`；两行都保留。`.csproj`：两边各加 `Compile` 行，全部保留。
- `tools/runtime-harness/oni_ctl.ps1`：只有 `liweijin` 改（`Save-OniArtifacts`），本分支的场景在函数存在时调用它。`launch_instance.ps1`、README 只有本分支改。
- `ClientReadyStatusPacket.cs`：本分支在主机分支末尾 2 行，`liweijin` 未改。
- 合并后要看一眼 `liweijin` 的实体对账（`EntityReconciler`）会不会把认领时打印的复制人在 `TelepadEntitySpawnPacket` 到达前当成客户端缺失的实体处理（它们和打印舱的复制人走的是同一条包）。
- 文档：`AGENTS.md` 基线里的协议版本改成合并后的值；计划 §2.4 的"认领时 `TemplateLoader.Stamp` 起始基地"改为"在该星打印舱交付初始复制人 + `SetDiscovered`"（待 §5 第 2 条确认）；根目录 `PROGRESS.md` 记一条（本分支没有改它，避免与另一个任务同时写）。
- 所有客户端和主机必须同时升级（协议版本已提升，包注册指纹也变了）。

## 7. 开放问题与下一步

- owner 决定：监听服务器的主机是否在新建宇宙时自动认领起始世界；后来者的初始复制人多 1 点技能点是否可以接受（否则要在生成包里加标志）；故事特质是否默认开启某几个。
- 选母星/选人的游戏内界面（本切片只有 TestHarness 命令、测试开关和聊天提示，普通玩家暂时无法认领）：复用 `CharacterSelectionController` 系列开局选人界面，数据来自 `ClaimClientState`。
- 每颗已认领母星独立的打印计时（计划 D4）；放弃/转让母星的命令和广播（纯逻辑 `Release` / `Transfer` 已有）。
- "新的希望"等效果目前只在主机上加，客户端显示要靠以后的效果同步或硬同步。
