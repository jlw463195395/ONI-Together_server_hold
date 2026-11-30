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
| `screen_prefs.ps1` | `-Mode show\|save\|restore\|set`：游戏在 Unity prefs（`HKCU\Software\Klei\Oxygen Not Included`，两个测试实例和正常游戏共用）里的分辨率与全屏模式；`scenario_claim_ui.ps1` 开头保存、结束恢复，因为改过窗口大小的实例退出时会把它写回 |
| `scenario_smoke.ps1` | 加入 → 3 倍速运行 → 暂停稳定 → 对比时钟、实体清单和逐对象 diff（`entities` / `entdiff`）→ 退出 → 恢复 `mods.json` → 两边的 `harness\` 和 `Player.log` 存到 `D:\oni-test\runs\<时间>\`；`-NoReconcile` 关掉主机的实体对账，测只靠事件的分叉 |
| `scenario_storage.ps1` | 仓储内容（`[-RunSeconds 120] [-ReconcileSeconds 90] [-Spawns 6] [-NoStorageReconcile]`）：仓库存档，加入后在主机上用 `store` 直接往几个仓储里放东西（储物箱、口粮箱、冰箱、制造机、建筑缓冲优先；在仓储里诞生、没有包通告）→ 3 倍速跑 `-RunSeconds` 秒让复制人送货 → 暂停，等对账窗口（暂停时摘要照发）→ 两边 `recon` 计数、逐对象 diff：要求 `divergent=0` 且 `internal=0`，放过东西的每个仓储两边 `storages` 的物品（预制体#NetId）一致；`-NoStorageReconcile` 两边 `recon storage off`，测只靠事件的差异 |
| `scenario_pause.ps1` | 暂停策略：加入后主机自动恢复、主机和客户端各一次 `toggle` 暂停/恢复、对比时钟和清单、客户端退出后（`-Server`）主机自动暂停 |
| `scenario_identity.ps1` | 玩家身份（M4 基础；`m4/claim-flow` 合并前叫 `scenario_universe.ps1`）：仓库存档，加入后主机 `universe` 里两名玩家在线、键是各自的 `guid:` 键；客户端退出再加入后映射回同一个键、玩家数不变；两边退出、主机重新读档（加入时写回的存档）后两个键都在（离线），客户端再加入是 `Reconnected` 而不是 `NewPlayer`；结束时把 `warehouse.sav` 恢复成开始前的样子；每个阶段的 `harness\`、`Player.log` 和 `[SharedUniverse]` 日志行存到 `D:\oni-test\runs\<时间>-identity\` |
| `scenario_universe.ps1` | 共享宇宙端到端（`[-Seed 424242] [-RunMinutes 3] [-Server] [-SkipReload]`）：主机无点击新建宇宙（`ONI_TOGETHER_AUTO=new\|种子\|ip\|端口\|殖民地名`，坏种子自动换下一个）→ `worlds` 核对 16 颗星、6 个打印舱各在一颗母星上、第一批复制人只在起始世界 → **监听模式**：主机开服前已认领起始世界（`claimed=1`），客户端加入并自动认领第一颗空母星（`ONI_TOGETHER_AUTO_CLAIM=first`，客户端自己掷初始复制人），主机自己的 `claim first random` 得到 `AlreadyHasHome`；**`-Server`（专用服务器）**：起始世界空闲，客户端（玩家 A）用 `ONI_TOGETHER_AUTO_CLAIM=<起始世界>` 接手世界生成的复制人（不打印），退出后以玩家 B（`ONI_TOGETHER_PLAYER_KEY`）重进并认领第一颗空母星 → 每次认领后两边的复制人 NetId、是否在打印舱旁、已发现的星球、`claims` 逐项一致，暂停后逐对象 diff → 拒绝路径（客户端本地拒绝、`claim … force` 让主机拒绝、主机认领别人的星和第二颗）→ `save` → 退出 → 主机读档、玩家 A 重进（自动认领仍开着）：认领、母星、复制人都在且没有重复打印，逐对象 diff → 3 倍速跑 `-RunMinutes` 分钟（两颗母星上都有复制人）→ 时钟、清单、逐对象 diff（全部星球）、两边各两次 `toggle`；产物存到 `D:\oni-test\runs\<时间>-universe\`（每个阶段的 `harness\` 和 `Player.log`） |
| `scenario_claim_ui.ps1` | 选母星界面（`[-Seed 424242] [-Server] [-Crew cards\|random] [-StoryTraits <设置>]`）：新建宇宙（监听主机拥有起始世界 / `-Server` 起始世界空闲，结果行 `dedicated=`、`stories=`）→ 客户端**不带**自动认领加入：界面自己打开，6 行与客户端 `claims` 一致，主客 `stories` 一致 → 真实按钮：稍后、暂停菜单「母星」、Esc（关列表，不开暂停菜单）→ 监听：`-Crew cards` 打开卡片、重掷、返回、再打开、Esc 回列表、再打开、改名、确认（打印出的名字与卡片一致）/ `-Crew random` 主机掷；`-Server`：接手起始世界（不打印）→ 界面关闭、相机切到母星、不能再认领 → 客户端退出重进：有母星的玩家不弹界面，菜单仍可打开；截图 `shot_homes/crew/home/hashome.png`，产物存到 `D:\oni-test\runs\<时间>\` |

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
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_universe.ps1 -Seed 424242'   # 新建宇宙（世界生成可能要几分钟）；加 -Server 为专用服务器
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_claim_ui.ps1 -Seed 424244'   # 选母星界面；-Crew random、-Server、-StoryTraits random
```

更新构建：8ka 的 `mod-output/ONI_Together_dev` 经控制机中转，`scp -r` 到测试机的 `D:/oni-test/deploy/<commit>/`，再运行 `deploy_mod.ps1 -Source D:\oni-test\deploy\<commit>\ONI_Together_dev -Expected <sha256>`。

注意：

- 每次启动前要清空 `harness\` 目录（`scenario_smoke.ps1` 会做），否则 `commands.txt` 里旧的 `quit` 会在新进程启动时被重放。
- 场景要临时改某个实例的环境变量（例如新建宇宙的 `ONI_TOGETHER_AUTO`）时，在 `D:\oni-test\<实例>\env.txt` 写 `名字=值` 行：`launch_instance.ps1` 只采用 10 分钟内写的文件，用后改名为 `env.used.txt`，不会带到下一次启动。
- 远端默认 shell 是 PowerShell：不要在 SSH 命令里再套一层 `powershell -Command "..."`，变量会被外层展开；一律上传脚本后用 `-File` 运行。
- 测试机的 Steam 账号如果同时在别的电脑上玩 ONI，会互相冲突。
- `entities NAME` 导出所有带 `NetworkIdentity` 的对象和本实例的实体日志（发送/派发/丢弃的生命周期包，注册、覆盖、销毁请求及其调用栈，瓷砖格被写成非固体），`entdiff 主机JSON 客户端JSON NAME` 逐对象对比并按预制体给出可能来源（纯逻辑在 `Shared/Diagnostics/`）；`recon [on|off]` 查看/开关实体对账，`recon storage on|off` 开关仓储对账（主机不发仓储摘要、客户端不再拦本地生成的仓储块），`recon` 的结果里 `storage=` 后面是仓储对账的计数（`sd`发/查、`smm`不一致、`sreq`请求、`sst`发/收、`upd/adopt/move/spawn/rm/skip`、`queue` 待处理、`blocked` 拦下的本地仓储块/制造品）。`entdiff` 的汇总行多了 `storedId`、`storedMass`（超过一档质量的仓储物品）、`helpers`（SleepLocator 等不可见的差事辅助对象）、`emptyStored`（无质量的仓储块），`internal` 现在是**所有**仓储里单边的物品；每个有差异的仓储一行 `STORAGE 持有者#NetId:序号 hostOnly= clientOnly= idDiff= mass= state= :: +只在主机 -只在客户端 =两个 NetId ~质量`。`storages [过滤]` 把本实例的仓储和物品写到 `harness\storages_<过滤>.txt`（过滤是持有者预制体的子串或持有者 NetId），`store 格子 物品 质量 [序号]` 把元素或预制体物品直接放进该格建筑的第 `序号` 个仓储（调试生成）。
- `speed` 的取值是 0 / 1 / 2（2 = 3 倍速）。联机时改速度会经 `GameSpeedSyncer` 恢复运行。
- `pause` / `unpause` 直接加减 ONI 的暂停计数；`toggle` 等同玩家按空格（一次即可恢复，见 `MultiplayerPauseHold`）。`status` 里的 `pauses=` 是计数，`hold=` 是 Mod 自己的暂停原因，`holdOwned` / `playerPaused` / `resumeReady` / `emptyPause` 是暂停策略的状态和生效配置。
- 场景脚本在 90 s 内等不到 `harness ready`（开发版 Mod 没加载）就打印 `Player.log` 末尾、结束实例、恢复 `mods.json` 并退出，不再继续启动客户端。
- 先启动的实例开机时会改写 `mods.json`（例如留下 `mod_load_in_progress`），后启动的实例就会进入 Mod 安全模式，所以每次启动前都要重新 `enable`。
- 强制结束游戏前先结束 `Restarter.exe`，否则父进程一退出它就拉起新实例（环境变量照样继承，又会自动开服或加入）。
- 通过 SSH 启动的场景脚本在 SSH 断开后仍会在测试机上继续运行；中途放弃时要结束那个 `powershell.exe`，否则它会往下一轮的 `commands.txt` 里写命令。
- 玩家键（M4 基础）：LAN 下每个实例的 `guid:` 键存在各自重定向的 Klei 根下，`D:\oni-test\<实例>\klei\OxygenNotIncluded\mods\config\ONI_Together\player_key.txt`（真实 Documents 下没有）；删掉它就换一个新玩家。`universe` 打印本机键、星团、存档里的玩家名单（`键=名字@连接号|offline home=母星`）和可认领星球。
- 主机在每次有人加入时把当前状态写回 `warehouse.sav`（`SaveHelper.GetWorldSave`），所以测试存档会随运行慢慢变化，现在也带着玩家名单；M4 合并前的存档备份在 `D:\oni-test\save-backup\warehouse-pre-m4\`。
- 共享宇宙命令：`claims [NAME]`（主机：权威母星表；客户端：认领状态机）、`claim 世界|first [random] [force]`（`force` 让客户端跳过本地检查，测主机的拒绝）、`save [路径]`、`worlds [NAME]`（每颗星：起始、已发现、打印舱及其格子、还压在世界生成里的打印舱 `pendingPods`、在世复制人、偏移和尺寸；主客两边都能用）。
- 选母星界面命令：`picker`（一行状态）、`picker state NAME`（写 `picker_NAME.json`）、`open` / `menu`（暂停菜单的「母星」项）/ `close` / `later`、`select W`、`crew` / `claim`、`reroll I`、`rename I 名字`（卡片自己的改名按钮、输入、回车）、`confirm` / `back`、`esc`（经 `KScreenManager` 的 Esc 键，结果里有 `pauseMenu=`）、`shot NAME`（`ScreenCapture`，写 `shot_NAME.png`；全屏 D3D 用 GDI 截图是白的，要用这个）。按钮一律 `KButton.SignalClick`，置灰的按钮返回 `button disabled`。`stories`：本局的故事特质（`StoryManager` 里的故事、所在星球、状态，随存档保存，主客可比）和新游戏设置。`dialogs [close]`：游戏的确认对话框（标题和第一行），`close` 按它们自己的"好的"——新部署开发版后第一次读档会弹出"模组情况"对话框，它在所有界面之上，会先吃掉 Esc。`resolution [W H]`：窗口大小或改成 W×H 窗口模式（游戏开机时按自己的设置恢复分辨率，188 上是 2560×1440，`launch_instance.ps1` 的 `-screen-width/-height` 不起作用；截图前用它切到 1024×576）。
- 188 上游戏语言是简体中文：界面和暂停菜单项都是中文（`zh.po`），场景按按钮动作而不是英文文字判断。
- 测试工具写出的 JSON 是无 BOM 的 UTF-8；在 Windows PowerShell 5.1 里要按 UTF-8 读（`Get-OniJson` 已这样做），否则中文的世界名和复制人名会让 `ConvertFrom-Json` 报错。
