# Slice 3c：自动化逻辑 tick 合包（2026-12-18，`feat/s3c-logic-tick`，基于 `feat/sim-edge-p2@e7338913`，协议仍为 39）

依据：评审拍板的 Slice 3（3a 热格子、3b 管道冻结、3c 逻辑 tick），本文件只记 3c。新包 `LogicTickBundlePacket`，协议号不变（未发布，包指纹可变）。

## 设计

- **主机**：`LogicCircuitManager.PropagateSignals` 前缀（`Priority.First`，比 WorldTimeline 的过滤前缀先跑）每次调用 `HostTick++`，再扫描每个未暂停网络的全部发送端（端口 `LogicEventSender` 和门电路 `LogicGate` 本身，反编译确认只有这两种 `ILogicEventSender`），和上一 tick 比较（`LogicTickCollector`，按发送端对象记影子，新对象一定发一次）。
  - 取值点是 tick 开始时：`UpdateLogicValue` 读的正是这些值；门电路在本 tick `SendLogicEvents` 里改的输出，下一 tick 才被网络读到，所以记在下一 tick，与原版一致。
  - 一帧内所有 tick 在 `LogicStateSyncer.LateUpdate` 里编成一个包（不挂 `RenderEveryTick` 后置：它只有一次调用，Mono 可能把它内联进 `Game.Update`），对每个就绪客户端发一次（ch3 可靠有序，`SendPreSerializedToPlayer`，不进热加入回放）。没有变化的 tick 不发。
  - 客户端就绪（或开关重新打开）时发关键帧：整张影子表，外加接在逻辑线上的门的当前控制状态。
  - 暂停的星不扫描：暂停期间 0 流量；暂停期间的变化留在影子里，恢复后第一个 tick 作为普通 tick 发出，不补放暂停期间的过程。
  - 门：`Door.Sim200ms` 前后比较 `controlState`，逻辑锁存造成的变化发 `DoorLogicState`（`BuildingConfigPacket`，与 `DoorOpenState` 同在 ch3，带 `HostFrame`）。
  - 开着合包时，`LogicStateSyncer` 的逐 tick 摘要发送暂停，只留 1 s 一轮（连续读数、新建筑初始化）。
- **客户端**：按 tick 号顺序回放：每个 tick 先把值写进自己的发送端，再把所有网络跑一遍（`UpdateLogicValue` + `SendLogicEvents`，不经 WorldTimeline 过滤，因为主机只发了在跑的星），导线颜色、端口灯、声音、接收端都走原版。
  - 冻结本地发送端：`LogicEventSender.SetValue` 前缀只放行我们自己的写入；已知主机值时把本地写改成主机值（新端口初始化、错过回放的端口），否则丢弃。门电路的所有输出写入都以 `RefreshAnimation` 结尾，在其前缀里恢复主机值。
  - 客户端自己的时钟 tick 不动网络（`UpdateLogicValue` / `SendLogicEvents` 前缀，按标志跳过）；重建网络时（强制传播）先把主机值写回所有发送端。
  - 门：`Door.OnLogicValueChanged` 在客户端忽略（不再本地锁存），改由主机的 `DoorLogicState`（`requestedState` + `ApplyRequestedControlState`，与主机同一路径）、`DoorOpenState`、`DoorStateComplete` 驱动；控制类事件按 `HostFrame` 丢弃过期的（完成事件走 ch0，锁存走 ch3）。
  - 关键帧可能比加载结束先到：未进游戏时按顺序暂存（上限 1024，关键帧清掉之前的），进游戏后回放。
- **开关**：主机 `synccfg logictickbundle=0/1`，默认 1，在线生效、不写配置；是 `FeatureFlags` 的新位 `LogicTickBundle`，随就绪和变化推给客户端。关 = Slice 2 行为（本地逻辑 + 摘要发送）；重新打开时主机重置影子表并给每个客户端发关键帧，客户端冻结时用最新主机值重写一遍发送端。

## 线格式（`Shared/Sync/LogicTickRules.cs`）

- flags 字节（bit0 关键帧）、varuint tick 数；每个 tick：tick 号（首个绝对值，其后为与前一个的正向差，32 位回绕不花字节）、varuint 条数、按格升序的条目。
- 条目：varuint `(格差 << 2) | code`，code 0/1 即值 0/1，2 表示后跟 zigzag varint 值（带宽 4 位导线、-16 未初始化）。0/1 发送端一般 1–3 字节。
- 同一 tick 同一格的条目按 OR 合并（替换建筑时新旧两个发送端短暂并存；网络本来就是 OR）。

## 进度

- [x] 代码：`3aa8ed45`（主体）、`7cf39c6f`（场景脚本、未进游戏时暂存、关闭模式下客户端按本地 tick 计边沿）、`8bb6ebee`（`LateUpdate` 发包、已销毁门电路跳过、单条写入异常不丢整个 tick、门计数改为事件驱动、慢门窗口），最后一个提交只改文档和注释。
- [x] Core Tests `LogicTickPlayoutTests` 9 项：编解码往返、tick 回绕、坏输入拒绝、0.1 s 脉冲（每帧 1/3 个 tick）、缓冲/过滤/计数门链按 tick 顺序、暂停星隔离（暂停期 0 条、恢复后同一 tick 出边沿）、迟到 tick 与关键帧、晚加入、清扫与快照。
- [x] TestHarness `logictick`、netstats `logicTickBundle`、`tools/runtime-harness/scenario_logic_tick.ps1`。
- [x] 8ka 全套门禁（见「验证」）。
- [ ] 188 实机（由 lead 跑，本分支不碰 188）。

## 验证

- 8ka `gate-s3.sh s3c feat/s3c-logic-tick`（`8bb6ebee`，`7cf39c6f` 也过）：三个项目 0 错误、`NEWWARN` 均为 0（告警 270 / 14 / 7）；Core Tests 727/727（新增 9 项）；Cecil 审计协议 39、1326 个补丁类 0 未解析、11573 条成员引用 0 未解析、`AUDIT_ERRORS=0`；Web 面板 typecheck / build / test 9/9；`ONI_Together.dll` 8,229,888 B，SHA-256 `bb9d0f3e66ea7bdd755dddf426854d7e4bc6bd25d40279f3186b153da123361d`。
- Harmony 实装（`/tmp/patchcheck-s3c`，CoreCLR + Lib.Harmony 2.4.2 打到 U60 真 DLL）：本片 6 个属性补丁类和 3 个 Door 手动补丁全部打上，`PropagateSignals` 上与 WorldTimeline、Sim-Edge 的补丁共存（Patch1/2/3）。同次失败的 7 个是既有 WorldTimeline/Sim-Edge 补丁，原因都是 CoreCLR 的 "ECall methods must be packaged into a system module"（p1 已记，游戏里的 Mono 不受影响）。

## 188 验收步骤（lead 执行）

1. 8ka 产物 `~/oni-build/mod-output-s3c/ONI_Together_dev/` 部署到 188 测试床（`deploy_mod.ps1`），主机和客户端同一 DLL。
2. `powershell -File D:\oni-test\scripts\scenario_logic_tick.ps1`（listen；`-Server` 再跑一轮）。每个窗口打印 `EDGES` / `DOOR` / `BUNDLE` 行，以及：
   - `PASS <窗口> rising edges identical on host and client (by host logic tick)`、`falling edges identical`；
   - `PASS <窗口> door takes every host logic latch once (equal control-state changes)`；慢窗口 `s1door`（2.0/3.0 s）另有 `PASS s1door door follows the host: 0 fights (equal opens and closes)`，快窗口只打印 `INFO <窗口> door fights=N`；
   - `PASS <窗口> ch3 queue depth P95 <= 8`；
   - `PASS <窗口> client replays in tick order (0 late ticks, 0 replay errors, frozen)`；
   - `PASS <窗口> client door ignores its own latch and applies the host's`、`no bundle errors`；
   - 窗口 `s1p23`（1x 0.2/0.3 s）、`s1p11`（1x 0.1/0.1 s）、`s3p23`（3x）、`s1door`（1x 2.0/3.0 s）、`s1pause`（中途暂停再恢复装置所在的星：`paused world: 0 logic entries while paused`、`resumed world: pulses continue`；存档没有按星时间线时打印 SKIP）、`s1off`（关合包对照，只打印 `CONTROL` 行）、`s1back`（重新打开后再次全部 PASS）；
   - 最后 `PASS no [ERROR] in the host/client Player.log`，`RESULT failures=0 aborted=False`。
3. 装置：主机在打印舱旁 `p30 find_open 3` 找 3 格宽的空地，`p30 build_direct LogicTimerSensor` / `Door`，`p30 instantbuild on` 后 `ubuild LogicWire` 连起来；门在传感器右边两格。场景不存档。

## 已知限制 / 风险

- 客户端传感器、开关自身的动画和状态（`switchedOn`）仍按本地模拟走，只有它们驱动的信号被冻结；1 s 的 `LogicStatePacket` 仍会把主机状态写到建筑上（不会改信号）。
- 门电路的动画在客户端比主机晚一个 tick（输出值要等下一个回放 tick 写入）；网络上的值与主机同 tick。
- 加载期间广播的 `DoorLogicState` 会被丢弃，靠关键帧里的门状态补；关键帧若早于加载结束到达，门状态那部分不暂存（只有逻辑关键帧暂存）。
- 构建装置依赖 `p30 build_direct`（BuildTool + 瞬建）在主机上可用；无头 Moono 主机上没验证过。
- 门的计数挂在 `Door.SetWorldState`（单独的补丁类，只在 harness 盯门时干活）：`updateSim=true` 是状态机进入 open/closed/locked，`false` 是 `RefreshControlState`（控制状态落地），都是事件计数，没有帧采样的混叠。
- 「门无冲突」= 两边开、关次数相等，只在慢窗口检查。快脉冲下，一个锁存事件如果恰好落在开门/关门动画结束前后一帧内，主客两边会走不同的状态机分支（例如一边开到 open、一边在 unlocking 里就被锁回去），随后主机的 `DoorOpenState` 会把客户端拉回来；这是动画时序，不是两个驱动源打架，所以快窗口只打印次数，改查「控制状态变化次数相等」（每个主机锁存在客户端恰好落地一次）。
- 两边都在定时器停住、门停稳后才比较，不受窗口边界影响；还没实跑。
- 每帧的合包在 `LogicStateSyncer.LateUpdate` 发，不挂 `LogicCircuitManager.RenderEveryTick` 后置：后者 IL 只有 8 字节，Mono 可能把它内联进 `Game.Update`，补丁就不生效。其余补丁目标都远超 Mono 的 20 字节内联上限（`LogicEventSender.SetValue` 28 字节）。

## 踩过的坑

- 测试工程 csproj 的 XML 注释里不能有 `--`（`<!-- ---- ... ---- -->` 会让 MSBuild 直接拒绝加载）。
