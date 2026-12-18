# Slice 4c：极限工程运行时测试台（rigs）— 进度

## 阶段 2 结论（2026-12-19，188 实机 A/B，分支 `feat/s4c-rigs2`）

- 最终一轮 `r188-s4c2-7.log`（代码 `a3b1cfd8`；默认引擎：原版窗口主机 + 无头 OniMoono 客户端；仓库存档；`-NativeMirror both -Seconds 60 -Steps rigs,logictick,conduitfreeze`，脚本由 `run-guarded.ps1` 守护存档）。**nativemirror=1：6 台的评审限值除两项「门开/关次数相等」外全部 PASS**（magmadrip 主机 42 / 客户端 43 次开门，boiler 73 / 135 次，两端闩锁完全相同）；第 8 类精细管道格（pump 台）3/3 在 0.1 K 内（最大 0.022 K）；第 7 类逻辑 tick `failures=0`；第 8 类管道冻结 `failures=0`（仓库存档里没有精细格，0.1 K 由 pump 台给出）。两个模式下所有「两模式」项（主机物理与复制）都 PASS；两端 Player.log 无 `[ERROR]`；存档守护：存档未变，新存档文件已删。
- 阶段 1 的工具在 188 上有 7 处让结果不可信的问题，已修（下表「修了什么」），只改测试台 / 探针 / 比较 / 场景，不改同步行为、协议仍 39、无新 Harmony 补丁。最要紧的两处：天空是太空区，原生步进把箱里的气体液体全删了（阶段 1 的箱子在客户端和主机上都会空掉）；岩浆台 0.4 s 气闸通常漏不下岩浆、原生 sim 也不为穿门的岩浆产生下落粒子，液滴各项只能 FAIL（改为滴落器）。
- 真实分歧（mirror=1，未放宽任何限值，详见下节）：① 短脉冲气闸的开门次数——闩锁同步正确，但门自己的状态机在两端各自决定短脉冲开不开，主机没开时没有包纠正客户端（mirror=0 同样）；② 钢砖温度就是格子温度，走单元流普通 2 K 阈值，间歇性超过评审 0.5 K（0.68–0.97 K，最终一轮 0.24 K 通过）。
- 8ka 门禁（`a3b1cfd8`）：3 个项目 0 错误、NEWWARN 0 / 0 / 0，core tests 781 passed 0 failed（`RigCompareTests` 10 项，扩充），Harmony/Cecil 审计 1357 类 0 unresolved、11948 处成员引用 0 unresolved、`AUDIT_ERRORS=0`，web panel 9/9；`ONI_Together.dll` sha256 `1a725002924566bd5b5e17f81a5d874f33eb930016285b173b70d3414dbafaac`。
- 188 日志（本机 `/tmp/c188/`）：`r188-s4c2-1`（`075475c6`，太空区）、`-2`（zone 修复后首轮 A/B）、`-3`/`-4`（岩浆探针，未提交的调试脚本）、`-5`（`-Rigs` 逗号问题）、`-6`（滴落器 2 列版 A/B）、`-7`（最终）。

### 每台结果（最终一轮 `r188-s4c2-7.log`，end 阶段；t0 / mid 同项无一 FAIL）

mirror=1 列是评审限值的判定；mirror=0 是对照（客户端自己的 sim 在跑），只有标「两模式」的主机物理 / 复制项计入失败，其余打印 ok / BAD。

| 台 | 限值 | mirror=1 | mirror=0（对照） |
|---|---|---|---|
| vacuumfood | 主机真空、客户端非真空的格 0 | PASS（0） | ok |
| | 冷藏级别 / 气氛品质两端相同 | PASS（6 件；CO2 库的 MushBar 240 → 256.83 / 256.75 K，两端同时 Frozen → Refrigerated；最大温差 0.87 K，itemStream=present） | ok |
| | CO2 库质量 1 % | PASS（52.500 / 52.496 kg，0.008 %） | t0 BAD（48.596 kg，7.4 %），mid / end ok（0.50 % / 0.14 %） |
| | 主机真空库无气体（两模式） | PASS | PASS |
| liquidlock | 元素 0 差 | PASS（0/83） | ok |
| | 薄液每格 max(1 g, 2 %) | PASS（0/13 超限，最大 1.45 g） | ok |
| | 液封不破（主机两模式 / 客户端） | PASS（左右区外来气体 0） | 主机 PASS，客户端 ok |
| doorcompress | 封闭腔流体质量 1 % | PASS（7256.613 / 7256.604 kg） | ok（0.000 %） |
| | 每扇门开/关次数相等 | PASS（3 扇，378 / 378 次，闩锁 189 / 189） | ok（378 / 378） |
| magmadrip | 门开/关次数相等 | **FAIL**（主机 42 次开门，客户端 43 次；开门请求 43 / 43，闩锁 86 / 86） | ok（两端都只开了 1 次，请求 42 / 42） |
| | 液滴（质量 5 %，事件 max(1, 10 %)） | PASS（473 / 473 事件，946.0 / 946.0 kg） | ok（101 / 101，202.0 / 202.0 kg） |
| | 元素 0 差（岩浆 / 火成岩） | PASS（0/44） | ok |
| | 板与砖温差 ≤ 0.5 K | PASS（最大 0.242 K，stream=present；见真实分歧 2） | mid BAD（0.996 K），end ok（0.016 K） |
| | 主机有滴落（两模式） | PASS | PASS |
| pump | 出口管道每格元素 0 差 | PASS（19 格，最大温差 0.02 K） | ok |
| | pool / outlet 质量 1 % | PASS（0.168 % / 0.059 %） | ok |
| | 主机出口腔进液（两模式） | PASS（1538 kg） | PASS |
| | 第 8 类：精细管道格 ≤ 0.1 K | PASS（3/3 有内容物，最大 0.022 K） | ok（3/3，最大 0.019 K） |
| boiler | 元素不一致 ≤ 0.1 % | PASS（0/65） | ok |
| | 相变点 3 K 内 \|ΔT\| ≤ 0.3 K | PASS（1 格，0.005 K；t0 / mid 无此类格，SKIP） | end BAD（1/2 格，蒸汽 375.05 / 375.86 K） |
| | ch0 / ch3 队列 P95 ≤ 8 | PASS（P95 2 / 0，max 7 / 3） | ok（P95 2 / 0，max 86 / 1） |
| | 主机有蒸汽（两模式） | PASS（42 格） | PASS |
| | 门开/关次数相等 | **FAIL**（主机 73 次开门，客户端 135 次；开门请求 156 / 156，闩锁 312 / 312） | BAD（65 / 129 次开门，请求 156 / 156） |

两端 Player.log 无 `[ERROR]`；`RIGS RESULT failures=2`（即上表两项门计数）。

### 真实分歧（mirror=1，未放宽任何限值）

1. **短脉冲气闸的开门次数**（boiler 0.2 s / 1.0 s，magmadrip 0.4 s / 4 s）。两端闩锁（控制状态变化）完全相同（boiler 312 / 312，magmadrip 86 / 86：Slice 3c 的逻辑 tick 捆包和门闩锁事件全部到达、各用一次），但门自己的状态机（locked → unlocking 动画 → closed → opening 动画 → open；下一个闩锁在动画中途到达时这次就不开）在两端各自决定一个短脉冲能不能开门：
   - boiler：主机在 156 次开门请求里开了 73 次，客户端开了 135 次（最终一轮）；之前三轮 38 / 57、38 / 69、32 / 52；mirror=0 同样（65 / 129）。
   - magmadrip：42 / 43（另三轮 21 / 22、22 / 22、22 / 22）；doorcompress（1.5 s）三轮都完全相同。
   - 机制：主机的 `DoorOpenState` 只在主机门真的开 / 关时发送（`Door_SetWorldState_Patch`），主机这次没开时没有任何包纠正客户端。mirror=1 下客户端门的 Dig / 置换是放行的结构写入，客户端那两格会短暂打开（之后由主机单元流 / 下次关门盖回），画面上就是主机没开而客户端开了的门。
   - 证据：`r188-s4c2-7.log` 的 `NOTES boiler_m1 end` / `NOTES magmadrip_m1 end`（含两端闩锁、开门请求、状态机状态、供电都为 True），以及 `r188-s4c2-2/6.log`；每轮 end 阶段（保持 + 5 s 后暂停测量）。
2. **砖（`MetalTile`）温度 = 格子温度，单元流普通阈值 2 K**。Slice 3a 的 Fine 只覆盖相变点 3 K 内、薄液、薄气，Hot 只覆盖落水落点一圈 5 步，所以落点之外的钢砖格最多可差 2 K。`r188-s4c2-6`（滴落器 2 列版）mirror=1：mid 主机 631.17 K、客户端 630.20 K（0.97 K），end 0.68 K，超过评审 0.5 K；同时导热板（ThermalBlock，4b 精细 0.2 K）只差 0.016–0.024 K。最终一轮砖泡在 1940 K 岩浆池里，差 0.242 K 通过；mirror=0 同项 mid 0.996 K。即间歇性超限，取决于砖格最后一次发送时的偏差。

### 第 7、8 类（同一轮，`-Steps logictick,conduitfreeze`，各自起实例）

- 第 7 类 `scenario_logic_tick.ps1 -NativeMirror 1`：`RESULT failures=0`。上升 / 下降沿按主机逻辑 tick 两端完全相同：s1p23 41/41、s1p11 103/103、s3p23 123/123、s1door 4/4、s1pause 50/50、s1back 41/41；门每个闩锁只用一次（控制状态变化两端相等）；ch3 P95 1；客户端 0 迟到 tick、0 重放错误；慢窗（2.0 / 3.0 s）门 0 冲突。快窗 s3p23 门冲突 4（主机开 0 / 关 1，客户端开 2 / 关 3，按设计只打印），与上面锅炉门是同一现象。s1pause 的世界暂停在仓库存档上 SKIP（没有分世界时间线）。对照 `-NativeMirror 0` 同样 `RESULT failures=0`（s1p23 40/40、s1p11 74/74、s3p23 123/123、s1door 4/4、s1pause 50/50、s1back 41/41；s3p23 门冲突同为 4）：逻辑 tick 捆包不依赖原生镜像。
- 第 8 类 `scenario_conduit_freeze.ps1 -NativeMirror 1`：`RESULT failures=0`（36 PASS）。冻结窗口重新对相比 0.941（1x）/ 1.016（3x）、相位冲突 0；暂停后视野内管道（最忙块 ±10 格）49 格两端元素全同、最大温差 0.025 K；精细格 0 个 → 0.1 K 一项 SKIP（仓库存档那里没有管道温度传感器 / 液温调节器）。0.1 K 限值由 pump 台实测：3/3 有内容物的精细格，mirror=1 最大 0.022 K，mirror=0 0.019 K（泵交替抽水和石油，传感器那几格的液体被 260 K 钢砖从约 339.7 K 冷到 334.6–336.9 K，`r188-s4c2-4` 探针）。对照 `-NativeMirror 0` 同样 `failures=0`（35 PASS，管道 49 格元素全同）：管道冻结（Slice 3b）与原生镜像无关。

### 修了什么（只改测试台 / 探针 / 比较 / 场景，不改同步行为）

| 提交 | 问题（188 证据） | 修法 |
|---|---|---|
| `d0344aff` | 天空是太空区（sim zone 255），原生步进删掉其中的气体和液体：CO2 库 52.5 kg → t0 20.3 kg → mid 0；doorcompress 7200 kg 水在 t0 前就没了；液封托盘全空（`r188-s4c2-1`） | `rig make` / `rig box` 把整箱设 zone 0（背墙 `ZoneTile` 的同一调用）；新命令 `rig zone`（两端），场景每次 make 后对客户端也执行 |
| `be4f6073` | 砖（`SimCellOccupier`，`UseStructureTemperature=false`）的 PrimaryElement 终身停在建造温度，板温检查比的是两个 300 K 常数 | `rig dump` 对砖记它所在格子的温度（`CellTemp`） |
| `14869a08` | boiler 门计数两端差很多，看不出是闩锁丢了还是门自己的状态机 | dump 记每扇门的闩锁（控制状态变化）次数、开门请求、`Operational` / `IsPowered`、状态机状态；end 加诊断项「door latches equal」，门的 NOTES 带两端闩锁（计数限值不变） |
| `46b18907` | 仓库存档移动最多的块附近没有精细管道格（Slice 3b 记录 fineCells=0/0），第 8 类的 0.1 K 只能 SKIP；4b 在时，阈值 1 K 以下"没动"的物品被当成「等 4b」豁免 | pump 台兼做第 8 类（340 K 池、两块 260 K 钢砖、液体管道温度传感器，只算两端都有内容物的精细格）；物品按建筑同样规则判 `itemStream`，只在 `absent` 时豁免 |
| `ceee148c`、`a3b1cfd8` | 0.4 s 气闸漏不下岩浆（22 次开门后储液 5×1800 kg 不变）；0.6 / 0.8 / 1.0 s 第一两次开门倒下约 8 t；这股流是逐格移动，原生 sim 不产生下落粒子（真空、CO2 竖井都是 0）→ 液滴各项只能 FAIL（`r188-s4c2-3/4` 探针） | 气闸保持 0.4 s / 4 s；加滴落器：运行时主机每 0.4 s 游戏时间按 `Dumpable`（复制人倒瓶）的调用 `FallingWater.AddParticle` 投 2 kg 2000 K 岩浆，轮流投在气闸下一行的 5 列，已冻成岩石的投放格跳过（2 kg 滴在 300 K 板上冻成火成岩柱，柱顶到投放格后 AddParticle 会把岩浆放到关着的门上面的储液里） |
| `a3b1cfd8` | boiler「主机有蒸汽」在 mid 检查：0.2 s 脉冲能否让水过门是门状态机的竞态，三轮里有一轮 mid 时主机蒸汽室还空着 | 该项（两模式）在 end 检查，mid 打 SKIP |
| `b1ee78ec` | `powershell -File`（`run-guarded.ps1`）不把 `-Rigs a,b` / `-Steps a,b` 解析成数组，场景收到一个叫 "magmadrip,boiler" 的台 | 场景按逗号拆分 |

### 阶段 1「尚未验证」清单的答案

1. 天空里找得到空矩形（世界 0，y≈255–266，x 5–98，cost=0），墙与内部在客户端照单元流出现（各台 t0 缺格 0、元素差 0）；但天空是太空区，见 `d0344aff`。
2. 客户端照 `BuildCompletePacket` 建出的门、砖、线、泵、传感器全部在（缺建筑 0）；两端门 `Operational` / `IsPowered` 都是 True（DevGenerator 供电）；定时器保持 / 运行两端闩锁次数相同；pump 的 19 格管道两端都在。
3. 液滴：原生 sim 不为穿门的岩浆生成下落粒子，见 `ceee148c`；滴落器之后两端事件 / 粒子 / 质量逐个相同（最终一轮 mirror=1 473 / 473 事件、946.0 / 946.0 kg，mirror=0 101 / 101、202.0 / 202.0 kg；`r188-s4c2-6` 246 / 246、249 / 249），10 % 容差没有用到。
4. end 门计数：doorcompress（1.5 s）每轮相等；magmadrip（0.4 s）四轮里三轮相等、最终一轮差 1；boiler（0.2 s）每轮都不等。都是真实分歧 1（上节）。
5. 岩浆没有在门上方凝固（储液 1990–1998 K，门 1898–1995 K）；客户端门按包里的温度建（两端门温度差 ≤ 0.1 K）。0.4 s 脉冲在三轮里一滴岩浆都没漏下（`ceee148c`）；最终一轮 mirror=1 那台的储液却在 mid 前倒进了竖井（9000 → 1379 → 749 kg，竖井成了 1940 K 的岩浆池，滴落全落进液体，堵 0 次），mirror=0 那台门在 42 次请求里两端都只开了 1 次、储液不动、5 个投放格冻成岩石（滴 101 次、堵 364 次）。台子本身的物理每轮不同，但每轮内两端的格子、元素、液滴都一致。
6. `-Server`：本阶段未跑。
7. CO2 库 240 K 的 MushBar：4b 下 PASS。最终一轮（`-Seconds 60`）主机 240 → 256.83 K、客户端 256.75 K，两端同时由 Frozen 变 Refrigerated；`-Seconds 30` 的轮次只到 251.85 K，还没跨过 255.15 K。
8. 第 8 类：仓库存档移动最多的块（`best=100168`，液体 12 格在流动）±10 格内没有精细管道格，`scenario_conduit_freeze.ps1` 的 0.1 K 一项两模式都 SKIP；改由 pump 台的管道温度传感器给出（3 格，≤ 0.022 K）。

## 结论（2026-12-19，阶段 1）

- 分支 `feat/s4c-rigs`（基于 `feat/sim-edge-p2@e46889a1`）：6 个测试台 + 测量/比较命令 + `scenario_extreme.ps1`，第 7、8 类复用现有场景加 `-NativeMirror`。只加测试工具，不改同步行为，协议仍为 39，无 Harmony 补丁。
- 8ka 门禁：见文末「验证」。
- **全部运行时行为尚未在 188 验证**（阶段 2）。纯比较逻辑有 core tests（`RigCompareTests`，10 项）。

## 文件

| 文件 | 内容 |
|---|---|
| `ONI_Together/DebugTools/RigHarness.cs` | `rig` 命令分发；找空地、封箱、刷格、即时建造、物品、门、定时器 |
| `ONI_Together/DebugTools/RigLayouts.cs` | 6 个测试台的地图与零件；`rig make` |
| `ONI_Together/DebugTools/RigProbe.cs` | `RigRuntime`（每帧计数：门、液滴）；`rig watch/dump/compare` |
| `Shared/Sync/RigCompareRules.cs` | 纯比较逻辑与评审限值（无游戏类型） |
| `tests/ONI_Together.Core.Tests/RigCompareTests.cs` | core tests |
| `tools/runtime-harness/scenario_extreme.ps1` | A/B 场景 |
| 共享文件（最小改动） | `TestHarness.cs` 一个 `case "rig"`；`Program.cs`、测试 csproj 各一行；`scenario_logic_tick.ps1`、`scenario_conduit_freeze.ps1` 加 `-NativeMirror`（默认 -1 不变） |

## 机制

- **封箱**：主机 `SimMessages.ReplaceElement`（沙盒笔刷同一调用）刷 Unobtanium 墙（不可破坏、导热 0）与真空内部。`rig find` 用前缀和找世界内无任何对象、无 Unobtanium、不在顶部边界带的矩形，真空天空优先（代价：真空 0、气体 1、液体/固体 8），从上往下取第一个代价 0 的；已登记的测试台外扩 2 格避让。
- **sim 区域（阶段 2）**：天空是太空区（sim zone 255），原生步进会删掉其中的气体和液体。`rig make` / `rig box` 先把整箱设为 zone 0（背墙 `ZoneTile` 的同一调用 `SimMessages.ModifyCellWorldZone`）；zone 是本机原生状态，没有包同步，所以场景在每次 make 后对客户端也执行 `rig zone`（mirror=0 时客户端自己的 sim 会步进）。
- **即时建造**：主机 `BuildingDef.Build`（与 `RocketCommands.BuildPad` 相同）+ 已完工工地会发的 `BuildCompletePacket`；客户端照包 `def.Build`，不校验位置（避免格子还没同步到时建失败）。电线/逻辑线/管道按集合内相邻格设连接（`KAnimGraphTileVisualizer.Connections`，同 `Constructable.FinishConstruction`），连接标志随包发出。
- **物品**：`KInstantiate` 后、激活前设温度，主机 `Pickupable.OnSpawn` 的通告带质量与温度；`rig make` 1.5 s 后再放（格子已存在）。
- **门计数**：每帧采样 `Door.IsOpen()` 与控制状态（门两次变化至少隔 0.5 s 关门延迟），不挂钩；客户端门被重建时按格子重新绑定。阶段 2 另记控制状态变化（主机逻辑闩锁）次数、其中进入 Opened 的次数（开门请求），dump 带门的 `Operational` / `EnergyConsumer.IsPowered` 与状态机状态；end 阶段在计数限值旁加一项诊断「door latches equal」（只看 Slice 3c 闩锁，计数限值不变）。
- **液滴计数**：每帧读 `FallingWater.physics`；粒子只受重力、x 终生不变，上一帧没有的 x 即新粒子；同帧同列的新粒子算 1 个事件（一次 `AddParticle` 会拆成多个粒子，主机与客户端拆法随机，故比质量与事件数，不比粒子数）。
- **测量**：主机 `toggle` 暂停，两端都 `paused=True` 后等 2 s，两端 `rig dump`，主机 `rig compare`，再取消暂停。门/液滴计数只在 end（定时器保持关闭并等待 `-SettleSeconds` 后）检查，mid 只打印。
- **4b 建筑温度流检测**：比较时带上 t0 的两端 dump；主机板温变化 > 0.5 K 而客户端变化 < 0.05 K → `stream=absent`，板温检查记 SKIP（Slice 4b 未合入时的预期）；客户端跟随 → `present`，按 0.5 K 检查。物品同理：主机温度变了而客户端没变的物品不计冷藏级别不一致，单独 SKIP 提示需要 4b。阶段 2：物品也按同样规则判定 `itemStream`，只有 `absent` 时才豁免（4b 在时，阈值 1 K 以下"没动"的物品不再被当成"等 4b"）。

## 命令（格子可写索引或 `x,y`）

```
rig find W H [WORLD]                         空矩形 -> rect=X0,Y0,X1,Y1
rig zone X0 Y0 X1 Y1 [ZONE]                  两端：sim zone（默认 0；255 = 太空，原生步进删气液）
rig box X0 Y0 X1 Y1 [WALL] [TEMPK]           封箱：边框 WALL（默认 Unobtanium），内部真空
rig paint X0 Y0 X1 Y1 ELEMENT KG [TEMPK]     逐格刷元素/质量/温度
rig item CELL PREFAB [TEMPK] [UNITS]         放物品（食物等）
rig place PREFAB CELL ELEMENT [ORIENT] [TEMPK]   即时建造
rig wire PREFAB ELEMENT CELL CELL ...        相连的 Wire / LogicWire / LiquidConduit
rig door CELL auto|open|locked               QueueStateChange（门补丁同步）
rig timer CELL ON OFF                        定时传感器开/关秒数
rig make KIND [X Y] [as=NAME] [world=W] [on=S] [off=S] [force]   整台（定时器保持关闭）-> rig_NAME.json
rig run NAME [ON OFF] | rig hold NAME | rig list | rig info NAME
rig watch X0 Y0 X1 Y1 | off                  两端：每帧门与液滴计数（重置）
rig dump TAG X0 Y0 X1 Y1                     两端：格子、建筑、门、物品/腐烂、管道、液滴 -> rigdump_TAG.json
rig compare HOST_JSON CLIENT_JSON TAG [phase=t0|mid|end] [base=H0,C0]   -> rigcmp_TAG.json + 一行摘要
```

## 六个测试台（`U` 墙，`.` 真空，`D`/`T` 门/砖下的格子；y 从下往上，左下为原点）

### 1 vacuumfood（15×7）真空库 / CO2 库
```
UUUUUUUUUUUUUUU
U.....UcccccccU   c = CO2 1.5 kg 270 K
U.....UcccccccU
U.....UcccccccU
U.....UcccccccU
UF.F.FUcFcFcFcU   F：MushBar 240 K、Meat 266 K、CookedMeat 300 K（两库各一套，x=1,3,5 / 8,10,12）
UUUUUUUUUUUUUUU
```
限值：主机真空而客户端非真空的格数 = 0；每件食物 `Rottable.RefrigerationLevel` 与 `AtmosphereQuality` 两端相同；CO2 库气体质量 1 %；主机真空库无气体（两模式）。

### 2 liquidlock（17×8）液封
```
UUUUUUUUUUUUUUUUU
UoooooooUhhhhhhhU   o = O2 1 kg，h = H2 0.5 kg
...（共 5 行）
U12345UabcU67890U   1-5：水 50/150/300/450/700 g；6-0：石油 700…50 g；a b c：坑中水滴 15/30/45 g（墙下的 3 格坑）
UUUUUUUUUUUUUUUUU
```
限值：元素 0 差；液体每格质量误差 ≤ max(1 g, 2 %)；液封不破：left 区无非 O2 气体、right 区无非 H2 气体（主机：两模式；客户端：mirror）。

### 3 doorcompress（12×9）门压缩封闭腔
```
UUUUUUUUUUUU
UccccccccccU   c = CO2 2 kg
UccccccccccU
UccccccccccU
UUDDUUUDDUUU   两扇横向气闸（PressureDoor R90，钢）
UooooDoooooU   o = O2 1 kg；中间竖向气闸（立在水里）
UwwwwDwwwwwU   w = 水 400 kg
UwwwwUwwwwwU
UUUUUUUUUUUU
```
一个定时器（1.5/1.5 s，铜）经逻辑线驱动三扇门，DevGenerator 供电。限值：封闭腔（内部全部）流体总质量与主机差 ≤ 1 %；每扇门开/关次数相等（end）；主机门在动（两模式）。

### 4 magmadrip（7×12）0.4 s 岩浆滴落 + 换热
```
UUUUUUU
UmmmmmU   m = 岩浆 600 kg 2000 K（3 行）
UUDDUUU   横向气闸 R90（钢，1900 K 建造，防止冷门冻住岩浆）
U.....U   竖井 5 格（定时器 (5,6)、DevGenerator (5,5)，钢线穿过滴落列）
U.....U
U.....U
U.....U
U.....U   (2,2)(3,2)：导热板 ThermalBlock（钢）
UUTTUUU   (2,1)(3,1)：钢砖 MetalTile
UUUUUUU
```
定时器 0.4 s 开 / 4 s 关（门关延迟 0.5 s，关得太短门不会关）。限值：门计数相等；液滴（质量 5 %、事件 max(1, 10 %)）；元素 0 差（岩浆/火成岩）；板与砖温差 ≤ 0.5 K（4b 缺失时 SKIP）；主机有滴落（两模式）。

阶段 2：188 探针表明 0.4 s 脉冲通常漏不下岩浆（22 次开门后储液 5×1800 kg 不变；最终一轮 mirror=1 例外，储液在 mid 前倒下），0.6 / 0.8 / 1.0 s 第一两次开门就倒下约 8 t；这种流动是逐格移动，原生 sim 不产生任何下落粒子（真空或 CO2 竖井都是 0）。所以加了**滴落器**：运行时（`rig run` 开，`rig hold` 关）主机每 0.4 s 游戏时间在气闸下一行 (1..5,6) 轮流投放 2 kg 2000 K 岩浆（已冻成岩石的投放格跳过、记为 blocked），调用 `Dumpable`（复制人倒瓶）的同一 `FallingWater.AddParticle`，主机的落水补丁照常发给正在看的客户端。气闸保持 0.4 s / 4 s（门计数、热门上的岩浆）。砖（`MetalTile`，`SimCellOccupier`）的温度是格子温度：`rig dump` 对砖记格子温度（`CellTemp`），PrimaryElement 终身停在建造温度。

### 5 pump（14×9）液泵 / 单元素分离
```
UUUUUUUUUUUUUU
U......T.....U   T：钢砖，管道从这里穿过隔墙
U......U..T..U   (10,6)(10,5)：260 K 钢砖，竖管从中穿过（阶段 2，第 8 类）
UppppppU..T..U   p = 石油 500 kg（阶段 2：340 K）
UppppppU.....U
UwwwwwwU..S..U   w = 水 600 kg（340 K）；液泵 2×2 在池底 (2,1)；S：液体管道温度传感器 (10,3)
UwwwwwwU.....U
UwwwwwwU..V..U   V：液体出口 (10,1)
UUUUUUUUUUUUUU
```
限值：出口管道每格元素 0 差；pool / outlet 两腔质量 1 %；主机出口腔在进液（两模式）。

阶段 2 兼做第 8 类（管道冷却，精细管道格 ≤ 0.1 K）：仓库存档移动最多的块附近没有精细管道格（Slice 3b 的 188 记录 fineCells=0/0），`scenario_conduit_freeze.ps1` 那一项只能 SKIP。现在池子 340 K，出口腔竖管穿过两块 260 K 钢砖 (10,5)(10,6)，(10,3) 有液体管道温度传感器（本格加四邻为 Slice 3b 精细格）；检查只算两端都有内容物的精细格（`FinePipeFilled`）。

### 6 boiler（9×12）高频相变锅炉
```
UUUUUUUUU
UoooooooU   O2 气袋：定时器 (1,10)、DevGenerator (2,10)
UwwwwwwwU   水 500 kg 300 K
UwwwwwwwU
UUUDDUUUU   横向气闸 R90，0.2 s 开 / 1.0 s 关
U.......U   蒸汽室（初始真空）
...（共 5 行）
UIIIIIIIU   铁 1000 kg 1000 K
UUUUUUUUU
```
限值：元素不一致 ≤ 0.1 % 非墙格（小箱子即 0）；距相变点 3 K 内的格子 |ΔT| ≤ 0.3 K；主机 netstats `cellSync.clients[].reliableLatest` 的 ch0 / ch3 队列深度 P95 ≤ 8；主机有蒸汽（两模式）。

## 7、8 类

- `scenario_logic_tick.ps1 -NativeMirror N`：客户端进游戏后主机 `synccfg nativemirror=N` 并等客户端生效，其余不变。
- `scenario_conduit_freeze.ps1 -NativeMirror N`：同上；结束前暂停，`rig dump` 移动最多的 16×16 块周围 ±10 格的管道，检查每格管道元素相同、精细管道格（温度传感器/恒温器附近）|ΔT| ≤ 0.1 K；没有精细格则 SKIP。
- `scenario_extreme.ps1 -Steps rigs,logictick,conduitfreeze`：测试台会话结束后在同一进程依次跑（各自起实例、查日志、存产物）；mirror=0 的结果只打印（对照）。

## 用法

```
scenario_extreme.ps1 [-Rigs vacuumfood,pump] [-Seconds 60] [-NativeMirror 1|0|both] [-Server] [-Save PATH [-Claim]]
                     [-Steps rigs,logictick,conduitfreeze] [-World N] [-SettleSeconds 5] [-AllowErrorPattern ...]
```
输出：`MAKE`、`RIG <name> mirror=<n> <phase> :: <指标>`、逐项 `PASS/FAIL/SKIP/INFO`、`QUEUE`、`NOTES`（前 16 个不一致），最后 `RESULT failures=N`；任一 Player.log 出现 `[ERROR]` 即失败。

## 尚未验证（阶段 2 在 188 上做；答案见上文「阶段 1『尚未验证』清单的答案」）

1. 天空里是否找得到空矩形；Unobtanium 墙在客户端是否正确出现（单元流 + 结构写入）。
2. 客户端照 `BuildCompletePacket` 建门/砖/线/泵后网络是否连通（逻辑线、电线、管道连接标志）；DevGenerator 供电、定时器保持/运行。
3. 液滴计数假设（x 不变）与事件数在两端的一致程度；10 % 容差是否够。
4. end 阶段门计数是否严格相等（保持 + 5 s 是否足够收敛）。
5. 岩浆是否在门上方或竖井里过早凝固堵住；气闸 1900 K 建造是否被客户端照样建出（包里带温度）。
6. `-Server`（专用服）下暂停是否被策略放掉（会打 WARN 并在线测量）。
7. CO2 库里 240 K 的 MushBar 升温跨越 255.15 K：4b 之前预期 SKIP「需要 4b」，4b 合入后应 PASS。
8. 第 8 类：存档里移动最多的块附近是否有精细管道格。

## 验证（8ka）

`gate-s3.sh s3c feat/s4c-rigs`，代码最终提交 `d1945e69`（之后只改了脚本与文档）：

- BUILD ONI_Together / ONI_Together_API / ONI_Together_DedicatedServer：exit 0，errors 0，NEWWARN 0 / 0 / 0
- core tests：766 passed, 0 failed（新增 `RigCompareTests` 10 项）
- Harmony/Cecil 审计：1355 个 `[HarmonyPatch]` 类 0 unresolved，11838 处游戏成员引用 0 unresolved，`AUDIT_ERRORS=0`
- web panel：typecheck / build / test exit 0，pass 9 fail 0
- `ONI_Together.dll` sha256 `3d34a337667c74b7e2484b9a1e7f3cca3c7128e6170a4ac4d5bb013850459996`（8348160 字节）
- 三个 `.ps1` 用 PowerShell 解析器检查语法：0 错误（只做了静态解析，未运行）。
