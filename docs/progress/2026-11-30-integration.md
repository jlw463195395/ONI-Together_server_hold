# 2026-11-30 集成分支 `integration/20261130`：实测 1 修复 + 重同步 + 仓储 + 火箭 + 主持流程

- 基线：`origin/fix/playtest-1` @ `0b8f48b9`（协议 10；含 `liweijin` `0c661ad0`、M5 高频同步合并、护理包 / 别星快照 / 去重力修复和实测 1 修复）。
- 合并顺序（每个一个合并提交，`--no-ff`）：`m5/resync` @ `85958994` → `1de000ff`；`m3/storage` @ `99cf2dda` → `ddec577c`；`m4/rockets-2` @ `4c93ceae`（含切片 1 `m4/rockets`）→ `6d976171`；`m6/host-flow` @ `d2c09f96` → `c308c032`。之后的集成修改是单独的提交（§2–§4）。
- 用途：下一次实测的构建，也是并入 `liweijin` 的候选。只推送了 `origin integration/20261130`，没有动 `liweijin`。
- **协议 11**（`ProtocolCompatibility.CurrentProtocolVersion`，注释列出全部线格式变化）：四个分支原先各自计划的 11 / 12 作废，统一用一次提升。
- 状态：8ka 每一步都 0 错误、核心测试全过（§5）。**没有任何实机运行**（本任务不用 188），所有运行时结论都要按 §6 在 188 上验证。

## 1. 合并决定

| 合并 | 文本冲突 | 处理 |
| :--- | :--- | :--- |
| `m5/resync` | `tests/…/Program.cs`、`tools/runtime-harness/README.md`、`scenario_netsync.ps1` | 测试列表两边都留（`CellResyncTests` 接在 `HighTickSyncTests` 后）；README 用较新的场景表，`scenario_netsync.ps1` 一行和 M5 命令说明换成重同步分支的超集；`scenario_netsync.ps1` 参数合并（重同步的 `-Resync/-DriftMinutes/-Inject/-InjectWaitSec` + 实测 1 的 `-AllowErrorPattern`，`TopTypes` 取 14），采样行函数和漂移曲线函数都留，结尾 `Assert-OniLogClean` + `RESULT` 带 `failures=` 和 `checkpoints=`、失败退出码 1。控制机 `Parser.ParseFile` 0 错误。 |
| `m3/storage` | `Program.cs`、测试 `.csproj` | `StorageReconcileTests` 放在 `PlantBranchTests` 后；链接文件高频 + 重同步 + `StorageReconcile.cs` 都留。`StorageItemPacket` / `GroundItemPickedUpPacket` 自动合并：仓储对账调用的 `TryConsumePending` 走实测 1 的 `PendingRemovals.Remove`，语义相同。 |
| `m4/rockets-2` | `TestHarness.cs`（用法注释、`case`）、`ClientReadyStatusPacket.cs`、`Program.cs`、测试 `.csproj`、README | 全部两边都留：Ready 时依次 `HomeClaimService` → `CommandHost` → `RocketCraftStateSync`；`Shared/Commands` 与 `Shared/Rockets` 都链接；`scenario_rocket.ps1` 一行接在 `scenario_netsync.ps1` 后。`NetworkTransform.cs` 自动合并（跳变处理在实测 1 的乱序丢弃之后、时钟偏移之前），语义另改，见 §2.5。 |
| `m6/host-flow` | `zh.po` 文末、`Program.cs`、README | `zh.po`：实测 1 的同步面板条目在前、主持流程条目在后，无重复 `msgctxt`；`HostFlowTests` 接在 `CommandTests` 后；`scenario_host_flow.ps1` 一行接在 `scenario_rocket.ps1` 后。`Configuration.cs`、`STRINGS.cs`、`TestHarness.cs` 自动合并。布局文件检查：8ka（LF 检出）`gen_shared_universe_layouts.py --check` → `layouts up to date`（控制机 CRLF 检出报 stale 只是换行符）。 |

另外：`scenario_storage.ps1`、`scenario_rocket.ps1`、`scenario_host_flow.ps1` 三个新场景补上实测 1 的日志错误检查（`-AllowErrorPattern`、`Start-OniLogWatch`、`Assert-OniLogClean`、失败退出码 1），控制机解析 0 错误。

## 2. 跨功能语义检查

### 2.1 重同步 × 火箭舱内格子重发

- 火箭切片 2 的 `InteriorCellResync`：客户端按公告建好舱内世界 3 s 后请求，主机原来回 32×32 的 `WorldDataPacket`。问题是 `WorldDataPacket` 不更新 M5 的逐玩家影子，影子仍以为客户端有建世界前发过的那些格子（已被客户端的真空初始化清掉），之后的差量从错误的基准算起。
- 改为：主机收到请求时先调 `CellDeltaSyncer.QueueInteriorResync(world, 玩家)`（新文件 `CellDeltaSyncer.InteriorResync.cs`），把整个舱内世界排进该玩家的区块修复队列：走 `CellChunkResyncPacket`（可靠、deflate）、重同步预算，并且**同时改写影子**。返回 0（重同步关、旧扫描模式、该玩家还没有重同步状态、主机区块表还不认识这个世界）时退回原来的 `WorldDataPacket`。`rockets` 汇总多一个 `viaResync=` 计数。

### 2.2 仓储对账 × 火箭货舱、燃料箱、氧化剂箱

- 货舱本来就有 `StorageSyncer`，切片 2 又给 `FuelTank`、`OxidizerTank` 挂上。仓储分支改了 `StorageSyncer` 的字节块（每件带 NetId）并让客户端用同一个计划器应用（`StorageReconciler.ApplyNow`），所以火箭储存的两条路径（`StorageSyncer` 字节块、区块仓储摘要）对同一份主机物品做同样的事，不会互相打架。
- `HolderMirrored`（只用于 `entdiff` 诊断）按"有没有 `StorageSyncer` 组件"判断，新挂的两种箱子自动算在内，不用改。
- **飞行中的模块在网格外**，没有区块：主机和客户端会把它们算进同一个非法区块的摘要，请求 / 状态无意义地来回。`StorageReconciler.Counts` 加了"持有者所在格必须合法"——飞行中只走 `StorageSyncer`，停在发射台上两条路径都走。
- 客户端拦截本地生成仓储块（`StorageLocalChunkPatch`）对燃料箱照样生效：管道灌燃料时客户端不造新块，主机的块到来后并入。火箭舱内世界仍不参与仓储和实体对账（`InReplicatedWorld`，与切片 1 一致）。

### 2.3 火箭玩家操作 × 命令管线

- **没有改成命令，记录原因**：`RocketModuleOp` / `RocketFlightOp` 已经有"请求 → 主机执行 → 应用 / 拒绝"的语义和请求号；并进管线要新增命令种类（`Shared/Commands`）、主机处理器、结果映射和待确认表的回滚规则，改动落在命令管线的热路径上，实测前风险大于收益。
- 两者互不干扰：火箭操作用自己的包，不经过 `PacketSender.SendToHost` 里只拦 `BuildingConfigPacket` 的命令钩子；火箭模块侧边栏的 `BuildingDef.TryPlace` 前缀只在火箭操作期间生效，与 `Build` 命令自己的活动星球修复不冲突。
- 已知缺口（照旧）：控制台的 `RestrictWhenGrounded` 没有同步；之后可以作为命令管线的一个 Setting 命令处理。并进管线的做法见 `docs/progress/2026-11-30-m4-rockets-2.md` §8（`Request` 换成 `CommandClient` 的一条 `RocketFlight` 命令，`Serve` 换成处理器）。

### 2.4 主持流程的设置界面 × 同步开关

- "主持游戏 → 附加设置"（`ShowSharedUniverseSettings`）和 PLib 选项"服务器模式与共享宇宙"一栏新增 5 个开关（中英文都有）：按玩家同步格子（`CellInterestSync`）、其他星球的复制人降频（`DupeWorldInterest`）、区块修复（`CellResync`）、仓储内容以主机为准（`StorageReconcile`）、火箭同步（`RocketSync`）。数据在 `config.json` 的 `Host.Server`，主机实时读取；在附加设置里改动会立即保存并把仓储 / 火箭开关推送给客户端。
- 技术性开关（动画事件队列、传送切点、重同步的容差和预算）不进界面，只用 `synccfg` / `config.json`。

### 2.5 实测 1 的动画 / 位置事件队列 × 火箭的门传送

- 火箭切片 2 在 `NetworkTransform.AddSnapshot` 里遇到相邻样本相距 > 12 格就**清空缓冲、立刻显示到新位置**。但实测 1 的事件队列把朝向、导航类型、`PlayAnim`、动画覆盖排在"主机时间 + 偏移 + 缓冲"上才生效：清空缓冲会让复制人先出现在舱内，进门动画还要再过一个缓冲（150–280 ms）才在舱内播放。
- 改为"切点"：跳变样本标记 `cut`，不清缓冲；插值到切点之前一直停在门口的最后位置，播放时间到达切点时直接跳过去（大于 `snapThreshold`，计入 `snaps`），与同一时刻的动画事件对齐；切点前后不做外推。新计数 `entitySync.teleports`（`netstats`）。
- 位置重同步（`TargetRpcReceiveFullState`）仍然立即重置并先把排队事件全部生效，不变。
- 开关：`synccfg teleport=0` 回到合并前的插值（横穿地图）；`synccfg animqueue=0` 关掉事件队列（事件到达即生效，队列里剩下的立即生效）。

## 3. 崩溃画面审计

ONI 把日志里的任何错误级输出（`Debug.LogError`、`Debug.LogException`、`DebugUtil.LogErrorArgs`、失败的 `DebugUtil.Assert`）和逃进游戏代码的异常（Harmony 补丁、`MonoBehaviour.Update`、Sim 回调、`GameScheduler` / 协程回调、界面按钮）都显示成崩溃画面。要点：

- 本 Mod 的 `DebugConsole.LogError(msg)` 默认第二个参数为 false，只写一条 `-[ERROR] [ONI_Together] …` **警告**，不弹崩溃画面；`LogError(msg, true)`、`LogErrorTriggerInGameScreen`、`DebugConsole.LogException` 才会。全仓库 grep：新功能里没有这三种调用，也没有直接的 `Debug.LogError` / `LogErrorArgs` / `Assert`。剩下的直接调用都在上游旧代码里（`ChoreDriverExtensions` 的 `LogException`、`SteamLobby` 初始化、`SaveHelper` 读档的 `Debug.Assert`、`Updater`、第三方 UI 库），本次不改。
- 所有传输层（LiteNetLib、Steamworks、外部传输）都把包处理（`Deserialize` / `OnDispatched`）的异常接住记成警告，所以包处理里的异常不会弹画面，但从包里排到 `Update` 再做的工作不受保护。
- 实测 1 的那次客户端崩溃（`KComponentManager.CleanUp`：`GravityComponent … not been registered`）已由基线的 `GravityComponents_Remove_Patch`（`NavigatorPatch.cs`）处理。
- 注意：默认 `LogError` 的警告行里也有字面量 `[ERROR]`，运行时场景的日志检查会把它们算作失败（这是实测 1 的设计：任何 `[ERROR]` 都要看）。

审计分两部分并行（火箭 / 其余新功能），只做最小的保护（空值检查提前返回，或 try/catch 改记限频警告），不改行为：

| # | 位置 | 保护了什么 | 为什么正常游戏能走到 |
| :--- | :--- | :--- | :--- |
| 1 | `Rockets/RocketInteriorSync.cs` `CreateNow` | 舱内世界建好后配门的回调：门已不在就返回，其余包 try/catch 记警告 | 游戏在模板盖完后（几帧后）才调这个回调，期间主机的移除操作 / 销毁包 / `CheckRemoved` 可能已删掉栖息舱；回调里抛异常就是崩溃画面 |
| 2 | `Rockets/SpaceStateSync.cs` `OnFog` | 新揭开的格子只有 `ClusterGrid.IsValidCell` 时才触发 `ClusterFogOfWarRevealed` / `GetAsteroidAtCell` | 主机的揭雾表里可能有星图外的"窥视"格；无效格会 `KeyNotFound`（还会跳过后面的 `SetDiscovered`），或者在 `GetRevealCompleteFraction` 里打游戏自己的 LogError——即使在我们的 try 里也会弹画面 |
| 3 | `Rockets/RocketFlightSync.cs` `MirrorLand` / `Relocate`（`PadTakenByOther`） | 主机的发射台上本地已有别的火箭时记冲突、不降落（每秒复查） | 客户端分叉时，或火箭同步关掉再打开之后（期间各自飞），`DoLand` / `MoveToPad` 会把两艘火箭的模块放进同一批格子 |
| 4 | `Rockets/RocketAssemblySync.cs` `OnHostApplied` | 主机侧边栏点击后缀里的广播包 try/catch，失败时对请求回"游戏没有执行" | 主机玩家自己的点击走这个 Harmony 后缀，`EnsureNetId` / `RegisterIdentity` 对新工地抛异常就会让主机崩溃 |
| 5 | `Rockets/RocketCraftStateSync.cs` `RocketSyncRunner.Update` | 每个 tick 单独 try/catch（原来一个 try 包全部） | 一个每帧都抛异常的 tick（例如舱内世界）会让飞行、组装、舱内格子 tick 全部停掉；日志限频 |
| 6 | `Networking/Synchronization/EntityReconciler.cs` `Runner.Update` | `HostTick()` 和 `StorageReconciler.ClientTick()` 各自 try/catch，限频警告 | 每帧在主客两边运行，原来没有 try；仓储状态的应用在这里执行 |
| 7 | `Networking/Synchronization/StorageReconciler.cs` `Drain` | 应用某个仓储状态抛异常时把它出队、计入 `skip` | 否则这条状态一直卡在队头，之后所有仓储状态都不再应用（每帧抛一次） |
| 8 | `Misc/BuildingUtils.cs` `RebuildFromBlob` | 整体 try/catch，限频警告 | `StateMachineSyncer.Update` → `OnClientApplyExtra` 在 `Update` 里调它（藻类箱、电解器、除锈机、倒瓶器、核反应堆；反应堆每帧调一次），现在里面走仓储计划器 |
| 9 | `SharedUniverse/HostUniverseScreen.cs` `Open`、所有 `PButton.OnClick`、关闭回调 | try/catch，`Open` 失败时提示 | 都是界面按钮处理；不支持的母星数会让 `HomeWorldsFor` 抛 `ArgumentOutOfRangeException` |
| 10 | `UI/UnityMultiplayerScreen.SharedUniverse.cs` `ShowSharedUniverseSettings` | 整体 try/catch | 在打开"附加设置"的按钮里运行 |
| 11 | `Shared/OxySync/NetworkTransform.cs` `Poll` | `ServerUpdate` / `ClientUpdate` try/catch，限频警告 | 每个同步实体每帧都跑（`LateUpdate`）；没找到具体触发点，属于加固 |
| 12 | `Networking/Packets/Core/PlayAnimPacket.cs`、`ToggleAnimOverridePacket.cs` | 已销毁的身份（`go == null`）直接返回 | `NetworkIdentityRegistry.TryGet` 可能返回已销毁的对象；原来是包处理里的 `MissingReferenceException` 警告 |

看过、认为安全的：新功能所有包的 `OnDispatched`（在传输层的 try 里）；`CellDeltaSyncer.Tick`（含重同步的 `ResyncTick` / `SendRepair`）和 `CellResyncClient.OnRepair` 自带 try，`WorldUpdatePacket` 校验格子；`SharedUniverseNewGamePatch` 前缀整体 try；`NewUniverseFlow` 每步走 `Guard`；`SyncHud.Sample` 在 try 里；`OxySyncEntityPositionHandler` 的延后事件在 `FlushVisuals` 的 try 里执行；火箭已有的终结器和守卫不变。

仍有风险、本次未改（记在这里供 188 观察）：

- 火箭镜像发射 / 降落 / 强制完成（`RocketFlightSync` 的 `SetCraftStatus`、`DoLaunch`、`DoLand`、状态机 `GoTo`）以及主机执行 / 客户端回放组装（`AddModule`、`ConvertModule`）内部如果打游戏自己的 LogError 或 Assert，我们的 try 拦不住。
- 火箭同步从关再打开是尽力而为：客户端本地揭开的迷雾不会收回；本地多出来的火箭靠规划器的冲突 / 强制路径收敛。

### 3.1 核对：客户端返回 null 的 `Storage.AddOre` / `AddLiquid` / `AddGasChunk`

仓储的 `StorageLocalChunkPatch` 在客户端对已建成建筑和植物的仓储返回 null。8ka 上临时反编译 U60-764961 的 `Assembly-CSharp.dll`（`/tmp/int-decomp`，只读，查完已删除，仓库里没有任何反编译内容），grep 所有使用这三个方法返回值的地方：只有两处——`LiquidPumpingStation`（链式 `.GetComponent<SubstanceChunk>()`，已被 `Counts` 排除）和 `MilkProductionMonitor.ExtractMilkIntoStorage`（直接 `return`，程序集内没有调用方）。其余调用都丢弃返回值。结论：不会因为返回 null 在游戏代码里抛空引用。

## 4. 运行时开关

新文件 `ONI_Together/Networking/Synchronization/FeatureFlags.cs`：主机说了算的功能开关。主机从 `config.json` 的 `Host.Server` 读取，`synccfg` 实时修改（只改内存，不写文件）；客户端 Ready 时和每次变化时，主机用新包 `SyncFeatureFlagsPacket`（一个 `uint` 位掩码）推给客户端，客户端一律用主机的值（收到之前全开，与默认相同）。环境变量 `ONI_TOGETHER_SYNC_OFF=rockets,storage,animqueue,teleport`（或 `all`）只在本机强制关闭。当前值在 `netstats` 报告的 `features` 里，`synccfg` 的回复行末尾也会打印。

| 功能（分支） | 开关 / 默认 | 运行时怎么关 | 关掉后的行为 | 作用范围 |
| :--- | :--- | :--- | :--- | :--- |
| 全部集成功能 | — | `synccfg features=0`（`=1` 恢复） | 下面四个 + 区块重同步一起关，接近实测 1 构建的行为（协议仍是 11） | 主机，推送 |
| 区块重同步（`m5/resync`） | `Host.Server.CellResync` = true | `synccfg resync=0`；附加设置 / PLib"区块修复" | 不再请求摘要、不再修复；舱内格子重发退回 `WorldDataPacket` | 只主机 |
| 高频同步（M5，已在基线） | `CellInterestSync`、`DupeWorldInterest` = true | `synccfg legacy` / `m5`、`cellInterest=0`、`dupeInterest=0`；附加设置 / PLib | 旧的统一扫描 / 全速复制人（`legacy` 也关重同步） | 只主机 |
| 仓储对账（`m3/storage`） | `Host.Server.StorageReconcile` = true | `synccfg storage=0`；附加设置 / PLib"仓储内容以主机为准"；`recon storage off`（测试工具）；`ONI_TOGETHER_SYNC_OFF=storage` | 主机不发仓储摘要；客户端恢复本地生成仓储块和制造机产品。`StorageItemPacket` 存入、字节块带 NetId 不受开关影响（线格式） | 主机，推送 |
| 火箭同步（`m4/rockets` 切片 1+2） | `Host.Server.RocketSync` = true | `synccfg rockets=0`；附加设置 / PLib"火箭同步"；`ONI_TOGETHER_SYNC_OFF=rockets` | 每台机器各自运行组装、发射、飞行、降落、迷雾、POI、乘员（合并前的行为）；主机不再广播火箭状态，客户端忽略收到的火箭包。**舱内世界仍由主机创建，崩溃防护照常**（关掉它们会回到"复制人进火箭崩溃"） | 主机，推送 |
| 动画 / 位置事件队列（实测 1） | `Host.Server.AnimEventQueue` = true | `synccfg animqueue=0`；`ONI_TOGETHER_SYNC_OFF=animqueue` | 朝向、导航类型、动画到达即生效（实测 1 之前），队列里剩下的立即生效 | 主机，推送 |
| 门传送切点（`m4/rockets-2` + §2.5） | `Host.Server.TeleportCut` = true | `synccfg teleport=0`；`ONI_TOGETHER_SYNC_OFF=teleport` | 跳变照普通移动插值（会横穿地图） | 主机，推送 |
| 主持流程（`m6/host-flow`） | `Host.Server.HostFlow` = true | `ONI_TOGETHER_HOST_FLOW=0` 或 `config.json`；打开多人游戏菜单 / 新游戏读档时读取 | 没有"主持共享宇宙"按钮；原版"主持游戏"新游戏路径回到在 `LoadFromWorldGen` 里开服。附加设置里的行保留 | 本机 |
| 命令管线（已在基线） | `Host.Server.CommandPipeline` = true | `commands mode off`；`ONI_TOGETHER_COMMAND_PIPELINE=0` | 旧的不确认包 | 主机，推送 |
| 同步面板（实测 1） | 关 | Shift+F3 | 只显示 | 本机 |

实测时怎么切（188 的专用服务器开着测试工具）：在 188 上 `. D:\oni-test\scripts\oni_ctl.ps1; Invoke-Oni host 'synccfg rockets=0'`（多个键可以写在一行，例如 `'synccfg storage=0 animqueue=0'`），回复行里有当前值；客户端随即收到推送（`Player.log` 一行 `[FeatureFlags] host switches: …`）。要在重启后仍然生效，改 188 主机配置的 `Host.Server.<键>` 或在主机的附加设置里点。客户端自己不需要任何操作。

## 5. 8ka 构建与核心测试

脚本 `data/oni-worktrees/m4-bundles/oni_build_test_8ka_int.sh <bundle> [branch]`（控制机上，不在仓库里；`oni_build_test_8ka_pt1.sh` 的副本，默认分支 `integration/20261130`，"新文件警告"的过滤词换成本次涉及的文件），工作区 8ka `~/oni-build/wt-m4`，ModFolder `~/oni-build/mod-output-m4`，bundle 从 `2aee4938` 起算。基线 `0b8f48b9`：0 错误、去重 265 条警告、核心测试 207/207。

| 提交 | 内容 | 错误 | 警告（总 / 去重） | 核心测试 | `ONI_Together.dll` SHA-256 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `1de000ff` | 合并 `m5/resync` | 0 | 530 / 265 | 219/219 | `f7262b0823e05ed0c03e564d5f87558d62210fde3751fb0b6dd1cbe604dd5fe6` |
| `ddec577c` | 合并 `m3/storage` | 0 | 530 / 265 | 234/234 | `29934e47f6f7dbf7654247b8f99a50a07dc7e334187dd39ab4f2d1d5a429d5f0` |
| `6d976171` | 合并 `m4/rockets-2` | 0 | 530 / 265 | 262/262 | `7fd83e4c4174d6ca2b6df87c7c8f1469a3d0ca0caf73ed203e1a10851bcdff27` |
| `c308c032` | 合并 `m6/host-flow` | 0 | 530 / 265 | 270/270 | `77d5d32660d99eb2d41a0c5d44d68a112a700f632beeb59a3916e61fbadb5bb2` |
| `ec4e70d5` | 协议 11、开关、语义修复、火箭审计 | 0 | 530 / 265 | 270/270 | `390fe369b7987c48701644b9074b5053f95bccb78bf55c0aa52910568b7a6323`（推送前用同一棵树的临时提交构建） |
| `10a20f37` | 其余新功能的崩溃审计 | 0 | 530 / 265 | 270/270 | `971a14f2acc2470463f0c929523d5eeb2513d10bb0061a56679d430192b918db` |

最后一个代码提交 `10a20f37` 的原样输出（略去翻译 / 世界生成文件列表；"新文件警告"列出的 8 条都是基线里已有的警告，只因文件名命中过滤词）：

```text
head=10a20f37 integration: crash-screen guards in storage, host flow, play-test and transform paths
warnings=530 unique=265
new-file warnings:
ONI_Together/Networking/Components/AnimReconciliationHelper.cs(74,31): warning CS0168: 声明了变量“e”，但从未使用过
ONI_Together/Networking/OxySync/Components/Entities/OxySyncEntityPositionHandler.cs(15,40): warning CS0649: 从未对字段“OxySyncEntityPositionHandler.kbac”赋值，字段将一直保持其默认值 null
ONI_Together/Networking/OxySync/Components/Entities/OxySyncEntityPositionHandler.cs(17,27): warning CS0649: 从未对字段“OxySyncEntityPositionHandler.navigator”赋值，字段将一直保持其默认值 null
ONI_Together/Networking/OxySync/Components/Entities/OxySyncEntityPositionHandler.cs(19,24): warning CS0649: 从未对字段“OxySyncEntityPositionHandler.facing”赋值，字段将一直保持其默认值 null
ONI_Together/UI/UnityMultiplayerScreen.cs(809,7): warning CS0414: 字段“UnityMultiplayerScreen.secondsPassed”已被赋值，但从未使用过它的值
ONI_Together/UI/UnityMultiplayerScreen.CustomTransport.cs(64,17): warning CS0162: 检测到无法访问的代码
Shared/OxySync/NetworkTransform.cs(31,26): warning CS8618: 在退出构造函数时，不可为 null 的 字段“target”必须包含非 null 值。请考虑将 字段 声明为可以为 null。
Shared/OxySync/NetworkTransform.cs(59,37): warning CS8618: 在退出构造函数时，不可为 null 的 字段“_snapshots”必须包含非 null 值。请考虑将 字段 声明为可以为 null。
BUILD_EXIT=0
971a14f2acc2470463f0c929523d5eeb2513d10bb0061a56679d430192b918db  /home/jlw/oni-build/mod-output-m4/ONI_Together_dev/ONI_Together.dll
minimumSupportedBuild: 764025
version: 0.8.1-alpha
APIVersion: 2
RESULT 270 passed, 0 failed
TESTS_EXIT=0
```

- 核心测试 270 = 基线 207 + `CellResyncTests` 12 + `StorageReconcileTests` 15 + `RocketTests` 15 + `RocketFlightTests` 13 + `HostFlowTests` 8。本次集成修改都在游戏侧（开关、补丁、Unity 组件），没有新的纯逻辑测试。
- 布局文件：8ka 上 `python3 tools/worldgen/gen_shared_universe_layouts.py --check` → `layouts up to date`。
- 本文档的提交之后在 8ka 上再构建、测试一次（只改文档）；构建不可逐位复现，部署到 188 时以当次 8ka 输出的哈希为准（最终哈希见交接报告）。
- 这只是编译和纯逻辑测试，**不是运行时验证**。

## 6. 188 回归与实测清单

部署：8ka `~/oni-build/mod-output-m4/ONI_Together_dev` → 控制机 → `scp -r` 到 188 `D:/oni-test/deploy/<commit>/` → `deploy_mod.ps1 -Expected <§5 的 SHA-256>`。主机和所有客户端必须是同一个 DLL（协议 11，旧客户端会在握手时被拒，先确认这一点）。所有场景默认带日志 `[ERROR]` 检查，任何一条都算失败。

**A. 自动场景（先跑，全部要 PASS）**
1. 回归（与 `0b8f48b9` 相同的预期）：`scenario_smoke.ps1` ×2（逐对象 `divergent=0`，现在还要 `internal=0`，见仓储文档 §4）、`scenario_pause.ps1 -Server`、`scenario_identity.ps1`、`scenario_universe.ps1`（监听和 `-Server`）、`scenario_claim_ui.ps1`、`scenario_immigration.ps1`、`scenario_commands.ps1`（含 `-Universe`）。
2. 重同步：`scenario_netsync.ps1 -Resync off -Inject` 与 `-Resync on -Inject`（`INJECT repaired=True` 只在 on 时出现；漂移曲线 on 低于 off）；`scenario_netsync.ps1 -RunMinutes 5` 看流量与实测 1 构建相比没有明显增加。
3. 仓储：`scenario_storage.ps1` 与 `-NoStorageReconcile` 对照。
4. 火箭：`scenario_rocket.ps1`（切片 1，仓库存档）和 `scenario_rocket.ps1 -Flight`（新宇宙，发射 / 飞行 / 降落 / 迷雾 / POI / 货物 / 乘员）。另看客户端 `rockets` 汇总 `interiorCells requested=1 served=…`、主机 `viaResync=1`（重同步开着时），以及客户端 `netstats` 的 `entitySync.teleports`。
5. 主持流程：`scenario_host_flow.ps1 -Homes 3`、`-Homes 6`、`-Server -Homes 2`。
6. 开关：跑一次冒烟时在中途 `Invoke-Oni host 'synccfg features=0'`，再 `features=1`：两边日志各一行 `[FeatureFlags]`，没有 `[ERROR]`，逐对象 diff 仍为 0。

7. 多实例与长跑（分支 `harness/multi-soak`，见 `docs/progress/2026-11-30-harness-multi-soak.md`）：`scenario_three_players.ps1`（M4：三人三母星 + 火箭）、`scenario_soak.ps1 -Hours 2`（M2：专用服务器长跑、客户端轮流进出）；两台测试床分摊的快速回归 `quick_regression.ps1 -Bed A|B`。注意该分支修正了 `scenario_rocket.ps1` 中永远不匹配的 `'^pad='` 等检查。

**B. 真人实测（房主客户端 + 188 专用服务器）**
1. 加入后按 Shift+F3：同步面板正常；复制人走路、转身、爬梯不再抽搐（实测 1 的主问题），`holdsPerMin` / `snapsPerMin` 接近 0。
2. 客户端点开碎石机、工地、电解器、马桶、冰箱，内容与主机一致；拆一个装满的储物箱，掉出的东西只有一份；窑不在客户端多出产品。
3. 建火箭（发动机 + 燃料箱 + 氧化剂箱 + 货舱 + 栖息舱），复制人进出舱门：**不崩溃**，进门时先在门口播放动画再出现在舱内（不先出现、不横穿地图）；舱内格子与主机一致。
4. 从客户端点发射、选目的地、往返、召集乘员：都变成请求，主机执行后客户端界面跟上；飞行进度条平滑；降落后货物、燃料与主机一致。
5. 看一会儿别的星球再切回：格子差异会在十几秒内被修好（`resync` 汇总的修复数增加），不出现整档 Hard Sync。
6. 任一项出问题：先用 §4 的开关单独关掉对应功能继续玩，记下时间点，事后取两边 `Player.log` 和 `harness\`。
7. 每次出现崩溃画面：记录画面上的第一行，取客户端 `Player.log` 中第一条 `[ERROR]` / `Exception` 及前后 50 行。
