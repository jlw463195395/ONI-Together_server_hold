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

**验证**：见 M2 提交后的门禁行（本节末尾补）。
