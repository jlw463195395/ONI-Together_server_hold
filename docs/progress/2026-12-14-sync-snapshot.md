# 2026-12-14 同步快照（`feat/sync-snapshot`）

- 基线：`liweijin` @ `11adb7b1`（协议 30）。分支 `feat/sync-snapshot`，只推 `origin feat/sync-snapshot`。
- 目的：同一瞬间让主机（专服或房主）和每个客机各写一份同格式的转储，逐对象、逐格对比，产出人能读的差异报告。
  客机平时不带测试 harness，这是第一个能在正常玩家机器上做实时对比的手段。
- **未做任何运行时测试**（按要求不碰 188 与本机游戏）。门禁结果见文末。

## 一、设计

### 流程（主机侧 `SyncSnapshotHost`，客机侧 `SyncSnapshotClient`）

| 阶段 | 主机 | 客机 | 超时 |
| :--- | :--- | :--- | :--- |
| Settling | `MultiplayerPauseHold.Acquire(SnapshotCapture)` 暂停（原本就暂停则不叠加、结束不恢复）；等暂停生效且 ≥10 帧；`DispatchPendingBulkPackets()` 冲掉批量队列；给每个参与客机发 `prepare` | — | 暂停 5 s 不生效也继续 |
| Preparing | 同时分帧算自己的格子摘要 | 收到 `prepare`（走**有序世界通道**，不是 priority 通道，所以它之前主机发的所有可靠包都已应用）→ 等本地暂停 + ≥1.5 s + ≥15 帧（让插值/逐帧队列/延迟掉落排空）→ 分帧算格子摘要 → 回 `ready`（附 24 B/块的紧凑摘要、`settleMs`、`deferredDrops`） | 20 s 未回 ready 的客机被剔除并写进报告 |
| Capturing | 对每个客机比较摘要，挑出差异块（最多 48 块/客机，合计 ≤192），发 `capture`；自己转储（含所有被挑中块的逐格数据） | 转储（含主机点名的块）→ 回 `captured` → 后台线程 gzip，并在本地留一份 | 30 s |
| Uploading | **默认此时恢复游戏**（转储已冻结在内存）；`hold` 选项则等上传完再恢复；按块重组上传 | 16 KB/块，令牌桶限速（默认 64 KB/s，`rate=` 可调 8–2048），每帧最多 4 块，可靠通道 | 60 s 无进展即放弃该客机 |
| Reporting | 工作线程解析+对比，写 `report.txt` / `summary.txt` / `status.json`，给客机发 `done` | 释放内存 | 180 s |

- 全程总上限 900 s；`snapshot cancel`、主机掉线/会话结束、任一阶段异常都会走取消路径：给客机发 `cancel`、释放暂停、写 status。
- 有热加入（`JoinReplayManager`）或硬同步进行中时拒绝开始；释放暂停时若热加入正持有同一原因则交给它释放。
- 只读：只读游戏状态，不改任何对象；所有异常只打 `LogWarning`（ONI 把任何 error 日志当崩溃界面）；包反序列化遇到非法长度只标记 `Invalid` 不抛异常。
- 不依赖 `ONI_TOGETHER_TEST_DIR`：在普通玩家客机上同样工作。

### 转储内容（`Shared/Diagnostics/SyncSnapshot.cs`，gzip 文本，一行一条，Tab 分隔）

| 记录 | 内容 |
| :--- | :--- |
| `H` | 头：tag、session、role、cycle、time、paused、frame、grid、registry、protocol、activeWorld、settleMs、deferredDrops、captureMs、统计 |
| `E` | 每个带 `NetworkIdentity` 的活对象（复用 `EntityDump.Describe`）：NetId、实例 id、prefab、cell、world、kind、是否在注册表、质量、温度、所在存储（holder NetId/prefab/index/是否镜像）、朝向/元素 |
| `T` | 可见状态（只写非默认值）：`active=0`、`selectable=0`、`animOff=1`；非散装物还有 `anim`、`mode`、`op`（IsOperational）、`working`（IsActive）、`enabled`（禁用按钮）、`prio`、`owner`（Assignable 归属）、`door`、`suit`/`suitTank`（服装柜里的服装与气罐质量）、`m.<子动画>`（仪表：动画@百分比，最多 4 个） |
| `S` | 每个存储：holder、index、cell、world、件数、总质量、`prefab#NetId:kg` 列表（每存储最多 300 件） |
| `M` | 小人：`eq.<槽>`=装备 `prefab#NetId`，`own.<槽>`=已分配的建筑 `prefab@cell` |
| `V` | 每个 OxySync 行为的 SyncVar：NetId、类型、BehaviourId、兴趣组、字段、值（浮点四舍五入，长串/集合取哈希） |
| `C` | 每世界每 16×16 块的格子摘要（与 `cells`/`celldiff` 同一 `CellDigestEntry`） |
| `X` | 差异块的逐格数据 `cell=元素:kg:K` |

### 对比（`Shared/Diagnostics/SyncSnapshotDiff.cs` + `SyncSnapshotReport.cs`，纯逻辑，核心测试覆盖）

- 对象：复用 `EntityDiff`（按 NetId → 按 prefab+位置 → 按建筑格配对）。报告里 **missing on client**（仅主机有）/ **extra on client**（仅客机有）/ **netid-mismatch**（同 prefab 同位置不同 NetId）/ prefab 不同 / kind 不同（地上 vs 存储里）；搬运中、存储内、辅助对象分开计数。
- 状态：两边都有的同 NetId 同 prefab 对象逐字段比较（数值容差 0.01 或 1%）。
- 存储：按 holder NetId+index 比较各 prefab 总质量；缺失/多出/内容不同。
- 小人：按 NetId（再按名字）比较装备与分配。
- SyncVar：按 NetId|BehaviourId|字段 比较；主机有而客机没有的按类型计数（客机只持有它订阅的兴趣组，这部分差异是预期的，单独列出）。
- 格子：`CellDigestCompare`（每世界元素/固体不一致块数、质量误差、温度误差、最差块），再加差异块的逐格对比。
- **TOP CATEGORIES**：所有差异按「类别 + 字段 + prefab」排行（前 20），最先看这一段。

### 新包（**改了线格式，未升协议号**，合并时由编排方统一升）

`PacketRegistry` 自动注册，未改注册表文件。三个新包（`ONI_Together/Networking/Packets/Events/SyncSnapshotPackets.cs`）：

1. `SyncSnapshotControlPacket`（主机→客机，可靠、非 priority）：session、tag、op（prepare/capture/cancel/done）、上传预算、差异块列表、备注。
2. `SyncSnapshotReplyPacket`（客机→主机）：session、tag、op（ready/captured/failed）、info、紧凑摘要。
3. `SyncSnapshotChunkPacket`（客机→主机）：session、tag、index、总块数、总字节、数据（≤64 KB）。

包指纹会变：新旧版本混连会因指纹不同被拒，所以主客必须同版。

## 二、文件

新文件：
- `Shared/Diagnostics/SyncSnapshot.cs`（格式读写、gzip）、`SyncSnapshotDiff.cs`、`SyncSnapshotReport.cs`、`SyncSnapshotTransfer.cs`（上传重组、限速、会话模型、差异块挑选、标签清洗）、`SyncSnapshotFolder.cs`（按目录生成报告，主机与离线工具共用）
- `ONI_Together/DebugTools/SyncSnapshot/SyncSnapshotService.cs`（命令、包入口、帧泵）、`SyncSnapshotHost.cs`、`SyncSnapshotClient.cs`、`SyncSnapshotCapture.cs`（采集 + `CellDigestBuilder`）、`SyncSnapshotFiles.cs`（目录、清理、桥接 JSON）
- `ONI_Together/Networking/Packets/Events/SyncSnapshotPackets.cs`
- `tests/ONI_Together.Core.Tests/SyncSnapshotTests.cs`（19 个用例）
- `tools/snapshot-diff/`（离线对比工具，.NET 8 控制台）
- `tools/web-panel/client/src/components/SyncSnapshotPanel.tsx`

**改动的已有文件（热文件改动均为几行）**：
- `ONI_Together/DebugTools/TestHarness.cs`：+1 个 `snapshot` case（3 行）
- `ONI_Together/DebugTools/EntityDump.cs`：`Describe` 由 private 改 internal（1 行）
- `ONI_Together/ServerMode/DedicatedCommandHandler.cs`：+`Snapshot` case
- `ONI_Together/ServerMode/DedicatedWebBridge.cs`：+2 个 GET 路由与 `QueryValue` 辅助函数
- `Shared/ServerMode/DedicatedCommandParser.cs`：+`DedicatedCommandKind.Snapshot = 14`、`/snapshot` 解析与帮助文本
- `tests/ONI_Together.Core.Tests/Program.cs`、`ONI_Together.Core.Tests.csproj`：注册测试、链接新文件
- `tools/web-panel`：`server/src/bridgeClient.ts`（`snapshots()`、`snapshotReport()`、`normalizeSnapshotList`）、`server/src/routes.ts`（4 个路由）、`server/tests/panel.test.ts`（1 个用例）、`client/src/api.ts`、`client/src/types.ts`、`client/src/components/SaveDashboardView.tsx`（诊断页挂卡片）
- **未改**：`PacketRegistry.cs`、`ProtocolCompatibility.cs`、`fix/suits` 涉及的服装/储物柜/装备文件。

## 三、给部署代理的使用指南

### 触发（任选其一，均需 OP/控制台权限）

1. Web 面板：存档 → 诊断页 → 「同步快照」卡片 → 填标签（可空）→「拍摄同步快照」。卡片自动刷新进度，完成后点「报告」查看全文。
2. 桥接（188 本机）：
   ```powershell
   $h = @{ 'X-Bridge-Token' = '<token>' }
   Invoke-RestMethod -Method Post http://127.0.0.1:18081/api/bridge/command -Headers $h -ContentType 'application/json' -Body '{"command":"snapshot start live1"}'
   Invoke-RestMethod http://127.0.0.1:18081/api/bridge/snapshots -Headers $h            # 列表 + 状态 + summary
   Invoke-RestMethod "http://127.0.0.1:18081/api/bridge/snapshots/report?tag=live1" -Headers $h   # 报告全文（≤1 MB）
   ```
   面板侧对应：`GET /api/snapshots`、`POST /api/snapshots {tag, rateKB, hold}`、`POST /api/snapshots/cancel`、`GET /api/snapshots/<tag>/report`。
3. 控制通道 / 聊天：`/snapshot start [标签] [rate=KB] [hold]`、`/snapshot status`、`/snapshot cancel`、`/snapshot list`、`/snapshot report <标签>`、`/snapshot diff <标签>`（按磁盘文件重新生成报告）。房主（非专服）也可在聊天里用。
4. TestHarness：`snapshot start TAG` 等同上（文件在 `$ONI_TOGETHER_TEST_DIR/snapshots/TAG/`）。

建议：在有玩家抱怨"看到的不一样"时立刻拍；`hold` 只在需要上传期间也完全静止时用（上传可能要几十秒）。默认 64 KB/s 对局域网几乎无感，公网玩家上传慢可设 `rate=16`。

### 文件位置

- 专服：`<run-home>\snapshots\<标签>\`，188 上即 `D:\oni-dedicated\server\snapshots\<标签>\`；保留最近 12 个标签。
- 房主 / 客机本地副本：`文档\Klei\OxygenNotIncluded\oni_together_snapshots\<标签>\local-<session>.snap.gz`（客机保留最近 4 个）。
- 目录内容：`host.snap.gz`、`<玩家名>-<玩家ID>.snap.gz`、`status.json`（阶段、每个客机 ready/captured/uploaded/失败原因）、`summary.txt`（每客机一行）、`report.txt`（全文）。
- 离线重算：把整个标签目录拷到 8ka，`DOTNET_ROLL_FORWARD=Major dotnet run --project tools/snapshot-diff -c Release -- <目录>`；或 `-- host.snap.gz 某客机.snap.gz` 只打印一对。`.snap.gz` 是 gzip 文本，`zcat x.snap.gz | grep '^T'` 即可人工翻查。

### 怎么读报告

1. `SUMMARY` 每客机一行：`missingOnClient`（客机缺的对象）、`extraOnClient`（客机多出的）、`netIdMismatch`、`stateDiff`、`storageDiff`、`dupeDiff`、`syncVarDiff`、`cellChunksDrifted=差异块/比较块`、`detailCells`（逐格不一致数）。
2. 第二行核对两端是否都 `paused=1`、客机 `settleMs`/`pendingDrops`；任一端没暂停时差异里会混入正常的模拟噪声。
3. `TOP CATEGORIES` 先看：例如 `object missing-on-client Atmo_Suit`、`state anim Ladder`、`dupe equipment`、`syncvar StatusItemsSyncer.xxx`。
4. 分节：`[OBJECTS]`（沿用 entdiff 的 PREFAB/DETAIL 行）、`[OBJECT STATE]`、`[STORAGES]`、`[DUPLICANTS]`（装备 NetId 主客不同正是 `fix/suits` 要的证据）、`[SYNCVARS]`、`[CELLS]`（每世界、最差块、`CELLS w3 (x,y)` 逐格 `host=元素:kg:K client=…`，块坐标 ×16 即格坐标）。
5. `status.json` / 报告头的 `LEFT OUT` 列出被剔除的客机及原因（未及时 ready、断线、上传停滞）。

## 四、限制

- 未经实机验证；首次实机建议先在 188 测试实例（非生产）或空闲时段跑一次，盯 `[SyncSnapshot]` 日志行与 `status.json`。
- 暂停期间玩家仍能下指令（挖、建），主机会在暂停中创建任务；所以要求尽快拍完（通常几秒），差异里少量与此相关的条目属正常。
- 客机只持有订阅兴趣组的 SyncVar 和视野块的位置/格子更新，报告里 `syncVarHostOnly`、远离客机视野的格子漂移有一部分是设计如此。
- 每存储最多列 300 件；超出只计件数与总质量。逐格数据每客机最多 48 块（按严重度：元素/固体 > 质量 > 温度）。
- 采集单帧最重的是对象段（`FindObjectsByType<NetworkIdentity>`，与 `entities` 命令相同），大存档可能一帧 100–300 ms；格子摘要分帧（每帧 13 万格）。内存：转储文本 + gzip 在客机上传完即释放；主机上传重组上限 48 MB/客机。
- 主机→客机的 `prepare` 作为屏障只保证可靠有序通道；不可靠的位置包靠 1.5 s 静置覆盖，不是严格保证。
- 新包改变包指纹，必须主客同版；协议号保持 30，待编排方合并时统一升。

## 五、门禁（8ka，`DOTNET_ROLL_FORWARD=Major`，工作区 `~/oni-build/wt-snap`，ModFolder `~/oni-build/mod-output-snap`）

代码提交 `6092d3dd`（本文档提交只改文档，不影响 DLL）：

| 门禁 | 结果 |
| :--- | :--- |
| Release 编译 `ONI_Together.csproj` | 0 错误；去重后 265 条警告（与基线相同，新文件 0 警告） |
| Core Tests | **493/493**（基线 474 + 本分支 19） |
| Mono.Cecil 审计（`/tmp/oni-audit-desync` 的扩展版拷贝为 `/tmp/oni-audit-snap`，只改 DLL 路径与期望协议 30） | `AUDIT_ERRORS=0`：协议 30、1216/1216 HarmonyPatch、10405 个游戏成员引用 0 未解析 |
| `tools/web-panel` `npm run typecheck && npm run build && npm test` | 全过，9/9（基线 8 + 1） |
| `tools/snapshot-diff` 编译 | 通过 |
| `ONI_Together.dll` | 7,791,616 bytes，SHA-256 `fc386e4ded30c1dff35b94a35adcccb111b6a8d6fabbd9bc3e12a9cee4b6a622` |

合并预演：开发期间 `origin/liweijin` 已前进到 `c3803df0`（合入 `fix/suits` + `fix/desync`，协议 31）。在 8ka 上把本分支合进
`c3803df0`：**无冲突**，Release 0 错误，Core Tests **514/514**。合并时协议号沿用/再升由编排方决定（本分支不改 `ProtocolCompatibility`）。
