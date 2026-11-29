# M4 每颗母星独立打印舱（计划 D4，2026-11-30）

- 分支：`m4/immigration`（基于 `m4/claim-ui` @ `28043e29`），只推送到 fork。
- 计划：`docs/plans/2026-11-30-server-mode-shared-universe.md` §2.4（移民/打印舱）、§6 D4；前置：`2026-11-30-m4-claim-flow.md`、`2026-11-30-m4-claim-ui.md`。
- 状态：8ka 编译 0 错误、警告 530 条/去重 265（与基线相同，改动和新增文件没有新警告），核心测试 132/132（claim-ui 110 + 新增 22）。**没有做任何实机运行**（188 由另一个任务占用、本机不启动游戏）；§5 列出 188 上要确认的项目，`tools/runtime-harness/scenario_immigration.ps1` 已备好（只做了语法解析）。
- 线格式有变化（§6）：打印舱同步组件多两个 SyncVar；没有新包、包注册指纹不变。协议版本在合并时提升（预计 7，§7）。

## 1. 设计

### 1.1 每颗母星一份计时

- 原版 `Immigration` 是全局一份：一个倒计时、一个"有可打印项"标志、一个打印次数（决定下一次间隔）。现在每颗**可认领母星中有打印舱的**都有自己的一份（纯逻辑 `WorldImmigrationModel`），语义与原版逐条对应：`Sim200ms` 倒计时到 0 置为可打印；`EndImmigration` 清掉可打印、打印次数 +1、按新次数取下一次间隔（表的最后一项重复）。
- **谁的计时在走**（`ImmigrationRules.Participates` + `IsRunning`）：已被认领的母星；监听服务器上的起始世界（算作主机的母星，即使旧存档里还没有认领记录）。未认领的母星、专用服务器上无人认领的起始世界**停表**。停表按世界判断：该世界自己的打印舱有 `Operational` 且可运行才走（原版是"所有打印舱都不能运行才停"）。
- **新认领**：认领时打印了新的初始复制人（`Claimed` 且打印人数 > 0）→ 该星计时从原版首个间隔重新开始（打印次数 0）。接手已有殖民地（`ClaimedExistingColony`，例如专用服务器上第一个人认领起始世界）→ 继续该星原有计时；这颗星无人认领期间一直停表，所以新宇宙里效果同样是"从认领时刻按首个间隔开始"，旧存档里则保留那个殖民地的打印历史。这是对任务描述的一处细化，理由：接手殖民地不是新开局，重置会白送一次短间隔。
- 新出现的母星（打印舱后生成、后认领）在打印舱生成时（`Telepad.OnSpawn`）或主机每约 5 s 的扫描中加入，初值为首个间隔。
- **打印舱什么时候存在**（orchestrator 提供的 188 运行时事实，已按此设计）：世界生成把五颗非起始母星的基地留在 `WorldGenSpawner` 里，世界被打开前没有打印舱；liweijin `7de16bc7`（`HomeBaseSpawner`）让主机在开服前生成所有母星的基地。本分支不假设读档时每颗母星都有打印舱：模式和起始世界的迁移只需要起始世界的打印舱；其余母星在自己的打印舱生成时登记（`Telepad.OnSpawn` 后缀）或被 5 s 扫描补上。worldgen 实体只由主机生成（liweijin `9f448434`），客户端从主机存档读到这些打印舱；万一某个打印舱之后才经同步出现在客户端，客户端在收到它第一个 SyncVar 时登记该星。母星只按 `SharedUniverseState` 的可认领世界 ID 取，不写死世界名或数量（布局 v2，liweijin `98beccd7`，换掉了外围世界；脚本同样从主机的 `claims` 数据读母星）。

### 1.2 存档与迁移

- 新组件 `WorldImmigrationState`（KSerialization，挂在 SaveGame 上，与 `SharedUniverseState` 同一处添加），字段：`dataVersion`、`mode`、`worldIds`、`timeRemaining`、`spawnIdx`、`availableWorldIds`。选择"兄弟组件"而不是扩展 `SharedUniverseState`：认领数据不动、`UniverseSaveData` 版本不变，与 claim-flow/claim-ui 的合并冲突最小。不带本 Mod 读档时整个组件被跳过。
- **模式在存档第一次被用到时确定并锁定**（通常是第一个打印舱生成时读仪表）：主机/单机按设置（只在共享宇宙里才可能是每星独立）；客户端用主机存进存档的模式，从不按自己的设置。客户端角色判断要覆盖"加入时断开连接读档"的窗口（`GameClient` 的 LoadingWorld/缓存的服务器/Connecting），见 `IsClientRoleNow`。
- **迁移**（`ImmigrationRules.PlanLoad`）：主机以每星独立模式读档，而存档没有本组件的数据（旧存档、新游戏），或上次以原版共用模式保存 → 起始世界接过原版全局计时（时间、可打印、打印次数），其他母星按首个间隔新建。上次就是每星独立 → 原样恢复，不再迁移。
- 每星独立运行期间，主机把起始世界的计时**镜像回原版全局字段**：不带 Mod 打开、或把设置改回共用后，原版从起始世界的状态继续。原版"打印舱调试工具"写全局字段（"Activate now"）时，主机把这个值应用到当前活动世界（或起始世界）。
- 读档时清空所有已锁定的打印选项（`ImmigrantScreenPatch.ResetForNewSave`），避免上一个存档的选项出现在这个存档的打印舱上；为此主机在"选项已锁定"时收到后来者的选项，会把已锁定的那一套重新广播（§1.4）。

### 1.3 主机权威与同步

- 只有主机（或单机）推进和结束计时：`Immigration.Sim200ms` 前缀在每星独立模式下改为主机逐星 tick，客户端完全不 tick；`EndImmigration` 在客户端是空操作，只有收到主机结果时才更新本地副本。
- 每个打印舱已有一个 `PrintingPodSyncer`（NetId 按世界）。每星独立模式下它同步**本星**的：剩余时间（原有 SyncVar，语义改为本星）、可打印（新，Reliable）、打印次数（新，Reliable）。客户端在 SyncVar 钩子里写入本地模型；原版共用模式下行为不变（新字段保持默认值、不发包）。
- 剩余时间的 SyncVar 精度从 0.01 s 改为 1 s：界面只显示 0.1 周期（60 s）、仪表 8 格；每个打印舱从每 0.2 s 一个包降到约每游戏秒一个，停表/可打印时为 0。可打印与打印次数是单独的 Reliable 字段，不受精度影响。
- 客户端就绪时（`HomeClaimService.OnClientReady`）主机把所有打印舱的 SyncVar 标脏重发一次：SyncVar 只在变化时发送，客户端读档期间丢弃的包不会补发，这样后加入者一定拿到当前的可打印状态（每颗星几个字节）。
- 主机的结束结果：`RpcCloseScreen`（已有）在客户端除了关界面，还把本星标为"无可打印"（"应用主机结果"），新时间和次数随后经 SyncVar 到达。

### 1.4 打印选项按世界加锁

- `ImmigrantScreenPatch` 的"第一个打开者决定选项"从一个静态集合改为按世界的字典（`OptionsKey`：每星独立 = 世界 ID，原版共用 = 所有打印舱一个键 -1，行为与原来相同）。Cmd 本来就带 `worldIndex`，Rpc 由各星自己的 `PrintingPodSyncer` 收发，所以 Rpc 天然知道是哪颗星。
- 两名玩家可以同时在不同母星上打开打印界面：各星的选项、打印、全部拒绝、重新洗牌只影响本星；主机关闭自己的界面、客户端关闭界面、清除卡片都只在界面显示的是那颗星时才做。
- 同一个 `ImmigrantScreen` 实例在原版里只在"没有卡片"时才掷新卡；每星独立时打开另一颗星的打印舱会先丢掉上一颗星的卡片（`Initialize` 前缀），再按该星已锁定的选项或新掷的卡显示。
- 单机的每星独立游戏也按世界保存卡片（否则切换打印舱就能刷新选项）。
- 主机收到某星的选项而该星已锁定（后来者、或读档后忘了锁定的客户端）→ 重新广播已锁定的那一套，后来者的界面切换过去；已锁定的客户端忽略重复。原版共用模式也受益于此（以前后来者会一直显示自己的卡）。

### 1.5 界面跟着正确的世界

原版读 `Immigration` 的地方都是"为某个打印舱"运行的，给这些方法开一个世界作用域（Harmony 前缀 + finalizer），被打补丁的读取按作用域里的世界回答：

- `Telepad.Update`：传送门开关、"有新的可打印项"状态项（它带 `AddNotification`，就是"可打印项"通知；每颗星的打印舱各自的通知）、"下次打印"状态项；
- `Telepad.GetTimeRemaining`（"下次打印"状态项文字、打印舱侧边栏的时间标签）、`Telepad.StatesInstance.UpdateMeter`（仪表）、`Telepad.OnAcceptDelivery` / `RejectAll`（结束本星）；
- `TelepadSideScreen.Update`（"查看可打印项"按钮是否可点、时间文字）、`ImmigrantScreen.OnShow`（关闭时的音效判断）。
- 没有作用域的读取（全局界面）按原版 `GameUtil.GetActiveTelepad` 的思路：当前活动世界有计时就用它，否则起始世界。

### 1.6 服务器设置

`Host.Server.PerWorldImmigration`（config.json，默认 `true`），环境变量 `ONI_TOGETHER_PER_WORLD_IMMIGRATION`（1/true/per-world 或 0/false/shared）覆盖。只在读档时生效（客户端必须从存档得知主机的模式；会话中切换需要新包）。新宇宙的结果行 `auto new: settings ...` 末尾多 `immigration=per-world|shared`。

### 1.7 打印频率

整库反编译里没有任何自定义游戏设置改变打印间隔：间隔只来自 `Immigration.spawnInterval` / `spawnTable`（预制体数据，代码里只有调试工具写 `timeBeforeSpawn`）。每颗星用同一张表、按自己的打印次数取间隔，因此原版（或别的 Mod）放在表里的值对每颗星都生效。"护理包"设置（`CustomGameSettingConfigs.CarePackages`）影响的是选项生成（`CharacterSelectionController.InitializeContainers`），每次打开打印界面时按星生成，天然按星生效。具体数值只在运行时可见：`immigration` 命令输出 `schedule=[...]`，188 上记录。

### 1.8 Printerceptor（Hijacked Headquarters 故事特质，默认关闭）

拦截消耗 Printerceptor 所在母星的可打印项；它在外围星球上时消耗活动世界/起始世界的（与原版"唯一的打印舱"一致）。原版 `Intercept` 还会调用 `ImmigrantScreen.ClearRejectedShuffleState`，经由打印界面上一次的打印舱再结束一次——现在这一次也落在同一颗星上（原版对唯一计时就是结束两次）。它的待机/拦截动画在状态机回调里读取，没有作用域（活动/起始世界）。Mod 本来就不同步 Printerceptor 的按钮（客户端点击只在本地生效），这里没有改。

## 2. 改动

| 文件 | 内容 |
| :--- | :--- |
| `Shared/SharedUniverse/WorldImmigration.cs`（新） | `ImmigrationMode`、`ImmigrationSchedule`（夹取下标、修复坏表）、`WorldPrintState`、`ImmigrationSaveData`（并行列表，`Version` 0 = 无数据）、`WorldImmigrationModel`（Track/Restart/Set、Tick、End、读取、Capture/Restore 带容错警告）、`ImmigrationLoadPlan`、`ImmigrationRules`（ConfiguredMode、PlanLoad、TrackedHomes、Participates、IsRunning、ResolveWorld、RestartsOnClaim） |
| `ONI_Together/SharedUniverse/WorldImmigrationState.cs`（新） | 存档组件、模式解析与迁移、主机 tick、结束、镜像、认领/就绪/打印舱生成钩子、客户端写入 |
| `ONI_Together/SharedUniverse/WorldImmigrationPatches.cs`（新） | `WorldImmigration` 门面（作用域、当前世界、可打印、主机值写入）和所有 Harmony 补丁（§1.3、§1.5、§1.8、`Telepad.OnSpawn` 登记母星） |
| `ONI_Together/SharedUniverse/WorldImmigrationCommands.cs`（新） | TestHarness `immigration` 命令 |
| `PrintingPodSyncer.cs`（上游） | 两个新 SyncVar、按世界的 Update/钩子、Cmd 用本舱世界并检查本星可打印、Rpc 按世界锁定和关界面、已锁定时重播、`All` 列表、时间精度 1 s |
| `ImmigrantScreenPatch.cs`（上游） | 按世界的选项字典（保留 `AvailableOptions`/`OptionsLocked` 作为"界面所显示世界"的兼容属性，旧 `ImmigrantOptionsPacket` 不用改）、`ClearOptionsLock(world)`、`OnImmigrationEnded`、`ResetForNewSave`、`Initialize` 前缀、单机按世界保存 |
| `ImmigrationPatch.cs`（上游） | 三个后缀改为按世界清除选项 |
| claim-flow/claim-ui 文件 | `HomeClaimService` 2 行（各自独立新增，不改原有行）：`OnClientReady` 的 `Sent universe info` 日志之后 `WorldImmigrationState.OnClientReady();`；`Process` 里 `if (IsAccepted) StartingCrewSpawner.MarkDiscovered(...)` 之后 `WorldImmigrationState.OnHomeClaimed(c.WorldId, result.Outcome, result.CrewSpawned);`（是否接受由被调方判断）。`SharedUniversePatches` 多一行 `AddOrGet<WorldImmigrationState>()`；`SharedUniverseSettings.PerWorldImmigration` 与 `Describe()` 末尾。`StartingCrewSpawner`、`SharedUniverseCommands` 没有改（命令在新文件里，TestHarness 直接分派） |
| 热点文件 | `Configuration.cs` +3 行（属性+注释）；`TestHarness.cs` +3 行（1 个 case、1 行注释）；`tests/.../Program.cs` 1 行（`.Concat(ImmigrationTests.All)`）；`tools/runtime-harness/README.md` +2 行 |

未改：旧的 `ImmigrantSelectionPacket` / `ImmigrantOptionsPacket`（已注册，但没有任何代码发出，只在自己的 `OnDispatched` 里回发；其中没有世界作用域的 `EndImmigration` 在每星独立模式下落到活动/起始世界并记警告）。

### 2.1 TestHarness `immigration`

- `immigration [NAME]`：一行 `mode= role= start= migrated= schedule=[..] global=t../avail=../idx=.. screen=open|closed/w../cards=N worlds=[w0 t=.. avail=.. idx=.. run|stopped|halted locked=N; ...]`；带 NAME 写 `immigration_NAME.json`（每星 time/available/spawnIdx/wait/takesPart/running/pod/operational/owner/locked/lockedIds，界面 open/world/populated/cards，全局字段，计划表）。
- `immigration time W S`（仅主机/单机，测试用）：设 W 的剩余时间为 S 秒（停表的星仍不走）；原版共用模式下设全局计时。
- `immigration open W`（等同侧边栏"查看可打印项"，无可打印时返回 `button disabled`）、`cards`、`pick I`（选第 I 张卡并按确认按钮）、`reject`（主机还会确认对话框）、`close`。

### 2.2 `tools/runtime-harness/scenario_immigration.ps1 [-Seed] [-Colony] [-WorldGenTimeoutSec] [-Server] [-SharedImmigration] [-SkipReload]`

新建宇宙 → 从主机 `claims` 读母星（不写死名字和数量），检查每颗都有打印舱、每颗有打印舱的都有计时、起始世界已迁移且（监听）在走/（`-Server`）停表、其他母星停在首个间隔、全局字段镜像起始世界 → 客户端带 `ONI_TOGETHER_AUTO_CLAIM=first,random` 加入 → 暂停后核对客户端母星重新计时、客户端模式来自存档、客户端每颗星的值与主机一致 → 3 倍速 8 s：两颗在走的星减少、未认领的不变 → 只给客户端母星出可打印项（监听模式先把起始世界推到 100000 s）→ 起始世界的按钮不可点、客户端打开自己的打印舱、主机锁定的正是客户端的卡 →（监听）主机同时打开起始世界：两套选项、客户端收到起始世界那套、客户端界面仍在自己母星 → 客户端打印：只消耗客户端母星（次数 1、下一间隔、锁清空）、主机的起始世界仍可打印且界面开着、客户端界面关闭、两边该星复制人 +1（第一张是护理包时只记 INFO）→ 主机打印起始世界：只动起始世界 → 客户端全部拒绝：次数 2 → `save` → 双方退出 → 主机读档：每星独立、未再次迁移、每颗星的值与存档前一致 → 退出、恢复 `mods.json`。`-SharedImmigration`：模式为共用，客户端打印一次后全局可打印消失、所有打印舱都不可点。

## 3. 用到的游戏 API（8ka 只读反编译 U60-764961，`~/.dotnet/tools/ilspycmd` 8.2 + `DOTNET_ROLL_FORWARD=Major`，整库输出在 `/tmp/m4-decomp/acs`，结束后已删除，未进仓库）

- `Immigration`：`spawnInterval`、`spawnTable`、`[Serialize] timeBeforeSpawn` / `bImmigrantAvailable` / `spawnIdx`、`OnPrefabInit`（时间 = 按次数取的间隔）、`Sim200ms`、私有 `IsHalted`（遍历 `Components.Telepads` 的 `Operational.IsOperational`）、`EndImmigration`（返回 `spawnTable` 项）、`GetTimeRemaining`、`GetTotalWaitTime`、`ImmigrantsAvailable`、`Instance` / `DestroyInstance`、`RandomCarePackage`。
- 写 `timeBeforeSpawn` 的只有 `DevToolPrintingPodDebug`（"Activate now"）和 `ImmigrantScreen.DebugShuffleOptions`；代码里没有任何地方改 `spawnInterval` / `spawnTable`；`Klei.CustomSettings.CustomGameSettingConfigs` 没有打印频率设置，只有 `CarePackages` 开关。
- `Telepad`：`Update`（`openPortal` / `closePortal` 信号、`BuildingStatusItems.NewDuplicantsAvailable` / `Wattson` 状态项、`DuplicantsLeftMessage` 分支）、`StatesInstance.UpdateMeter`、`RejectAll`、`OnAcceptDelivery`、`GetTimeRemaining`、`OnSpawn`（先加入 `Components.Telepads` 再 `StartSM`，idle 进入时读仪表）。
- `Database.BuildingStatusItems`：`NewDuplicantsAvailable`（`AddNotification`，点击在各打印舱间循环并 `GameUtil.FocusCameraOnWorld`）、`Wattson.resolveStringCallback`（`telepad.GetTimeRemaining`）。
- `TelepadSideScreen`：私有 `targetTelepad`、`TimeRemainingString`、私有 `Update` → `SetContentState(!ImmigrantsAvailable)`、`viewImmigrantsBtn` → `ImmigrantScreen.InitializeImmigrantScreen`。
- `ImmigrantScreen`：静态 `instance`、`Telepad`、私有 `Initialize(Telepad telepad)`、`OnProceed`、`OnRejectAll` / `OnRejectionConfirmed` / `ClearRejectedShuffleState`、`OnShow`、`rejectButton` / `confirmRejectionBtn` / `closeButton` / `rejectConfirmationScreen`。`CharacterSelectionController`：`InitializeContainers`（容器为空才掷卡；护理包设置）、`proceedButton`、`containers`、`selectedDeliverables`、`AddDeliverable`。`CharacterContainer` / `CarePackageContainer`：`SelectDeliverable`、`Stats` / `Info`。
- `GameUtil.GetTelepad(worldId)`、`GameUtil.GetActiveTelepad()`（活动世界，否则起始世界）、`ClusterManager.activeWorldId` / `GetStartWorld`、`ClusterUtil.GetMyWorldId`（KMonoBehaviour、GameObject、`StateMachine.Instance` 三个重载）。
- `HijackedHeadquarters.Instance.Intercept`、其状态机里读 `ImmigrantsAvailable` 的回调、`PrinterceptorSideScreen.RefreshDisplay`（私有 `target`）。
- 加载顺序：`SaveLoader.Load` → `SaveManager.Load`（`SaveLoadRoot.Load` 实例化并 `SetActive`，之后读入组件数据）→ `Game.Load` → `ClusterManager.InitializeWorldGrid`；`KMonoBehaviour.Start` → `Spawn` → `OnSpawn`（在加载完成之后），`OnDestroy` 先 `OnForcedCleanUp`、切换场景时跳过 `OnCleanUp`。
- Harmony 2.4.2（游戏自带 `0Harmony.dll`）：`MethodCreatorConfig.Fixes` = 前缀 ∪ 后缀 ∪ finalizer，同一补丁类的 `__state` 在三者间共享，所以作用域用 finalizer 恢复（原方法抛异常也能恢复）。
- Mod 侧：OxySync SyncVar 按字段名哈希、只在超出 Epsilon 时发送、钩子只在值变化时调用；`OxySyncManager` 用 unscaled 时间（暂停时照常同步）；组 -1 发给所有人、加入时不补发；`MarkAllDirty`。

## 4. 验证（8ka，`~/oni-build/wt-m4`，与 liweijin 工作区无关）

脚本 `oni_build_test_8ka_m4c.sh`（控制机 `colab/data/oni-worktrees/m4-bundles/`，不在仓库里），分支参数 `m4/immigration`。命令：`git bundle create m4i-N.bundle origin/m4/claim-ui..m4/immigration` → `scp` 到 `8ka:/tmp/` → `bash /tmp/oni_build_test_8ka_m4c.sh /tmp/m4i-N.bundle m4/immigration`。

最后一个代码提交（`da098afb`；之后只有本文档）：

```text
head=da098afb fix(universe): one-line claim hook; scenario reads homes from the claim data
warnings=530 unique=265
new-file warnings:
BUILD_EXIT=0
f9e8cf92ead26b0332c777f8f67970faa779a97388ed3b41fd3129b22c3abeb1  /home/jlw/oni-build/mod-output-m4/ONI_Together_dev/ONI_Together.dll
minimumSupportedBuild: 764025
version: 0.8.1-alpha
APIVersion: 2
translations/de.po
translations/pl.po
translations/zh.po
worldgen/clusters/OniTogetherSharedUniverse.yaml
RESULT 132 passed, 0 failed
TESTS_EXIT=0
```

- 警告数与基线（530 / 去重 265）相同。脚本的"new-file"过滤不含上游的打印舱文件，另外 grep 了 `PrintingPodSyncer|ImmigrantScreenPatch|ImmigrationPatch|WorldImmigration|SharedUniverseSettings|HomeClaimService|SharedUniversePatches`：只有 `PrintingPodSyncer.cs` 原有的两条 CS8632（`PrintingPodSyncer?` 两处，行号因新代码后移），基线就有。测试工程没有警告。
- 合并后的 `ONI_Together.dll`（`ilspycmd -l c`）里有 `ONI_Together.SharedUniverse.{WorldImmigration, WorldImmigrationState, WorldImmigrationCommands, WorldImmigrationPatches.*}`（Sim200ms/ImmigrantsAvailable/GetTimeRemaining/GetTotalWaitTime/EndImmigration 补丁、Telepad 的 OnSpawn/Update/GetTimeRemaining/OnAcceptDelivery/RejectAll/UpdateMeter 作用域、TelepadSideScreen、ImmigrantScreen.OnShow、HijackedHeadquarters、PrinterceptorSideScreen）和 `Shared.SharedUniverse.{ImmigrationRules, ImmigrationSaveData, ImmigrationSchedule, WorldImmigrationModel, WorldPrintState}`。字符串指定的补丁目标（`TelepadSideScreen.Update`、`PrinterceptorSideScreen.RefreshDisplay`）在反编译源码里逐个核对过签名；其余用 `nameof` 编译期检查。
- 新增核心测试 22 项（`tests/ONI_Together.Core.Tests/ImmigrationTests.cs`）：计划表夹取与坏表修复；可跟踪的母星；认领/监听起始世界/专用起始世界的参与规则；运行 = 参与且打印舱可用；倒计时、到 0 可打印、可打印后不再减；忽略 0/负/NaN 步长；结束一颗不影响另一颗、下一间隔、表尾重复、未跟踪返回 false；各星打印次数独立；Track 不覆盖、Restart 归零；未认领停表、认领后从首个间隔走；坏打印舱只停自己那颗；客户端写入只对已跟踪的星、无穷/负数/NaN 处理；存档往返；畸形数据逐条修复（8 条警告）；无数据 = 共用；主机迁移规则（旧存档、版本 0、上次共用、已是每星、设置关）；客户端跟随存档、从不迁移；模式需要共享宇宙且设置打开；读取世界的解析顺序；只有打印了新船员的认领才重启；监听服务器端到端（迁移 → 认领 → 两颗星各自可打印 → 只结束一颗 → 存档往返不再迁移）；专用服务器起始世界无人认领时停表、被接手后从停住处继续。
- 两个 PowerShell 版本（5.1 与 7.6）对 `scenario_immigration.ps1` 做了 `Parser.ParseFile`，0 错误；未执行。
- 这只是编译和纯逻辑测试，**不是**运行时验证。

## 5. 需要在 188 上实机验证

**前提**：在 claim-ui 本身上，非起始母星的打印舱要等世界被打开才生成（188 第一次新宇宙只有 w0 有打印舱），认领会因没有打印舱被拒；liweijin 已合并的 `7de16bc7`（`HomeBaseSpawner`，主机开服前打开所有母星的基地）解决这个问题。所以 `scenario_immigration.ps1` 要在合并结果（liweijin `ca37b898` 之后 + claim-ui + 本分支）上跑；只用本分支跑时第一项 `every home has a printing pod` 会失败（脚本会把缺打印舱的母星列出来）。本分支在打印舱任何时候生成时都会登记该母星，两种情况都能工作。

1. 跑 `scenario_immigration.ps1`（默认监听 + `-Server` + `-SharedImmigration` 三种）；看 `results.txt` 里 `immigration` 各行和 `Player.log` 的 `[SharedUniverse] Printing pod...` 日志。
2. 记录 `SCHEDULE initial=... intervals=[...]`（原版间隔表只在运行时可见），确认客户端母星在认领后从 `initial` 开始。
3. 界面（截图或人工看一眼）：两颗星的打印舱传送门各自开合；"有新的可打印项"通知只在有可打印项的星出现，点击后镜头切到打印舱；侧边栏时间和仪表按本星；未认领母星的"下次打印"时间停着不动。
4. 两名玩家同时在两颗星上打开打印界面（脚本第 4 步）后各自打印，互不关界面；客户端打印出的复制人在两边 NetId 一致（`dupes`）。
5. 客户端的重新洗牌（护理包卡片的重掷按钮，原版可用时）只更新本星选项。
6. 后加入的第二个客户端（需要 `client2`）拿到正确的可打印状态（就绪时重发），在已锁定的星上打开界面看到的是锁定的那套（重播）。
7. 硬同步（客户端重新读档）后可打印状态与选项正确。
8. 用 claim-ui 时期的宇宙存档（无本组件数据）读档：起始世界接过原版计时（`migrated=True`），其他母星从首个间隔开始；不带本 Mod 读本分支保存的存档：原版计时等于起始世界的计时。
9. `Host.Server.PerWorldImmigration=false` 或 `ONI_TOGETHER_PER_WORLD_IMMIGRATION=0`：与原版一致（一个计时、打印一次所有打印舱都关）；从共用切回每星独立后起始世界继续共用计时。
10. 原版打印舱调试工具（DevTools → Printing Pod）"Activate now" 让当前活动母星可打印。
11. 故事特质 `-StoryTraits` 含 Hijacked Headquarters 时：Printerceptor 拦截只消耗所在母星（外围星球上：活动/起始世界）的可打印项。

## 6. 线格式与存档格式变化（协议版本在合并时提升，预计 7）

- `PrintingPodSyncer`（每个打印舱一个，BehaviourId 不变）新增 SyncVar `_printablesAvailable`（bool，Reliable）和 `_printIndex`（int，Reliable），即 `SyncVarPacket` / `SyncVarBatchPacket` 里出现两个新的字段哈希；旧版本对端找不到哈希会静默忽略（不会崩，但不会按世界显示）。
- 每星独立模式下 `_timeBeforeSpawn` 的含义改为"本舱所在世界的剩余时间"；Epsilon 0.01 → 1（只影响发送频率）。
- `CmdBroadcastOptions` 在该星已锁定时回一个已有的 `RpcOptionsReceived`（已有 Rpc，参数不变）。各 Cmd/Rpc 的签名和方法名都没变。
- 没有新包、没有改包字段，`PacketRegistry` 指纹不变。
- 存档：SaveGame 上新组件 `ONI_Together.SharedUniverse.WorldImmigrationState`（`dataVersion`=1、`mode`、`worldIds`、`timeRemaining`、`spawnIdx`、`availableWorldIds`）。
- 新旧版本混用的后果：旧客户端仍在本地 tick 全局计时，并把每个打印舱发来的本星时间都写进同一个全局计时（各星互相覆盖），打印一次又会结束它自己的全部可打印项，所以必须提升协议版本。

## 7. 合并说明（相对 `m4/claim-ui` 和 `liweijin`）

- **协议版本**：本分支没有改 `ProtocolCompatibility`（仍是 claim-ui 的 4）。liweijin 合并 claim-flow 后为 5（`ca37b898`），claim-ui 正在以 6 合并，**本分支合并时为 7**。
- **`m4/claim-ui`**：本分支直接基于它（`28043e29`），无冲突。没有 rebase 或合并 liweijin（按要求）。
- **本分支对已有文件的全部挂钩**（合并时逐条核对）：
  - `HomeClaimService.cs`：2 行新增（§2 表格里的位置），没有改原有行；`StartingCrewSpawner.cs`、`SharedUniverseCommands.cs` 未改。
  - `SharedUniversePatches.cs`：`SaveGame_OnPrefabInit_Patch.Postfix` 里多一行 `AddOrGet<WorldImmigrationState>()`（+ 注释）。
  - `SharedUniverseSettings.cs`：新属性 `PerWorldImmigration` / 常量，`Describe()` 末尾加 `immigration=`。
  - `Configuration.cs`：`ServerSettings` 在 `SharedUniverseStoryTraits` 后加 `PerWorldImmigration`（+2 行注释）。
  - `TestHarness.cs`：`case "picker"` 后加 `case "immigration"`（2 行），命令注释在 `picker` 那行后加 1 行。
  - `tests/.../Program.cs`：`Concat` 那一行末尾 `.Concat(ImmigrationTests.All)`；`tools/runtime-harness/README.md`：场景表和命令块各 1 行。
  - 上游文件 `PrintingPodSyncer.cs`、`ImmigrantScreenPatch.cs`、`ImmigrationPatch.cs`（§2）：liweijin 自 foundations 以来没有改过；以后与上游合并时，上游对它们的修改要按"按世界的键"重新落一遍（结构和方法名保持原样，便于对照）。
- **预计冲突**（对照 liweijin `ca37b898`，只读查看）：`Program.cs` 同一行（全部 `Concat` 保留：liweijin 的 `EntityDiffTests` + claim-flow/claim-ui + `ImmigrationTests`）；`TestHarness.cs` 的命令注释块和 case 列表（全部保留）；`README.md` 场景表（全部保留）；`HomeClaimService.cs` 只在 claim-ui 的合并结果与本分支两行的上下文不同时才会冲突，两行原样放回即可（`OnClientReady` 里放在发送宇宙信息之后；`Process` 里放在 `MarkDiscovered` 之后、仍在"认领已提交"分支内）。
- liweijin 的 `HomeBaseSpawner` 与本分支配合：那些打印舱生成时触发 `Telepad.OnSpawn` 登记母星；客户端从主机存档读到它们。`WorldGenSpawnSyncPatch`（客户端不 TrySpawn）不影响打印舱。
- `scenario_universe.ps1` 在 liweijin 上大改过，本分支没有动它，新场景是单独文件。
- 合并后在 8ka 对合并结果重跑编译和核心测试；`AGENTS.md` 基线里的协议版本按最终值更新；根目录 `PROGRESS.md` 记一条（本分支没有改它）。

## 8. 已知限制与下一步

- 设置只在读档时生效；会话中切换需要新包。
- 未认领母星的打印舱显示停住的"下次打印"时间，没有专门的状态说明"无人认领，停表"。
- "可打印项"通知对所有玩家显示所有母星的（任何人都能操作任何星球）；如果嫌吵，可以只对自己母星和当前世界显示——需要 owner 决定。
- 主机不校验客户端选的卡是否在锁定选项里（原有行为，可信朋友场景）。
- Printerceptor 的按钮仍不同步（原有缺口）；其动画按活动/起始世界。
- 放弃/转让母星后该星停表（不再参与），重新认领按 §1.1 的规则；放弃/转让的界面仍未做。
