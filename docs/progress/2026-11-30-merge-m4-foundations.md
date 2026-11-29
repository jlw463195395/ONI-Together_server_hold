# 合并 M4 基础到 `liweijin`（2026-11-30）

- 来源：`origin/m4/foundations` @ `d6778885`（内容见 `docs/progress/2026-11-30-m4-foundations.md`）；目标：`liweijin` @ `4f86f1c9`（M3 切片 1）；合并基 `ce948922`。
- 提交：`4054fb9c`（合并 + 协议 4）、`473db7d2`（对账区块与兴趣组共用一套区块网格）、`eac75e43`（没有母星的玩家报 -1 而不是 0 号世界，188 上发现）、本文档与脚本。
- 结果：8ka 0 错误、核心测试 92/92（`473db7d2` 与最终 `eac75e43`）；188 两个构建各跑一遍：冒烟各两轮逐对象差异 0，`scenario_pause.ps1 -Server` 11/11，新的 `scenario_universe.ps1` 12/12。

## 1. 冲突

文本冲突只有 3 个文件，都是两边各加一段：

| 文件 | 处理 |
| :--- | :--- |
| `ONI_Together/Networking/ProtocolCompatibility.cs` | 两边都把版本升到 3，线格式不同（M3：3 个对账包 + 已知散物的再通告；基础：握手包末尾的玩家键和名字 + 兴趣组 ID 公式）。合并后 **`CurrentProtocolVersion = 4`**，两段注释都保留，只装了其中一边的对端在版本校验处被拒。 |
| `ONI_Together/DebugTools/TestHarness.cs` | 只有命令说明的注释冲突：保留 `universe` 和 `entities` / `entdiff`；两边新增的 `case`（`universe`；`recon`、`entities`、`entdiff`）以及 M3 的 `EntityJournal.Install` / `Tick` 自动合并。 |
| `tests/ONI_Together.Core.Tests/ONI_Together.Core.Tests.csproj` | 两边的源文件链接都保留（M3 的 `Shared/Diagnostics/*`、`CellGatedQueue`、`EntityDigest`；基础的 `InterestGroupIds`、`Shared/SharedUniverse/*`）。 |

预计会冲突但没有冲突的：`GameStateRequestPacket.cs`、`WorldChunkHelper.cs`（`liweijin` 自 `ce948922` 起没有改过，直接取基础的版本：玩家键和名字仍在包尾），`Program.cs`（自动合并成 `tests = tests.Concat(SharedUniverseTests.All)`）。其余基础的改动（`MultiplayerSession`、`DevToolMultiplayer`、`NetworkingOverlayMode`、新目录 `SharedUniverse/`、星团 YAML）与 M3 没有交集。

## 2. 语义重叠：区块坐标

- M3 对账（`Shared/Sync/EntityDigest.cs`）：区块是全局网格上从 0 格起算的 16×16 方块，`cx = x / 16`、`cy = y / 16`（`x = cell % 宽`、`y = cell / 宽`），按 `cy × 每行块数 + cx` 线性编号；不分世界，跨两个世界的方块里两边的对象算进同一份摘要；火箭内舱世界不计。
- 基础的兴趣组（`Shared/OxySync/InterestGroupIds.cs`，经 `WorldChunkHelper`）：同样用 `Grid.CellToXY` 的全局坐标除以 16，再把对象所在世界的 ID 打包进去；同一个方块在两个世界里是两个组。
- 结论：两边是**同一套方块**，没有一边按世界偏移对齐（`BestFit` 按格子逐个试位置，世界偏移不保证是 16 的倍数；若有一边按世界原点对齐，同一个 (cx, cy) 就是不同的格子）。对账区块 (cx, cy) = 该方块内各世界兴趣组 (w, cx, cy) 的并集。原来两边各有一个 16 的常量和各自的算式，只是碰巧一致。
- `473db7d2`：`EntityDigest.ChunkOf` 的轴换算改用 `InterestGroupIds.ChunkOf`，新增 `ChunkIndex` / `ChunkXY`；`WorldChunkHelper.ChunkSize` 默认取 `EntityDigest.ChunkSize`；对账日志写出 `chunk N (x,y)`，与叠加层的 `wN chunk x,y` 同一坐标；核心测试"reconciliation chunks are the interest-group chunks of every world"在 736×304（仓库）、1850×306、1851×307 的网格上逐格核对线性编号往返、每个编号都用到、以及世界 0/5/15 的兴趣组解码出同一个 (cx, cy)。
- 没有改：对账仍向所有客户端广播，不按兴趣组裁剪（对账覆盖的建筑和散物由生命周期包维护，本来就发给所有人）。共享宇宙约 1850×306 格 = 116×20 = 2320 块，其中有世界之间的空隙和 136 格宽的火箭内舱区；按现在每 2 s 48 块、1/4 预算巡检全图，一轮约 6.4 分钟（仓库 874 块约 2.5 分钟）。跳过不含任何非内舱世界格子的区块可以省掉一部分，见 §5。

## 3. 验证

### 8ka（`~/oni-build/Oxygen_Not_Included_Together`，bundle `e3ddb079..liweijin`）

```text
head=473db7d2 fix(sync): one chunk grid for the reconciliation digests and interest groups
warnings=530            # 去重 265，与基线相同；改动和合并进来的文件没有警告，测试工程 0 警告
BUILD_EXIT=0
9800e1c47cde6bf48ea8563cfaa1eb937d9fef2cfd64ddc205534993aa1fb5e1  /home/jlw/oni-build/mod-output/ONI_Together_dev/ONI_Together.dll
minimumSupportedBuild: 764025 / version: 0.8.1-alpha / APIVersion: 2
worldgen/clusters/OniTogetherSharedUniverse.yaml   # 在 Mod 输出目录里
RESULT 92 passed, 0 failed                         # 57（M3）+ 34（基础）+ 1（区块一致性），基线 35 项两边共有
TESTS_EXIT=0

head=eac75e43 fix(universe): a player without a home reports -1, not world 0     # 最终代码，bundle 473db7d2..liweijin
warnings=530 (去重 265)   BUILD_EXIT=0
47dbb155dd5b6ea32ef9c1fcf743b8b8742d36a907f9c351254d5bcfb0b75a84  ONI_Together.dll
minimumSupportedBuild: 764025 / version: 0.8.1-alpha / APIVersion: 2
RESULT 92 passed, 0 failed   TESTS_EXIT=0
```

### 188（先 `473db7d2`，后最终 `eac75e43`；`deploy_mod.ps1` 哈希一致；每轮开头清残留进程，每次启动前 `enable`，结束 `restored identical=True`）

`473db7d2` 冒烟（`scenario_smoke.ps1 -RunSeconds 45`，仓库存档，对账开）：

| 轮次 | census（主机/客户端） | ENTDIFF divergent | inFlight | internal | 时钟（暂停稳定后） | 对账（客户端） | 产物 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| 1 | 4170 / 4159 | **0** | 1 | 9 | 22723.0 / 22723.1 | `d0/32-mm10-req6-st0/10-built0-removed0-spawned0-moved3` | `runs\20261130-051217` |
| 2 | 4170 / 4159 | **0** | 1 | 11 | 22724.6 / 22724.8 | `d0/33-mm7-req6-st0/7-built0-removed1-spawned0-moved1` | `runs\20261130-051601` |
| M3 最终 `e3ddb079`（对照） | 4172 / 4165、4170 / 4162 | 0、0 | 1、2 | 13、11 | — | — | `runs\20261130-045011`、`-045300` |

- 两轮都是 `UNPAUSE commands needed: 0`、`RESULT aborted=False`、`restored identical=True`；主机读档到开服 18–19 s，客户端加入 23 s。
- census 差 11（M3 最终两轮是 7、8）：逐对象看全部是同一类——碎石机里的锌矿（4 个）、工地里的材料、洗手池/液泵/除盐器/氧蕨里刚生成的液体气体块（主机生成、按设计不复制）、复制人手里的 1 件、冰箱重建（主机 2 份、客户端 1 份，质量相同）。差多少取决于快照那一刻内部仓储里有多少块，不是新的分叉；`divergent` 仍为 0。

`473db7d2` 暂停策略（`scenario_pause.ps1 -Server -RunSeconds 20`）：**11/11 PASS，`RESULT failures=0 aborted=False`，`restored identical=True`**

```text
HOST READY after 16s … paused=True pauses=2 hold=Starting+Empty holdOwned=True … emptyPause=True
CLIENT READY after 19s
PASS host resumes after the join without an unpause :: +0.8s paused=False pauses=0 hold=None
PASS 主机 / 客户端各一次 toggle 暂停和恢复（6 项，客户端均 +0.4s 内跟随）
CLOCK host=22636.4 client=22636.4 paused host=True client=True
CENSUS ids host=4164 client=4154
PASS host pauses once the last client left :: paused=True pauses=1 hold=Empty holdOwned=True   （客户端退出后 0 s）
```

玩家身份（新脚本 `scenario_universe.ps1`，listen server，`473db7d2`，`runs\20261130-051849-universe`）：**12/12 PASS，`RESULT failures=0 aborted=False`，`restored identical=True`**

```text
UNIVERSE host after load: localKey=guid:2b9761af... cluster=dlc5::clusters/AquaticSpacedOutCluster sharedUniverse=False saved=True players=2 online=0 [guid:2b9761af...=Player 1@offline home=0; guid:011cc515...=Player 2@offline home=0] claimable=[] unclaimed=[]
UNIVERSE host after join (+0.4s): … players=2 online=2 [guid:2b9761af...=Player 1@1 home=0; guid:011cc515...=Player 3@3 home=0]
UNIVERSE client: localKey=guid:011cc515... … saved=True players=2 online=0 [… @offline …]      （客户端从存档读到名单，不绑定连接）
PASS keys are persistent guid keys, one per instance :: host=guid:2b9761af... client=guid:011cc515...
PASS host registry lists both players online :: players=2 host@1 client@3
PASS client goes offline in the host registry :: +0.4s … players=2 online=1 [… guid:011cc515...=Player 3@offline …]
PASS rejoined client keeps its key
PASS rejoined client maps back to the same registry entry :: players 2 -> 2, client @3 -> @3
INFO LAN id changed on rejoin: False (3 -> 3)
PASS host logged the rejoin as Reconnected :: Reconnected lines 2 -> 4
UNIVERSE host after reload: … players=2 online=0 [guid:2b9761af...=Player 1@offline …; guid:011cc515...=Player 2@offline …]
PASS host key is stable across restarts / both keys survive the host save and reload :: players=2 host@offline client@offline
PASS host log reports the loaded players :: 'Loaded N known players' lines: 1
PASS client key is stable across restarts / client is recognised after the reload :: players=2 client@3
PASS reload + join is a Reconnected, not a NewPlayer :: Reconnected=2 NewPlayer=0
```

- 主机日志（重新读档后的会话）：`Loaded 2 known players, 0/0 homes claimed.` → `Loaded player key guid:2b9761af...` → `Reconnected: guid:011cc515... 'Player 2' on connection 2.` → `went offline (connection 2)` → `Reconnected: guid:011cc515... 'Player 3' on connection 3.`
- "LAN ID 变化"：每次加入内部都会从连接 2 换到连接 3（见 §4），注册表每次都按键映射回同一名玩家；退出再加入后最终的连接号仍是 3（LiteNetLib 回收 peer ID），所以跨加入的连接号没有变。
- `473db7d2` 的冒烟两轮也带出了同样的结论：第 1 轮两边 `Created player key`、主机 `NewPlayer: guid:011cc515... 'Player 2' on connection 2.` → `Reconnected … on connection 3`；第 2 轮两边 `Loaded player key`（键不变），主机读档 `Loaded 2 known players`，客户端加入只有 `Reconnected`。
- 发现并修复（`eac75e43`）：`home=0` 是错的。`HomeWorldClaims.TryGetHome` / `Release` 先把出参设成 -1，再交给 `Dictionary.TryGetValue`，没找到时被写成 0；存档的 `Capture` 判断了返回值所以没受影响，但 `universe` 把每个没有母星的玩家显示成 `home=0`（0 号是起始世界）。现在没找到时返回 -1，`ClaimRelease` 测试固定了这一点。

最终构建 `eac75e43`（`47dbb155…5a84`）复测，先把测试存档恢复成 M4 之前的备份（存档里没有玩家名单，第一次加入应为 `NewPlayer`）：

| 场景 | 结果 | 细节 | 产物 |
| :--- | :--- | :--- | :--- |
| `scenario_universe.ps1` | **12/12 PASS**，`failures=0`，`restored identical=True`，`save restored identical=True` | 读档后 `players=0 online=0 []`；加入后 `players=2 online=2 [guid:2b9761af...=Player 1@1 home=-1; guid:011cc515...=Player 3@3 home=-1]`；主机日志 `NewPlayer: guid:011cc515... 'Player 2' on connection 2.` → `Reconnected … on connection 3`；再加入、重新读档后都是 `Reconnected`（`NewPlayer=0`），两个键与前一轮相同 | `runs\20261130-052351-universe` |
| 冒烟 1 | divergent **0**、inFlight 1、internal 12 | census 4166 / 4159，时钟 22745.9 / 22745.9，`UNPAUSE` 0，对账（客户端）`d0/37-mm15-req11-st0/14-built2-removed2-spawned1-moved7` | `runs\20261130-053012` |
| 冒烟 2 | divergent **0**、inFlight 1、internal 12 | census 4171 / 4163，时钟 22742.3 / 22742.3，`UNPAUSE` 0，对账 `d0/36-mm19-req12-st0/14-built3-removed1-spawned1-moved6` | `runs\20261130-053239` |
| `scenario_pause.ps1 -Server` | **11/11 PASS**，`failures=0` | 加入后 +0.4 s 恢复，toggle 均 +0.4 s 跟随，时钟 22635.0 / 22635.0，census 4170 / 4161，客户端退出后 0 s `hold=Empty` | — |

- census 差回到 −7 / −8（与 M3 最终两轮相同），对账的修补量也与 M3 记录的同一量级（built 3～4、removed 2、spawned 1、moved 7～9）。
- 每轮结束 188 上没有 ONI、`Restarter.exe` 或场景脚本进程，`mods.json` 与备份逐字节一致；最后把测试存档恢复成 M4 之前的备份（`restored identical=True`）。两个实例的键文件留着（只在测试实例目录里，让以后的运行键不变）。
- 6 轮的 `harness\` 和 `Player.log` 打包在控制机 `data/oni-together/runs/m4-merge-runs.tgz`（4.2 MB）。

## 4. 观察与踩坑

- LAN 加入本身就换一次连接：客户端先在连接 2 握手（主机此时登记 `NewPlayer` 或 `Reconnected`），下载存档后断开（`went offline (connection 2)`），读档后在连接 3 再握手（`Reconnected … on connection 3`）。所以每次加入都会走一遍"LAN ID 变了、按键映射回同一名玩家"。
- 客户端的显示名是 `Player <连接号>`（LAN 没有昵称），随连接变；键不变，注册表只更新名字。
- 主机在每次有人加入时把当前状态写回 `warehouse.sav`（`SaveHelper.GetWorldSave` → `SaveLoader.Instance.Save`，上游行为），所以第一次加入之后测试存档里就带着 `SharedUniverseState`（2 个键），之后每次读档主机都打印 `Loaded 2 known players, 0/0 homes claimed.`。冒烟和暂停场景在主机读档后马上加入，写回的游戏时间不变（22563.8）；身份场景里 listen 主机在客户端退出和再加入之间一直在跑，再加入时写回的存档往前走了约 84 s（重新读档后 `time=22647.9`），所以 `scenario_universe.ps1` 结束时把存档恢复成开始前的样子。M4 之前的存档备份：188 `D:\oni-test\save-backup\warehouse-pre-m4\`（`warehouse.sav` 1643906 字节）。
- 键文件按实例分开：`D:\oni-test\host\klei\OxygenNotIncluded\mods\config\ONI_Together\player_key.txt` = `guid:2b9761af…`，客户端 = `guid:011cc515…`，真实 Documents 下没有生成（TestHarness 的 Klei 根重定向在主菜单生效，键在第一次握手时才创建，已经在重定向之后）。
- 8ka 工作区现在停在 `eac75e43`（之后只有文档提交），下一个 bundle 从 `eac75e43` 起算。188 的 `mods\Dev\ONI_Together_dev` 是 `eac75e43` 的构建（`47dbb155…5a84`），`D:\oni-test\scripts` 里多了 `scenario_universe.ps1`；测试存档已恢复成 M4 之前的备份（逐字节一致）。
- 从 PowerShell 给 `git commit -F -` 传 here-string 要用管道（`@'…'@ | git commit -F -`）；写成参数会被当成路径，报 `cannot do a partial commit during a merge`。

## 5. 未完成 / 下一步

- 基础 §5 里验证了身份相关的第 1–4 条（第 4 条只验证了带本 Mod 读档；不带本 Mod 读同一存档未测）和第 7 条的冒烟部分（叠加层标签 `wN chunk x,y` 和 DevTool 订阅列表要看界面，没看）。未测：v3 对端连 v4 主机被拒（第 5 条）、Steam 路径（第 6 条）、共享宇宙星团的新游戏界面和世界生成、6 个打印舱和非起始母星的状态（第 9–14 条），以及共享宇宙网格（x > 1600）上的兴趣组和对账（第 8 条）。这些要在 `m4/claim-flow` 的新宇宙创建里一起跑。
- 对账可以跳过不含任何非内舱世界格子的区块，并在共享宇宙存档上重新估一轮巡检时间；以后若按兴趣组裁剪对账，用 `EntityDigest.ChunkXY` + `InterestGroupIds.TryPack(world, cx, cy)` 找出一个区块对应的组。
- 认领命令、界面、复制人生成（计划 §2.4 已改为在已有打印舱生成）、每星球独立打印计时：`m4/claim-flow`。
