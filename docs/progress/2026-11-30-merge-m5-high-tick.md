# 合并 M5 高频同步切片 1 到 `liweijin`（2026-11-30）

- 来源：`origin/m5/high-tick` @ `5cf86829`（基于 `ca37b898`，5 个提交，设计见 `docs/progress/2026-11-30-m5-high-tick.md`）；目标：`liweijin` @ `0c661ad0`（命令管线合并后，协议 8）。
- 目的：先把"多少流量、多大延迟、漂移多少"测出来，再看按兴趣发复制人和按玩家发格子差量是不是真的降了延迟和漂移、没有回归。
- 提交（临时分支 `merge/m5-high-tick`，验证后快进 `liweijin`）：`e22f97a7`（合并 + 协议 9）、`1fb667ce`（护理包只在主机生成、测量指标、场景修正）、`cb77f5e7`（别的星球的复制人快照只在有变化时发），以及文档提交。
- 结果：8ka 0 错误、警告不变（530 / 去重 265）、核心测试 **207/207**（187 + `HighTickSyncTests` 20）。188 测量（同一构建、`synccfg legacy` 对 M5 默认）：格子漂移在仓库存档和共享宇宙都明显下降（温度误差约降一个数量级，质量误差降 1–2 个数量级，元素不一致的区块约减半），代价是每个客户端多 20–33 KB/s 格子流量（受每人 48 KiB/s 预算封顶）和主机主线程每秒多 7–12 ms；复制人位置包延迟不变（受帧率限制，p50 约 30 ms）。共享宇宙里按星球发复制人原本反而多花流量，已修（§3.3）。护理包问题已修（§3.1）。回归结果见 §4.2。

## 1. 合并决定

### 1.1 冲突

文本冲突 4 个文件，全部两边都留：

| 文件 | 处理 |
| :--- | :--- |
| `ONI_Together/DebugTools/TestHarness.cs` | 命令注释：本分支的 `worlds … \| stories`、`dialogs`、`resolution`、`picker`、`immigration`、`commands` 之后接 `netstats`、`synccfg` / `world`、`cells` / `celldiff` 三行（去掉高频分支里重复的 `worlds` 行）。`case` 列表自动合并。 |
| `tests/ONI_Together.Core.Tests/Program.cs` | 同一行：`….Concat(ImmigrationTests.All).Concat(CommandTests.All).Concat(HighTickSyncTests.All)`。 |
| `tests/ONI_Together.Core.Tests/ONI_Together.Core.Tests.csproj` | `PlantBranchSlots.cs` 之后接 `TrafficCounters.cs`、`CellDigest.cs`、`CellSyncPlanner.cs`、`RateTiers.cs` 四个链接。 |
| `tools/runtime-harness/README.md` | 场景表保留本分支较新的 `scenario_universe.ps1`（监听 / `-Server`）、`scenario_claim_ui.ps1`、`scenario_immigration.ps1`、`scenario_commands.ps1` 四行，接上 `scenario_netsync.ps1`；命令示例和命令说明同样两边都留。 |

自动合并的 `Configuration.cs`：`ServerSettings` 里本分支的 `DedicatedServer`、`SharedUniverseStoryTraits`、`PerWorldImmigration`、`CommandPipeline` 之后接高频同步的 9 个键，默认值不变。

### 1.2 语义交点（读代码核对）

- **命令管线的格子检查**：命令的分类（`CellStates`）比较的是挖掘标记、工地、优先级等"标记层"，不读格子元素；格子差量只改元素 / 质量 / 温度，经 `WorldUpdatePacket.OnDispatched` 写进客户端 Sim，人工砖和 `doReplaceElement` 的格子照旧跳过。两者不冲突。`PlayerCommandAppliedPacket` 发给除发起者外的所有客户端、不按兴趣筛，格子差量按玩家发，也不冲突。
- **M3 的挖掘 / 拖地对账**（`RecentLocalDigs` / `RecentLocalMops`）：在 `WorldStateSyncer` 每 4 s 的"挖掘清单"和拖地对账里，M5 只替换了气体 / 液体扫描那一段（`CellDeltaSyncer.Enabled` 二选一），这两个对账在两种模式下都照常运行。挖完的格子现在最慢 250 ms（视口里）就以可靠的元素变化到达客户端（旧扫描 1.5 s × 负载倍率）。
- `ClientViewPacket` 走 `PacketSender.SendToHost`；命令管线在那里只拦 `BuildingConfigPacket`，不受影响。
- `WorldStateSyncer.Update` 的客户端分支多了一行 `WorldViewRegistry.ClientTick()`；`MultiplayerSession.RemoveConnectedPlayer` 多了 `WorldViewRegistry.Forget`，与身份服务的掉线处理并列。

### 1.3 协议 9

`ProtocolCompatibility.CurrentProtocolVersion = 9`（注释补一段）：新包 `ClientViewPacket` 改变包注册指纹；`WorldUpdatePacket` 改为逐玩家发、可能只因温度变化而发，看别的星的玩家收到复制人的低频 `SyncVarBatchPacket` 快照。`m4/rockets` 取 10、`m3/storage` 取 11（§6）。

### 1.4 编排方追加的 `m5/resync`（未合并）

合并进行中，编排代理要求改合 `origin/m5/resync` @ `85958994`（`m5/high-tick` 之上 12 个提交，区块摘要漂移修复，3 个新包），仍用协议 9。用户给本任务的指令明确写了"不要合并 `m5/resync`"，执行合并的命令也被权限系统拦下，所以本次只合了 `m5/high-tick`，`m5/resync` 留作下一步（需要用户确认；合并说明见 §6）。

## 2. 188 测量（`scenario_netsync.ps1`，构建 `1fb667ce`）

每轮：主机开服后 `synccfg legacy`（`DupeWorldInterest` 和 `CellInterestSync` 都关，等于 `ca37b898`）或 `synccfg m5`（默认），客户端加入，3 倍速跑 5 分钟，每 60 s 两边写一次 `netstats`（每类包 × 通道 × 方向）、暂停做一次 `cells` / `celldiff`（暂停期间的流量不计）。LiteNetLib，主机和客户端在同一台 188 上（`127.0.0.1`），所以 RTT 是 0、位置包年龄就是单程延迟加上帧间隔。两边帧率都在 31–32 fps（两个实例同机、2560×1440 全屏），帧时间看不出主机的额外开销，所以另记了各同步器的主线程耗时（`SyncStats` 每秒累计毫秒数，"Gas/Liquid" 在旧模式是旧扫描，在 M5 是 `CellDeltaSyncer`）。

- **仓库存档**：736×304、单颗星、643 个区块，主客都看起始星（复制人兴趣不起作用，测的是格子）。`runs\20261130-155231-netsync`（旧）、`runs\20261130-155949-netsync`（M5）。
- **共享宇宙**：种子 424244、1708×304、16 颗星、1803 个区块；主机看 w0，客户端认领并看着 w1。`ns-u-legacy` / `ns-u-m5`（运行目录同名带 `-netsync`）。

### 2.1 对比表（每列 5 次采样；流量是 5 分钟平均，漂移列出 5 次采样的范围）

| 指标 | 仓库 旧 | 仓库 M5 | 宇宙 旧 | 宇宙 M5 |
| :--- | ---: | ---: | ---: | ---: |
| 主机→客户端 总计 | 220 091 B/s | 258 035 B/s | 50 595 B/s | 70 635 B/s |
| `WorldUpdatePacket` 不可靠 + 可靠 | 7 964 + 1 225 | 35 382 + 7 227 | 1 770 + 251 | 19 684 + 2 251 |
| 复制人位置（`SyncVarPacket` 不可靠 + `SyncVarBatchPacket`） | 7 443 + 0 | 7 368 + 0 | 3 443 + 0 | 2 422 + 1 305 |
| `SyncVarPacket` 可靠（非 M5 管的部分） | 143 771 | 148 730 | 9 788 | 9 606 |
| 客户端→主机 总计 | 3 286 B/s | 3 280 B/s | 1 088 B/s | 1 085 B/s |
| 其中 `ClientViewPacket` | 8 B/s | 8 B/s | 8 B/s | 8 B/s |
| RTT（LiteNetLib，同机） | 0 ms | 0 ms | 0 ms | 0 ms |
| 位置包年龄 p50 / p95 / p99（ms，各次采样范围） | 30–32 / 42–46 / 48–96 | 30–32 / 42–50 / 50–130 | 32 / 36–40 / 46–252 | 30–32 / 34–46 / 44–246 |
| 主机帧率、帧时间 p50 / p95 | 31 fps，32 / 36–38 ms | 31 fps，32 / 35–38 ms | 32 fps | 32 fps |
| 主机 Gas/Liquid 同步耗时 | 2.1–2.6 ms/s | 12.0–14.8 ms/s | 0.5–1.4 ms/s | 7.0–8.8 ms/s |
| 主机 OxySync 耗时 | 30.4–32.4 ms/s | 30.4–33.8 ms/s | 0.9–1.7 ms/s | 1.7–3.0 ms/s |
| 元素直方图不一致的区块 % | 9.2 / 11.4 / 11.4 / 10.6 / 10.4 | 5.1 / 5.8 / 6.8 / 6.2 / 5.8 | 4.2 / 4.0 / 3.7 / 3.8 / 3.3 | 2.1 / 1.9 / 2.8 / 1.8 / 2.3 |
| 固体布局不一致 % | 0 | 0 | 0.06–0.28 | 0–0.06 |
| 总质量误差 % | 0.052 → 0.172（逐次增长） | 0.0008 → 0.0095 | 0.0003–0.0006 | 0–0.0001 |
| 逐区块质量误差 p95 % | 0.002–0.019 | 0.001–0.004 | 0 | 0 |
| 温度误差 质量加权均值 / p95（K） | 0.013–0.025 / 0.002–0.007 | 0.0003–0.001 / 0.001–0.003 | 0.0005–0.0018 / 0.002–0.004 | 0.0001–0.0002 / 0–0.001 |
| 温度误差最大（K） | 12.2–23.4 | 0.85–0.87 | 0.08–0.24 | 0.011–0.067 |
| 最差区块（最后一次采样） | 质量 w0 (8,11) 233 753 / 205 678 kg（12.0 %）；温度 w0 (6,11) 151.79 / 139.60 K | 质量 w0 (6,9) 3.4 %；温度 w0 (4,8) 304.29 / 303.44 K | 元素不一致只在 w0（16.7 %）和 w1（15.2 %） | w0 11.1 %、w1 10.6 %，其余 14 颗星 0 |

M5 格子同步的内部计数（`netstats` 的 `cellSync`，每分钟窗口）：

- 仓库：层级区块数 18 / 162 / 694；每分钟扫描 3304–3418 / 132–495 / 59 个区块，971 个 tick 里 939 个"预算用完"，低层级退避一直在上限 ×8；每分钟可靠 32k 条、不可靠 177k 条、只因温度 4–5k 条。**预算整个花在视口上**：视口里每 250 ms 约 15 % 的格子质量变化超过阈值（气体在流动），层级 1（同一颗星的其余部分）每分钟只扫到 132–495 个区块。
- 宇宙：层级区块数 8 / 190 / 1835；每分钟扫描 1616 / 6198 / 4316，983 个 tick 里 33 个受限（每 tick 64 个区块的上限），每分钟可靠 10k、不可靠 89k、只因温度 21k；预算没用满（约 22 KB/s）。
- 复制人兴趣（宇宙，修复前）：每分钟全速发送 366 次、跳过 378 次、快照 782 次。

### 2.2 判读

- **漂移**：M5 在两个场景的每一项都低于旧模式。仓库存档的旧模式质量误差逐次上涨（0.05 % → 0.17 %），温度最差区块差 12–23 K（只因温度变化从不发送）；M5 下质量误差低两个数量级、温度最差不到 1 K（阈值 1 K）。剩下的元素不一致集中在有复制人干活的星球（宇宙 w0、w1；其余 14 颗星 0），是"主客在暂停那一刻各自多走了几帧"加上最后一批在途更新，不是长期漂移（逐次不增长）。
- **延迟**：位置包年龄两种模式相同，p50 约等于一帧（31 fps 时 32 ms），p95 40–50 ms；p99 偶尔上百毫秒是个别帧卡顿（两种模式都有）。复制人兴趣不改看同一颗星的玩家的节奏，所以这里本来就不该变。RTT 同机为 0，Steam / 公网下的延迟没测。
- **代价**：格子流量每个客户端多 20–33 KB/s，被 48 KiB/s 预算封顶；主机主线程多 7–12 ms/s（31 fps 时每帧约 0.3–0.4 ms），帧率看不出差别。仓库存档的总流量里大头是与 M5 无关的可靠 `SyncVarPacket`（144–149 KB/s）和 `ToggleEffectPacket`（31 KB/s），M5 的增量约占 15 %。

### 2.3 调过但没有采用的默认值

预算全部花在视口的现象让人怀疑相对质量阈值太低（0.2 %），于是在仓库存档上用 `-MassRel` 各跑一轮（`ns-w-mr02`、`ns-w-mr01`）：

| `CellMassRelativeThreshold` | `WorldUpdatePacket` | 元素不一致 % | 总质量误差 % | 温度最大 K |
| :--- | ---: | :--- | :--- | :--- |
| 0.002（默认） | 42 609 B/s | 5.1–6.8 | 0.0008–0.0095 | 0.85–0.87 |
| 0.01 | 42 723 B/s | 5.3–6.4 | 0.0056–0.0137 | 0.61–1.07 |
| 0.02 | 43 003 B/s | 6.1–7.5 | 0.0026–0.0234 | 0.85–1.79 |

流量不降（不可靠更新每分钟仍约 17 万条：视口里的变化不是 0.2 %–2 % 的噪声，而是更大的流动），漂移反而略升，所以**默认值不改**。预算 48 KiB/s 是真正的上限；LAN 下没有问题，公网多人时按 §5 再测再定。

## 3. 修复的问题

### 3.1 主机打印小动物护理包，客户端自己多生一只（合并前就有，`1fb667ce`）

上次打印舱场景 67/68 的那一条：护理包是一个 `CarePackage` 对象（`CarePackageInfo.Deliver`，主机以 `TelepadEntitySpawnPacket` 发给客户端），它的状态机打开时调用 `CarePackage.SpawnContents` 生成内容；客户端收到的那份也会走到这里，于是生出一只只有客户端有的小动物，而主机生成的那只不会发给客户端（实体对账不管小动物，`Pickupable.OnSpawn` 的广播也跳过 `CreatureBrain`）。修复（`EntitySpawnSyncPatches.CarePackage_SpawnContents_Patch`，与孵化、成年、屠宰掉落同一模式）：客户端跳过 `SpawnContents`；主机在里面抓取 `Util.KInstantiate` 的结果，小动物（有 `CreatureBrain` / `Health`，或者不是可拾取物）用 `SpawnUtils.BroadcastSpawn` 发给客户端，物品仍走 `Pickupable.OnSpawn` 的广播。`CarePackage` 只有一个无参 `SpawnContents`（元数据核对过）。逻辑都绑在 Unity 对象上，没有核心测试；改为在场景里确定性地测：TestHarness 新增 `immigration package WORLD ID [QTY]`（仅主机，在那颗星的打印舱位置按 `Telepad.OnAcceptDelivery` 的方式投放护理包），`scenario_immigration.ps1` 在第 7 步之后投放 `SquirrelBaby x1`、运行 12 s、两边 `census` 对比（参数 `-PackageCritter`），然后才做逐对象 diff。上次失败的那轮里，主机护理包的 3 个 `Meter`（护理包图标的子对象）只在主机注册了 NetId，护理包销毁后就没了；所以新步骤让游戏跑到护理包打开、消失之后再比。

### 3.2 `scenario_netsync.ps1`（从未运行过）的问题

- 位置包年龄读的是 `positionAge`，报告里的键是 `positionAgeMs`，所以从来不会打印。
- `$script:Samples`（新加的每次采样记录）与循环次数 `$samples` 在 PowerShell 里是同一个变量（不分大小写），第一次采样就中止（"PSObject 不包含 op_Addition"，`ns-try`）；改名 `SampleRows`。中止时打印出错的位置。
- 没有保存 / 恢复屏幕设置和 `warehouse.sav`（主机在客户端加入时会写回存档）；现在开头保存、结尾恢复，中止时等被强制结束的进程退出后再恢复（第一次中止时 "save NOT restored"，之后 `restore_save_m4.ps1` 恢复并核对过）。
- 新增输出：每次采样的帧时间、各同步器主线程耗时、RTT、位置包年龄分位数（`SAMPLE n=…` 行），发送和接收分开的每类包合计（`TYPE …` 行），每次采样的漂移（`DRIFTROW` 行）。对应的指标是新加的：`NetStats` 的 `frameMs`（TestHarness 每帧记录 `Time.unscaledDeltaTime`，1 ms 一档）和 `syncCost`（`SyncStats` 每个指标的运行次数、累计和最长耗时，`netstats reset` 时清零）；旧格子扫描原来按整数毫秒记耗时，改成和 `CellDeltaSyncer` 一样的小数毫秒。

### 3.3 别的星球上的复制人：4 Hz 快照比 30 Hz 差量还贵（`cb77f5e7`，核心测试）

宇宙测量里，客户端看 w1、主机的复制人在 w0：复制人位置的不可靠 `SyncVarPacket` 从 3 443 降到 2 422 B/s，但新增的 `SyncVarBatchPacket` 快照 1 305 B/s，合计反而多 8 %。原因：差量只在复制人动了才发（站着不动时只有 1 s 心跳），快照却每 250 ms 无条件发一份完整状态。修复：快照槽到了，只有自上次快照以来确实有差量被扣下（`TrySendDelta` 跳过了某个玩家）才发（`OffWorldSchedule.MarkChanged` / `TakeDue`，核心测试"a slot sends only after a change"）；没变的槽计入 `unchangedSlots`。玩家切换到那颗星时仍立刻收到全部快照。修复后的宇宙测量见 §4.2。

## 4. 验证

### 4.1 8ka 构建与核心测试

脚本 `data/oni-together/oni_build_test_8ka_br.sh <bundle> merge/m5-high-tick <警告正则>`（控制机上），工作区 `~/oni-build/Oxygen_Not_Included_Together`（开始时在 `merge/m3-commands` / `ba50ff64`），bundle 从 `ba50ff64` 起算。

| 提交 | 内容 | 编译 | 警告（去重） | 核心测试 | `ONI_Together.dll` SHA-256 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `e22f97a7` | 合并 + 协议 9 | 0 错误 | 530（265） | **206/206**（187 + 19） | `3366b607abdad8a08bf4fd4c0fb20be79855af0c305df0fa27245aa4b0cb6d3b` |
| `1fb667ce` | §3.1、§3.2 | 0 错误 | 530（265） | 206/206 | `4f288432fa12ffc2d83c3eeef50eba74c84de7accff1fa56806429086ad2ae64` |
| `cb77f5e7`（最终代码） | §3.3 | 0 错误 | 530（265） | **207/207** | `cd67a802993c7608f2c934584b5bc6af0958d208d00501468d2a0c61f3da9fa1` |

警告正则命中的只有原有的 `SyncTests.cs(21,16) CS0219 MaxCellDelta`；Mod 输出 `minimumSupportedBuild: 764025`、`version: 0.8.1-alpha`、`APIVersion: 2`、`worldgen/clusters/OniTogetherSharedUniverse.yaml`。之后只有文档提交。

### 4.2 回归

本合并当时没有跑回归就进了实测分支 `fix/playtest-1`（`8b69a290` 之上的实测修复，协议 10）。回归在那条分支合并进 `liweijin` 时一并在 188 上跑完，结果和期间修掉的问题见 `docs/progress/2026-11-30-merge-playtest-1.md`。
