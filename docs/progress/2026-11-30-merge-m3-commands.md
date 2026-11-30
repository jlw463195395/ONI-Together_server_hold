# 合并 M3 权威命令管线到 `liweijin`（2026-11-30）

- 来源：`origin/m3/commands` @ `145d3ab8`（基于 `liweijin` @ `ca37b898`，11 个提交，设计见 `docs/progress/2026-11-30-m3-commands.md`）；目标：`liweijin` @ `f6d082c8`（每颗母星独立打印舱合并后，协议 7）。
- 目的：owner 的头号痛点"成员做的操作在下一次同步后消失"。合并后客户端的每个工具操作和侧边栏设置都由主机确认：在所有机器上生效，或者被明确拒绝、在发起方撤销并弹出原因，不会悄悄丢失。
- 提交（临时分支 `merge/m3-commands`，验证后快进 `liweijin`）：`6c2c11d9`（合并 + 协议 8）、`44bac7a7`（场景改写、TestHarness、环境变量）、`b9123567`（§2.1、§2.2）、`f8c96ed1`（场景：主机镜头不动）、`dd129da5`（储物箱设置、`dumpc` 字段）、`f0909da3` + `ba50ff64`（§2.3 及其核心测试）、文档提交。
- 结果：8ka 0 错误、警告不变（530 / 去重 265）、核心测试 **187/187**（168 + `CommandTests` 19）。188：`scenario_commands.ps1` 第一次实机运行，最终代码 `ba50ff64` 上仓库存档 **34/34**、共享宇宙 **38/38**（客户端在自己母星上建造挖掘、主机一直看着起始世界）：`lost=0`、`timedOut=0`，拒绝只有故意造的四条，被拒格子在客户端撤销，逐格、逐对象一致；修了管线的 2 个问题和 1 个合并前就有的空引用（§2.1–§2.3）。回归（`b9123567`）：冒烟两轮逐对象差异 0、`ONI_TOGETHER_COMMAND_PIPELINE=0` 旧路径冒烟 0、`scenario_pause.ps1 -Server` 11/11、`scenario_identity.ps1` 12/12、共享宇宙端到端 63/63 与 76/76、打印舱监听 67/68（主机打印小动物护理包，见 §3.4，与本次合并无关），`dd129da5` 上重跑 **69/69**；最终代码上再跑冒烟一轮差异 0。

## 1. 合并决定

### 1.1 冲突

文本冲突 4 个文件，全部两边都留：

| 文件 | 处理 |
| :--- | :--- |
| `ONI_Together/Configuration.cs` | `ServerSettings` 末尾：本分支的 `DedicatedServer`、`SharedUniverseStoryTraits`、`PerWorldImmigration` 之后接命令管线的 `CommandPipeline`（默认 `true`）。 |
| `ONI_Together/DebugTools/TestHarness.cs` | 命令注释：`worlds … \| stories`、`dialogs`、`resolution`、`picker`、`immigration` 之后接两行 `commands …`（去掉命令分支里重复的 `worlds` 行）；`case` 列表 `immigration` 之后接 `commands`。命令分支对区域导出加的拖地层自动合并。 |
| `tests/ONI_Together.Core.Tests/Program.cs` | 同一行：`….Concat(PlantBranchTests.All).Concat(ImmigrationTests.All).Concat(CommandTests.All)`。 |
| `tools/runtime-harness/README.md` | 命令说明：选母星界面、打印舱、中文说明三行之后接命令管线一行。命令分支把 `scenario_commands.ps1` 一行放在场景表后面的空行之后（表格断开、显示成普通段落），移到表内 `scenario_immigration.ps1` 一行之后。 |

两边都改过、但自动合并的只有 `ONI_Together.Core.Tests.csproj`（各加一行链接）。核对过的语义交点：`ClientReadyStatusPacket` 收到 Ready 时先 `HomeClaimService.OnClientReady`、再 `CommandHost.OnClientReady`（发 `PlayerCommandModePacket`）；`liweijin` 自 `ca37b898` 以来没有新增 `BuildingConfigPacket` 的发送点（`PacketSender.SendToHost` 的设置钩子仍覆盖全部侧边栏补丁）；认领、选母星界面、打印舱都不经过工具补丁。命令分支执行建造时临时切换主机的活动星球（`ClusterManager.TimelapseModeOverrideActiveWorld`，同一调用内恢复），打印舱通知规则每帧按活动星球判断，不受影响；场景里核对了命令执行前后主机查看的星球不变（§3.3）。

### 1.2 协议 8

`ProtocolCompatibility.CurrentProtocolVersion = 8`（注释补一段）：4 个新包（`PlayerCommandPacket`、`PlayerCommandResultPacket`、`PlayerCommandAppliedPacket`、`PlayerCommandModePacket`）改变包注册指纹；`BuildPacket` / `UtilityBuildPacket` 线格式不变，但主机在任何星球上都放得下（旧对端在主机没看着的星球上一律放不下）。`m5/high-tick` 原计划用 8，顺延为 9；`m4/rockets` 10、`m3/storage` 11。

### 1.3 开关

`Host.Server.CommandPipeline`（PLib 配置 JSON，默认 `true`）之外加了环境变量 `ONI_TOGETHER_COMMAND_PIPELINE=0/1`（与 `ONI_TOGETHER_PER_WORLD_IMMIGRATION` 同一写法，测试机用它做旧路径冒烟；TestHarness `commands mode on|off|config` 仍可实时切换，优先级最高）。

## 2. 验证中发现并修复的问题

### 2.1 菜单拆除与菜单取消在同一帧：误报"被拒绝"（`b9123567`，核心测试）

`scenario_commands.ps1` 第一次完整运行（仓库存档，30/32）里，同一帧对一栋建筑先菜单拆除、再菜单取消，拆除那条 `BuildingAction` 被主机报成 `Rejected`（`HostState`），客户端弹"Refused"、拒绝计数加 1，虽然两边最终状态一致。原因：预测在动作后一帧才读（设计如此：可旋转工地和延迟销毁要等一帧），读到的已经是取消之后的状态（未标记），主机执行了拆除（已标记），而 `BuildingActionCommandHandler.Classify` 对标记不同一律判拒绝，不看动作意图。修复：对象动作按意图判断——拆除看成"置位"、取消看成"清位"，与其他工具同一个 `CellStates.ClassifyMask` 规则；存在性规则不变（主机上没了 = 分叉，主机保留了客户端删掉的 = 拒绝）。纯逻辑在 `CellStates.ClassifyObjectAction`，核心测试 1 个（同帧拆除 + 取消、取消 + 再拆除、真拒绝、存在性）；`CellCommandHandler` 多一个带条目数据的 `Classify` 重载（默认调用旧的）。真正的拒绝（主机上不能拆、取消后主机仍标记）仍判拒绝。玩家两次点击之间隔着至少一帧时不会出现，场景的同帧连发才暴露出来。

### 2.2 每拆掉一栋没有 NetId 的建筑就一条空引用（`b9123567`，合并前就有）

同一轮客户端日志 45 条、主机 2 条 `[LogicBuildingCleanup] NullReferenceException`，栈是 `Building.OnCleanUp` 后缀 → `LogicStateSyncer.Unregister` → `GetNetIdentity`，Unity 同时报 "Can't add component to object that is being destroyed"：`GetNetIdentity` 在对象没有 `NetworkIdentity` 时会 `AddComponent`，被销毁的工地（被拒绝撤销的梯子、完工的工地）都走这条。改为 `GetExistingNetIdentity`（没有就说明从未登记过）。代码在 `LogicBuildingRegistrationPatch` / `LogicStateSyncer`，不属于命令分支；修复后命令场景两种模式两端 `exceptionLines=0`。不是纯逻辑，没有核心测试。

### 2.3 同一栋建筑连改几个设置，只有最后一个的主机值到达客户端（`f0909da3`，核心测试）

场景加上主机建的储物箱后（§2.4），客户端一组连发改过滤（加 Water）、容量（12345）、只拿清扫物品：主机三条都执行并带回读值，但客户端只采用了最后一条（只拿清扫），容量仍是 20000、过滤里没有 Water，逐格对比两格不同（仓库存档和共享宇宙都复现）。原因：客户端收到结果时，若同一格还有一条"改动同一部分"的更新命令在等，就不按旧结果校正，交给新结果；而侧边栏设置整体算一个部分，后两条设置让前两条的回读值被跳过，可它们改的是别的设置。修复：待确认表的条目带"哪一部分"（设置命令 = 哪个设置；储物过滤的加 / 删 / 整体设置算同一个，标签过滤和元素过滤算同一个；读不出时为 0 = 全部），名字不同的两条设置互不压住，同一个设置仍然只采用最新的（`PendingCommandTable.HasNewerTouching` 的 `part`，核心测试补在"待确认表让位给更新命令"里）。命令分支的设计文档 §2.1 早就写了这条规则，但场景从没在一栋建筑上连改两个设置。

### 2.4 场景脚本（从未运行过）的问题

- **没有真正的连发**：原脚本每条 TestHarness 命令都等结果再发下一条（≥ 0.5 s 一条），每个操作都成了一条一格的命令，批次、`Partial`、同帧先后动作都没测到。现在一组命令一次写进 `commands.txt`，TestHarness 一次读入、同一帧执行（结果行的时间戳证实），挖掘一组是一条 8 格命令、建造一组是一条 9 格命令。
- 仓库存档打印舱周围半径 12 全是建筑（`solid=0`），原脚本直接中止；现在区域翻倍扩大（最多 40），选格按到打印舱的距离排序。
- **共享宇宙模式里把主机镜头移到客户端母星会切换主机的活动星球**（第一次宇宙运行结尾的检查 `activeWorld=1` 才发现），等于没测"主机看着别的星球"。`-HostView` 让主机镜头不动，连发之后和结束时各核对一次主机查看的星球。
- 砖块同时占 Building 层，"被拒的梯子不在、主机的砖在"的检查改为看那一格有没有梯子。
- 原脚本没有保存/恢复屏幕设置；中止时没等进程退出就恢复存档（第一次运行 "save NOT restored"，之后用 `restore_save_m4.ps1` 和 `screen_prefs.ps1 -Mode restore` 恢复，都已核对）。
- 两个区域都没有储物箱，侧边栏设置只有两条无效的；现在主机先建一个只有主机有的储物箱（`commands obstacle build StorageLocker`），实体对账把它带到客户端后，客户端改过滤（Water）、容量（12345）、只拿清扫物品，两边都要一致。
- TestHarness：`dumpc` 增加拔除、收获、容量、过滤探针、只拿清扫标记和电线/管道的瓦片层（工地在那一层）；`commands tool dig`（挖掘工具自己的拖拽，带"拔除植物"层；`dig` 只是 `PlaceDig`）；`ubuild` 结果行不再是 "path 0 cells"（`BuildPath` 会清空传入的列表）；环境变量 `ONI_TOGETHER_COMMAND_PIPELINE`（§1.3）。

## 3. 验证

### 3.1 8ka 构建与核心测试

脚本 `data/oni-together/oni_build_test_8ka_br.sh <bundle> merge/m3-commands <警告正则>`（控制机上），工作区 `~/oni-build/Oxygen_Not_Included_Together`，bundle 从 `2bbf75f5` 起算。

| 提交 | 内容 | 编译 | 警告（去重） | 核心测试 | `ONI_Together.dll` SHA-256 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `6c2c11d9` | 合并 + 协议 8 | 0 错误 | 530（265） | **186/186**（168 + `CommandTests` 18） | `328a4add…a6df596` |
| `44bac7a7` | 场景改写、TestHarness、环境变量 | 0 错误 | 530（265） | 186/186 | `dee0a929…a0a3a0f1` |
| `b9123567` | §2.1、§2.2 | 0 错误 | 530（265） | **187/187** | `ab3982c0a439aff3044b478173e4abf272476d9593804199e81ac312fa8bf116` |
| `dd129da5` | 储物箱设置、`dumpc` 字段 | 0 错误 | 530（265） | 187/187 | `39393b913fdd4849700fd85fca151f2017a0c3ce69f977e5d74b4df64d2cd04c` |

改动文件没有新警告；Mod 输出 `minimumSupportedBuild: 764025`、`version: 0.8.1-alpha`、`APIVersion: 2`、`worldgen/clusters/OniTogetherSharedUniverse.yaml`。`f8c96ed1` 只改场景脚本。`f0909da3` 主 Mod 编译通过（DLL `4375e2b9…`），但核心测试工程报 `CS1501`（测试里的 `False` 不带说明参数），`ba50ff64` 改正：

| 提交 | 内容 | 编译 | 警告（去重） | 核心测试 | `ONI_Together.dll` SHA-256 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `ba50ff64`（最终代码） | §2.3 | 0 错误 | 530（265） | **187/187** | `494af3e6c1e9a4f6186c167ba53a9f4204c89e7becea3b1550e1346966083cbb` |

之后只有文档提交（`AGENTS.md`、计划、本文档、harness README）。

### 3.2 `scenario_commands.ps1`（仓库存档，监听，`b9123567` 上 **32/32**，`runs\20261130-140900-commands`）

半径 12 没有自然岩石，扩到 24（2401 格，连发前两边 0 格不同）。客户端连发 18 条命令：挖掘（8 格）、建梯子（9 格）、3 格电线路径、单格电线 / 液体管 / 气体管（各 1 条）、优先级 ×3、拖地（3 格）、拆除 + 取消 + 优先级、菜单拆除 + 菜单取消、菜单拆除（保留）、取消自己的挖掘、两条无效设置。

- 计数：`sent=18 accepted=14 partial=2 rejected=2 timedOut=0 abandoned=0 dropped=0 lost=0`，`rejectedCells=5`、`correctedCells=2`、`resent=0`，最大往返 321 ms；主机 `applied=18 queued=0 lostSequences=0 duplicates=0`，转发给其他客户端 30 格。客户端 `converged=5 skipped=2 failed=0 linked=25 relinked=0`（工地 NetId 本来就确定，没有一个需要改写）。
- 拒绝恰好是故意造的几个：`dig#1 Partial 1/8 Obstacle`（虚拟障碍）、`build#2 Partial 2/9`（虚拟障碍 + 主机自己的砖）、`setting TargetMissing`（空格子）、`setting Unsupported`（不存在的设置）；空中挖掘、往岩石里建与主机结果一致（都没有），算接受。
- 两边逐格一致（2401 / 2401）：被拒的挖掘标记和工地在客户端已撤销，主机的砖 1 s 内经实体对账到了客户端，被接受的 5 个挖掘、6 个工地在主机上，单格电线 / 液体管 / 气体管和 3 格路径两边都有，菜单拆除保留的那栋两边都标记。逐对象 diff `divergent=0`（4197 / 4189，差的是储存、搬运中的物品）。
- 旧路径（`commands mode off`）：客户端挖掘、梯子、单格电线，主机单格电线，两边逐格一致，这期间客户端没有发命令；`commands mode config` 回到管线。两端 Player.log `exceptionLines=0`。
- 修复前同一场景（`44bac7a7`，`runs\20261130-140214-commands`）30/32：§2.1 的误报和 §2.4 的砖块检查。

### 3.3 `scenario_commands.ps1 -Universe`（新宇宙种子 424244，`b9123567` 上 **36/36**，`runs\20261130-141519-commands`）

51 s 开服，客户端 16 s 进入、认领 w1；主机始终看着 w0（连发前、连发后、结束时三次核对 `activeWorld=0`），客户端在 w1 的打印舱周围（半径 12，625 格）连发 19 条命令。**主机在没看着的星球上接受了全部挖掘、工地、电线和管道**（旧代码在这里一律放不下），拒绝只有故意的四条（同 §3.2）；`lost=0`、`timedOut=0`、`applied=19`，两边逐格一致，逐对象 diff 0（484 / 483）。**挖掘工具拖过植物**（一棵乔木）：拔除跟着挖掘命令走（没有单独的设置命令，`setting` 只有两条无效的），两边都标记拔除；同一棵树的"不收获"两边一致。旧路径在客户端母星上挖掘、梯子、单格电线，两边一致（`BuildPacket` 不再限活动星球、`UtilityBuildPacket` 外套 `ActiveWorldOf`）。修镜头问题前那一轮（`runs\20261130-141132-commands`，33/34）主机其实被切到了 w1，不算跨星球证据。

### 3.3a 最终代码（`ba50ff64`）上的命令场景（加了主机建的储物箱和三条有效设置）

- 仓库存档 **34/34**（`runs\20261130-151421-commands`）：储物箱 3 s 到达客户端；客户端 21 条命令 `accepted=17 partial=2 rejected=2 timedOut=0 abandoned=0 dropped=0 lost=0`，`rejectedCells=5`、`correctedCells=5`、最大往返 358 ms；主机 `applied=21 queued=0 lostSequences=0`；客户端 `converged=8 skipped=2 failed=0 linked=28 relinked=0`。拒绝仍只有故意的四条；储物箱两边都是容量 12345、过滤含 Water、只拿清扫物品；逐格 2401 / 2401 一致，逐对象 diff 0（4193 / 4184）；旧路径一致；两端 0 条异常。
- 共享宇宙 **38/38**（`runs\20261130-151701-commands`，51 s 开服，客户端母星 w1，主机三次核对都在看 w0）：23 条命令 `accepted=19 partial=2 rejected=2 lost=0`，主机 `applied=23`；挖掘拖过一根乔木树枝（这次下面的地也挖了），拔除两边一致；储物箱 5 s 到达、三项设置两边一致；逐格 625 / 625、逐对象 diff 0（478 / 477）；旧路径一致；0 条异常。
- 中间两轮：`dd129da5` 上两种模式都在储物箱等待之后中止（脚本里的 `$r` 和半径 `$R` 在 PowerShell 里是同一个变量），且等储物箱的几秒里对账把主机的砖也带到了客户端，梯子在客户端本地就放不下，建造只剩 `Partial 1/9`——障碍改为在储物箱到达之后才放；`f0909da3` 之前的 `dd129da5` 重跑（仓库 31/34、宇宙 35/38）暴露 §2.3。

### 3.4 回归（`b9123567`，对照每颗母星独立打印舱合并的数字）

部署用控制机 `runtime/188/m3m/deploy.sh`（不在仓库里）核对 DLL；每轮开头 `oni_mods.ps1 enable`、结尾 `restored identical=True`；回归前后 `restore_save_m4.ps1`（每次 `restored identical=True`）。

| 场景 | 结果 | 细节 | 打印舱合并（`257b7910`） |
| :--- | :--- | :--- | :--- |
| 冒烟 1 | divergent **0**，inFlight 0，internal 12 | census 4173 / 4166（−7），时钟 22743.6 / 22743.8，`UNPAUSE` 0 | divergent 0（−10） |
| 冒烟 2 | divergent **0**，inFlight 1，internal 8 | census 4168 / 4158（−10），时钟 22723.6 / 22723.7 | divergent 0（−11） |
| `scenario_pause.ps1 -Server` | **11/11** | 时钟 22637.4 / 22637.4，census 4170 / 4159 | 11/11 |
| `scenario_identity.ps1` | **12/12**，`save restored identical=True` | | 12/12 |
| 冒烟，**`ONI_TOGETHER_COMMAND_PIPELINE=0`**（旧路径） | divergent **0**，inFlight 1，internal 11 | census 4168 / 4161，时钟 22742.8 / 22743.0；主机 `Told 3: command pipeline off (legacy packets)`，客户端 `Host says: command pipeline off`，两端 0 条异常 | — |
| `scenario_universe.ps1 -Seed 424244` | **63/63** | 认领后 diff 0（440 / 440），读档重进后 0（450 / 450），3 倍速 3 分钟后时钟 631.9 / 631.9、diff 0（565 / 570，internal 5） | 63/63 |
| `scenario_universe.ps1 -Seed 424244 -Server` | **76/76** | 接手起始世界后 0（360 / 360），第二名玩家认领后 0（464 / 464），读档重进后 0（473 / 474），3 分钟后时钟 642.7 / 642.7、diff 0（580 / 584） | 76/76 |
| `scenario_immigration.ps1`（监听） | **67/68**；`dd129da5` 上重跑 **69/69** | 见下 | 69/69 |

合并提交 `6c2c11d9` 上的第一轮回归：冒烟两轮 divergent 0（census −12 / −8），`scenario_pause.ps1 -Server` 11/11，`scenario_identity.ps1` 12/12。

打印舱场景那一条失败：主机在 w0 打印了小动物护理包（`SquirrelBaby x1`），打印后逐对象 diff `divergent=4`——主机护理包的 3 个 `Meter` 只在主机（"spawned on host, nothing sent"），客户端自己执行了 `CarePackage.SpawnContents`，生出一只只有客户端有的 `SquirrelBaby`（"client-local spawn"）；读档重进后 diff 0。护理包和打印舱都不经过命令管线，打印舱合并的几轮恰好都抽到复制人或物品护理包，所以这次才碰到：**小动物护理包的内容在客户端本地生成、主机的那只不同步**（实体对账不管小动物），合并前就有，未修，记在 §4。重跑（`runs` 里 `final-imm-listen-2`）两次打印都是复制人，69/69，两次 diff 0（585 / 585、593 / 592）。

最终代码 `ba50ff64` 上：命令场景两种模式（§3.3a）、冒烟一轮 divergent 0（census 4170 / 4162，时钟 22747.9 / 22748.0）。结束时 `inspect_m4.ps1`：`mods.json identical to backup=True`，开发版 DLL `494af3e6…083cbb`，188 上没有 ONI 进程和场景脚本，屏幕设置仍是 2560×1440 全屏（Unity 注册表与 `kplayerprefs.yaml` 一致），`warehouse.sav` 已恢复（`restored identical=True`）。控制机日志在 `data/oni-together/runtime/188/m3m/`（不在仓库里）。

## 4. 仍未验证

1. 三个实例（第二个客户端）：`PlayerCommandAppliedPacket` 校正别的客户端（工地、标记、优先级、电线路径重放）只有主机侧计数（转发 27–30 格），没有第二个客户端接收。
2. 大范围拖拽（几百格，每批最多 256 项）、Steam 传输下的大结果包；硬同步 / 读档时还有待确认的命令（应计为 `abandoned`）；重发与超时（这几轮 `resent=0`、`timedOut=0`，丢包下没跑）。
3. 拒绝弹窗（`PopFX`）和侧边栏刷新只看了日志与计数，没有截图；弹窗文字是英文。
4. 可旋转建筑的 NetId 链接（`relinked` 一直是 0，场景只建梯子、电线、管道）、替换砖拖拽，以及未接入命令的操作（攻击 / 捕捉、消毒、清扫、复制设置、技能、日程等，见命令分支文档 §1 表）。
5. 门、阈值、滑块、制造队列等其他侧边栏设置的回读值（只测了储物箱的过滤、容量、只拿清扫）。
6. 优先级、收获、拔除对第三个客户端的转发：核心状态不含优先级和拔除（命令分支文档 §7），只有主机和发起方一致。
7. **未修（合并前就有）**：主机打印的小动物护理包，内容在客户端本地另生成一份（`CarePackage.SpawnContents`），主机的那只不发给客户端（§3.4）；应改为只在主机生成内容并发给客户端。

## 5. 后续合并的说明

基于 git 元数据（各分支相对其基点改过的文件与本次合并改过的文件求交），没有读那些分支的代码：

- **`m5/high-tick`（协议 9）**：`origin/m5/high-tick` @ `5cf86829`，基于 `ca37b898`。重叠：`Configuration.cs`（它在 `ServerSettings` 的 `PauseWhileEmpty` 后加高频同步设置；同一个类里本分支有 `DedicatedServer`、`SharedUniverseStoryTraits`、`PerWorldImmigration`、`CommandPipeline`，全部保留）、`TestHarness.cs`（命令注释与 case 列表；它的局部变量曾与 `Execute(string line)` 同名）、`Program.cs`（同一行接 `.Concat(CommandTests.All).Concat(HighTickSyncTests.All)`）、核心测试 `csproj`、harness README。协议注释已写明 9 归它。它按兴趣发格子增量，而 `PlayerCommandAppliedPacket` 发给除发起者外的所有客户端、不按兴趣筛，合并后确认两者不冲突。188 至少重跑本场景两种模式、它的 `scenario_netsync.ps1` 和本文 §3.4 全部。
- **`m4/rockets`（协议 10）**：`origin/m4/rockets` @ `0fd82d31`，基于 `906de3b0`。重叠：`ClientReadyStatusPacket.cs`（它在 Ready 分支加 `RocketCraftStateSync.OnClientReady`，紧挨 `HomeClaimService.OnClientReady` / `CommandHost.OnClientReady`，三行都留）、`TestHarness.cs`、`Program.cs`、`csproj`、README。火箭舱内（`IsModuleInterior`）的建造同样经 `ActiveWorldOf`，合并后在舱内建造、挖掘各试一次。
- **`m3/storage`（协议 11）**：另一个代理正在做（`m3/storage` @ `cf9fd4ec`，基于 `906de3b0`）。重叠：`Misc/BuildingUtils.cs`（它改储存内容的序列化，本次改的是 `EncodeUtilityPathWithValidity` 的单格路径，不同函数，预计自动合并，合并时核对那三行还在）、`TestHarness.cs`、`Program.cs`、`csproj`。储物箱设置现在经命令管线确认并回读（§3.2 的储物箱），它的储存对账不应覆盖这些设置。
- 三个分支都要把 `CurrentProtocolVersion` 提到各自的号、注释补一段，并把 `scenario_commands.ps1` 两种模式加进回归。
