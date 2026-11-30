# M6 每位玩家自己的研究与作息表（2026-11-30）

- 分支：`m6/per-player`，基于 `origin/hotfix/friends-1` @ `f3bbc754`（朋友们正在玩的版本：liweijin `c425926a`，代码 `85a1688a`，协议 10），后快进合入同一分支新增的 `03d551af`、`aa09990c`（打印舱卡片协程、研究完成刷新用真实队列）。只推送 `origin m6/per-player`。
- 需求（房主原话转述）：① 科技树共享，但每位玩家自己选研究目标/队列，两人选同一项会一起推进、更快完成，已解锁科技仍对所有人共享；② 每位玩家看到、编辑自己复制人的作息表，可切换去看/改别人的；新认领的母星有自己的默认作息表，新玩家的复制人不会落进别人的作息表。这是归属与界面，不是权限：任何人仍可改任何东西。
- 状态：8ka 编译 0 错误，警告 530 条/去重 265（与基线相同），核心测试 229/229（基线 210 + 新增 19）。**没有做任何实机运行**（188 由另一个任务占用，本机不启动游戏）；§5 列出 188 要确认的项。
- 线格式有变化：三个新包 + `ScheduleAddPacket` 末尾追加一个字段，**协议版本 10 → 12**（§6）。

## 1. 设计与决定

### 1.1 研究：每人一个目标，进度按科技共享

- 原版 `Research` 只存一个"目标科技"，读档时由目标重建队列（目标 + 递归加入未完成的前置，按 tier 排序，队首即当前研究）。所以**每位玩家的全部状态就是一个目标科技 id**（纯逻辑 `PlayerResearchModel`，`ResearchQueues.Build/Active` 复刻原版的队列推导，同 tier 按发现顺序稳定排序）。
- **进度仍在原版每个科技自己的 `TechInstance.progressInventory` 里**，因此两人队列里有同一项时，两边研究站的点数加在同一处，自然"更快完成"；完成后（`TechInstance.Purchased`）所有队列里该项都消失（`PruneCompleted` 清掉已完成的目标）。解锁仍是全局的。
- **点数去向**（`ResearchRouting`）：研究站所在世界的主人的队列；火箭内部按其停靠的世界算；**无主世界**交给"默认主人"：监听服务器 = 主机玩家；专用服务器 = 注册表里最早出现的、有母星的玩家（"第一个认领者"）；都没有 = 无主槽位 `""`。主人没有选研究时，该站像原版"未选择研究"一样停工，点数不转给别人。
- **研究站代码按站点主人运行**（`ResearchScope`）：原版研究站到处直接读 `Research.GetActiveResearch()`（是否有研究、是否需要本站点数类型、完成百分比、停工判断、状态栏）。补丁在这些方法前把原版字段 `activeResearch` 临时换成"该站世界主人的当前科技"，结束（finalizer，异常也会执行）时换回；可嵌套。`AddResearchPoints` 在主机上改由本模块处理：加点、`CanAfford` 时扣点 → `Purchased` → 触发 `ResearchComplete` → 刷新各队列，然后像原版一样通知所有研究站。客户端不加点（进度只来自主机）。
- **原版队列 = 本地玩家的队列**（镜像）：研究界面、左上角研究按钮、"缺研究站/缺技能"提示都按本地玩家显示，原版也按它存档。专用服务器没有本地玩家，镜像默认主人的队列。镜像后把原版队列顺序改成与模型一致，避免原版不稳定排序选出不同的队首。
- **选研究**：任何一端点研究树（或取消）都走原版 `SetActiveResearch`，其 postfix 把新目标记为本地玩家的目标；主机直接生效并广播，客户端先本地显示再发请求给主机，主机的广播为准。客户端原来"点了只发请求、本地不动"的逻辑在每人模式下改为本地先动。
- **界面**：研究界面顶部加一行（PLib 标签，只在界面显示时更新，点数变化时每 0.5 s 最多一次）："你的研究：目标（当前：X n%）/ 其他玩家：A: …, B: … / 无主星球的研究站帮助 谁"。原版树上的进度条本来就按科技显示，所以别人推进的进度也能看到。
- **迁移**：存档没有本模块数据（旧档、新游戏），或上次以全局模式保存 → 原版当前目标交给**起始世界的主人**；起始世界无主时监听服务器交给主机玩家，专用服务器放进无主槽位，之后认领起始世界的人（且自己没选研究）继承它。**开关**：`Host.Server.PerPlayerResearch`（默认 true）或 `ONI_TOGETHER_PER_PLAYER_RESEARCH=0/1`，只在共享宇宙里生效，读档时锁定；关回全局时原版从镜像的队列继续，再打开时其他人的目标还在。客户端始终跟随主机存档/广播的模式。

### 1.2 作息表：每张表有主人，界面按人筛选

- 作息表列表仍是原版一份、仍按下标同步（原有 6 种包不变），本模块只给每张表加一个**主人**（`Dictionary<Schedule, key>`，存档时按下标 + 表名保存，名称用于列表变化后的对齐 `ScheduleRules.AlignSaved`）。
- **复制人属于谁** = 它所在世界的主人（火箭内部按停靠世界）。选择这个而不是"出生地"：所有端都能直接算出、无需新存档字段，正是"在自己母星上的复制人"。
- **界面**（`ScheduleUi`）：作息表界面顶部加一个按钮"{玩家} 的作息表"，点一下切到下一位玩家，最后是"所有人"；默认看自己（专用服务器默认所有人）。显示规则（`ScheduleRules.IsVisible`）：被查看玩家的表、无主（共享）的表、以及装着被查看玩家复制人的表。只隐藏条目不删除，所以原版 `scheduleEntries[i] = schedules[i]` 的下标对应（`ScheduleRowPacket` 等依赖）不变。用界面按钮新建/复制的表归当前查看的玩家（"所有人"视图下归被复制表的主人或自己）。任何人都能改任何表。
- **新母星的默认作息表**（`PlayerScheduleState.OnHomeClaimed`，主机，认领成功后）：认领者还没有表时——若该星复制人所在的那张表无主且只装这颗星的复制人（例如世界生成船员的"默认作息表"），直接接管；否则新建"{玩家}的作息表"（复制该星多数复制人所用表的时间块，没有则用原版默认），并把该星所有复制人移进去。认领时打印的船员下一帧才注册，经 `ScheduleManager.OnAddDupe` 补丁进入其世界主人的"主表"（下标最小的那张）；仿生人仍走原版的仿生人默认表。删除表时原版把人移到第 1 张表，补丁改为移到各自主人的主表。
- **旧档迁移**（主机，首次以每人模式运行，`ScheduleRules.PlanMigration`）：无主的表归其中复制人最多的玩家（并列取 key 较小者）；其他在这张表里有复制人的玩家各得一份**同样时间块**的副本"原名（玩家）"，复制人移过去；已有主人的表不动；无主世界上的复制人不动。在第一次 `Sim33ms` 或第一个客户端就绪时执行，之后保存的模式为每人模式不再迁移。开关：`Host.Server.PerPlayerSchedules`（默认 true）或 `ONI_TOGETHER_PER_PLAYER_SCHEDULES=0/1`，只在共享宇宙生效。
- **同步**：新表的主人随 `ScheduleAddPacket`（新字段 `OwnerKey`）到达各端；主机在客户端就绪、迁移、认领后发完整的 `ScheduleOwnershipPacket`；单张改主人发部分列表。主机程序化建表直接加进列表并发一个"复制"型 `ScheduleAddPacket`；顺带修了原有问题：收到"复制"包的一端会把表名变成"Copy of 原名"，现在改回发送方的名字。

### 1.3 不变的部分

- 两个功能关闭（或非共享宇宙）时所有补丁都是空操作，旧的全局研究包（`ResearchStatePacket`/`ResearchRequestPacket`/`ResearchProgressPacket`）照旧工作；每人模式下它们只用于解锁，进度改由 `PlayerResearchStatePacket` 每 4 s（不可靠）+ 每次变化（可靠）发送，带每种点数的精确值（原来的进度包把总百分比平均摊到各类型，混合类型的科技会显示错）。
- 客户端正常游戏路径不抛异常、不写 `LogError`：界面代码全部 try/catch 且只警告一次；只在收到格式错误的包或未知连接时写 warning。

## 2. 改动

- 纯逻辑（`Shared/SharedUniverse/`，核心测试覆盖）：`PlayerResearch.cs`（`ITechTree`、`ResearchQueues`、`ResearchRouting`、`ResearchRules`、`PlayerResearchModel`、`ResearchSaveData`、线格式 `PlayerResearchSnapshot`）；`PlayerSchedules.cs`（`ScheduleRules`：可见性、主表、视图循环、存档对齐、迁移计划、`ScheduleSaveData`；线格式 `ScheduleOwnershipSnapshot`）。
- 游戏侧（`ONI_Together/SharedUniverse/`）：`PlayerResearchState`（存档组件 + 主机/客户端逻辑）、`ResearchScope`、`PlayerResearchPatches`、`ResearchUi`；`PlayerScheduleState`（存档组件）、`PlayerSchedulePatches`、`ScheduleUi`；`PerPlayerOwnership`（主机读认领表、客户端读主机发来的宇宙信息，两边答案一致）；`PerPlayerPackets`（3 个新包）；`PerPlayerCommands`（TestHarness）。两个存档组件与 `WorldImmigrationState` 一起挂在 SaveGame 上；不带 Mod 读档会跳过它们。
- 既有文件：`HomeClaimService`（认领成功、客户端就绪时调用两个模块）、`SharedUniversePatches`、`SharedUniverseSettings`/`Configuration`（两个开关，`Describe()` 多 `research=… schedules=…`）、`ResearchPatch`/`ResearchEntryPatch`/`ResearchStatePacket`/`ResearchProgressPacket`/`ResearchRequestPacket`/`WorldStateSyncer`（每人模式分支）、`ScheduleManagerPatch`/`ScheduleAddPacket`（主人字段、改名修复）、`TestHarness`、`STRINGS.cs` + `zh.po`、`ProtocolCompatibility`。
- 测试：`tests/ONI_Together.Core.Tests/PerPlayerTests.cs` 19 项（队列顺序/跳过已完成、同一科技共享并清空两人队列、路由、默认主人、迁移主人、读档计划、开关、无主继承、存档往返与修复、快照往返与越界、作息表可见性、主表、视图循环、存档对齐、迁移的多数/副本/保留已有主人、作息表读档计划、所有权快照往返）。
- 运行时脚本：`tools/runtime-harness/scenario_per_player.ps1 [-Seed] [-Colony] [-Server] [-GlobalResearch] [-SkipReload]`，PowerShell 7.6 与 Windows PowerShell 5.1 解析均 0 错误，纯 ASCII，**未运行**。

### 2.1 TestHarness 命令（WHO = `me` | `unowned` | `world:N` | 玩家 key）

- `research [NAME]`：一行状态（模式、本地/镜像/默认主人、是否迁移、路由计数、原版目标/当前、每位主人的目标/当前/百分比/队列）；NAME 另写 `research_NAME.json`（含每个世界的主人与路由、研究界面文字）。
- `research set WHO TECH`（`-` 清空）/ `research clear WHO`：主机直接设置，客户端发 `PlayerResearchRequestPacket`。
- `research points WHO TYPE N`：主机测试钩子，按 WHO 的研究站加点（可测"两人同一科技一起推进"和完成）。`research route WORLD`、`research avail [N]`（可研究的科技及成本）。
- `schedules [NAME]`：每张表的主人、复制人（世界/主人）、在本端当前视图是否可见；JSON 含各主人的主表。`schedules view me|all|next|WHO`、`schedules own INDEX WHO|none`、`schedules migrate`（主机重跑迁移，已有主人的表不受影响）、`schedules screen`（界面实际显示的条目）。

## 3. 用到的游戏 API（8ka 只读反编译 U60-764961 到 `/tmp/m6p-decomp`，结束后已删除，未进仓库）

- 研究：`Research`（`activeResearch`、`queuedTech`、`SetActiveResearch`、`AddResearchPoints`、`CheckBuyResearch`、`GetNextTech`、`CancelResearch` 实为清空整个队列、`CompleteQueue`、`NotifyResearchCenters`、`GetTargetResearch`、`GetOrAdd`、`OnSerializing/OnDeserialized` 只存目标）、`TechInstance`（`progressInventory`、`Purchased`）、`Tech`（`requiredTech`、`tier`、`costsByResearchTypeID`、`CanAfford`、`IsComplete`）、`ResearchPointInventory`、`GameHashes.ActiveResearchChanged/ResearchPointsChanged/ResearchComplete`。
- 研究站：`ResearchCenter`（`ConvertMassToResearchPoints`、`UpdateWorkingState`、`GetPercentComplete`、`GetStatusString`、`Sim200ms` 建 chore 依赖 operational 标志）、`NuclearResearchCenter.States`（`IsResearchSelected`、`IsResearchApplicable`、`UpdateNoResearchSelectedStatusItem`）、`NuclearResearchCenterWorkable`（`OnWorkTick`、`GetPercentComplete`）、`ResearchPointObject.OnSpawn`（数据库加点）、`Components.ResearchCenters`。
- 研究界面：`ManagementMenu.researchScreen`、`ResearchScreen`（`OnShow`、`CancelResearch`、`UpdateProgressBars`、`entryMap`、`IsScreenActive`、`OnActiveResearchChanged`）、`ResearchEntry.OnResearchClicked/OnResearchCanceled`。
- 作息表：`ScheduleManager`（`schedules`、`OnAddDupe`、`DeleteSchedule`、`AddSchedule`、`DuplicateSchedule`、`onSchedulesChanged`、`Sim33ms`、`OnSpawn`）、`Schedule`（`name`、`GetBlocks`、`GetAssigned`、`Assign/Unassign`、`alarmActivated`、`GetScheduleBlocksFromGroupDefaults`）、`Schedulable.GetSchedule`、`ScheduleScreen`（`scheduleEntries`、`scheduleEntryContainer`、`OnSchedulesChanged`、`OnAddScheduleClick`、`OnShow`）、`ScheduleScreenEntry.DuplicateSchedule/schedule`、`MinionIdentity.model`（仿生人）、`WorldContainer.IsModuleInterior/ParentWorldId`。
- 所有用字符串指定的 Harmony 目标都在反编译源码里逐一核对过存在。

## 4. 验证（8ka `~/oni-build/wt-m6`，ModFolder `~/oni-build/mod-output-m6`，脚本 `data/oni-together/oni_build_test_8ka_m6.sh`）

基线（`f3bbc754`，未改动）：

```
warnings=530 unique=265
BUILD_EXIT=0
4e9bc89cb17986df1f3074a500d48611b0f1c059df2c994c1ebbeeb3aaf26d21  /home/jlw/oni-build/mod-output-m6/ONI_Together_dev/ONI_Together.dll
RESULT 210 passed, 0 failed
TESTS_EXIT=0
```

最终代码（`658b981f`，其后只有本文档提交）：

```
head=658b981f fix(m6): instant-build CompleteQueue never loops on a per-player client; host completes the local queue, bounded
warnings=530 unique=265
changed-file warnings (/PlayerResearch|PlayerSchedule|PerPlayer|Research|Schedule|TestHarness|ProtocolCompatibility/):
BUILD_EXIT=0
86dd765c4279511299531a7bc608635a84449669e4001f0e3a68f3f73f9b047b  /home/jlw/oni-build/mod-output-m6/ONI_Together_dev/ONI_Together.dll
minimumSupportedBuild: 764025
version: 0.8.1-alpha
APIVersion: 2
RESULT 229 passed, 0 failed
TESTS_EXIT=0
```

## 5. 需要在 188 上实机验证

1. `scenario_per_player.ps1`（监听）与 `-Server`：两边模式、监听主机接管起始世界船员的表、客户端船员进自己的新表、两端主人按下标一致、默认视图只显示自己的、`view next` 切换、`own` 从客户端传到主机；研究两人不同目标、各自原版队列显示自己的、路由、两人同一科技点数相加并一起完成、客户端也看到已研究；保存/重载/重进后目标与主人保留且不二次迁移。`-GlobalResearch`：研究保持全局、命令拒绝。
2. **研究站真机行为**（脚本用 `research points` 钩子，不等复制人）：在客户端母星建研究站、客户端选研究，复制人真的去做、点数进客户端队列；主机未选研究时主机母星的站显示"未选择研究"并停工；两端研究站状态栏/进度条各按站点主人显示；核研究站（辐射粒子）同样。原版"完成研究"通知、左上角研究按钮按本地玩家。
3. **研究界面**：顶部文字的位置/遮挡（1024x576 与常规分辨率、中文），客户端点研究树和右键取消后主机广播回来不闪烁；多人选同一项时进度条一起涨。
4. **作息表界面**：顶部按钮位置、点击循环、隐藏条目后列表高度；在别人视图里新建/复制的表归别人；删除表后复制人回到各自主表；旧存档（M4 时代宇宙存档）的迁移结果（副本名"原名（玩家）"、时间块一致、复制人移动、客户端看到同样结果）。
5. 日志：两端 `Player.log` 无 `[ERROR]`；`[PerPlayer]` 行只有预期内容；回归 smoke / immigration / universe 场景。

## 6. 线格式与存档（协议 12）

- 新包：`PlayerResearchStatePacket`（主机→客户端：模式、默认主人、每位主人的目标、正在研究的科技每类点数）、`PlayerResearchRequestPacket`（客户端→主机：SenderId、ForKey、TechId）、`ScheduleOwnershipPacket`（任一端：模式、是否完整、下标/主人/表名）。`ScheduleAddPacket` 末尾追加 `OwnerKey` 字符串。包注册表指纹随之改变。
- `CurrentProtocolVersion` 10 → **12**（注释已写明）：集成分支 `integration/20261130b` 用的是 11，所以 m6 直接取 12，避免任何 10/11 的端与它相连。
- 存档：SaveGame 上新增 `PlayerResearchState`（`dataVersion`、`mode`、`ownerKeys`、`targetTechIds`）与 `PlayerScheduleState`（`dataVersion`、`mode`、`ownerKeys`、`scheduleNames`）。原版字段不变，原版仍保存镜像的那份队列。

## 7. 合并说明（相对 `integration/20261130b` @ `71d16151`）

- `git merge-tree` 试合并：5 个文本冲突，全是两边各自追加，无语义冲突：
  - `ProtocolCompatibility.cs`：保留集成分支的 11 注释，再接上本分支 12 的注释，取 **12**；若届时 m3/storage 也要 12，m3/storage 顺延。
  - `SharedUniverseSettings.cs`：集成分支新增 `Saved()`/`ServerModeValues`（主机共享宇宙对话框）；合并时保留它，并把 `Describe()` 合成一行（含 `research=`/`schedules=`）。建议把 `PerPlayerResearch`/`PerPlayerSchedules` 加进 `ServerModeValues` 与对话框（可后续做）。
  - `TestHarness.cs`：两处（文档注释 + `case`）把集成分支的 `hostui`/`rockets*` 与本分支的 `research`/`schedules` 都保留。
  - `tests/.../Program.cs`：`Concat` 行合并为同时含 `StorageReconcileTests.All` 与 `PerPlayerTests.All`。
  - `zh.po`：两边都在文件末尾追加，全部保留。
- `Configuration.cs`、`STRINGS.cs`、`SharedUniversePatches.cs` 自动合并。合并后需在 8ka 重新编译 + 全部核心测试，并在 188 跑 §5 与集成分支自己的回归。
- 本分支没有更新 `AGENTS.md` 基线段与根目录 `PROGRESS.md`（避免与正在进行的集成冲突）；合并时补一行。

## 8. 已知限制

- 研究站的部分原版状态文字（`BuildingStatusItems`/`DuplicantStatusItems` 里"正在研究 X"的 lambda）没有包作用域，仍显示本地玩家的研究；不影响点数与工作判断。
- 专用服务器上，若第一个认领者认领的不是起始世界，无主槽位里迁移来的目标要等有人认领起始世界才被继承；在此之前无主世界的点数进第一个认领者的队列。
- 复制人归属按"当前所在世界"：去别人母星帮忙的复制人在那段时间算对方的（只影响筛选显示和新复制人入表，不会自动换表）。
- 原有的按下标同步作息表在两人同时新建表时仍可能错位（本分支未改变这一点）。

## 9. 2026-12-01 合并入 `integration/20261130b`（协议 16）与 188 实机验证

- 合并提交：`6dcdc325`（协议升至 16，与 `m6/pod-mail` 一并合入 `integration/20261130b`），8ka 0 错误、303/303 核心单测通过。
- 修复提交：`405de872`（DLL `0e761dd2edac8f3937824f71a3e2c6643cff8f32a85bc82d9c2ff894ad6b4bc8`）：
  1. `PlayerSchedulePatches.cs`：客户端在 `ScheduleManager.OnAddDupe` 收到新仿生复制人时不再本地自建仿生默认作息表并广播，消除与主机并发建表造成的重复仿生表与下标错位。
  2. `PerPlayerCommands.cs`：`world:N` 在专用服无主世界时解析为空槽位 `""`；`ScheduleSnapshot` 附带 `bionic` 标记。
  3. `scenario_per_player.ps1`：默认种子改为 `424244`，修正内层 `-match` 覆盖 `$Matches` 导致的科技 ID 解析空串，`Test-CrewIn` 跳过按设计走原版仿生默认表的仿生复制人。
- 188 实机验证结果（0 `[ERROR]`）：
  - `scenario_per_player.ps1`（监听，构建 `6dcdc325`）：**PASS（`failures=0`，2 次启动 0 `[ERROR]`）**。
  - `scenario_per_player.ps1 -Server`（专用服，构建 `405de872`，`D:\oni-test\runs\20261201-012855-per-player`）：**PASS（`failures=0`，2 次启动 0 `[ERROR]`）**，含仿生复制人时主客作息表下标与主人 100% 一致，双方研究目标/合并加点（40%）/共享完成清空/读档重载恢复全过。
