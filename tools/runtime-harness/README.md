# 双实例运行时测试（Windows）

在一台装有 ONI 的 Windows 机器上，让两个游戏进程（主机 + 客户端，LiteNetLib 连 `127.0.0.1:8090`）无人值守地联机测试。由 `ONI_Together/DebugTools/TestHarness.cs` 的环境变量和文件命令驱动，不需要截图或识图。

- 不改 Steam 安装目录：游戏数据复制到 `D:\oni-test\shared`，两个实例目录用 junction 共享它，并各自带一份 exe 和 `steam_appid.txt`（日志 `ONI_Together_Log.txt` 写在 exe 旁边，所以每个实例要有自己的 exe 目录）。
- 副本里的 `boot.config` 去掉了 `single-instance=`，否则 Unity 只允许运行一个实例。
- 测试期间只临时启用开发版 Mod，结束后把 `mods.json` 按备份逐字节恢复。
- SSH 会话在 session 0，没有桌面；`oni_task.ps1` 用 `/IT` 计划任务把游戏启动到已登录用户的桌面会话里。

| 脚本 | 作用 |
| :--- | :--- |
| `setup_188.ps1` | 建测试副本、两个实例目录和存档目录，备份 `mods.json` |
| `discover_188.ps1` | 首次启动一次（不带测试工具），让 KMod 登记 `mods\Dev\ONI_Together_dev` |
| `oni_mods.ps1` | `enable` / `restore` / `show` `mods.json`（`enable` 只开开发版、关掉其他所有 Mod（Mod Updater 会在开机时更新创意工坊 Mod 并重启游戏），备份里没有开发版条目时补回，清零 `crash_count` 和 `mod_load_in_progress`） |
| `deploy_mod.ps1` | 用暂存在测试机上的构建替换 `mods\Dev\ONI_Together_dev`，核对 DLL 的 SHA-256 |
| `oni_task.ps1` / `launch_instance.ps1` | 在桌面会话里启动 `host` 或 `client` 实例；`-Server` 给主机设 `ONI_TOGETHER_SERVER=1` |
| `oni_ctl.ps1` | `Invoke-Oni`（写 `commands.txt`、等 `results.txt`）、`Get-OniJson`；场景护栏：`Clear-OniTest`（开始前清掉残留实例、`Restarter.exe` 和别的场景脚本）、`Start-OniInstance`（每次启动前重新 `enable`，只启动一个实例）、`Assert-OniSingle`（同一路径出现第二个进程就中止）、`Wait-OniReady` / `Stop-OniTest`（启动失败时打印 `Player.log` 末尾、结束实例、恢复 `mods.json`） |
| `scenario_smoke.ps1` | 加入 → 3 倍速运行 → 暂停稳定 → 对比时钟、实体清单和逐对象 diff（`entities` / `entdiff`）→ 退出 → 恢复 `mods.json` → 两边的 `harness\` 和 `Player.log` 存到 `D:\oni-test\runs\<时间>\`；`-NoReconcile` 关掉主机的实体对账，测只靠事件的分叉 |
| `scenario_pause.ps1` | 暂停策略：加入后主机自动恢复、主机和客户端各一次 `toggle` 暂停/恢复、对比时钟和清单、客户端退出后（`-Server`）主机自动暂停 |
| `scenario_identity.ps1` | 玩家身份（M4 基础；`m4/claim-flow` 合并前叫 `scenario_universe.ps1`）：仓库存档，加入后主机 `universe` 里两名玩家在线、键是各自的 `guid:` 键；客户端退出再加入后映射回同一个键、玩家数不变；两边退出、主机重新读档（加入时写回的存档）后两个键都在（离线），客户端再加入是 `Reconnected` 而不是 `NewPlayer`；结束时把 `warehouse.sav` 恢复成开始前的样子；每个阶段的 `harness\`、`Player.log` 和 `[SharedUniverse]` 日志行存到 `D:\oni-test\runs\<时间>-identity\` |
| `scenario_universe.ps1` | 共享宇宙端到端（`[-Seed 424242] [-RunMinutes 3] [-Server] [-SkipReload]`）：主机无点击新建宇宙（`ONI_TOGETHER_AUTO=new\|种子\|ip\|端口\|殖民地名`，坏种子自动换下一个）→ `worlds` 核对 16 颗星、6 个打印舱各在一颗母星上、第一批复制人只在起始世界 → 客户端加入并自动认领第一颗空母星（`ONI_TOGETHER_AUTO_CLAIM=first`，客户端自己掷初始复制人）→ 两边的复制人 NetId、是否在打印舱旁、已发现的星球、`claims` 逐项一致，暂停后逐对象 diff → 主机 `claim first random` 认领另一颗 → 拒绝路径（客户端本地拒绝、`claim … force` 让主机拒绝、主机认领别人的星和第二颗）→ `save` → 退出 → 主机读档、客户端重进（自动认领仍开着）：认领、母星、复制人都在且没有重复打印 → 3 倍速跑 `-RunMinutes` 分钟（三颗星上都有复制人）→ 时钟、清单、逐对象 diff（全部星球）、两边各两次 `toggle`；产物存到 `D:\oni-test\runs\<时间>-universe\`（每个阶段的 `harness\` 和 `Player.log`） |
| `scenario_netsync.ps1` | 网络同步测量（M5 高频同步，`[-RunMinutes 5] [-SampleSeconds 60] [-Legacy] [-NoDupeInterest] [-NoCellInterest] [-TempK K] [-MassRel R] [-Budget 字节/秒] [-ViewportMs/-WorldMs/-OtherMs 毫秒] [-DupeHz] [-SyncCfg 'key=value ...'] [-ClientWorld N] [-NoCellDiff] [-Universe [-Seed]] [-Server] [-Resync on|off [-DriftMinutes '0,2,5,10'] [-Inject [-InjectWaitSec 30]]]`）：主机启动后用 `synccfg` 设开关（不写配置文件）→ 客户端加入（`-ClientWorld N` 让客户端看第 N 颗星；`-Universe` 新建共享宇宙，客户端认领第一颗空母星并看着它）→ 3 倍速运行，每个采样周期两边各写一次 `netstats`（每类包 × 通道 × 方向的消息数/字节数和速率、每个对端的合计、RTT、位置包从主机发出到客户端应用的时间、M5 状态），再暂停做一次 `cells` / `celldiff`（元素直方图不一致的区块比例、质量误差、质量加权温度误差、最差区块、按星球汇总）→ 最后打印整段运行的每类包带宽和每次采样的漂移。给了 `-Resync on|off`（或 `-DriftMinutes`）时改为在运行第 0、2、5、10 分钟各采一次，采样暂停期间 `resync hold on`，最后打印漂移随时间的表（漂移区块比例 = 元素或固体布局不同、质量差 > 1 % 或平均温度差 > 1 K，加上每个窗口的重同步比较数/不一致数/修复数）；`-Inject` 在第一次采样后让客户端镜头下的区块自己漂移（`resync inject heat|mass|solid`），等主机修复该区块（`-Resync on` 应修复，`off` 不会）；产物在 `D:\oni-test\runs\<时间>-netsync\` |

路径按测试机 188 写死（游戏在 `D:\steam\steamapps\common\OxygenNotIncluded`，测试副本在 `D:\oni-test`），换机器时修改脚本顶部的变量。

```bash
H=Administrator@<test-host>
scp tools/runtime-harness/*.ps1 "$H:D:/oni-test/scripts/"
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\setup_188.ps1'
# 8ka 构建产物 mod-output/ONI_Together_dev -> Documents/Klei/OxygenNotIncluded/mods/Dev/
# 测试存档 -> D:/oni-test/host/klei/OxygenNotIncluded/save_files/warehouse/warehouse.sav
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\discover_188.ps1'   # 只需首次
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_smoke.ps1 -RunSeconds 45'
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_pause.ps1 -Server -RunSeconds 20'
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_identity.ps1'
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_universe.ps1 -Seed 424242'   # 新建宇宙（世界生成可能要几分钟）
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_netsync.ps1 -Legacy -RunMinutes 5'   # M5 之前的行为（基线）
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_netsync.ps1 -RunMinutes 5'           # M5 默认开关
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_netsync.ps1 -Resync off -Inject'      # 区块重同步关：漂移随时间
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_netsync.ps1 -Resync on -Inject'       # 区块重同步开
```

更新构建：8ka 的 `mod-output/ONI_Together_dev` 经控制机中转，`scp -r` 到测试机的 `D:/oni-test/deploy/<commit>/`，再运行 `deploy_mod.ps1 -Source D:\oni-test\deploy\<commit>\ONI_Together_dev -Expected <sha256>`。

注意：

- 每次启动前要清空 `harness\` 目录（`scenario_smoke.ps1` 会做），否则 `commands.txt` 里旧的 `quit` 会在新进程启动时被重放。
- 场景要临时改某个实例的环境变量（例如新建宇宙的 `ONI_TOGETHER_AUTO`）时，在 `D:\oni-test\<实例>\env.txt` 写 `名字=值` 行：`launch_instance.ps1` 只采用 10 分钟内写的文件，用后改名为 `env.used.txt`，不会带到下一次启动。
- 远端默认 shell 是 PowerShell：不要在 SSH 命令里再套一层 `powershell -Command "..."`，变量会被外层展开；一律上传脚本后用 `-File` 运行。
- 测试机的 Steam 账号如果同时在别的电脑上玩 ONI，会互相冲突。
- `entities NAME` 导出所有带 `NetworkIdentity` 的对象和本实例的实体日志（发送/派发/丢弃的生命周期包，注册、覆盖、销毁请求及其调用栈，瓷砖格被写成非固体），`entdiff 主机JSON 客户端JSON NAME` 逐对象对比并按预制体给出可能来源（纯逻辑在 `Shared/Diagnostics/`）；`recon [on|off]` 查看/开关实体对账。
- `speed` 的取值是 0 / 1 / 2（2 = 3 倍速）。联机时改速度会经 `GameSpeedSyncer` 恢复运行。
- `pause` / `unpause` 直接加减 ONI 的暂停计数；`toggle` 等同玩家按空格（一次即可恢复，见 `MultiplayerPauseHold`）。`status` 里的 `pauses=` 是计数，`hold=` 是 Mod 自己的暂停原因，`holdOwned` / `playerPaused` / `resumeReady` / `emptyPause` 是暂停策略的状态和生效配置。
- 场景脚本在 90 s 内等不到 `harness ready`（开发版 Mod 没加载）就打印 `Player.log` 末尾、结束实例、恢复 `mods.json` 并退出，不再继续启动客户端。
- 先启动的实例开机时会改写 `mods.json`（例如留下 `mod_load_in_progress`），后启动的实例就会进入 Mod 安全模式，所以每次启动前都要重新 `enable`。
- 强制结束游戏前先结束 `Restarter.exe`，否则父进程一退出它就拉起新实例（环境变量照样继承，又会自动开服或加入）。
- 通过 SSH 启动的场景脚本在 SSH 断开后仍会在测试机上继续运行；中途放弃时要结束那个 `powershell.exe`，否则它会往下一轮的 `commands.txt` 里写命令。
- 玩家键（M4 基础）：LAN 下每个实例的 `guid:` 键存在各自重定向的 Klei 根下，`D:\oni-test\<实例>\klei\OxygenNotIncluded\mods\config\ONI_Together\player_key.txt`（真实 Documents 下没有）；删掉它就换一个新玩家。`universe` 打印本机键、星团、存档里的玩家名单（`键=名字@连接号|offline home=母星`）和可认领星球。
- 主机在每次有人加入时把当前状态写回 `warehouse.sav`（`SaveHelper.GetWorldSave`），所以测试存档会随运行慢慢变化，现在也带着玩家名单；M4 合并前的存档备份在 `D:\oni-test\save-backup\warehouse-pre-m4\`。
- 共享宇宙命令：`claims [NAME]`（主机：权威母星表；客户端：认领状态机）、`claim 世界|first [random] [force]`（`force` 让客户端跳过本地检查，测主机的拒绝）、`save [路径]`、`worlds [NAME]`（每颗星：起始、已发现、打印舱及其格子、还压在世界生成里的打印舱 `pendingPods`、在世复制人、偏移和尺寸；主客两边都能用）。
- M5 高频同步命令：`netstats [NAME [reset]]`（写 `netstats_NAME.json`：自上次清零以来按包类型 × 通道 × 方向、按对端的消息数/字节数和速率，分片单独计；RTT、LiteNetLib 丢包率或 Steam 队列；客户端位置包年龄的分位数；复制人兴趣和格子同步的状态；当前开关），`netstats reset` 清零；`synccfg [legacy|m5] [key=value ...]`（只改内存，键：`dupeInterest`、`dupeHz`、`cellInterest`、`viewportMs`、`worldMs`、`otherMs`、`budget`、`tempK`、`massRel`；`legacy` 关掉全部 M5 行为，`m5` 恢复默认）；`world N`（切到第 N 颗星，等同玩家点星球列表）；`cells TAG`（只读：按星球 × 16×16 区块算元素直方图哈希、固体布局哈希、总/气/液质量和质量加权平均温度，分几帧做完，结果行 `cells TAG done` 出现后才有 `cells_TAG.json`）；`celldiff 主机JSON 客户端JSON NAME [WORST]`（写 `celldiff_NAME.json` 并返回一行摘要，含 `drifted` 比例）；`resync [NAME [reset]]`（区块重同步：主机写每个玩家的请求/比较/不一致/复查/冷却/修复计数、各原因次数、RTT 和误差分数直方图（1 = 正好在容差上）、星球升级状态和最近 50 次修复；客户端写应答和收到的修复），`resync reset`、`resync hold on|off`（主机：暂停请求和修复、保留状态）、`resync world W [玩家]`、`resync chunk W CX CY [玩家]`（主机：手动排队整颗星或一个区块）、`resync inject heat|mass|solid [格子]`（客户端：让一个区块本地漂移）；`synccfg` 的重同步键见 `docs/progress/2026-11-30-m5-resync.md`。
- 测试工具写出的 JSON 是无 BOM 的 UTF-8；在 Windows PowerShell 5.1 里要按 UTF-8 读（`Get-OniJson` 已这样做），否则中文的世界名和复制人名会让 `ConvertFrom-Json` 报错。
