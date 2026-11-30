# 2026-12-01 集成分支验证 2：`integration/20261130b`（死亡同步合入、火箭飞行打通、快速回归全绿、自动存档验证）

- 分支：`integration/20261130b`（基于验证 1 的 `e1ac7fc1`），合入 `hotfix/friends-1`（复制人死亡同步，协议升至 **15**），完成火箭飞行链路、客户端视口区块订阅、重定位行为重索引与小动物清理同步修复。
- 机器：构建与核心单测在 8ka（`~/oni-build/wt-m4`，`oni_build_test_8ka_int.sh`）；实机验证在 188（Steam 离线模式，`mods.json` 与 `warehouse.sav` 每次测试后均校验 `restored identical=True`）。

## 1. 提交与 8ka 构建记录

| 提交 | 内容 | 8ka 编译 / 单测 | `ONI_Together.dll` SHA-256 |
| :--- | :--- | :--- | :--- |
| `ada76854` | 合并 `hotfix/friends-1`（死亡同步）进集成分支，协议号 `15` | — | — |
| `e9f72fc1` | `rocketbuild above` 单条命令逐个叠加模块（修复同帧加双模块 NRE） | 0 错误 / 274/274 | `247868fb2b2782a0ea8e6bc6582e34b947e5f44f0160f4548cd4a65b8b482ec8` |
| `b324bd1e` + `d8f66196` | 双向去重火箭舱门（`ClustercraftInteriorDoor`）、新增小动物销毁同步（`CritterRemovedPacket` / `CritterRemovalSync`）、修正 `-Flight` 与 `three_players` 脚本 | 0 错误 / 274/274 | `ef88cdfe89193564a52546bfc3a31dba4ac1dbbbcd3c39525f4fbd80113e707c` |
| `0021cdc1` | 发射前空路径防护 + `rocketfly reveal` 揭开飞行走廊星图迷雾 | 0 错误 / 274/274 | `cf762aa628163e5f5cafd1bbb48217d3bd75e9aec11285a888336f230a96081b` |
| `964a0182` | `OxySyncManager.ProcessBehaviourTick` 在差量早退前先重索引跨星重定位行为的 `InterestGroup` 并标脏 | 0 错误 / 274/274 | `bc067dd17994e826fab9a4c98680b87fceb07816948db88103f146e43a21dfe3` |
| `fd4c266f` | `PlayerCursorPacket` 改用视口中心 + `WorldViewRegistry` 判定订阅区块所属世界，修复缩放靠近星球边界时光标落进相邻世界导致区块漏订阅 | 0 错误 / 274/274（警告 530 / 去重 265） | `e538df49159778127c95be82d94017d2b9e8d04802d4ce43c7f1e02f4e799991` |

## 2. 188 实机验证结果（最终构建 `fd4c266f`，DLL `e538df49…`）

### 2.1 死亡同步与火箭飞行

| 场景 | 构建 | 结果 | 产物目录 | 要点 |
| :--- | :--- | :--- | :--- | :--- |
| `scenario_death.ps1` | `e9f72fc1` | PASS（`failures=0`，0 `[ERROR]`） | `D:\oni-test\runs\20261130-224730-death` | 协议 15 死亡同步在集成分支验证通过 |
| `scenario_rocket.ps1 -Flight` | `fd4c266f` | **PASS（45/45，`failures=0`，0 `[ERROR]`）** | `D:\oni-test\runs\20261201-000010-rocket` | A `(0,0)` 发射 → 飞行 5 格 → B `(1,-5)` 着陆（`landings=1 forced=0/0`）；燃料/氧化剂/货舱两端一致（`Petroleum=180.0`、`OxyRock=315.0`、`Iron=200.0`）；`ENTDIFF divergent=0 internal=0 mass=0 storedId=0 storedMass=0` |

### 2.2 快速回归套件（`quick_regression.ps1 -Bed all -Level quick`）

与上表同构建 `fd4c266f`（`rocket-flight` 已于同构建单独全绿通过，回归跑其余 9 项，合计 **10/10 全绿**，9 项耗时 **33.9 min**，日志 `D:\oni-test\runs\quick-20261201-000539-all-quick`）：

| 组 / 场景 | 时长 (min) | 结果 | 通过项 / 失败项 |
| :--- | ---: | :--- | :--- |
| A `smoke -RunSeconds 30` | 2.5 | PASS | 2 / 0 |
| A `pause-server` | 2.0 | PASS | 13 / 0 |
| A `identity` | 4.3 | PASS | 14 / 0 |
| A `storage` | 3.7 | PASS | 13 / 0 |
| A `commands` | 3.2 | PASS | 36 / 0 |
| A `rocket -SkipReload` | 2.1 | PASS | 35 / 0 |
| B `universe-server`（种子 424244） | 7.4 | PASS | 78 / 0 |
| B `immigration -Server -SkipSwitch` | 5.5 | PASS | 49 / 0 |
| B `commands-universe` | 3.2 | PASS | 40 / 0 |
| B `rocket-flight`（同构建前置运行） | ~4.5 | PASS | 45 / 0 |

### 2.3 高频同步与客户端跳过自动存档（`scenario_netsync.ps1 -Universe -Resync on`）

产物目录：`D:\oni-test\runs\20261201-005325-netsync`，结果：`RESULT failures=0 aborted=False`，两端 0 `[ERROR]`。

- **客户端自动存档跳过实测确认**：`client-Player.log` 在第 2、3、4 周期均记录 `[ClientAutoSave] cycle N: the host saves the colony; this client skips ONI's autosave (1/2/3 skipped)`。
- **客户端帧耗时与缓冲时钟重置**（无旧版 1.2–6.2 s 自动存档卡顿）：
  - `0→2 min`（`ct2`）：fps 41.1，p95 37 ms，p99 46 ms，max 511 ms，`clockResets=0`
  - `2→5 min`（`ct3`）：fps 43.3，p95 33 ms，p99 43 ms，max 982.6 ms，`clockResets=0`
  - `5→10 min`（`ct4`）：fps 43.1，p95 34 ms，p99 45 ms，max **396.3 ms**，`clockResets=0`
- **漂移随时间（1803 区块）**：`2.163%`（0m）→ `2.052%`（2m）→ `2.829%`（5m）→ `1.775%`（10m）；全程 `solid%=0.0%`、`massDrift%=0.0%`、`tempDrift%=0.0%`、`tempMaxK ≤ 0.091 K`。主机总上传 `61.1 KB/s`（其中 `ToggleEffectPacket` 占 `22.4 KB/s` ≈ 36.7%）。

## 3. 下一步

按阶段计划进入 C2：合入 `origin/m6/pod-mail`（含 `m6/per-player`）到 `integration/20261130b`，协议号升至 **16**，并在 188 首次实机验证按玩家研究/作息表与打印舱互寄（含在途存档/重载）。
