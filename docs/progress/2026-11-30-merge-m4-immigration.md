# 合并 M4 每颗母星独立打印舱到 `liweijin`（2026-11-30）

- 来源：`origin/m4/immigration` @ `1f8b3022`（基于 `m4/claim-ui` @ `28043e29`，新内容只有 7 个提交，设计见 `docs/progress/2026-11-30-m4-immigration.md`）；目标：`liweijin` @ `906de3b0`（选母星界面合并后，协议 6）。
- 提交（临时分支 `merge/m4-immigration`，验证后快进 `liweijin`）：`3eb5a9c1`（合并 + 协议 7）、`4478da98`（"有新的可打印项"通知只给母星主人和正在看那颗星的玩家 + 测试工具读数）、`24b84294`（`scenario_immigration.ps1` 改写）、`257b7910`（客户端排班分配的空引用，188 上发现）、文档提交。
- 结果：8ka 0 错误、警告不变（530 / 去重 265）、核心测试 **168/168**（145 + `ImmigrationTests` 22 + 通知规则 1）。188：`scenario_immigration.ps1` 第一次实机运行即全部通过——监听 **68/68**、专用服务器 **58/58**、新宇宙共用计时 **8/8**、旧存档迁移 **12/12**；最终代码 `257b7910` 上监听重跑 **69/69**，回归冒烟两轮逐对象差异 0（census −10 / −11）、`scenario_pause.ps1 -Server` 11/11、`scenario_identity.ps1` 12/12、共享宇宙端到端监听 **63/63**、专用服务器 **76/76**（§3.6）。打印舱代码本身在 188 上没有发现问题；修了一个早已存在的客户端空引用（§2.1）和场景脚本里的问题（§2.2）。

## 1. 合并决定

### 1.1 冲突

文本冲突 3 个文件，与上一次合并文档 §5 的预计一致：

| 文件 | 处理 |
| :--- | :--- |
| `ONI_Together/DebugTools/TestHarness.cs` | 命令注释：本分支的 `entities` / `entdiff`、`claim … [force]`、`worlds`、`stories`、`dialogs`、`resolution`、`picker … rename … esc` 全部保留，`immigration` 一行接在 `picker` 后；`case "immigration"` 自动合并在 `picker` 之后。 |
| `tests/ONI_Together.Core.Tests/Program.cs` | 同一行：`….Concat(HomePickerTests.All).Concat(PlantBranchTests.All).Concat(ImmigrationTests.All)`。 |
| `tools/runtime-harness/README.md` | 场景表保留本分支详细的 `scenario_universe.ps1` / `scenario_claim_ui.ps1` 行，加 `scenario_immigration.ps1` 行；命令块同样各留一行。 |

自动合并、逐条核对过的挂钩：`HomeClaimService.OnClientReady` 里 `Sent universe info` 日志之后 `WorldImmigrationState.OnClientReady()`；`Process` 里 `MarkDiscovered` 之后、仍在"认领已提交"分支内 `WorldImmigrationState.OnHomeClaimed(…)`；`SharedUniversePatches` 的 `AddOrGet<WorldImmigrationState>()`；`SharedUniverseSettings.PerWorldImmigration`（`Describe()` 末尾 `immigration=`）；`Configuration.cs` 的 `Host.Server.PerWorldImmigration` 接在 `SharedUniverseStoryTraits` 后。上游文件 `PrintingPodSyncer.cs`、`ImmigrantScreenPatch.cs`、`ImmigrationPatch.cs` 在 `liweijin` 上自 foundations 以来没有改过，直接取本分支版本。

### 1.2 协议 7

`ProtocolCompatibility.CurrentProtocolVersion = 7`（注释补一段）：`PrintingPodSyncer` 多两个 Reliable SyncVar（`_printablesAvailable`、`_printIndex`），`_timeBeforeSpawn` 改为本舱所在世界的时间、精度 1 s。版本 6 的对端会自己跑全局计时、并把每个打印舱发来的本星时间都写进同一个全局计时，所以必须拒绝。没有新包，包注册指纹不变。

### 1.3 Owner 决定：通知只给母星主人和正在看那颗星的玩家（`4478da98`）

- 原版"有新的可打印项"通知不是单独的代码，而是 `Telepad.Update` 每帧设置的状态项 `BuildingStatusItems.NewDuplicantsAvailable`（`AddNotification()`）：`StatusItemGroup.AddStatusItem` 在 `shouldNotify` 时创建 `Notification` 并交给打印舱的 `Notifier`，`RemoveStatusItem` 时撤掉（U60-764961，只在 8ka `/tmp` 只读反编译，未进仓库）。
- 实现：`Telepad.Update` 的转译器把读取 `NewDuplicantsAvailable` 的那条 `ldfld` 换成 `WorldImmigration.PrintablesStatusItem(…)`：本机该通知时返回原版状态项；否则返回它的浅拷贝（同 id、文字、图标、提示，`shouldNotify = false`）。`SetStatusItem` 按引用比较，两者互换时旧条目连同通知立即移除、新条目加入，所以通知随认领和当前查看的星球每帧更新；打印舱自己的状态项、世界图标、侧边栏和打印界面对所有人不变（合作玩家可以操作任何星球）。转译器找不到那条读取时记警告、行为回到原版。
- 规则（纯逻辑 `ImmigrationRules.NotifiesLocalPlayer`，核心测试）：在会话中，打印舱所在世界是本机玩家的母星（客户端看认领状态机，主机看本机键在认领表里的母星）或当前查看的世界时通知；不在会话中（单机）每个打印舱都通知，与原版一致；专用服务器的主机没有母星，只看当前查看的世界。
- 测试工具：`immigration` 的 JSON 里每颗星多 `status`（`NewDuplicantsAvailable` / `NewDuplicantsAvailable:quiet`）、`notified`（通知管理器里这个打印舱的该通知数，含待显示的）、`notifies`（规则的答案），顶层多 `localHome`、`activeWorld`、读档时的原版全局计时 `loadedGlobal` 和存档里本组件的数据 `saved`；`immigration view W` 切换当前查看的星球；读档时 `Printing pods: …` 日志行带 `loadedGlobal`。

## 2. 验证中发现并修复的问题

### 2.1 客户端的排班分配空引用（`257b7910`，早已存在）

监听端到端第一次会话的客户端日志里有一次 `NullReferenceException`（`ScheduleAssignmentPacket.OnDispatched`），时间正好在认领打印出 3 名复制人之后；选母星界面合并时的最终运行（`runs\20261130-103111-universe`）里同样出现，说明从认领流程起就有。原因：主机给刚打印的复制人分配排班（`Schedule.Assign` 后缀发包），客户端收到时自己的副本还没被 `ScheduleManager.OnAddDupe` 分配任何排班，`previousSchedule.Unassign` 对 null 调用，主机的分配丢失（之后客户端自己的 `OnAddDupe` 分到默认排班，主机若分到别的排班两边就不一致）。修复：只在有旧排班时才取消分配（`previousSchedule?.Unassign`）；原版 `OnAddDupe` 看到已有排班就不再改。打印舱打印复制人走同一条路。不是纯逻辑，没有核心测试；最终代码上的监听重跑与回归里客户端日志的这条异常计数见 §3.6。

### 2.2 场景脚本（从未运行过）的问题（`24b84294`）

- `New-Printables` 在函数里输出了 `TIME …` 一行，返回值因此是"字符串 + 哈希表"的数组：`.Ok` / `.Json` 靠 PowerShell 的成员枚举碰巧还能用，但那一行从不打印。现在只返回结果，提示放进 `.Time`。
- `Clear-OniHarness` 没有 `-Recurse`（上一次合并的教训），没有 `dialogs close`，默认种子 424242 在这个布局上世界生成要失败两次（改为 424244）。
- 补上任务要求而脚本没有的检查：通知规则（主人、查看者、两者都不是，主机用 `immigration view` 切换视角）、打印后逐对象 diff、主机打印的复制人两边计数、留着可打印项存档并比较存档数据、客户端重进后拿到每颗星的状态并打印留下的可打印项、切到原版共用计时再切回、旧存档迁移（`-OldSave`）。产物按阶段存到 `D:\oni-test\runs\<时间>-immigration\`，开头保存、结尾恢复屏幕设置（`screen_prefs.ps1`）。

## 3. 验证

### 3.1 8ka 构建与核心测试

脚本 `data/oni-together/oni_build_test_8ka_br.sh <bundle> merge/m4-immigration <警告正则>`（控制机上，不在仓库里），工作区 `~/oni-build/Oxygen_Not_Included_Together`，bundle 依次为 `906de3b0..3eb5a9c1`、`3eb5a9c1..4478da98`、`4478da98..257b7910`。

| 提交 | 编译 | 警告（去重） | 核心测试 | `ONI_Together.dll` SHA-256 | 188 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `3eb5a9c1` 合并 + 协议 7 | 0 错误 | 530（265） | **167/167** | `587fd417…31a9e2` | — |
| `4478da98` 通知规则 | 0 错误 | 530（265） | **168/168** | `a9f2348b…a4b02` | §3.2–§3.5 |
| `257b7910`（最终代码） | 0 错误 | 530（265） | **168/168** | `d8369f05445be84f6e40812b0a01e3859975ddfeb07455e3dd8740de589ff5b1` | §3.6 |

`257b7910` 之后只改了文档和 README（`git diff --stat 257b7910..2bbf75f5`：`AGENTS.md`、计划、本文档、`tools/runtime-harness/README.md`），推送前对分支头 `2bbf75f5` 又构建一次：0 错误、警告 530（265）、核心测试 168/168，DLL `ad92658255b850dece7e053896680603cadd411caa267cd83fc61f96062d53e3`（每次构建的程序集不逐字节相同，源码与 188 上验证的 `257b7910` 一致）。改动文件里只有 `PrintingPodSyncer.cs` 原有的两条 CS8632（基线就有）；Mod 输出 `minimumSupportedBuild: 764025`、`version: 0.8.1-alpha`、`APIVersion: 2`、`worldgen/clusters/OniTogetherSharedUniverse.yaml`。

### 3.2 `scenario_immigration.ps1`，监听服务器（`4478da98`，**68/68**，`runs\20261130-113100-immigration`）

- 新宇宙（种子 424244）51 s 开服，结果行 `immigration=per-world`；6 颗母星、6 个打印舱、6 份计时；**原版间隔表 `SCHEDULE initial=1500 intervals=[1500,1800]`**（首个间隔 1500 s = 2.5 周期，之后每次 1800 s = 3 周期，表尾重复）。起始世界 `migrated=True`、在走（1495.6），其余 5 颗停在 1500；全局字段镜像起始世界。
- 客户端 15 s 进入游戏、认领 w1：w1 从 1500 重新计时（1497.0）；客户端模式来自存档、每颗星的值与主机一致；3 倍速 8 s：w1 1497.0 → 1464.6、w0 1492.6 → 1460.2，未认领的 4 颗仍是 1500。
- 只给 w1 出可打印项（起始世界先推到 100000 s）。**通知**：客户端（母星 w1）`NewDuplicantsAvailable`、通知 1；主机（母星 w0、在看 w0）`:quiet`、通知 0；主机 `view 1` 后通知 1，`view 0` 后回到 0。起始世界出可打印项时：主机通知 1，客户端（在看 w1）`:quiet`、0。
- 两个界面同时开：客户端在 w1 掷出 `Funky_Vest x1` + 3 人，主机为 w1 锁定的正是这一套；主机同时打开 w0，另一套（ULTI、`GardenForagePlant x3`、OTTO、`SquirrelBaby x1`），客户端收到 w0 那套、界面仍停在 w1。
- 客户端打印（护理包）只消耗 w1：次数 1、下一间隔 1800、锁清空，主机 w0 的可打印项和打开的界面不受影响；主机打印 ULTI 只消耗 w0，w0 复制人两边都是 3 → 4；客户端全部拒绝 w1 → 次数 2。**逐对象 diff `divergent=0 inFlight=0 internal=0`，564 / 564**。
- 留着 w1 的可打印项存档、退出、读档（33 s，读档时暂停 `hold=Starting`）：`migrated=False`，存档数据 v1 / 每星独立，每颗星的存档值等于存档前（`loadedGlobal=t1784.4/idx=1` 即起始世界），w1 仍可打印。客户端 16 s 重进：仍是 w1 的主人，每颗星与主机一致，w1 可打印、通知 1（这时客户端在看 w0，按"主人"规则通知）；打开、打印 NAILS → 次数 3。**逐对象 diff `divergent=0`，565 / 565**。
- 切换：带 `ONI_TOGETHER_PER_WORLD_IMMIGRATION=0` 读档 → `Shared`、不迁移，载入的全局计时 1778.3 / 次数 1 = 存档前起始世界；客户端 17 s 加入、共用模式；两边都出可打印项，客户端在 w1 打印一次 → 全局次数 2，两边所有打印舱都不可点。共用模式存档后按每星独立读档 → `migrated=True`（存档模式 0），起始世界 = 共用计时（1800 / 次数 2），其他母星保持切换前的值（w1 1800 / 次数 3，其余 1500 / 0）。
- 屏幕设置开头保存、结尾恢复（2560×1440 全屏窗口不变），`restored identical=True`。三个阶段的 Player.log 里没有打印舱相关的警告。

### 3.3 专用服务器（`-Server`，`4478da98`，**58/58**，`runs\20261130-113859-immigration`）

起始世界无人认领，一直停在 1500（3 倍速 8 s 也不动）；客户端认领 w1。通知：客户端 1；主机（没有母星、在看 w0）`:quiet`、0，`view 1` 后 1、回去后 0。客户端打印只消耗 w1；打印后 diff `divergent=0`（555 / 555）；读档（`hold=Starting+Empty`）、重进、打印留下的可打印项（`GardenDecorPlantSeed x1`）后 diff `divergent=0`（560 / 560）；切到共用：载入的全局计时 = 停着的起始世界（1500 / 0）；切回：起始世界接过共用计时（1800 / 1），w1 保持 1800 / 3。

### 3.4 新宇宙直接用共用计时（`-SharedImmigration`，**8/8**，`runs\20261130-114538-immigration`）

主客都是 `Shared`；两边都出可打印项，客户端在自己的母星打印一次，全局次数 0 → 1，两边的所有打印舱都不可点。

### 3.5 旧存档迁移（`-OldSave …\OTUniverseTest.sav -Server`，**12/12**，`runs\20261130-114745-immigration`）

存档是选母星界面合并时专用服务器端到端最后一轮（`653bd497`，10:42）写的共享宇宙，w0 属于玩家 A、w1 属于玩家 B，没有本组件的数据；备份在 188 `D:\oni-test\save-backup\universe-pre-immigration\`（SHA-256 前缀 `E14C5E98`），场景只用副本。先按原版读档：`saved=null`，全局计时 t=1475.356 / 不可打印 / 次数 0。再按每星独立读档：`migrated=True`，载入的全局计时与原版看到的相同，**起始世界继承了它（1475.4 / 0）**，w1~w5 从 1500 开始，已认领的 w0、w1 参与、其余停表，全局镜像起始世界。客户端（玩家 A 的键）16 s 加入，母星 w0，每颗星与主机一致，客户端不迁移；diff `divergent=0`（494 / 494）。存档、读档：`migrated=False`，存档数据 v1 / 每星独立，每颗星的值不变。

### 3.6 最终代码（`257b7910`）上的重跑与回归

部署 `deploy_mod.ps1` 核对 DLL `d8369f05…ff5b1`；每轮开头 `oni_mods.ps1 enable`、结尾 `restored identical=True`；回归前后各用 `restore_save_m4.ps1` 把 `warehouse.sav` 恢复成 M4 之前的备份（两次 `restored identical=True`）。控制机日志在 `data/oni-together/runtime/188/m4i/`（不在仓库里）。

| 场景 | 结果 | 细节 | 选母星界面合并（`653bd497`）对照 | 产物 |
| :--- | :--- | :--- | :--- | :--- |
| `scenario_immigration.ps1`（监听） | **69/69** | 同 §3.2；这次客户端的第一张卡是复制人，两边 w1 都 3 → 4，主机打印的 w0 也 3 → 4；diff 打印后 `divergent=0`（561 / 561）、重进后 0（562 / 562）；**客户端日志 0 条异常**，认领的 3 人都有 `[ScheduleAssignmentPacket] Assigned … to Schedule 0` | — | `runs\20261130-115058-immigration` |
| 冒烟 1（`-RunSeconds 45`） | divergent **0**，inFlight 0，internal 15 | census 4171 / 4161（−10，全是储存、搬运中的物品和客户端本地的 SleepLocator），时钟 22744.1 / 22744.3，`UNPAUSE` 0 | divergent 0（census −7） | `runs\20261130-120025` |
| 冒烟 2 | divergent **0**，inFlight 3，internal 7 | census 4169 / 4158（−11），时钟 22722.7 / 22722.7，`UNPAUSE` 0 | divergent 0（census −5） | `runs\20261130-120254` |
| `scenario_pause.ps1 -Server -RunSeconds 20` | **11/11** | 时钟 22667.2 / 22667.2，census 4167 / 4157，客户端退出后 `hold=Empty` | 11/11 | — |
| `scenario_identity.ps1` | **12/12**，`save restored identical=True` | 重进映射回同一条（`@3 → @3`，`Reconnected` 2 → 4），主机重新读档后 `Reconnected=2 NewPlayer=0` | 12/12 | — |
| `scenario_universe.ps1 -Seed 424244`（监听） | **63/63** | 认领后 diff 0（448 / 448，`grown=24`、`missingTrunk=0`），读档重进后 0（502 / 502），3 倍速 3 分钟 2.99 倍、时钟 638.1 / 638.1、diff `divergent=0`（internal 6）；仿生奖励诞生主客都是 0 | 63/63 | `runs\20261130-120830-universe` |
| `scenario_universe.ps1 -Seed 424244 -Server` | **76/76** | 接手起始世界后 diff 0（356 / 356），第二名玩家认领后 0（465 / 465），读档重进后 0（471 / 471），3 倍速 3 分钟 2.99 倍、时钟 642.5 / 642.6、diff `divergent=0`（internal 5） | 76/76 | `runs\20261130-121600-universe` |

结束时 `inspect_m4.ps1`：`mods.json identical to backup=True`，开发版 DLL `d8369f05…ff5b1`；188 上没有 ONI 进程和场景脚本，屏幕设置仍是 2560×1440 全屏窗口（Unity 注册表与 `kplayerprefs.yaml` 一致）。

## 4. 仍未验证

1. Printerceptor（Hijacked Headquarters 故事特质）拦截按母星消耗、原版打印舱调试工具 "Activate now"、护理包卡片的重新洗牌、硬同步（客户端重新读档）、三个实例同时在线（第二个客户端后加入看到锁定的那套）都没有在实机上跑。
2. 通知只核对了状态项和通知管理器里的条目，没有截图看界面；点击通知时原版回调在**所有**打印舱之间循环（没改），所以可能把镜头带到本机不该收到通知的那颗星；切换查看的星球时通知会被移除再加入，可能每次都再响一次提示音（没有实际听）。
3. 不带本 Mod 打开每星独立的存档（原版应从起始世界的计时继续）没有跑；Steam 传输、v6 对端被 v7 主机拒绝没有跑。
4. 专用服务器、共用计时、旧存档三轮跑在 `4478da98` 上，与最终代码只差 §2.1 的一行；切回每星独立时共用期间的打印算在起始世界上（设计如此，见设计文档 §1.2）。
5. 认领打印时客户端还会收到 17 条 `DuplicantPriorityPacket NetId 0 not found`（主机在新复制人拿到 NetId 前就发了优先级），属于认领流程，未处理。

## 5. 合并 `m5/high-tick` 的说明（协议 8）

按 `origin/m5/high-tick` @ `5cf86829`（基于 `liweijin` @ `ca37b898`，协议 5；只读查看了 git 元数据和它的进度文档 §4、§7）预估：

- **协议**：它新增 `ClientViewPacket`（客户端 → 主机：`PlayerId`、`ActiveWorldId`），包注册指纹会变；合并进 `liweijin`（本次为 7）时取下一个空号 **8**，注释补一段，写进 `AGENTS.md` 基线。
- **会冲突的地方**：`TestHarness.cs` 命令注释（它在 `worlds` 行后加 3 行）和 case 列表（`recon` 附近加约 30 行）——全部保留，注意它的局部变量曾与 `Execute(string line)` 同名（`CS0136`，它已改名）；`Program.cs` 同一行接 `.Concat(ImmigrationTests.All).Concat(HighTickSyncTests.All)`；`Configuration.cs` 服务器设置里它在 `PauseWhileEmpty` 后加一段，本分支在同一个类里有 `DedicatedServer`、`SharedUniverseStoryTraits`、`PerWorldImmigration`，都保留；核心测试 `csproj`（+4 行链接）、`tools/runtime-harness/README.md`（+4 行）、计划 §3 行、`AGENTS.md`。
- **与本次合并的交互**：`PrintingPodSyncer` 是 `[FixedInterestGroup]`、`InterestGroup = -1`、0.2 s 同步，每颗星的计时必须发给所有人（客户端看任何星都要能开打印界面）——合并后确认 M5 对 `OxySyncManager` 的改动只按兴趣筛复制人，不筛 -1 组；`scenario_immigration.ps1` 的 `Test-SamePods` 会在客户端比对每颗母星。M5 的 `WorldViewRegistry` 让主机知道每名玩家在看哪颗星；本次的通知规则在每台机器上本地判断，不需要它。
- 合并后在 8ka 重跑编译和核心测试（本次 168 项 + `HighTickSyncTests`），188 上至少重跑 `scenario_immigration.ps1`（监听、`-Server`）、`scenario_universe.ps1`（监听、`-Server`）、M5 的 `scenario_netsync.ps1`，以及冒烟两轮、`scenario_pause.ps1 -Server`、`scenario_identity.ps1`。
