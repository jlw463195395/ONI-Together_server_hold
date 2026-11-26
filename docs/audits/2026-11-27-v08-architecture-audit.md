# v0.8 架构深度审计与 Colab CPU 验证记录 (2026-11-27)

- **审计基线**：上游 `Lyraedan/Oxygen_Not_Included_Together` `main` @ `b58714d7`（`v0.8` + November Bugfix Update `764025` + `FixRoomConstrains`），`liweijin` Rebase 后提交 `2847c0da`。
- **代码规模**：591 个 C# 文件（较 `v0.7.3` 基线 489 个文件新增约 102 个文件，主要来自 OxySync 与 LiteNetLib）。

---

## 一、Colab CPU 实测验证结果

在 Google Colab 标准 CPU 运行时（`oni-cpu`：`m-s-usw4a1-33h6oexrqmpnf`，2 vCPU / 12 GiB RAM / Ubuntu 24.04）安装 `.NET SDK 8.0.428` 并拉取 `liweijin`（`2847c0d`）执行：

```bash
dotnet run --project tests/ONI_Together.Core.Tests/ONI_Together.Core.Tests.csproj -c Release
```

- **结果**：`RESULT 13 passed, 0 failed`（`EXIT=0`），验证完成后已执行 `colab stop -s oni-cpu` 释放实例（本次仅消耗约 `0.10` Compute Units）。
- **验证边界**：仅覆盖无 ONI 依赖的纯托管核心测试（`SnapshotFreshness`、`SnapshotOrdering`、`FrameActionQueue`）。主 Mod `ONI_Together.csproj` 编译与双端联机实测仍需在持有正版 ONI `Managed` DLL 的构建机（8ka）完成。

---

## 二、Rebase 差异与既有修复评估

1. **已由上游替代并移除**：旧 `EntityPositionHandler.cs` 与 `EntityPositionPacket.cs` 在 `v0.8` 被移除，迁移为 `ONI_Together/Networking/OxySync/Components/Entities/OxySyncEntityPositionHandler.cs`（继承 `Shared.OxySync.NetworkTransform`），其内部已改为本地单调时间 `_lastSyncReceivedTime = Time.unscaledTime` 判断过期。
2. **依然有效的 `liweijin` 修复**：上游 `v0.8` 的 `ONI_Together/Networking/Components/MainThreadExecutor.cs` 仍保留原版 `WaitForSecondsRealtime(0.5f)` 递归协程，我们保留的 `FrameActionQueue` 每帧有界 FIFO 派发依然直接解决主线程队列卡顿与异常中断问题。

---

## 三、v0.8 新架构核心问题审计

### 1. [P0] `NetworkTransform` 未接入 `SnapshotTimeline`，跨机器时钟偏差破坏插值
- **证据**：
  - `Shared/OxySync/SnapshotTimeline.cs` 已实现远端时间戳到本地单调时钟映射与抖动缓冲，但全仓仅在 `ONI_Together/DebugTools/UnitTests/OxySyncTests.cs` 中被单测调用，**未在 `NetworkTransform.cs` 中实例化或调用**。
  - `OxySyncManager.cs:348` 使用主机系统时间 `DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()` 作为 `Timestamp`。
  - `Shared/OxySync/NetworkTransform.cs:256`（`UpdateInterpolation`）与 `L301`（`PruneSnapshots`）直接拿**客户端本地** `DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()` 与主机时间戳做差比较。
  - `NetworkTransform.cs:88–103`（`AddSnapshot`）仅判末尾相等去重，不拒绝乱序晚到的 `Unreliable` 旧包，会破坏 `_snapshots` 的时间有序假设。
- **后果**：只要主客机系统时钟相差超过 ~200 ms，客户端就会把收到的快照全部判过期丢弃或永远卡在首帧，导致小人高频闪现/退化为无插值跳变。
- **修复方向**：在 `NetworkTransform` 中接入 `SnapshotTimeline`，统一在本地单调时钟域内排序、剪枝与插值，并拒绝 `timestamp <= lastRemoteTimestamp` 的乱序包。

### 2. [P1] `OxySyncManager` 热路径每 Tick 临时分配、销毁索引泄漏与跨区更新盲区
- **证据**：
  - `OxySyncManager.cs:382`：`InterestGroupManager.GetPlayersInGroup(key.Group).Count > 0` 每次都会 `new List<ulong>()`；对每 Tick 所有脏对象构成不必要的 GC 压力（应改为零分配的 `HasPlayersInGroup(int groupId)`）。
  - `OxySyncManager.cs:321–325`：检测到 `behaviour.IsDestroyed` 时仅从 `_behaviours` 移除，未清理 `_behaviourLookup` 与 `_behavioursByGroup`，若清理事件漏触发会导致字典/集合残留。
  - `OxySyncManager.cs:394–408`：只有在 `L338` 存在脏 SyncVar 时才会执行世界/区块迁移检查；静止或未触发 SyncVar 的对象切换世界/区块后不会及时迁移 `InterestGroup`。
  - `OxySyncManager.cs:405`：跨区块迁移后调用 `behaviour.MarkAllDirty()`（上游注释也质疑其必要性），容易引起小人跨 16x16 chunk 边界时重复全量广播。

### 3. [P1] LiteNetLib 传输层清理与重载重连缺口
- **正面进展**：`LiteNetLibServer` / `LiteNetLibClient` 实现了原生 LAN 广播发现、`UnsyncedEvents = false` 主线程安全投递、4 通道以及内置带宽/PPS 统计。
- **发现的问题**：
  - `LiteNetLibServer.cs:221–241`：`OnPeerDisconnected` 未调用 `InterestGroupManager.ClearPlayer(clientId)`，断线客户端的旧兴趣组订阅会长期残留。
  - `LiteNetLibServer.cs:39–40`：`MarkClientLoading` 为空实现、`ConsumeReconnectFromLoad` 恒返回 `false`，存档重载重连期间的 loading 状态管理尚未补齐。
  - `LiteNetLibClient.cs:28–39`：上游注释记录了重载世界重连后 `PeerConnectedEvent` 延迟 3.5s 甚至丢失的问题，目前依靠 `_connectedEventDelivered` 轮询兜底，需在双端回归测试中重点观测。

### 4. [P1] `string.GetHashCode()` 被用作网络协议标识
- **证据**：`Shared/OxySync/NetworkBehaviour.cs:100`（`BehaviourId`）、`L157`（`SyncVarField.Hash`）、`NetworkTransform.cs:71–73`、`PrintingPodSyncer.cs:31`、`SpaceBuildingPatches.cs` 等多处直接使用 `string.GetHashCode()`。
- **风险**：.NET 8（`ONI_Together_DedicatedServer`）中 `string.GetHashCode()` 每次进程启动都会随机加盐，无法与 Unity Mono 客户端对齐；未来若启用独立服务端或跨运行时通信会直接失效，建议逐步替换为确定性哈希（如 FNV-1a 32-bit）。

### 5. [P0/待实机堆栈确认] 上游已知问题：小人进入太空火箭崩溃 (`Crash when duplicant enter the space rocket`)
- **静态代码线索**：
  - `RocketPatches.cs` 目前仅对 `LaunchableRocketCluster.StatesInstance.IsNotGroundBound` 做了空保护；`RocketConduitReceiverPatch` / `RocketConduitSenderPatch` 仅覆盖导管。
  - `DuplicantPatch.cs` 给小人挂载了 `OxySyncEntityPositionHandler` 与 `VitalStatsSyncer`，`MinionMultiplayerInitializer.cs` 在客户端禁用了 `ChoreDriver`/`ChoreConsumer`/`MinionBrain`/`Sensors` 并挂载 `StatusItemsSyncer`。
  - 当小人进入火箭座舱或切入 `IsModuleInterior` 内部小世界时，涉及网格位置突变/暂时无效 cell、实体存储销毁或隐藏与跨世界切换：
    1. `OxySyncManager.cs:260` 与 `L399` 调用 `WorldChunkHelper.GetGroupId(worldId, Grid.PosToCell(pos))` 前未校验 `Grid.IsValidCell(cell)`；
    2. `VitalStatsSyncer.cs:80–83` 每秒直接访问 `_element.DiseaseIdx` 与 `_amounts.ModifierList`，缺少对 `_element` / `_amounts` 为空的防御判断；
    3. 缺少 `PassengerRocketModule` / `ClustercraftInteriorDoor` 登舱状态同步与客户端空保护。
  - **下一步**：在 8ka 双端复现小人进火箭，采集第一现场 `Player.log` 堆栈后再做精准修复（同时关注上游未合入 PR `#268` `Effects.Add` null crash 与 `#265` `SweepBotStation` operational getter）。
