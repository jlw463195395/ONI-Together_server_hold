# perf/motion：实体运动与时钟流畅度（2026-12-14）

- 分支 `perf/motion`，基于 `origin/fix/gameplay-1214` @ `ec4f65a0`（协议 33，不升协议）。
- 依据：`data/oni-together/perf-audit/REPORT_2026-12-14_jitter-bandwidth.md` 与 `A-client-smoothness.md`（反编译原版只在本机 scratch 与 8ka `/tmp/oni-perfA`，不进 Git）。
- 并行分支 `perf/net` 负责带宽、通道、动画、状态项、格子、SyncVar、存档、GC；本分支不改那些文件。
- 门禁（8ka，`~/oni-build/wt-motion`，`DOTNET_ROLL_FORWARD=Major`）：布局 `--check`；三项目 Release 0 错误、告警不增（基线 268 / 14 / 7，按"去行号"逐条比对）；Core Tests 全过（基线 544）；Cecil 审计 `/tmp/oni-audit-motion` 协议 33、`AUDIT_ERRORS=0`。
  - 门禁脚本：本机 `%TEMP%\gate-motion.sh`（复制自 gate-gameplay.sh，改路径；构建前清空四个项目的 obj/bin，避免增量构建少报告警）。

## M1 埋点（A-F13 运动部分）

**已完成**
- `Shared/Sync/MotionStats.cs`（纯逻辑、无分配）：按 `EntitySyncCategory`（dup / crit / pick / oth）统计
  - 视野内移动样本到达率 `rx`（= 移动样本数 / 显示位置在动的实体·秒）、主机时间戳间隔直方图（≤20/40/80/160/320/>320 ms）与 `gap>2x`；
  - 事件制欠载 `under`（播放越过最新样本后流继续）、外推事件 `ext`、等待 >100 ms 的 `hold`、停步 `stop` 与停步过冲 `over` 均值/最大（格）；1 s 无后续视为停步；正常停步不算欠载；
  - `snap` / `resync` / `tele`、本地抢写 `lw`（两帧之间 transform 被非同步代码改动）、FallMonitor 写入 `fm`（放行）/ `fmBlk`（被拦）；
  - 视觉事件偏差 `skew`（实际执行 − due + 身体滞后插值位置的毫秒数）、缓冲均值/最大与阶跃 `step`（相邻帧变化 >10 ms）、客机帧时间；
  - 时钟：样本数、回拨、SnapForward、Hold、slew 秒数、停滞帧、lead 最小/最大/|lead| 均值；散落物 glide/snap；主机：停步样本、心跳、进视野补发、节流。
- 每 30 s 在 Player.log 写一行 `[MotionStats] ...`（SyncHud.Update 驱动，离开会话清零）；Shift+F3 HUD 增加 motion / skew·clock 两行；同步快照客机头增加 `motionStats` 键（最近一个窗口）。
- `FallMonitorClientGuard.cs`：FallMonitor 各写位置路径 + `Navigator.BeginTransition` 的客机前缀，M1 只计数（`Block=false`）。
- `NetworkTransform`：样本、事件、过冲、本地抢写、缓冲统计；`NoteAuthoritativeWrite()` 让 resync / 重新显示小动物等自身写入不算抢写；`EstimateBodyLagMs()`。

**关键决定**
- 统计只计"视野内"实体（`IsInLocalView`，250 ms 复查一次），避免视野外 10/3 Hz 降档污染欠载率。
- 计数放新文件 `MotionStats`，不动 `VisualSyncCounters.cs`（其中的 `AnimSyncCounters` 属 perf/net 动画范围）。

**验证**：8ka 门禁 268/14/7 无新告警，548/548，AUDIT_ERRORS=0，协议 33。

**踩过的坑**：增量构建会少报依赖项目的告警（第二次构建只剩 218/0），门禁改为每次清空 obj/bin。

## M2 客机拦截 FallMonitor 抢写（A-F1）

**已完成**
- `FallMonitorClientGuard.Block = true`：客机上带 `OxySyncEntityPositionHandler` 的实体
  - `FallMonitor.Instance.UpdateFalling` 前缀直接置 `isFalling=false`、`isEntombed=false` 并跳过原判定；
  - 兜底拦截 `MoveToCell`、`TryEntombedEscape`、`TeleportInWorld`、`LandFloor`、`MountLadder`、`MountPole`、`Swim`、`Recover`、`AttemptInitialRecovery`，`CanRecoverToLadder/Pole/Swim` 返回 false；
  - `Navigator.BeginTransition` 也拦（正常路径已被 AdvancePath 补丁拦住，剩下的只会来自本地恢复逻辑，会留下 TransitionDriver 倍速、朝向、层级副作用）。
- 规则放 `Shared/Sync/ClientMotionGuards.cs`（纯逻辑 + Core 测试）；只在 `InActiveSession && !IsHost` 生效。
- 计数：被拦的写入记 `fmBlk`，放行的记 `fm`（Block=true 时 `fm` 应恒为 0，作回归哨兵）；`lw` 仍记录其余本地写入者。

**关键决定**
- 不强行把状态机切回 standing（读档时停在 falling / entombed.stuck 的实体由参数转移自行回到 standing；falling 态的重力本就被拦），避免触发 EntombedChore 等退出回调。
- RationalAi 里其余 Monitor 是否写 transform 没有逐个审计，改为看 `[MotionStats]` 的 `lw`：若实机 `lw>0`，再按 prefab 定位。

**验证**：8ka 门禁（HEAD a39a13f6）268/14/7 无新告警，549/549，AUDIT_ERRORS=0，协议 33；DLL SHA-256 `92417a25…4110`，7,883,264 B。

## M3 停步、平滑、时间戳（A-F2、A-F3、A-F5 时间戳部分、B-F6）

**已完成**
- 主机停步样本（`NetworkTransform.ServerUpdate` + `Shared/Sync/MotionSmoothing.cs: StopSampleDetector`）：移动后连续 2 帧位置不变，就把位置 SyncVar 标脏补发一次（`MotionStats.StopSamplesSent`）；单帧无子 tick 不算停步。掉落物同样有停步样本。
- 位置按采样时刻盖时间戳：`ServerUpdate` 记 `SampleTimestampUtcMs`（每帧读一次 UTC），`OxySyncManager` 第一轮（变换）改用 `OxySyncEntityPositionHandler.PositionSampleTimestamp()`；缺失、比 tick 新或老于 1 s 时回退 tick 时间戳。
- 客机外推：上限 `min(100, 1.5×实测间隔)`，速度线性衰减到 0（最远走 cap/2）；最近一段间隔 >2× 实测间隔不外推；超过上限后停在外推终点，不再弹回 `last.position`。
- 去掉快照实体的 `lerpSpeed=20` 指数跟随，直接画插值位置；只在不连续点（缓冲重置/resync/偏移重置、外推后新样本到达）记误差向量，τ=80 ms 衰减；误差 >snapThreshold(4) 才 Snap；跨传送切点直接跳且清误差（不再计入 Snaps）。
- 静止后起步：新移动样本距上一个样本 >max(250 ms, 4×间隔) 时，补一个"上一位置 @ 新样本−1 个间隔"的点，起步不再一次滑过整段空档。
- 静止心跳 1 s → 3 s，心跳只带位置，不再标脏 FlipX/FlipY；`_netNavType` 改 `ReliableImmediate`；`STALE_THRESHOLD` 改为 1.5×心跳（4.5 s），避免静止实体被当成过期而反复 resync。
- 视觉事件 due 改用"实际播放延迟"（`PlaybackDelayMs`），与身体同一时间轴。
- M4 的一部分已顺带落地（同一函数内，不拆）：播放延迟按 ≤5%（0.95–1.05×）追赶目标缓冲；抖动改为 2 s 窗口 P90（`JitterWindow`，长帧 >100 ms 不喂）；偏移 1 s 重置改为连续 5 个离群样本才重置；`CurrentBufferMs` 用每实体实测移动样本间隔（EMA）。

**关键决定**
- 停步判定用"连续 2 帧不动"而不是时间阈值：停步样本盖的是采样帧时间，客机最小缓冲 45 ms > 2 帧 + 1 tick，局域网下停步样本总能在播放越过最后一个移动样本前到达。
- 误差捕获用"上一帧的外推模型在本帧播放时刻的值 − 新插值值"，保证画面连续，而不是比较两帧位置（那样会把正常位移当误差）。
- 不加旧路径开关（FeatureFlags/Configuration 不属本分支）；靠 Core 测试和 `[MotionStats]` 验收。

**验证**：8ka 门禁（HEAD 51cafa70）268/14/7 无新告警，557/557，AUDIT_ERRORS=0，协议 33；DLL SHA-256 `aa2f5888…a3d5`，7,888,384 B。

**混跑提示**：主机与客机须同版本（ModVersion 校验本就会拒绝不同版本）。若旧客机连新主机，静止实体 3 s 心跳会触发旧客机 2 s 过期 resync。

## M4 视野、卡顿、缓冲（A-F6、A-F7、A-F4、A-F11）

**已完成**
- A-F6 `DupeWorldInterest`：视野外同世界小人只节流**不可靠**的位置包（10 Hz/每观看者）；Flip、NavType 等可靠字段一律照发。被节流掉的位置记 `PendingCatchUp`，槽位一到就补发最新快照（停步前最后一个位置不会丢）。每 tick 按观看者判断"进入视野"，进入时**立即**可靠补发全量快照（`MotionStats.ViewEnterSends`）。快照时间戳改用采样时刻。
- A-F7：客机任意实体超过 1 s 没收到位置样本即判定主机卡顿，不发 resync；resync 回复不再 `SetPosition` 硬拽、不再 `FlushVisuals(all)`，改为重置缓冲到回复位置，由误差衰减滑过去；回复里的朝向/NavType 排在已排队视觉事件之后。
- A-F4：播放延迟 5% 追赶、2 s 窗口 P90 抖动、长帧不喂、5 个连续离群才重置偏移（M3 已落地）。
- A-F11：视野余量 `max(6 格, 视口 20%)`（`Shared/Sync/ViewportRules`，整数 ceil），同时用于 OxySync 变换分档（`OxySyncManager.ResolveTransformSyncInterval`，一行）和 DupeWorldInterest；`MotionViewport` 每帧缓存一次已连接视口，逐实体判定无分配。缓冲按实测间隔计算（M3）。

**关键决定**
- 进入视野补发走 DupeWorldInterest.Tick（每 tick、每小人、每观看者一次矩形判定），不依赖"有增量才发"——静止小人进入视野同样立即补齐。
- "上报视口时带相机速度前瞻"在 `CursorManager/PlayerCursorPacket`（属 perf/net），本分支不做；余量放宽已覆盖大部分平移场景。

**共享文件**：`OxySyncManager.cs` 两行（第一轮变换的时间戳参数；分档视野判定改调 `MotionViewport`）。

**验证**：8ka 门禁（HEAD 4a2dc386）268/14/7 无新告警，558/558，AUDIT_ERRORS=0，协议 33；DLL SHA-256 `b3e48f97…b284`，7,891,456 B。

## M5 时钟（A-F8）

**已完成**
- `Shared/Time/ClientClockSlew.cs`（纯逻辑）：客机 `GameClock.AddTime` 前缀改为
  - 按样本限速：最多跑到"最后样本 + min(距样本实时, StallAfter)×本地速度"，StallAfter = clamp(2×实测样本间隔, 0.35, 3) s——主机停（卡顿/暂停）客机钟就跟着停，这是跟随主机，不是纠正冻结；
  - 连续调速：`dt' = dt × clamp(1 + 误差/2 s, 0.5, 1.5)`，死区 ±0.02 s；
  - 只保留两种阶跃：落后 >5 s SnapForward（SetTime，只向前），领先 >30 s 回拨（主机回档/重连）。
- `ClientClockSync`：样本时间按"到达 − RTT/2"折算；同一主机时间的第二路样本（SyncVar 与 WorldCyclePacket 重复）不移动锚点；回拨日志去掉 5 条上限，改为每分钟至多 1 行并带累计数；`Describe()` 增加 slewFrames / stallFrames / maxLead / stallAfter。
- 旧的 `ClientClockCorrection.Decide` 与 `ClockHoldBudget` 保留（原测试仍覆盖），运行时不再使用。
- `[MotionStats]` clock 段：`rew`（应为 0）、`snap`、`slew`（调速掉/补的游戏秒）、`stall`（跟随主机停的帧数）、`lead` 区间与 |lead| 均值。

**关键决定**
- 主机速率直接用客机本地 `Time.timeScale`（速度由 GameSpeedSyncer 同步）；主机实际比名义慢的部分（每帧 0.2 游戏秒截断）由每个新样本重新锚定吸收，0.2 游戏秒一个样本时误差 ≤ 几毫秒，不做速率估计。
- 只影响 GameClock（时段、昼夜、周期事件）；模拟 dt、动画、插值时间轴（UTC/Stopwatch）不受影响。

**验证（Core 模拟）**：3× 专服 + 2.05 s 主机卡顿：0 次阶跃，最大领先 ≤1.2 s（旧逻辑约 6 s 并回拨），4 s 内回到 <0.1 s；1× 监听主机 1 s 一个样本：预热后 0 次停钟；阶跃阈值、调速因子边界、双路重复样本各有测试。

**验证**：8ka 门禁（HEAD 06d081e4）268/14/7 无新告警，561/561，AUDIT_ERRORS=0，协议 33；DLL SHA-256 `4572cc32…3c9e`，7,893,504 B。

## M6 开工包与散落物（A-F9 协议 33 版、A-F12）

**已完成**
- `StandardWorker_WorkingState_Packet.OnDispatched`：工人带 `OxySyncEntityPositionHandler` 时，把开工/收工（NavType、朝向、StartWork/StopWork、MultitoolController 动画）克隆一份排进该实体的视觉延后队列：due = 到达时刻按"最快到达"映射回主机时间 + 播放延迟，并排在已排队事件之后；版本号与重试协程在真正执行时才取（保持新包取消旧重试的语义）。
- `ScatterGlide`（新文件）：`ItemAnnouncements.ApplyToKnownItem` 发现格子不同时，≤3 格的校正用 150 ms smoothstep 滑过去（滑动期间移除本地重力，结束时恢复 Faller），>3 格或物体未激活仍直接 SetPosition；被拾取/销毁即取消。计数 `scatter glide / snap`。

**关键决定**
- 开工包没有主机时间戳（协议 33 不改线格式），只能用"到达时间 − 最快单程"近似；精确对齐需协议 34 给包加时间戳。

**验证**：8ka 门禁（HEAD b71b47f5）布局 up to date，268/14/7 无新告警，561/561，Cecil 1251 个补丁类 0 未解析、成员引用 10660 / 0 未解析，协议 33，AUDIT_ERRORS=0；DLL SHA-256 `db1a2c8577eeec5a643098d973788a34c1127d284a7001647090328abb62f20d`，7,895,040 B。

## 需要协议 34 才能做的增强
1. 开工/收工包（`StandardWorker_WorkingState_Packet`）带主机时间戳，按真实主机时刻排队（A-F9 精确版）。
2. resync 回复（`TargetRpcReceiveFullState`）带主机时间戳，回复可直接按时间插入缓冲而不是重置（A-F7(c)）。
3. （可选）停步样本加显式"静止"标记，客机无需靠"两样本位置相同"判断。

## 未完成 / 下一步
- 实机验收（188 / 本机均未碰）：同一存档 3×、改前（M1 构建）与改后各 20–30 min，看 `[MotionStats]`：`lw`/`fm`=0、`snap`=0、`over` 最大 ≤0.05 格、`skew` 均值 ≤10 ms、`under` ≤1%、`rew`=0、`|lead|` P95 ≤0.3 s。
- 相机速度前瞻上报视口（`CursorManager`/`PlayerCursorPacket`，属 perf/net）。
- RationalAi 其余 Monitor 是否写 transform：看实机 `lw`。
