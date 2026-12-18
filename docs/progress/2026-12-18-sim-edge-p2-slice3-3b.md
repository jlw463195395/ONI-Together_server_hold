# Slice 3b：客户端气液管道冻结 + 主机 tick 对相（2026-12-18，`feat/s3b-conduit-freeze`，协议仍为 39）

基于 `feat/sim-edge-p2@e7338913`。与 3a（热格，CellDeltaSyncer）、3c（逻辑 tick 打包）并行，本片不碰 `CellDeltaSyncer*.cs` 和 `Shared/Sync/CellSyncPlanner.cs`。共享文件的改动都在 `// ---- Slice 3b: conduit freeze ----` 块里。

## 设计

- **客户端冻结**（`ConduitClientFreeze`、`ConduitFreezePatches`）：
  - `ConduitFlow.Sim200ms` 前缀（`Priority.Last`，排在 `WorldTimelineSimPatches` 之后，暂停星的 updater 已被它摘掉）跳过原函数，只推进 `elapsedTime`；每过 1 s tick 照常跑一遍 conduit updater（dt = 1，按优先级排序）。
  - 冻结时 `AddElement` 和两个 `RemoveElement` 重载改为"空跑"：返回原版会给的结果，不写管道。这样消费者、分配器、传感器、阀门动画、通风口动画都照常工作，但管道内容只由主机包改变。
  - 视觉相位只归主机：每个主机 tick 的第一个包（内容包或脉冲）把 `lastUpdateTime` 设为到达时刻，`elapsedTime` 设为主机余数；同时对所有管道做一次 BeginFrame（`initialContents` = tick 前内容），暂停星的管道清掉流向（与主机一致，静止显示）。
  - 冻结期间原版写 `lastUpdateTime` 的路径不再运行，`ConduitFlowVisualizer` 的 `ContinuousLerpPercent` 只随主机 tick 走。
  - 对相时客户端本地 tick 若还没到（`elapsedTime >= 0.5`），在本包内容应用后补跑 updater，避免每秒被推迟一次而永远不跑。
- **主机**（`ConduitFlowSyncer`）：
  - tick 边缘扫描的每个包都带 `ConduitTickHeader`：flow、每 flow 的 tick 序号、`elapsedTime` 余数（1/256 s），以及主机冻结标志（`conduitfreeze=1` 且 `conduitedge=1`）。
  - 本 tick 有可见流动管道、但什么都没收到的客户端（稳态同质环路，0 增量）补发脉冲：只有包头、空包体，约 8 B，不可靠。
  - 影子增加"流出质量"比较：冻结客户端一直保留主机的流向信息，直到主机改变它。
  - tick 内的 `EnqueueImmediate` 被抑制（泵出口每 tick 先被搬空再被补满，旧的立即包方向为 None，会让球停下），这些格由 tick 末的边缘扫描带正确流向发出。
  - 冻结标志变化或暂停星恢复时清空影子，所有客户端重新收到完整视野。
- **精细阈值**：管道温度传感器（`ConduitTemperatureSensor`）本格加四邻、温度调节器和液温调节器（`AirConditioner`）的进出口格加四邻，使用 0.1 K 温度阈值，其余仍为 0.5 K。
  - Slice 2 的紧凑编码温度精度为 0.05 K，误差不超过 0.025 K，已用单测验证。
  - "温控阀"在原版没有对应类，按"决策或读数依赖管道温度的设备"解释为以上两类，待复审。
- **开关**：`synccfg conduitfreeze=0/1`（默认 1）。
  - 主机上设置对所有客户端生效（经包头传给客户端，变化时整视野重发）；客户端上设置只影响自己，客户端必须本地和主机都为开才冻结。
  - 解冻后从当前内容恢复本地模拟；重新冻结时开新 epoch，解冻期间的本地改动不计入相位冲突。
  - `conduitfine=0/1` 控制精细阈值。

## 已验证排除的依赖（客户端依赖本地管道移动的地方）

- 搬运内容的 updater 全部改为空跑：`ConduitBridge`（含计量阀 `LimitValve`）、`ValveBase`（含 `OperationalValve`）、`ConduitOverflow`、`ConduitPreferentialFlow`、`ContactConductivePipeBridge`、通风口的 `ConduitConsumer.Consume`（`Exhaust` 例外放行）。
- 已经在客户端拦截的：`ConduitConsumer`（非通风口）、`ConduitDispenser.Dispense`、`EntityConduitConsumer`、`ElementFilter.OnConduitTick`、`EmptyConduitWorkable`、`MorbRoverMaker.Flow`、`AirConditioner.UpdateState`、`ConduitTemperatureManager.Sim200ms`、`DumpPipeContents`。
- 游戏内调用 `ConduitFlow.AddElement` / `RemoveElement` 的只有上面这些 updater 和已拦截的类，`SetContents` 只在 ConduitFlow 内部和调试工具里用（反编译 grep 结果）。
- `RebuildConnections` 会把所有 `lastFlowInfo` 清成 DEFAULT，而主机不会重发没变的格。冻结客户端因此在 `OnUtilityNetworksRebuilt` 之后，从本地缓存的主机流向信息恢复；否则任何地方建管道，所有球都要停到 6 s 强制刷新。
- 立即包（`EnqueueImmediate`，空格变非空）原来固定写流向 None，冻结后会抹掉出口格的移动球。现在改为带该格真实的上一 tick 流向。
  - tick 内的立即包已被抑制；剩下的是 tick 之间补满的格，比如液温调节器自己的 Sim200ms 往出口格加液体。
- 冻结且本 epoch 已跟踪的格，帧起点（`initialContents`）只在主机 tick 时变，和原版 BeginFrame 一样；第一次见到的格（热加入、平移视野）立即显示新内容。

## 进度

- [x] 设计 + 实现 + 单测：`c51caeb8`。8ka 主 mod 构建 0 错误，Core Tests 727/727（新增 9 项 `ConduitClientInterpolationTests`）。
- [x] 自查修正：管网重建后恢复流向信息；对相时补跑的 updater 跳过暂停星。
- [x] 场景脚本 `tools/runtime-harness/scenario_conduit_freeze.ps1`：PS 5.1 / 7 语法解析均为 0 错误，ASCII；未在 188 跑过（本 agent 禁止碰 188）。
- [x] 8ka 门禁（`02591c8b`，`gate-s3.sh s3b`）：
  - 三个项目 0 错误，新增告警 0 / 0 / 0；
  - Core Tests 727/727；
  - 审计协议 39，1328 个补丁类 0 未解析，11512 条引用 0 未解析，`AUDIT_ERRORS=0`；
  - Web 面板 typecheck、build、test 9/9；
  - `ONI_Together.dll` 8,224,256 B，`dfdd84cd…`。
- [x] 再修：局部改动检测改读格点（`GetContents(int)` 在 0 K 有质量时会打 error）；立即包带真实流向；冻结时帧起点只在 tick 变。
- [x] 8ka 门禁（`810a047e`）：
  - 三个项目 0 错误，新增告警 0 / 0 / 0；Core Tests 727/727；
  - 协议 39，`AUDIT_ERRORS=0`（1328 个补丁类、11512 条引用，0 未解析）；Web 面板 9/9；
  - `ONI_Together.dll` 8,224,256 B，`a0222e23bd5910e2be3d0f96521540fca2a61d51f44e764d6f8867048970a276`。
  - 本文档提交之后又跑了一次门禁，结果写在交接报告里。
- [ ] 188 实机（由主控执行，步骤和期望的 PASS 行见交接报告）。

## 未完成 / 风险

- 场景脚本没在实机跑过。它依赖 warehouse 存档里有正在流动的气管或液管：`pipes find` 找不到时直接 FAIL 并中止。
- 无头 Moono 客户端上，`camera` 和 `GridVisibleArea` 是否可用未验证。不可用时 `client sees moving pipes` 会 FAIL，可以改用带窗口的客户端。
- 只有全局暂停在场景里覆盖到。单星暂停（共享宇宙）只有代码路径：
  - 主机跳过暂停格；
  - 客户端在 tick 时清掉暂停格的流向；
  - 恢复时主机整视野重发。
- 空跑仍保留了现状里的本地副作用：
  - `LimitValve` 的计数在客户端本地累加，由主机同步覆盖；
  - 传感器在客户端本地评估开关，由 `LogicStateSyncer` 覆盖；
  - 导热桥在客户端本地和建筑交换温度。
- 某个主机 tick 发给某客户端的包全部丢失时，球会在终点停最多 1 s，计入 `phaseErrorMs.late` / `stalled`。
- `ConduitContentsPacket` 线格式变了，协议号仍为 39（未发布）。新旧 39 版本不能混用。

## 验证命令

- 快速循环：`dotnet build ONI_Together/ONI_Together.csproj -c Release` 和 `dotnet run --project tests/ONI_Together.Core.Tests/... -c Release`，在 8ka `~/oni-build/wt-s3b` 上执行。
- 门禁：`bash ~/oni-build/gate-s3.sh s3b feat/s3b-conduit-freeze`。

## 踩过的坑

- 工作区隔离检查会拒绝带 `$(...)` 或 `~` 的 bundle 路径，要写成固定路径（`C:/Users/Administrator/AppData/Local/Temp/s3b-N.bundle`）。
- token-guard 会把 `sed -n A,Bp` 误判为整文件转储，读反编译窗口要改用 `awk 'NR>=A && NR<=B'`。
- 8ka 上 `/tmp/fa-full-decomp` 有一份完整的 Assembly-CSharp 反编译（2026-12-15），可以直接 grep，不用再跑 ilspycmd；只读，不入库。
