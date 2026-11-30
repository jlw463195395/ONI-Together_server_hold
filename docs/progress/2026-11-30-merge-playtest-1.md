# 合并实测 1 构建到 `liweijin`（2026-11-30）

- 来源：`origin/fix/playtest-1` @ `0b8f48b9`（协议 10）= `liweijin` `0c661ad0` + M5 高频同步合并（`e22f97a7`，协议 9）及其修复 `1fb667ce`、`cb77f5e7` + `8b69a290`（客户端不再移除从未注册组件的重力）+ 实测 1 的修复（`docs/progress/2026-11-30-playtest-1.md`）。
- 工作分支 `merge/playtest-1`（主工作区，从 `merge/m5-high-tick` 快进到 `0b8f48b9` 后继续提交），全部通过后快进 `liweijin`。协议仍是 **10**：本次修改都不改线格式。
- 结论：实测的两条线索都查清了。上行 `CommandPacket` / 下行 `ClientRpcPacket` 是位置重同步的死循环（TargetRpc 在客户端从不执行 + 在主机不推送的区块要位置），已修；服务器 30 FPS 是 Unity 垂直同步锁在 188 远程桌面显示器的 32 Hz 上，不是我们限的，但同步节奏因此把 30 Hz 的复制人降成 15.6 Hz，已修。另修了两条会让场景判失败的软 `[ERROR]` 日志。同步面板（Shift+F3）在主机和客户端都能打开、数值合理。owner 马上要和朋友开玩，按编排方要求在最终代码上只重跑了冒烟和命令场景就收尾，共享宇宙端到端、打印舱、选母星界面没有在新构建上跑完（§4）。
- 最终代码 `85a1688a`：8ka 0 错误、去重警告 265、核心测试 **210/210**，`ONI_Together.dll` SHA-256 `55169ab073d937a3fe2327e62afc3b67f1e25ffa2ac7a5c1a4932a4f85b4202d`，8ka 上的 Mod 文件夹 `~/oni-build/mod-output/ONI_Together_dev`（188 已部署同一份）。之后只有文档提交。

## 1. 实测线索的结论

### 1.1 客户端约 7 个 `CommandPacket`/s 上行、7.8 个 `ClientRpcPacket`/s 下行：**确认是位置重同步的死循环，已修**

用新计数器在原构建（`0b8f48b9`，DLL `76e4e580…`）上跑 `scenario_netsync.ps1 -Universe -Server -Seed 424244 -RunMinutes 5`（专用服务器，与实测相同；客户端认领并看着 w1）：客户端 `entitySync.resyncRequests` 每分钟 1312 / 1330 / 1374 / 1407 / 1404（约 22/s），**`resyncApplied` 每次采样都是 0**；`CommandPacket` 上行 21.9–23.5/s，`ClientRpcPacket` 下行 13.1–14.4/s，主机侧数字一致。也就是：请求几乎全是位置重同步，主机回了一大半，但客户端一个都没用上。三个原因叠在一起：

1. **TargetRpc 在客户端从来不执行**（上游就有）。`CallTargetRpc` 把 `[TargetRpc]` 当作带目标玩家 id 的 `ClientRpcPacket` 发出，客户端的 `ClientRpcPacket.OnDispatched` 却只在 `[ClientRpc]` 表里找方法，找不到就静默返回。于是 `TargetRpcReceiveFullState`（位置重同步的回复）和聊天记录 `TargetRpcReceiveHistory` 全被丢掉，过期的实体每 0.5 s（冷却时间）再要一次，永远停不下来。修复：带目标 id 的包调用 `InvokeTargetRpc`（`c3219a68`）。
2. **在主机不推送的地方要位置**。主机按客户端相机矩形覆盖的区块订阅兴趣组（`PlayerCursorPacket.UpdateChunkSubscriptions`，不加边距），客户端却对视口外再加两个区块（32 格 + 2 格）内的所有过期实体要位置。那一圈里的小动物永远收不到更新，所以永远过期。修复：只对正在看的星球上、落在订阅区块内的实体要位置（`InterestGroupIds.ChunkOverlapsRect`，核心测试与 `CollectRect` 逐格对照）；主机的订阅矩形把相机右上角那一格当成开区间，顺带 +1（`c3219a68`）。
3. **主机不回的请求也照样每 0.5 s 一次**。前两项修完后（构建 `2f3bf6dc`）同一场景仍有每分钟 566–582 次请求（约 9.6/s），`resyncApplied` 只有 2–10/分钟，主机 `ClientRpcPacket` 只发 0.6/s，说明这些请求主机根本没回。没回的原因还没查清（见 §4）；先让没有回音的请求退避：0.5、1、2、4、8、16 s，之后每 30 s 一次，收到主机任何更新就复位（`ResyncBackoff`，核心测试）。`netstats` 的 `entitySync` 增加 `resyncServed`（主机回了几次）、`commandsUnresolved`、`resyncTargets`（客户端：要过哪些 NetId、名字、次数）、`commandTargets`（主机：每个 NetId 的指令落到了哪个组件）（`84037e82`）。

结果见 §3.2。仓库存档（单星，客户端看着复制人）上修复后 21 s 里只有 0–1 次请求、1 次生效。

### 1.2 专用服务器只有约 30 FPS：**是垂直同步锁在远程桌面显示器的 32 Hz 上，不是我们限的；同步 tick 因此只有约 31/s。修了 tick 节奏的半速问题，帧率上限不改**

- 188 上 `fps`（新 TestHarness 命令）两个实例都是 `targetFrameRate=-1 vSyncCount=1 refreshRate=32.0 fullScreen=False size=2560x1417`；Unity 偏好里 `RefreshRateNumerator=32`。ONI 自己的代码不设 `targetFrameRate` / `vSyncCount`（8ka 上只读反编译核对：只有开发用的 `PerformanceCaptureMonitor` 设），所以就是 Unity 默认的垂直同步对着远程桌面会话的 32 Hz 虚拟显示器：帧时间稳定 32 ms（31.25 fps），后台窗口没有额外限速（`runInBackground=True`）。实测服务器同样跑在 188 的远程桌面会话里。
- 同步 tick 每帧最多一次（`OxySyncManager.Update` 与 `GameServer.Update` 的累加器），所以设定 60 TPS，`serverTicksPerSec` 实测 31.4–32.0。
- 关掉主机的垂直同步、`targetFrameRate=60`（`scenario_hud.ps1` 的第二段测量，仓库存档、两个实例同机）：主机帧时间 p50 从 32 ms 降到 25 ms、均值 27.6 ms，tick 从 30.6/s 升到 36.3/s。两个实例同机时机器本身就只能跑到约 36 fps，放开垂直同步只多 19 %，还会让渲染多占 CPU/GPU，所以**不改帧率上限**（不是我们的设置，收益小）。
- **是我们的、而且便宜的那部分已修**：`ProcessBehaviourTick` 要求距上次发送满一个间隔，32 ms 一帧时 33 ms 的复制人间隔只能隔帧满足，复制人实际只有 15.6 Hz（实测 1 记录的"间隔 32 或 64 ms"就是这个）。改为允许半个服务器 tick 的余量，在最接近到期时刻的那个 tick 发（`SyncCadence.IsDue`，核心测试：31 / 60 / 128 tick/s 下 30 Hz 的组件都是约 30 Hz，慢组件不变）（`b165afb5`）。同一场景主机不可靠 `SyncVarPacket` 从 48.5 / 48.6 / 36.6 / 40.1 / 31.3 升到 61.9 / 60.3 / 41.7 / 43.5 / 35.4 条/s，客户端位置样本从 27.9 / 26.9 / 14.0 / 17.9 / 7.9 升到 40.5 / 37.7 / 17.8 / 21.7 / 11.6 个/s。

## 2. 修复的问题

| 提交 | 问题 | 修复 | 核心测试 |
| :--- | :--- | :--- | :--- |
| `c3219a68` | TargetRpc 在客户端从不执行；客户端在主机不推送的区块要位置；订阅矩形少一列/一行（§1.1） | `ClientRpcPacket` 按目标 id 调 `InvokeTargetRpc`；只在订阅区块内要位置；订阅矩形 +1 | `ChunkOverlapsRect` 与 `CollectRect` 对照 |
| `b165afb5` | 31 fps 时 30 Hz 的复制人只有 15.6 Hz（§1.2） | `SyncCadence.IsDue`：半个 tick 的余量 | 31 / 60 / 128 tick/s 的发送次数 |
| `caba8715` | 主机日志每次加入有 5 条 `-[ERROR] … Syncer not registered: ForestTreeBranch … AnimStateSyncer`（`DebugConsole.LogError` 的软错误，写成 WARNING，但含 `[ERROR]`，新场景检查判失败）：分片扫描还没走到的动画同步器，重同步请求被丢弃，客户端只能重试 | 去掉那段检查，`UpdateObservedState` 本来就会建状态（上游就有） | 无（Unity 对象） |
| `84037e82` | 主机不回的位置请求每 0.5 s 重复（§1.1 第 3 点） | `ResyncBackoff`，`netstats` 增加请求和指令的去向 | 退避时间表、目标表上限 |
| `9a0d9ad5`、`576ac6be` | 同步面板没有测试入口；帧率上限没有观测手段 | TestHarness `hud [on\|off\|toggle]`（与 Shift+F3 同一开关，返回面板文字）、`fps [N [VSYNC]]`；`scenario_hud.ps1` | — |
| `85a1688a` | 加入时主机偶发 `-[ERROR] Tried to update ready state for a null player`（冒烟第 2 轮、仓库命令场景）：客户端发完 Loading 就关掉第一条连接去读档，主机有时在断线移除玩家之后才处理这条状态 | 正常的加入竞态，改为普通日志（上游就有） | 无 |

## 3. 验证

### 3.1 8ka（`~/oni-build/Oxygen_Not_Included_Together`，`oni_build_test_8ka_br.sh`，bundle 从 `8b69a290` / `0b8f48b9` 起算）

| 提交 | 内容 | 编译 | 警告（去重） | 核心测试 | `ONI_Together.dll` SHA-256 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `0b8f48b9` | 实测 1 构建原样 | 0 错误 | 530（265） | 207/207 | `76e4e5805e7933b8738a405c705505c6da90ec277a87d68e8c7163c02d64925f` |
| `9a0d9ad5` | §1.1 第 1、2 点、§1.2、动画重同步、面板入口 | 0 错误 | 530（265） | 209/209 | `2f3bf6dca2e50f33ff2bfc573957f513bc0211da9aa5eba7eb9cfc3828b0b290` |
| `576ac6be` | 退避与诊断 | 0 错误 | 530（265） | 210/210 | `6c4746e8…8b7863` |
| **`85a1688a`（最终代码）** | 加入竞态日志 | 0 错误 | 530（265） | **210/210** | `55169ab073d937a3fe2327e62afc3b67f1e25ffa2ac7a5c1a4932a4f85b4202d` |

中间一次构建（`b1b1490c` 之前）因 `Resolution.refreshRate` 已过时报 CS0618，改用 `refreshRateRatio`。Mod 输出 `minimumSupportedBuild: 764025`、`version: 0.8.1-alpha`、`APIVersion: 2`、`worldgen/clusters/OniTogetherSharedUniverse.yaml`。

### 3.2 188（每轮 `oni_mods.ps1 enable` / 结束 `restore`，`mods.json identical to backup=True`；仓库存档前后 `restore_save_m4.ps1`，`restored identical=True`；屏幕设置保持 2560×1417 窗口、32 Hz；实测存档 `OTPlaytest` 先备份到 `D:\oni-test\save-backup\OTPlaytest-pt1\`，结束时 8 个文件逐一相同）

| 场景 | `0b8f48b9`（原样） | `9a0d9ad5` | `85a1688a`（最终） |
| :--- | :--- | :--- | :--- |
| `scenario_netsync.ps1 -Universe -Server -Seed 424244 -RunMinutes 5` | **1/2**：主机 5 条 `Syncer not registered`（§2） | 2/2 | 未跑 |
| `scenario_hud.ps1 -Server`（仓库存档） | — | **10/10** | 未跑 |
| 冒烟 1 | 2/2，divergent 0，census 4167 / 4157，时钟 22723.4 / 22723.4 | 2/2，divergent 0 | **2/2，divergent 0**，census 4174 / 4164，时钟 22724.9 / 22724.9 |
| 冒烟 2 | 2/2，divergent 0，census 4170 / 4159 | 1/2：divergent 0（4171 / 4158），主机 1 条加入竞态日志 | — |
| `scenario_pause.ps1 -Server` | 中止（换构建） | **13/13**（11 + 两条日志检查），时钟 22637.3 / 22637.3 | — |
| `scenario_identity.ps1` | — | **14/14** | — |
| `scenario_commands.ps1`（仓库） | — | 35/36：同一条加入竞态日志 | **36/36**：`sent=21 accepted=17 partial=2 rejected=2 timedOut=0 lost=0`，主机 `applied=21`，逐对象 divergent 0 |
| `scenario_commands.ps1 -Universe` | — | **40/40**，divergent 0（496 / 495） | — |
| `scenario_universe.ps1` 监听 / `-Server`、`scenario_immigration.ps1`（含护理包小动物）、`scenario_claim_ui.ps1` | — | 监听运行中被中止（owner 要开玩），其余未跑 | 未跑 |

**netsync 计数器**（专用服务器，每列一次 60 s 采样，c1–c5；原样 → `9a0d9ad5`）：

- 客户端 `entitySync`：`resyncRequests` 1312–1407/分钟 → 566–582/分钟（剩下的就是 §1.1 第 3 点，`84037e82` 的退避在新宇宙里还没测）；`resyncApplied` 0 → 2–10/分钟；`snaps` 0–1/分钟；`outOfOrderDrops`、`clockResets`、`visualsDropped` 全是 0；`meanBufferMs` 158–166 → 161–180；`holds` 112–392 → 223–515/分钟（这个计数按帧算，复制人停下后、1 s 心跳到来前的每一帧都算一次，所以主要是正常的停步，不是缓冲欠载）。
- `anims`：`playApplied` 约 4000/分钟，`playStale` 0，`reconcileOverrides` 0–4/分钟，`reconcileSkipped` 300–790/分钟。
- `lookupFailures`：客户端每分钟约 100–270 次 `SyncVarPacket` 找不到同一个 NetId（`-690072382` 附近，实测日志里也有），另有一次采样里 2832 次"无包"查找和 236 次 `WorkableProgressPacket` 指向同一个 NetId（`39106246`），两个构建都有；主机 0。
- `serverTicksPerSec` 31.4–32.0（设定 60，见 §1.2）。
- 位置包年龄（不受时钟差影响的新算法；同机，RTT 0）p50 / p95 / p99：原样 10–12 / 16–30 / 22–238 ms，`9a0d9ad5` 12–32 / 22–54 / 30–256 ms。新构建的 p50 随运行时间从 12 升到 32 ms：每个实体的时钟偏移只以每样本 0.2 % 向上追，站着不动的复制人 1 s 才一个心跳样本，本机 Stopwatch 与 UTC 的漂移会积累成几十毫秒的偏差。都在一帧（32 ms）左右。

**仓库存档的同步面板**（`scenario_hud.ps1 -Server`）：主机"服务器 tick：设定 60 TPS，实测 29.3/秒"、下行 0.5 KB/s、上行 285 KB/s、复制人全速 64/s、玩家 3 区块 18 / 162 / 694；客户端下行 290 KB/s、位置更新 115/s、显示滞后 165 ms、最近一分钟瞬移 30 / 重同步 46 / 停顿 404 / 动画覆盖 80（刚加入的那一分钟）、指令 0 / 0 / 0、主机时钟比本机 −22 ms。`hud off` / `toggle` 正常，`ScreenCapture` 截图里面板在右上角，主客文字与上面一致（`runs\20261130-191400-hud`）。同一场景加入后 21 s 的计数：位置重同步请求 0（关垂直同步那 21 s 里 1 次、生效 1 次），位置包年龄 p50 16–18 ms。

## 4. 仍未验证 / 遗留（下一步）

1. **最终代码上只跑了冒烟和仓库命令场景**（编排方要求尽快交付）。`84037e82`（退避 + 诊断）和 `85a1688a`（加入竞态日志）之后没有跑：`scenario_netsync.ps1 -Universe -Server`（看退避是否把每分钟约 580 次请求压下来、`resyncTargets` / `commandTargets` 指向谁）、`scenario_hud.ps1 -Server`（`PROBE` 行现在会打印）、`scenario_pause.ps1 -Server`、`scenario_identity.ps1`、`scenario_commands.ps1 -Universe`、`scenario_universe.ps1` 监听和 `-Server`、`scenario_immigration.ps1`（含护理包小动物那一步，M5 合并后从没跑过）、`scenario_claim_ui.ps1`。`9a0d9ad5` 上监听宇宙场景跑到一半被中止。
2. 共享宇宙里主机不回的那部分位置请求（约 9.6/s）的根因没查：主机 `lookupFailures` 为 0，所以指令都解析到了某个组件，却没有回复。用 `netstats` 的 `commandTargets`（主机）和 `resyncTargets`（客户端）对一下就知道是哪些实体。
3. 客户端 `SyncVarPacket` 持续找不到同一个 NetId（约 2–4 次/s），和一次采样里每帧一次的"无包"查找，都还没对应到实体（`entdiff`）。
4. 位置时钟偏移对不动的实体向上追得太慢（§3.2），长时间跨机运行时值得改成按时间而不是按样本收敛。
5. `holds` 计数把正常停步也算进去，判断缓冲欠载要换个定义。
6. 实测 1 文档 §7 的 DGSM 遗留（编辑复制人不广播、重抽不检查锁、复制人上限按全宇宙计）。
7. 跨机实测（188 服务器 + 房主本机客户端）：抽搐是否消失、诊断是否主客一致、`DiagnosticPacket` 降到每秒个位数（同机测得 8.8/s）、NetId 0 的优先级突发是否消失。
8. `integration/20261130` 基于 `0b8f48b9`，要把 `liweijin` 的 `c3219a68..85a1688a` 合进去（改到的文件：`ClientRpcPacket`、`CommandPacket`、`OxySyncEntityPositionHandler`、`NetworkTransform`、`PlayerCursorPacket`、`OxySyncManager`、`AnimSyncCoordinator`、`ClientReadyStatusPacket`、`NetStats`、`TestHarness`、`SyncHud`、`Shared/Sync/*`、核心测试）。
