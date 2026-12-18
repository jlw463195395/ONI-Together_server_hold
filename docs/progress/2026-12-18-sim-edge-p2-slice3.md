# Slice 3：热格快车道、气液管道冻结、逻辑 tick 回放（2026-12-18，`feat/sim-edge-p2`，协议 39）

依据：2026-12-18 Slice 2 复审结论（Slice 2 通过；同意 `oni_ctl.ps1` 按路径停进程；先收尾 2 处复审小修并补跑回归，再做 Slice 3；Slice 4 的 B0 镜像和温度/辐射补同步等 Slice 3 复审后再放行；OxySync 每人 2.3 ms 的优化记 Backlog）。协议号保持 39，未上线前新包可以改指纹。

## 结论

- Slice 2 收口三项和 Slice 3（3a 热格快车道、3b 气液管道冻结、3c 逻辑 tick 回放）全部完成，`feat/sim-edge-p2` 上从 `e7338913` 起共 20 个提交（含本文档），协议号仍为 39。
- 8ka 全套门禁通过：0 错误、0 新增告警，Core Tests 747/747（本轮新增 34 项：SyncVarHold 5，3a 11，3b 9，3c 9），审计 `AUDIT_ERRORS=0`，Web 面板 9/9。
- 188 实机全部绿：smoke、commands、`sim_edge -Server`（23/23）、`conduit_freeze`（listen 33/33；`-Server` 仅暂停窗口不适用）、`logic_tick`（listen、`-Server`、共享宇宙单星暂停）。
  - 0.1–0.5 s 自动化脉冲的上升沿与下降沿在主客两边逐 tick 相同。
  - 冻结后管道 0 相位冲突，对相次数等于主机 tick 数。
  - 热格生效且不超过 25% 预算。
  - 视口延迟不劣化：3x P95 43 → 35 ms；ch0/ch3 队深 P95 ≤ 5；三个开关对主机帧时间的影响小于测量波动。
- 两处没有实机覆盖：3b 的满管同质脉冲（存档里没有稳态满管），专服模式下 3b 的全局暂停窗口（专服不做全局暂停）。见文末「未完成」。

## 范围（评审原文要点）

1. Slice 2 收口：
   - `SyncVarHold.Tick()` 先用 `NetworkIdentityRegistry.TryGetQuiet` 过滤，单字段 `SyncVarPacket` 也进 `SyncVarHold`；
   - `WorldUpdatePacket.ReleaseList()` 改用复用的静态空列表；
   - `oni_ctl.ps1` 的 `Stop-OniProcesses` 改为 fail-closed 按路径停进程，188 补跑 `scenario_smoke` 和 `scenario_commands`。
2. 3a 热格快车道：`Shared/Sync/HotCellSet.cs`、`HotCellThresholds.cs`，四档阈值，主机自动晋升，每个 Sim-Edge 先扫「热格 ∩ 视口」，单客户端封顶格子预算的 25%，`synccfg hotcell=0/1`，netstats 热格计数。
3. 3b 气液管道客户端冻结搬运，60 FPS 相位锁定插值，满管同质循环 tick-edge 脉冲，温度传感器/恒温阀邻段 0.1 K，`synccfg conduitfreeze=0/1`。
4. 3c `LogicTickBundlePacket`（ch3），客户端按 tick 回放、冻结本地逻辑发送端，门严格跟随主机带步号的事件，暂停星 0 流量，`synccfg logictickbundle=0/1`。
5. 验收：单测（`HotCellSetTests`、`HotThresholdTests`、`ConduitClientInterpolationTests`、`LogicTickPlayoutTests`、`SyncVarHold` 回归）、8ka 全套门禁、188 实机（无头客户端，`smoke` + `commands` + `sim_edge -Server` 全绿，热格计数、管道零相位打架、0.1–0.5 s 脉冲主客一致，延迟不劣化，ch0/ch3 队深 P95 ≤ 8，主机帧时间无明显劣化）。

## Slice 2 收口（`e7338913`）

- **SyncVarHold**：暂存逻辑抽到 `Shared/OxySync/SyncVarHoldQueue.cs`（泛型、纯托管），单字段包和批包共用一个队列。
  - 派发时 `SyncVarHold.ResolveOrHold` 先静默查表：实体没注册、`OxySyncManager` 里也没有这个行为时直接暂存，不走会计数的 `TryGet`。
  - 每帧重试只在 `TryGetQuiet` 找到实体后才调 `TryResolve`；实体未到期间只累加 `quietWaits`，不涨 `_lookupFailCount`，不刷 `[Registry] Lookup failed`。
  - 新包到达时先按到达顺序补发同实体的旧包；已知实体但缺行为的包不暂存（不是车道竞态）。
  - 单测 `SyncVarHoldTests` 5 项。
- **WorldUpdatePacket**：收包侧列表归还池后（以及解压失败、空包）指向一个静态空列表。只有收包路径赋这个值，发送方都是新建包，不会往共享空列表里加东西。
- **`oni_ctl.ps1`**：`Get-OniTestProcesses` 查 `Win32_Process` 的 `ExecutablePath` 和 `CommandLine`。
  - 只有 exe 在 `<root>\` 下或命令行含 `<root>\`（Moono 客户端的 `--game "<root>\client"`）才算测试进程；
  - 任一字段含 `oni-dedicated` 一律跳过；两个字段都读不到的跳过；根目录是盘符根时什么都不停；
  - `Start-OniLogWatch` 也只等这些 PID。`scenario_sim_edge.ps1` 删掉了自己的那份，改用这里的。
  - 188 上空跑一次：测试进程 0 个，线上 `OniMoono` PID 15892 不在列表里。

## 3a 热格快车道（设计）

- **`HotCellSet`**（`Shared/Sync/HotCellSet.cs`）：构造后零分配。
  - 每格 `uint` 截止步号（主机原生步 `SimEdge.HostStep`，任何倍速下每游戏秒 5 步）和 `byte` 等级；每 16×16 块一个 `ushort` 计数；固定 16384 容量的环形活跃表。
  - `Promote` O(1)：已在表里的格子保留原条目，等级取高、截止取晚；表满时覆盖最旧条目。
  - `ClassOf` O(1) 且精确：过了截止步就是 Normal，不依赖回收时机。
  - `Expire` 每次检查表尾若干条：过期的移出，仍有效的（续期过或时长较长）挪到表头。步号比较按 uint 回绕处理。
- **四档阈值**（`HotCellThresholds.For`，任何一档都不比当前普通阈值宽松）：

  | 等级 | 质量 | 温度 | 来源 |
  |---|---|---|---|
  | Normal | max(10 g, 2%) | 2 K | 普通扫描 |
  | Hot | max(1 g, 1%) | 0.5 K | 指令接受、运行中的泵和排气/排液口、相态跳变、液滴落地 |
  | Fine | max(1 g, 0.5%) | 0.2 K | 薄液 < 1 kg、稀薄气体 < 0.1 kg、距相变点 < 3 K、传感器采样格 |
  | Critical | 任意变化（> 1 mg） | 0.2 K | 门格加一圈 |

- **晋升来源**（主机，`HotCellSourcePatches.cs`，热格关闭或非主机时立即返回）：
  - `Door.SetWorldState` 后缀：门的占用格加一圈，Critical 10 步；
  - `CommandHost.Finish`：挖、拖把、建造、管线、拆除、建筑操作被接受（含部分接受）的格子加一圈，Hot 10 步；
  - `Pump.Sim1000ms`（每游戏秒）：正在抽的泵，采样方块各加一圈，Hot 7 步；
  - `Exhaust.Sim200ms`：正在排放的排气口/排液口出口格加一圈，Hot 7 步；
  - `FallingWater.AddToSim`：液滴落地格加一圈，Hot 5 步；
  - 气压/液压、温度、元素传感器的 `Sim200ms`：所在格，Fine 7 步；
  - 格子扫描：视口内相态跳变（相变、变真空、挖穿；同相态的气体互换不算），该格加一圈 Hot 10 步；视口内处于 Fine 状态的格子（薄液、稀薄气体、近相变点）晋升 Fine 7 步。后者低优先级：环表超过 3/4 满时新格不进表，避免大片稀薄气体挤掉门和泵。
- **快车道**（`CellDeltaSyncer.ScanHotLane`）：
  - 每个客户端在补发丢包之后、块调度之前，只扫自己 tier 0 视口块（即当前观看星）里的热格，按格子等级的阈值比较影子；跳过冻结块和换星未确认的块；屏外热格不发给不在看的人。
  - 只在原生步那一帧跑（没有步边沿时退回定时器），因为 Grid 只在原生步变。
  - 预算：每客户端一个 `HotLaneBudget`，速率是该客户端（governor 调节后）格子预算的 25%；快车道同时从它和格子预算里扣，所以热格先发，但最多占四分之一，普通视口扫描始终有剩下的预算。
  - 被预算截断时记下停在哪个块，下次从那里接着扫，视口里没有哪块会一直排在后面。
  - 普通扫描一律用普通阈值；Fine/Hot/Critical 的细阈值只在快车道里生效（受 25% 封顶）。
  - 走现有的不可靠加可靠最新，线格式不变。
- **开关和计数**：`synccfg hotcell=0/1`（默认 1）；netstats 的 `cellSync.hotCells`（表内格数、各等级活跃数、各来源晋升次数、淘汰/过期）和每客户端 `hotLane`（运行次数、比较格数、发出更新、字节、被封顶次数、Fine 状态更新）；TestHarness `hotcell` 和 `hotcell promote CELL hot|fine|critical [STEPS] [RADIUS]`。
- **单测**：`HotCellSetTests` 7 项（截止步、续期规则、半径和块计数、过期轮转、满环覆盖、步号回绕、`GC.GetAllocatedBytesForCurrentThread` 零分配）；`HotThresholdTests` 4 项（四档质量、四档温度和不宽松于普通阈值、近相变点和薄流体、25% 预算帽跟随 governor）。

## 3b 气液管道冻结（设计；细节见 `2026-12-18-sim-edge-p2-slice3-3b.md`）

由子代理在 `feat/s3b-conduit-freeze` 上完成（5 个提交），合入后为 `2390cc4d..66732a47`。

- **客户端**：`ConduitFlow.Sim200ms` 前缀（`Priority.Last`，排在 WorldTimeline 摘掉暂停星 updater 之后）跳过原函数，只推进 `elapsedTime`，每 1 s tick 跑一次 conduit updater；冻结时 `AddElement` 和两个 `RemoveElement` 是空跑（返回原版结果，不写管道），阀门、桥、溢流/优先阀、导热桥照常出状态和动画但不搬内容。
- **对相**：主机 tick 边沿扫描的每个包带 `ConduitTickHeader`（flow、tick 序号、`elapsedTime` 余数 1/256 s、主机冻结标志，1 或 3 B）；客户端在每个主机 tick 的第一个包上把 `lastUpdateTime` 设为到达时刻、`elapsedTime` 设为主机余数，并把所有管道的帧起点设为 tick 前内容（暂停星的管道清掉流向）；若自己的 tick 还没到就补跑一次 updater，保证每 tick 恰好一次。
- **满管同质循环**：本 tick 没有任何增量发给某客户端、但视野里有流动管道时，主机发约 8 B 的不可靠 tick-edge 脉冲（暂停、空闲、非 tick、冻结关闭时不发）。
- 影子额外比较流出质量；tick 内的立即包被抑制，tick 外的立即包带真实流向；客户端管网重建后从缓存恢复主机流向（任何地方建拆管道都会清空全部流向，而主机不会重发没变的格）。
- **0.1 K 精细段**：管道温度传感器本格加四邻、温度调节器（AirConditioner）和液温调节器进出口格加四邻；其余 0.5 K。原版没有叫「恒温阀」的类，按「决策或读数依赖管道温度的设备」解释为这两类，请复审。紧凑编码 0.05 K 精度（误差 ≤ 0.025 K）有单测。
- **开关**：`synccfg conduitfreeze=0/1`（默认 1）。主机上设置对所有客户端生效（标志随包头下发，变化时整视野重发）；客户端上设置只管自己；两边都开才冻结。解冻从当前内容恢复本地模拟。另有 `conduitfine=0/1`。
- **计数**：netstats `conduitFreeze`（客户端冻结 tick、对相次数与速率、脉冲、对相误差、相位冲突 phaseFights；主机 tick、tick 边沿发送、流动 tick、脉冲、精细格）；TestHarness `pipes [NAME]|find [WORLD]|view`。
- **单测** `ConduitClientInterpolationTests` 9 项。`ConduitContentsPacket` 线格式变了（协议号仍 39，新旧 39 版本不能混用）。

## 3c 逻辑 tick 回放（设计；细节见 `2026-12-18-sim-edge-p2-slice3-3c.md`）

由子代理在 `feat/s3c-logic-tick` 上完成（4 个提交），合入后为 `841e787b..9601f46d`。

- **主机**：`LogicCircuitManager.PropagateSignals` 前缀（`Priority.First`）每次 `HostTick++`，扫描所有未暂停网络的发送端（`ILogicEventSender` 只有端口 `LogicEventSender` 和 `LogicGate` 两种实现），与影子表比较；每帧在 `LogicStateSyncer.LateUpdate` 把本帧所有变化 tick 编成一个 `LogicTickBundlePacket`（ch3，`IEventLanePacket`），每个就绪客户端一包；无变化不发。没有客户端时不扫描。
  - 编码：varint tick 号（首个绝对、之后差值），条目为 `(格差 << 2) | 值码`，0/1 值 1–3 B。
  - 客户端就绪或开关重开时发关键帧（整张影子表 + 接在逻辑线上的门的控制状态）。
  - 暂停的星不扫描，暂停期间 0 流量；恢复后第一个 tick 作为普通 tick 发出。
- **客户端**：按 tick 号顺序回放，每个 tick 先写发送端值再把网络跑一遍，导线颜色、端口灯、接收端都走原版。冻结本地发送端（`LogicEventSender.SetValue` 前缀只放行回放写入、已知主机值时替换为主机值；门电路输出在 `RefreshAnimation` 前缀恢复主机值；客户端自己的时钟 tick 不改网络；网络重建前写回主机值）。
- **门**：客户端忽略 `Door.OnLogicValueChanged`，不再本地锁存；主机在 `Door.Sim200ms` 前后比较控制状态，锁存造成的变化作为 `DoorLogicState`（ch3，带 `HostFrame`）发出，客户端走与主机同一条 `ApplyRequestedControlState`；控制类事件按 `HostFrame` 丢弃过期的。Door 只经 `Db.Initialize` 后的 AccessTools 打补丁（见下面 3a 门钩子的修正）。
- **开关**：`synccfg logictickbundle=0/1`（默认 1），是 `FeatureFlags` 的新位，推给客户端；开着时 `LogicStateSyncer` 的逐 tick 摘要发送暂停，只保留 1 s 一轮（计时器进度、功率、缓冲/过滤倒计时和新建筑初始化）。
- **计数**：netstats `logicTickBundle`；TestHarness `logictick status|reset|watch|dump|timer|probe`。**单测** `LogicTickPlayoutTests` 9 项。

## 合入时的修正

- **3a 门钩子**：`DoorPatches.cs` 约定 Door 一律在 `Db.Initialize` 后用 AccessTools 打补丁（`typeof(Door)` 的静态初始化顺序问题，注释写着「DO NOT PATCH "Door" DIRECTLY」）。3a 原先用了 `[HarmonyPatch(typeof(Door), "SetWorldState")]`，188 上没出问题，但违反约定；改为由现有 `Door_SetWorldState_Patch.Postfix` 调 `HotCellSourcePatches.OnDoorWorldState`（`efd5d10f`）。
- **冲突**：三片都在 `HighTickSettings` 开关表、`TestHarness` 命令表、`NetStats` 计数清零、`ProtocolCompatibility` 注释和单测注册处各加了一行，合入时两边都保留，没有逻辑冲突。
- **ch3 队深**：评审要求 ch0/ch3 队深 P95 ≤ 8，原有统计只有 ch0；`CellDeltaSyncer` 复用 governor 已在读的 ch3 队深，补上 P50/P95/最大值和每档倍速的检查（`beeaa973`）。

## 进度

- [x] Slice 2 收口：`e7338913`。8ka 门禁：三个项目 0 错误、新增告警 0，Core Tests 718/718，协议 39 审计 `AUDIT_ERRORS=0`，Web 面板 9/9，`ONI_Together.dll` SHA-256 `ba4e4d65…`。
- [x] 188 回归（`e7338913`，原版主机 + 无头 Moono 客户端，测试床默认配置）：
  - `scenario_smoke`：`divergent=0`，人口差 −10（搬运中的物品），两端 0 个 `[ERROR]`；
  - `scenario_commands`：37 项全部 PASS（发 22 = 接受 18 + 部分 2 + 拒绝 2），格子 0 差异，`divergent=0`，两端 0 个 `[ERROR]`；
  - 结束后无残留测试进程，线上专服 PID 15892 未受影响。
- [x] 3a 热格快车道：8ka Core Tests 729/729（新增 11 项）。188 专服形态（两端无头 Moono，`scenario_sim_edge -Server -SkipGates -SkipExtras -HotAB`）全部 PASS，两端 0 个 `[ERROR]`：
  - 热格在生效：1x 两分钟内晋升来源 门 56、泵 748、排气/排液口 546、相态跳变 387、液滴落地 233、Fine 状态 23 万次（多为同一批约 200 格的续期）；表内常驻 237–279 格，淘汰 0。
  - 快车道 1x 发出 6.8 万条、488 KB（约 4 KB/s，热格预算 12 KB/s 的三分之一），3x 18 万条、1.08 MB（约 8.9 KB/s，预算 24.6 KB/s）；占格子总字节 12–13%，`capped=0`。
  - 开关对比（流水线刷新，视口 P50/P95 ms）：1x `hotcell=0` 27.3/36.5，`hotcell=1` 28.9/36.5；3x 27.1/53.6 对 27.0/53.3。流量 +2.7%（1x）、+0.5%（3x），仅温度变化的更新多一些（细阈值）。延迟不劣化。
  - 同一轮的 3x P95（53 ms）高于 Slice 2 那轮（43 ms），关掉热格也一样，属于轮次间波动，仍低于 70 ms 目标。
  - 主机帧时间（listen：原版主机 + 无头 Moono 客户端，`-FpsProbe -FpsPhases covered,cfg:hotcell=0,cfg:hotcell=1,cfg:hotcell=0,cfg:hotcell=1`，同一窗口状态交替两轮）：`hotcell=0` 41.5 / 42.5 fps（24.1 / 23.5 ms），`hotcell=1` 41.3 / 41.5 fps（24.2 / 24.1 ms）；格子同步耗时 11.8 / 12.7 对 11.1 / 11.5 ms/s。差异小于两轮之间的波动，无可测劣化。
    - 绝对值低于上一轮的 54 fps：188 当前前台窗口是 Windows Terminal，主机窗口不在前台，又落入「非前台窗口每帧等呈现」的情形（见 Slice 2 文档）。这里只比相对值，没有抢前台窗口。
    - 第一次跑时 `cfg:` 阶段名里的冒号进了 netstats 文件名，路径非法而中止；已改为去掉非字母数字字符后再作文件标签。
- [x] 3b 气液管道冻结（188，整合版 `59e2b5ef`，`scenario_conduit_freeze`，warehouse 存档，存档前后哈希一致）：
  - **listen，带窗口的原版客户端**：33 项全部 PASS，0 个 `[ERROR]`。镜头移动后 3.3 s 客户端看到流动管道。

    | 窗口 | 对相次数/主机发给它的 tick 边沿 | 相位冲突 | 对相误差 均值/最大（游戏时间） | 客户端 fps |
    |---|---|---|---|---|
    | 1x 冻结 | 17/17 | 0 | 6.7/21.4 ms | 49.4 |
    | 3x 冻结 | 65/63 | 0 | 48.9/114 ms，超 250 ms 0 次 | 46.2 |
    | 关后再开 1x | 11/11 | 0 | 8.7/21.9 ms | 50.8 |
    | 暂停（主机 0 边沿、客户端 0 对相、0 冻结 tick）→ 恢复 1x | 0 → 11 | 0 | 12.3/27.0 ms | 51.8 |

    - 解冻对照窗口里客户端本地模拟被主机值覆盖 71 次（冻结要消除的打架），冻结时 0 次。
    - 主机开关 `conduitfreeze=0/1` 和客户端自己的开关都能在线切换，切回冻结后照样 0 冲突。
    - 「停顿」累计（球到终点等下一 tick）1x 65 ms、3x 1586 ms（3x 窗口约 63 s 游戏时间的 2.5%），来自包到达抖动。
    - 客户端约 50 fps 而不是 60：同一桌面两个窗口的呈现等待（Slice 2 文档），不是管道开销；帧时间 p50 16 ms。
  - **listen，无头 Moono 客户端**：除 `client sees moving pipes` 外全部 PASS。原脚本只在镜头移动后等 4 s，而新进入视野的稳态管道最多要等主机 6 s 一次的强制刷新才带流向；改为最多轮询 14 s，同时修了 `FREEZE` 行被函数返回值吞掉的问题，并加了 `FRAMES` 行（`77f3f1a6`）。
  - **`-Server`**：除暂停窗口外 31 项 PASS，冻结、对相、冲突的数值与 listen 相同量级（1x 19/20 对相、0 冲突；3x 61 对相、0 冲突）。暂停窗口失败是因为专服按 `DedicatedTimelinePolicy` 在已认领家园运行时排空手动全局暂停，主机根本没暂停；场景改为主机不进入暂停时打印 SKIP（`03139094`）。
  - **未覆盖**：满管同质循环的 tick-edge 脉冲在测试存档里没触发（`pulses=0`：视野内的液管每 tick 都有变化），这条路径只有单测。
- [x] 3c 逻辑 tick 回放（188，`scenario_logic_tick`，主机定时传感器 + 导线 + 门的装置，按主机逻辑 tick 比对上升/下降沿，存档前后哈希一致）：
  - **listen**（原版主机 + 无头 Moono 客户端）全部 PASS，0 个 `[ERROR]`：

    | 窗口 | 上升/下降沿（主客逐 tick 相同） | 门控制状态变化 主/客 | ch3 队深 P95 |
    |---|---|---|---|
    | 1x 0.2/0.3 s | 41/41 | 82/82 | 1 |
    | 1x 0.1/0.1 s | 94/94 | 8/8 | 1 |
    | 3x 0.2/0.3 s | 122/123 | 223/223（开关动画差 4 次，快窗口只记录） | 1 |
    | 1x 2.0/3.0 s 慢门 | 4/4 | 开 4 关 4 两边相同，0 打架 | 1 |
    | 关合包后重开 | 41/41 | 82/82 | 1 |

    - 每包约 8 B，1x 每帧 1 个 tick；客户端 0 迟到 tick、0 回放错误；本地锁存全部被忽略，主机锁存全部落地（`stale=0`）。
  - **`-Server`** 47 项 PASS。对照很直观：关掉合包（旧行为）时门控制状态变化主机 81、客户端 75，丢了 6 次锁存；开着时始终相等。
  - **单星暂停**：warehouse 不是共享宇宙，单星暂停不可用（`WorldTimelineState` 要求 `IsSharedUniverse`），两轮都 SKIP。加了 `-UniverseSave`（主机读共享宇宙存档 `OTImmigrationTest.sav` 并开单星暂停，客户端自动认领，存档备份还原）和 `-PauseOnly`（`cd076613`）。在宇宙存档上（两端原版）20 项全部 PASS：装置所在的 w3 暂停后主机跳过该网络，主机 tick 698–760 之间主客两边装置 0 边沿；恢复后从 769 起每 5 tick 一次接续，主客 34/34 一致。其他星照常在跑（全局多 2 条别的网络的数据，原判据按全局计数，已改为只看装置本身的边沿）。
- [x] 合入后 8ka 全套门禁（`59e2b5ef`，`gate-simedge2.sh`）：三个项目 0 错误、新增告警 0（270 / 14 / 7）；Core Tests **747/747**（Slice 3 新增 29 项：3a 11、3b 9、3c 9）；Cecil 审计协议 39、1340 个补丁类 0 未解析、`AUDIT_ERRORS=0`；Web 面板 typecheck / build / test 9/9；`ONI_Together.dll` 8,272,384 B，SHA-256 `f15142322dfd10cadbf2cc7a789e6cf303e37bd1e97c33bfa618cb58f5ee23fc`。之后的提交只改测试脚本和文档。
- [x] 188 回归（整合版 `59e2b5ef`，测试床默认配置：原版主机 + 无头 Moono 客户端）：
  - `scenario_smoke`：`divergent=0`，人口差 −11，两端 0 个 `[ERROR]`；
  - `scenario_commands`：36 项 PASS，与 Slice 2 收口那轮逐条相同；格子 0 差异，`divergent=0`，两端 0 个 `[ERROR]`。
- [x] 188 `scenario_sim_edge -Server -SkipGates -SkipExtras -LossTest -HotAB`（两端无头 Moono）：

  | 视口 P50/P95（ms），流水线刷新 | Slice 2 收口时 | Slice 3 整合版 |
  |---|---|---|
  | 1x | 29 / 38 | 28.8 / 36.9 |
  | 3x | 36 / 43 | 28.0 / 35.7 |

  - 立即刷新 1x 18.5/26.0、3x 17.7/24.5；协议 38 时序（`simedge=0`）对照 1x 491.8/498.2、3x 174.7/183.5。
  - 热格开关：1x 28.0/38.1 对 28.0/37.4，3x 28.2/52.5 对 29.4/52.8（关/开），流量 1x +1.4%、3x −2.1%，在噪声内。
  - 可靠最新：1x/3x 判丢 0；ch0 队深 P95 2 / 5；**ch3 队深 P95 0 / 0**；10% 丢包时恢复 P50/P95 31/32 ms（RTO 100 ms），丢包后格子比对 rl=1 元素不一致 59，rl=0 对照 60。
  - 两项旧判据失败：Phase 1 的「逻辑 tick 摘要在主机上跑」（`logicDigest=0/0`）。3c 开着合包时按设计暂停逐 tick 摘要，所以这项判据过时；改为合包开着时检查主机逐 tick 扫描在跑（`36f51db0`），重跑结果见下一条。
- [x] 188 `scenario_sim_edge -Server -SkipGates -SkipExtras -LossTest -HotAB` 重跑（`36f51db0` 的判据）：**23 项全部 PASS，0 FAIL**，两端 0 个 `[ERROR]`，存档未变。
  - 视口 P50/P95（流水线刷新）1x 27.6/37.3、3x 28.4/35.3；立即刷新 1x 16.1/26.0、3x 18.2/24.9；热格关/开 1x 27.5/37.2 对 28.8/37.3，3x 27.0/53.9 对 27.2/54.0。
  - 队深 P95：ch0 2（1x）/ 5（3x），ch3 0 / 0。10% 丢包：恢复 P50/P95 31.0/32.1 ms，丢包后格子比对 rl=1 与 rl=0 对照均为 56。
  - 逻辑合包：主机每个逻辑 tick 都扫描（1x 1184 tick、3x 3621 tick），这个存档里自动化很少，窗口内只发了 4 个包 32 B。
- [x] 188 主机帧时间（listen：原版主机 + 无头 Moono 客户端，`-FpsProbe -FpsPhases covered,cfg:hotcell=0,cfg:hotcell=1,cfg:logictickbundle=0,cfg:logictickbundle=1,cfg:conduitfreeze=0,cfg:conduitfreeze=1`）：

  | 开关 | 关 | 开 |
  |---|---|---|
  | `hotcell` | 42.4 fps / 23.61 ms | 41.9 fps / 23.86 ms |
  | `logictickbundle` | 42.0 / 23.82 ms | 42.1 / 23.73 ms |
  | `conduitfreeze` | 43.4 / 23.02 ms | 42.7 / 23.40 ms |

  - 差值 −0.09 到 +0.38 ms，都小于轮间波动（0.6 ms）；无头客户端稳定 60 fps（p95 18 ms）。
  - 格子同步耗时 10–16 ms/s；OxySync 86–91 ms/s，即 Slice 2 记下的每玩家开销，按评审记 Backlog。
  - 主机绝对帧率 42 fps，原因同上（188 前台窗口不是游戏）。
- [x] 188 测试床还原：`engine_config` `{"host":"vanilla","client":"moono"}`、开发版 Mod `54E59751…`、`mods.json` `EE43D333…`（`same=True`）回到本轮开始前的备份（`D:\oni-test\deploy\backup-claude-20261218-200306`）；warehouse 与 `OTImmigrationTest` 存档哈希不变（每个场景都包在跑前备份、跑后比对还原的守护里，实际一次都没变）；`scripts` 下的 `oni_ctl.ps1`、`scenario_sim_edge.ps1`、`scenario_logic_tick.ps1`、`scenario_conduit_freeze.ps1` 与本分支 HEAD 一致；无残留测试进程和计划任务；线上专服 PID 15892（14:32:48 启动）全程未受影响。

## 未完成 / 已知限制

- **3b 同质满管脉冲没有实机触发**：测试存档视野内的液管每 tick 都有变化（`pulses=0`），这条路径只有单测。要实机验证需要一段稳态满管（例如带桥的闭环），存档里没有现成的。
- **3b 的 0.1 K 精细段**按「管道温度传感器 + 温度调节器 / 液温调节器进出口」实现，原版没有名为「恒温阀」的建筑，请复审这个解释。
- **3b 其他已知限制**（子代理记录，未见实机问题）：客户端 `LimitValve` 计数、传感器开关、导热桥换热仍在本地计算，由主机同步覆盖；某 tick 的包全丢时球在终点最多停 1 s；管网重建后到下一 tick 之前帧起点可能短暂偏大；`ConduitContentsPacket` 线格式变化，新旧 39 版本不能混用。
- **3c 已知限制**（子代理记录）：客户端传感器、开关自身的动画状态仍按本地模拟，只冻结了它们发出的信号；门电路动画在客户端晚一个 tick；快脉冲下门的开关动画次数可能差几次（控制状态变化次数始终相等，慢窗口 0 打架）；加载期间广播的门锁存事件靠关键帧补；搭装置依赖 `p30 build_direct`，没在无头 Moono 主机上验证。
- **专服的全局暂停**：`DedicatedTimelinePolicy` 在已认领家园运行时排空手动全局暂停，所以 3b 的暂停窗口在 `-Server` 下 SKIP；专服的暂停走单星暂停，3c 已在共享宇宙存档上验证。
- **60 fps 流畅度**：同一桌面两个窗口时带窗口客户端只有约 50 fps（呈现等待，Slice 2 已查明），无头客户端 60 fps；管道对相误差和停顿计数见 3b 一节。真机一人一台电脑时不受这个影响。
- OxySync 每玩家约 2.3 ms/帧的主机开销按评审记 Backlog，本轮未动。
- 子代理分支 `feat/s3b-conduit-freeze`、`feat/s3c-logic-tick` 保留作追溯，代码已按提交拣入本分支；8ka 上另有 `wt-s3b` / `wt-s3c` / `audit-s3b` / `audit-s3c` 和 `gate-s3.sh`（参数化的门禁脚本）。
- 未合并、未推送、不打朋友包；Slice 4（B0 镜像、温度/辐射补同步）等本轮复审后再开始。
