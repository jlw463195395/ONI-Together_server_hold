# 上游 v0.8.1 合并复核记录 (2026-11-29)

- **合并基线**：上游 `Lyraedan/Oxygen_Not_Included_Together` `main` @ `450822e0`（tag `v0.8.1`，2026-11-28 发布；相对 `b58714d7` 共 74 个提交、166 个文件 `+9863/-2418`）；合并前 `liweijin` @ `342e287f`（基于 `b58714d7`）。
- **合并方式**：`main` 快进至 `450822e0`；在 `merge/upstream-20261129` 上执行 `git merge --no-ff main` 生成 `1f17d276`，零冲突（`liweijin` 改动的 17 个文件与上游改动没有交集）。
- **语义冲突排查**：
  - `MainThreadExecutor` 公开 API（`dispatcher`、`QueueEvent(Action)`、`QueueEvent(bool, Action)`）与上游一致，0.8.1 新增代码中没有新的调用点；
  - `Shared.Networking` 下的 `FrameActionQueue` / `SnapshotFreshness` / `SnapshotOrdering` 在合并后的代码树中没有同名类型；
  - `ONI_Together.csproj` 只改了版本号（`0.8.1-alpha`）并移除了 `RiptideNetworking.Riptide`；`TargetGameVersion`（`764025`）与 `CurrentProtocolVersion`（`2`）不变。
- **许可证**：上游自 `v0.8` 起改用自定义 source-available 许可 *Lyraedan ONI Together License v1.0*：允许公开托管源码与 fork；禁止公开发布编译产物、禁止商业用途；向上游提交的贡献不得主要由 AI 生成。`AGENTS.md` 与 `docs/PROJECT_MEMORY.md` 中的 MIT 表述已更正。
- **CI 风险**：fork 上 Actions 处于开启状态，`DISABLED_publish.yml` 实际为 `active`，推送 `v*` tag 会触发 NuGet 打包发布流程，因此本次没有向 fork 推送 tag。

## 验证

| 项目 | 结果 |
| :--- | :--- |
| 8ka 纯托管核心测试 `tests/ONI_Together.Core.Tests`（`.NET SDK 8.0.128`；`git archive 1f17d276` 解压至 `~/oni-verify/merge-1f17d276`；归档 SHA-256 `33219a875bb253bc13c4c1cadeca1e747bb591cad1b161ca56a3236bedfc4e1d`，本地与 8ka 一致） | `RESULT 13 passed, 0 failed`，`EXIT=0` |
| 主 Mod `ONI_Together.csproj` 编译 | **未执行**：8ka 的 `/opt/mengyao-build/oni-game/OxygenNotIncluded_Data/Managed` 是空目录，全盘找不到 `Assembly-CSharp*.dll` |
| 双端联机、存档传输、重连实测 | **未执行**（原因同上） |

## v0.8 审计项在 0.8.1 中的状态（静态阅读，待实机确认）

| 审计项 | 0.8.1 状态 |
| :--- | :--- |
| P0-1 `NetworkTransform` 跨机时钟偏差 | **上游已修**：改用本地 `Stopwatch` 单调时钟，估计主机时钟偏移与到达抖动，并丢弃 `hostTimestamp < _lastHostTimestamp` 的乱序包（`Shared/OxySync/NetworkTransform.cs:94–161`） |
| P1-2 `GetPlayersInGroup(...).Count > 0` 热路径分配 | 未修（`OxySyncManager.cs:436`） |
| P1-3 断线清理 / 重载重连 | `LiteNetLibServer.MarkClientLoading` / `ConsumeReconnectFromLoad` 已有实现；但 `InterestGroupManager.ClearPlayer` 全仓**没有调用方**，任何传输层断线后都会残留兴趣组订阅 |
| P1-4 `string.GetHashCode()` 用作协议标识 | 未修（`Shared/OxySync/NetworkBehaviour.cs:100`、`L157`、`L201–259`） |
| P0-5 进火箭崩溃：`GetGroupId` 之前未校验 cell | 未修（`OxySyncManager.cs:268`、`L453`） |

## 下一步

1. 在 8ka 恢复正版 ONI（`764025`）的 `Managed` 目录，补做 `v0.8.1` 主 Mod 编译与双端冒烟测试。
2. 按优先级修复剩余审计项：P0-5 → P1-3 → P1-2 → P1-4（P1-4 会改变网络 ID，主客机必须同时升级到同一版本）。
