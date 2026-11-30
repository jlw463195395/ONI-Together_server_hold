# 2026-11-30 集成分支验证 1：`integration/20261130b`（188 实机）

- 分支：`integration/20261130b`（已推送 `origin`），从 `origin/integration/20261130` @ `fb86d87e` 拉出，依次合并 `origin/liweijin` @ `c425926a`（代码 `85a1688a`）和 `origin/harness/multi-soak` @ `db216de1`，之后是本文 §5 的修复。**协议仍是 11**：`liweijin` 的 `c3219a68..85a1688a` 和本文的修复都不改线格式（没有新包、没有字段变化）。
- 目标（房主）：高频同步（延迟、漂移）和物品零丢失（含仓储内容）。
- 机器：构建与核心测试只在 8ka（`~/oni-build/wt-m4`，`oni_build_test_8ka_int.sh`）；运行时只在 188（Steam 保持离线模式，没有动房主电脑、`E:\oni-test`、`liweijin`）。
- 结论：
  1. **原集成分支在 188 上根本加载不了**：Harmony 拒绝 `PassengerRocketModule.GetCrewBoardedFraction` 的前缀（`System.Tuple` 对游戏的全局 `Tuple<T, U>`），`PatchAll` 中止，整个 Mod 不加载、测试工具不启动（§5 #1）。修好后快速回归 A 组 6/6、B 组除火箭飞行外全过（§2）。
  2. **高频同步默认值定为：M5 默认 + 区块重同步开**（即当前构建的默认，不改代码），理由见 §3.2。另修了客户端每个周期的自动存档卡顿（§5 #4）。
  3. **物品零丢失：仓储对账开时 `internal=0`**（仓储场景、冒烟、共享宇宙 4 次比对、命令场景全部为 0，逐对象 `divergent=0`）；关掉对账作对照是 `internal=11`。修了一个让客户端仓储保持空的问题（流体块被本地流动抽到 0 kg 后永远补不回来，§5 #3），之后仓储质量差只剩设计上排除的 `LiquidPumpingStation`。

## 1. 合并

| 步骤 | 提交 | 冲突与处理 |
| :--- | :--- | :--- |
| 合并 `origin/liweijin` | `2a65f4a0` | `AGENTS.md`（协议说明一行：取集成分支的"11"版本）；测试 `.csproj`（两边的链接文件都留：重同步 / 仓储 + `SyncCadence.cs` / `VisualSyncCounters.cs`）；`tools/runtime-harness/README.md`（三处：取集成分支的 `scenario_netsync.ps1` 超集说明和 M5 命令说明，再加 `liweijin` 的 `scenario_hud.ps1` 行和同步面板 / 帧率说明，删掉 `liweijin` 那两行旧的重复说明）。其余（`NetworkTransform.cs`、`OxySyncEntityPositionHandler.cs`、`ClientReadyStatusPacket.cs`、`TestHarness.cs`、`NetStats.cs`、`VisualSyncCounters.cs`、`SharedUniverseTests.cs`）自动合并，逐段看过：退避 / `ResyncTargets` 落在集成分支 `Poll` 的 try 之内，就绪包的空玩家分支改成普通日志，与 `HomeClaimService → CommandHost → RocketCraftStateSync` 顺序无关。 |
| 合并 `origin/harness/multi-soak` | `f1d8c6dc` | 只有 README 的示例命令块：两边都留（`scenario_hud.ps1` 一行 + 多实例 / 快速回归 / 三人 / 长跑四行和房主电脑那一段）。 |
| 测试根参数补到 `scenario_hud.ps1` | `5ee89d8f` | 它来自 `liweijin`，没有经过测试工具分支的 `$PSScriptRoot` / `$script:OniRoot` 改造。 |

8ka 构建（`oni_build_test_8ka_int.sh <bundle> integration/20261130b`，bundle 从 `0b8f48b9` 起算）：

| 提交 | 内容 | 错误 | 警告（总 / 去重） | 核心测试 | `ONI_Together.dll` SHA-256 |
| :--- | :--- | :--- | :--- | :--- | :--- |
| `5ee89d8f` | 两次合并 | 0 | 530 / 265 | 273/273 | `5f02aa6dd34eb42a98175ff3130a39bfe0e3b4926a87eb8724c65d9df175837a` |
| `0661910c` | §5 #1 | 0 | 530 / 265 | 273/273 | `0ad41faa9af7ccead576f342183b4c02745fdad46ffc32a04072790eb6dcd333` |
| `71d16151` | §5 #3 | 0 | 530 / 265 | 274/274 | `a3ca78b2764cb1dfde4fa2b7e6fffb2cc4c634c86c2234174d19ba76c9e999d4` |
| `25df930e` | §5 #4 | 0 | 530 / 265 | 274/274 | `4d79fb25bba5671828024d89b16ee6204a88bcf8df085de3a4a87e27737f3520` |

核心测试 273 = 集成基线 270 + `liweijin` 的 3 个（`SyncCadence`、`ChunkOverlapsRect`、`ResyncBackoff`）；274 多 §5 #3 的一个。Mod 输出 `minimumSupportedBuild: 764025`、`version: 0.8.1-alpha`、`APIVersion: 2`。

## 2. 188 快速回归（`quick_regression.ps1`，A 组、B 组先后在 188 上跑）

每个场景都带 `Player.log` 的 `[ERROR]` 检查（任何一条都算失败）。时长是 `quick_regression.ps1` 自己记的分钟数。

| 组 / 场景 | 构建 | 时长 | 结果 | 要点 |
| :--- | :--- | ---: | :--- | :--- |
| A `smoke`（第一次） | `5ee89d8f` | 1.6 | **ABORT** | 主机 `harness ready` 超时；`Player.log`：`[ERROR] … Exception while loading mod ONI_Together … Patching exception in method Tuple`2<Int32,Int32> PassengerRocketModule::GetCrewBoardedFraction() … Cannot assign method return type`（§5 #1）。整轮中止 |
| A `smoke -RunSeconds 30` | `0661910c` | 2.3 | 2/2 | `divergent=0 internal=0`，普查 4170 / 4173，时钟 22678.3 / 22678.7 |
| A `pause -Server -RunSeconds 10` | `0661910c` | 1.9 | 13/13 | |
| A `identity` | `0661910c` | 3.8 | 14/14 | 存档恢复 identical |
| A `storage -RunSeconds 60 -ReconcileSeconds 45 -Spawns 4` | `0661910c` | 3.5 | 13/13 | `internal=0`、`storedMass=3` |
| A `commands` | `0661910c` | 2.7 | 36/36 | `sent=21 accepted=17 partial=2 rejected=2 timedOut=0`，`divergent=0 internal=0` |
| A `rocket -SkipReload`（切片 1） | `0661910c` | 2.0 | **35/35** | 不崩溃；修过的 13 条检查都匹配上了 |
| **A 合计** | | **16.1** | **6/6** | 估计 15 |
| B `universe -Server -RunMinutes 1` | `0661910c` | 7.7 | 77/78 | 唯一失败是主机日志里两条**游戏自己的世界生成错误**（种子 424242、424243 生成失败后自动换种子：`TemplateSpawning: Guaranteed placement failure …`、`Could not guarantee minCount …`），最后用 424244。四次逐对象比对都是 `divergent=0 internal=0`（349 / 449 / 494 / 559 个对象）。脚本已改（§5 #2） |
| B `immigration -Server -SkipSwitch` | `0661910c` | 5.4 | 50/50 | |
| B `commands -Universe` | `0661910c` | 3.1 | 40/40 | |
| B `rocket -Flight` | `0661910c` | 12.1 | **27/45** | 主机 `rocketbuild` 一次加两个附加模块时游戏里抛 NRE（`ReorderableBuilding.ApplyAnimOffset` ← `MoveVertical` ← `AddModuleAbove` ← `RocketCommands.Build`），之后火箭不完整，后面 17 条连锁失败；没有 `[ERROR]`。留给火箭代理（§6） |
| **B 合计** | | **28.3** | 2 个失败 | 估计 21 |

（最终构建 `25df930e` 上的复跑见 §2.1。）

## 3. 高频同步

### 3.1 测量

同一个构建（`71d16151`），`scenario_netsync.ps1 -Universe -DriftMinutes 0,2,5,10`（新宇宙、种子 424244、监听主机）：主机在起始世界 w0，客户端认领 w1（ForestMoonlet）并看着它，**两名玩家在两颗星上**；3 倍速，第 0、2、5、10 分钟各采一次（暂停快照、采样时 `resync hold`）。四次运行：`-Legacy`（全部 M5 关）、`-Resync off`（M5 默认、重同步关）、`-Resync on`、`-Resync on -Inject`。每次 13–14 min。

本次 188 的桌面会话从远程桌面换成了控制台显示器（20:17–20:27 之间，`query session`：Administrator 会话"断开"），所以两个实例跑在 60 Hz 上（约 40 fps / 40 tick/s），不是实测 1 的 32 Hz。

**漂移随时间**（`drifted` = 元素直方图或固体布局不同、质量差 > 1 % 或平均温度差 > 1 K 的区块占全部 1803 个区块的比例；括号里是 w0 / w1 的漂移区块数，其余 14 颗星每次都是 0；重同步 = 该采样之前那个窗口里主机的 比较 / 不一致 / 修复 区块数）：

| 配置 | 0 min | 2 min | 5 min | 10 min | 固体布局不同的区块 | 重同步（0→2 / 2→5 / 5→10 min） |
| :--- | ---: | ---: | ---: | ---: | :--- | :--- |
| legacy | 4.38 %（39 / 38） | 3.99 %（33 / 45） | 3.38 %（28 / 35） | 3.88 %（29 / 45） | 1 / 6 / 2 / 5 | 关 |
| M5 默认，重同步关 | 1.61 %（14 / 15） | 2.05 %（30 / 7） | 2.88 %（36 / 16） | 1.33 %（19 / 5） | 0 | 关 |
| M5 + 重同步开 | 2.50 %（27 / 18） | 2.55 %（34 / 12） | 2.33 %（25 / 17） | 2.50 %（32 / 12） | 0 | 1428/3/0、2112/2/0、3348/16/4 |
| M5 + 重同步开 + `-Inject` | 3.05 %（36 / 19） | 2.77 %（37 / 13） | 2.66 %（34 / 15） | 1.61 %（8 / 21） | 0 / 0 / 1 / 0 | 1428/2/1、2124/1/0、3504/23/5 |

- 所有配置的质量误差 ≤ 0.001 %、质量加权温度误差均值 ≤ 0.05 K，`massDrift%` / `tempDrift%` 都是 0（legacy 第 0 分钟温度 0.17 %）。M5 各次剩下的漂移全是**元素直方图**不同，也就是气体前沿（重同步按设计不比气体的元素存在，`CellResyncGasElements` 关），所以重同步不会让这个数字下降；它修的是固体、液体、质量和温度。
- `-Inject`（第 0 分钟后客户端镜头下的 w1 区块 15,8：249 格 +40 K、71 格流体质量减半、4 个固体格抽成真空）：`INJECT repaired=True after 7.0s: w1 chunk 15,8 reasons=solid+temperature attempt=1 cells=256 bytes=2199`。重同步关时这种客户端自己的漂移永远不会被修（M5 差量只发主机变了的格子）。
- 在这个新开局里漂移不随时间增长（10 分钟内持平）；差别在水平：M5 约为 legacy 的一半，legacy 还有固体布局不同的区块。

**每个窗口的延迟与开销**（2 / 5 / 10 = 0→2、2→5、5→10 分钟的窗口；位置包年龄是客户端从主机发出到应用、不受时钟差影响的算法；`snaps`/`teleports`/位置请求是客户端 `entitySync`；主机帧时间和同步耗时来自主机 `netstats`）：

| 配置 | 窗口 | 位置年龄 p50/p95/p99 ms | 位置样本/s | snaps | teleports | 位置请求 / 生效 | 缓冲时钟重置 | 主机 fps | 主机帧 p95 / p99 / max ms | 主机同步 ms/s（OxySync + 格子） |
| :--- | :--- | :--- | ---: | ---: | ---: | :--- | ---: | ---: | :--- | :--- |
| legacy | 2 | 12/32/46 | 56.8 | 4 | 1 | 31 / 11 | 0 | 40.8 | 35 / 41 / 156 | 13.8（12.1 + 1.3） |
| legacy | 5 | 12/32/60 | 27.6 | 8 | 1 | 52 / 19 | 2 | 40.5 | 35 / 43 / 838 | 11.9（10.1 + 1.4） |
| legacy | 10 | 14/66/286 | 11.4 | 5 | 0 | 130 / 71 | 49 | 30.9 | 52 / 179 / 8792 | 18.9（16.3 + 1.8） |
| M5 | 2 | 12/32/50 | 33.7 | 1 | 0 | 26 / 6 | 0 | 40.3 | 35 / 42 / 89 | 27.5（14.6 + 12.5） |
| M5 | 5 | 10/30/42 | 18.7 | 5 | 1 | 52 / 19 | 2 | 40.3 | 35 / 44 / 808 | 23.0（12.6 + 10.1） |
| M5 | 10 | 14/114/314 | 10.7 | 4 | 1 | 95 / 36 | 50 | 28.1 | 71 / 316 / 1338 | 38.3（18.4 + 18.5） |
| M5 + 重同步 | 2 | 12/32/46 | 36.4 | 3 | 1 | 32 / 12 | 0 | 40.1 | 35 / 43 / 92 | 27.9（14.3 + 13.1） |
| M5 + 重同步 | 5 | 12/32/60 | 15.7 | 4 | 0 | 48 / 15 | 0 | 41.0 | 34 / 41 / 826 | 21.7（11.2 + 10.1） |
| M5 + 重同步 | 10 | 12/70/316 | 10.9 | 7 | 2 | 109 / 50 | 16 | 36.1 | 37 / 70 / 6489 | 24.6（12.1 + 11.8） |
| + `-Inject` | 2 | 12/32/214 | 37.4 | 1 | 1 | 26 / 6 | 0 | 40.0 | 35 / 43 / 131 | 25.9（13.7 + 11.9） |
| + `-Inject` | 5 | 12/30/42 | 20.9 | 4 | 0 | 47 / 14 | 3 | 40.2 | 35 / 42 / 876 | 22.6（11.8 + 10.4） |
| + `-Inject` | 10 | 12/32/46 | 10.2 | 4 | 0 | 89 / 30 | 6 | 41.2 | 34 / 42 / 1468 | 22.2（11.5 + 10.3） |

- 5→10 分钟窗口里的尖峰（主机帧 max 1.3–8.8 s、客户端 max 4.1–6.2 s、缓冲时钟重置 16–50、位置年龄 p99 约 300 ms）是**新周期的自动存档**：主机和客户端的 `Player.log` 在同一秒都有 `Saved to …\auto_save\OTNetSync Cycle N.sav` 和 `Saving screenshot`，客户端的存档名是 `Cycle 2.sav (5).sav` 这种不断累积的副本。客户端这一份已在 §5 #4 去掉（验证见 §3.3）；主机的存档必须保留。
- 位置样本/s 随时间下降是复制人停下来（只剩 1 s 心跳），不是丢包；M5 的复制人兴趣把客户端看不到的 w0 复制人降频，所以同一时刻样本数比 legacy 少约 40 %，客户端正在看的星球上照样 30 Hz。

**每类包的带宽**（主机发出，整段 10 分钟平均，B/s；客户端收到的与之相差 < 1 %）：

| 包 | legacy | M5 | M5 + 重同步 | + `-Inject` |
| :--- | ---: | ---: | ---: | ---: |
| `BulkSenderPacket(ToggleEffectPacket)` 可靠 | 20,234 | 20,638 | 21,636 | 16,132 |
| `SyncVarPacket` 可靠 | 10,866 | 11,128 | 12,642 | 11,149 |
| `SyncVarPacket` 不可靠 | 3,420 | 2,276 | 2,349 | 2,508 |
| `SyncVarBatchPacket` 不可靠（复制人快照） | — | 437 | 438 | 457 |
| `PlayAnimPacket` 可靠 | 2,303 | 2,223 | 2,284 | 2,287 |
| `WorldUpdatePacket` 不可靠 + 可靠（格子） | 2,029 + 307 | 14,888 + 1,634 | 15,447 + 1,704 | 14,936 + 1,580 |
| `BulkSenderPacket(SymbolOverridePacket)` | 578 | 506 | 506 | 412 |
| `PlayerCursorPacket` | 489 | 481 | 508 | 526 |
| `DuplicantStatePacket` | 389 | 371 | 377 | 391 |
| `DiagnosticPacket` | 389 | 391 | 399 | 393 |
| `EntityDigestPacket` / `StorageDigestPacket` | 378 / 378 | 383 / 383 | 379 / 379 | 385 / 385 |
| **主机全部发出 / 收到** | **42,638 / 516** | **56,585 / 510** | **59,953 / 1,294** | **52,264 / 1,330** |

### 3.2 决定：默认值保持"M5 默认 + 区块重同步开"（`Host.Server.CellInterestSync`、`DupeWorldInterest`、`CellResync` 都是 true，代码不改）

1. **漂移**：M5 的按玩家格子差量把漂移区块从 legacy 的 3.4–4.4 % 降到 1.3–2.9 %，并且没有固体布局不同的区块（legacy 每次 1–6 个，那是玩家能看到的墙 / 地形不一致）。
2. **重同步**：正常运行时 10 分钟比较 3.3–3.5 千个区块，只有 16–23 个确认不一致、修了 4–5 个，说明容差没有误报；注入的漂移 7 s 内修好。代价是下行 +3.4 KB/s、上行 +0.8 KB/s，主机主线程看不出差别（22–28 对 23–28 ms/s）。没有它，客户端自己算出的偏差（主机不变的格子）永远留着。
3. **带宽**：M5 每个客户端多 14 KB/s（+33 %），几乎全是格子差量（`WorldUpdatePacket` 2.3 → 16.5 KB/s）；合计约 57–60 KB/s ≈ 0.5 Mbit/s，局域网和几位朋友的公网都够用。最大的一项其实是 `ToggleEffectPacket` 批量包（16–22 KB/s，约 35 %），与 M5 无关，是下一步省带宽的目标。
4. **延迟**：自动存档窗口之外，三种配置的位置年龄都是 p50 10–12 ms、p95 30–32 ms、p99 42–60 ms，M5 不增加延迟。
5. **主机开销**：M5 格子同步在主机主线程上 10–13 ms/s（legacy 扫描 1.3–1.8 ms/s），约 1 % 的帧预算，主机 fps 不变（40–41）。
6. **剩下的最大延迟来源是自动存档**，不是同步开关：客户端那份已去掉（§5 #4）；主机那份（0.8–8.8 s）需要的话以后做成专用服务器可调的存档间隔或异步存档。

### 3.3 最终构建上的复查（`25df930e`，`-Universe -Resync on`）

（见下方 §2.1 / 本节补充。）

**未完成**：编排方要求立即暂停交接（22:2x）。`25df930e` 上的 `scenario_netsync.ps1 -Universe -Resync on` 跑到约 9 分钟时被中止（`exit=1`，结果不计），之后排队的快速回归 A / B 复跑没有开始。所以 §5 #4（客户端不自动存档）**只有 8ka 编译 + 核心测试，没有 188 运行时证据**。

## 4. 物品零丢失（仓储）

| 运行 | 构建 | 时长 | 结果 | `entdiff` 汇总 |
| :--- | :--- | ---: | :--- | :--- |
| `scenario_storage.ps1`（默认 120 s / 90 s / 6 处） | `0661910c` | 5 min | 18/18 | `divergent=0 internal=0 storedId=0 storedMass=3`；客户端 `skip13`：Desalinator Water 4.65/0 kg、LiquidPump SaltWater 4/0 kg 一直补不回来（§5 #3） |
| `scenario_storage.ps1 -NoStorageReconcile`（对照） | `0661910c` | 5 min | 12/18（预期的对照失败） | `internal=11 storedId=9 storedMass=22`；`store` 放进去的 6 处里 5 处客户端缺物品 |
| `scenario_storage.ps1` | `71d16151` | 5 min | **18/18** | `divergent=0 internal=0 storedId=0 storedMass=1`（只剩按设计排除的 `LiquidPumpingStation`），客户端 `skip0` |
| 冒烟（快速回归 A） | `0661910c` | 2.3 min | 2/2 | `divergent=0 internal=0 storedMass=3` |
| 共享宇宙 `-Server`（B，四次比对） | `0661910c` | 7.7 min | 77/78（世界生成日志） | 四次都是 `divergent=0 internal=0` |
| 命令（A）/ 命令 `-Universe`（B） | `0661910c` | 2.7 / 3.1 min | 36/36、40/40 | `internal=0` |

## 5. 修复的问题

| # | 提交 | 问题 | 修复 | 测试 |
| :--- | :--- | :--- | :--- | :--- |
| 1 | `0661910c` | 集成分支的 Mod 在 188 上加载失败（Harmony 前缀的 `__result` 是 `System.Tuple<int,int>`，游戏方法返回 firstpass 的全局 `Tuple<T,U>`），`PatchAll` 中止：没有测试工具、没有任何补丁 | 改用 `global::Tuple<int, int>`（与 `System.Action` / `System.DateTime` 同类的全局类型坑，方向相反） | 188 冒烟起来了；纯 Harmony 签名，无核心测试 |
| 2 | `59687fbd` | 新宇宙场景默认种子 424242：U60-764961 上 424242、424243 世界生成失败，游戏自己打两条 `[ERROR]`，日志检查判失败；`quick_regression.ps1` 的 RESULT 列用不区分大小写的 `-match`，命令场景取到了 `results=0 rejected` | 默认种子改 424244（universe、claim_ui、netsync、rocket、three_players、soak；README 记原因）；RESULT 改为 `-cmatch '(?m)^RESULT'` | 脚本 |
| 3 | `71d16151` | 客户端仓储里被本地流动抽到 0 kg 的块：摘要不算无质量物品，计划器把主机的那件当作缺失要新建，而 `Create` 因 NetId 已存在拒绝 → 每轮 `skip`，客户端那个仓储一直是空的 | `Apply` 把"无质量、但主机在本仓储列了它的 NetId"的本地物品留在计划里，按主机数值补回（`StorageDigest.RefillsDrained`） | 核心测试 `storage plan: a local item drained to zero mass…`；188 仓储场景 `skip13 → 0`、`storedMass 3 → 1` |
| 4 | `25df930e` | 客户端每个周期写 ONI 自动存档（含截图）：1.2–6.2 s 卡顿、约 50 次缓冲时钟重置、位置年龄 p99 约 300 ms，存档副本越堆越多 | `GameClock.DoAutoSave` 前缀：会话中的客户端跳过（`ONI_TOGETHER_CLIENT_AUTOSAVE=1` 恢复） | 8ka 编译 + 274/274；**188 未验证** |
| — | `0661910c` | `scenario_netsync.ps1` 不打印 `entitySync`、漂移模式不记采样行 | 加 `entitySync` 行（snaps / teleports / 请求 / 生效 / 服务 / 停顿 / 时钟重置 / tick）和 `resyncTargets` / `commandTargets`；每个检查点 `Add-Sample` | 本文 §3 |

## 6. 留给下一个代理（火箭 / 三人 / 长跑）及其他

1. **火箭飞行（`scenario_rocket.ps1 -Flight`）从没成功发射**：主机 `rocketbuild … SmallOxidizerTank,SolidCargoBaySmall` 在同一帧连加两个模块时游戏里 NRE（`ReorderableBuilding.ApplyAnimOffset` ← `MoveVertical` ← `AddModuleAbove`，`RocketCommands.Build` 里），火箭只剩发动机 + 栖息舱，且两边栖息舱格子不同（主机 418464 / 客户端 421880），后面 17 条连锁失败、飞行后 `divergent=1`。先查 `RocketCommands.Build` 是否要逐帧加模块。切片 1（仓库存档）35/35。
2. **复制人死亡不同步**：netsync 的 M5 运行里主机 3 个复制人在第 3 周期死亡（`OnDeath -- … has died!`），客户端一直显示 6 个；全仓库没有任何死亡同步代码。对玩家可见，建议优先排查。
3. 待在 188 上跑：`25df930e` 的 `scenario_netsync.ps1 -Universe -Resync on`（看 5→10 分钟窗口的客户端帧 max 和缓冲时钟重置是否消失、日志 `[ClientAutoSave]`）、快速回归 A / B 复跑（B 组的宇宙场景应在种子 424244 下全过）、三人场景、长跑。
4. 主机自动存档卡顿 0.8–8.8 s（每周期一次）：专用服务器可考虑调存档间隔或去掉截图。
5. 带宽最大项 `ToggleEffectPacket` 批量包 16–22 KB/s（约 35 %）。

## 7. 188 现状

- 无 ONI 进程、无场景脚本；`oni_mods.ps1 -Mode restore` → `restored identical=True`；Steam 仍离线（`WantsOfflineMode 1`）；`OTPlaytest` 与备份 `D:\oni-test\save-backup\OTPlaytest-intb\` 逐文件相同；`playtest_server.ps1` / `steam_offline.ps1` 未改（大小 / 时间与开始时相同）。
- 屏幕设置恢复为开始时的 2560×1417 窗口（yaml `RefreshRateNumerator=32`）。开始前的脚本目录备份：`D:\oni-test\save-backup\scripts-before-intb-20261130-195845\`；188 上现在是本分支的测试脚本，部署的 Mod 是 `25df930e`（`4d79fb25…`）。
- 188 的桌面会话已从远程桌面换成控制台（Administrator 的 RDP 会话"断开"），实例跑在 60 Hz 上。
