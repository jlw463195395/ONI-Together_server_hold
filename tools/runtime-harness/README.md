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
| `oni_ctl.ps1` | `Invoke-Oni`（写 `commands.txt`、等 `results.txt`）、`Get-OniJson`；场景护栏：`Clear-OniTest`（开始前清掉残留实例、`Restarter.exe` 和别的场景脚本）、`Start-OniInstance`（每次启动前重新 `enable`，只启动一个实例）、`Assert-OniSingle`（同一路径出现第二个进程就中止）、`Wait-OniReady` / `Stop-OniTest`（启动失败时打印 `Player.log` 末尾、结束实例、恢复 `mods.json`）；`Player.log` 错误检查 `Start-OniLogWatch` / `Assert-OniLogClean`（见表后） |
| `screen_prefs.ps1` | `-Mode show\|save\|restore\|set`：游戏在 Unity prefs（`HKCU\Software\Klei\Oxygen Not Included`，两个测试实例和正常游戏共用）里的分辨率与全屏模式；`scenario_claim_ui.ps1` 开头保存、结束恢复，因为改过窗口大小的实例退出时会把它写回 |
| `scenario_smoke.ps1` | 加入 → 3 倍速运行 → 暂停稳定 → 对比时钟、实体清单和逐对象 diff（`entities` / `entdiff`）→ 退出 → 恢复 `mods.json` → 两边的 `harness\` 和 `Player.log` 存到 `D:\oni-test\runs\<时间>\`；`-NoReconcile` 关掉主机的实体对账，测只靠事件的分叉 |
| `scenario_pause.ps1` | 暂停策略：加入后主机自动恢复、主机和客户端各一次 `toggle` 暂停/恢复、对比时钟和清单、客户端退出后（`-Server`）主机自动暂停 |
| `scenario_identity.ps1` | 玩家身份（M4 基础；`m4/claim-flow` 合并前叫 `scenario_universe.ps1`）：仓库存档，加入后主机 `universe` 里两名玩家在线、键是各自的 `guid:` 键；客户端退出再加入后映射回同一个键、玩家数不变；两边退出、主机重新读档（加入时写回的存档）后两个键都在（离线），客户端再加入是 `Reconnected` 而不是 `NewPlayer`；结束时把 `warehouse.sav` 恢复成开始前的样子；每个阶段的 `harness\`、`Player.log` 和 `[SharedUniverse]` 日志行存到 `D:\oni-test\runs\<时间>-identity\` |
| `scenario_universe.ps1` | 共享宇宙端到端（`[-Seed 424242] [-RunMinutes 3] [-Server] [-SkipReload]`）：主机无点击新建宇宙（`ONI_TOGETHER_AUTO=new\|种子\|ip\|端口\|殖民地名`，坏种子自动换下一个）→ `worlds` 核对 16 颗星、6 个打印舱各在一颗母星上、第一批复制人只在起始世界 → **监听模式**：主机开服前已认领起始世界（`claimed=1`），客户端加入并自动认领第一颗空母星（`ONI_TOGETHER_AUTO_CLAIM=first`，客户端自己掷初始复制人），主机自己的 `claim first random` 得到 `AlreadyHasHome`；**`-Server`（专用服务器）**：起始世界空闲，客户端（玩家 A）用 `ONI_TOGETHER_AUTO_CLAIM=<起始世界>` 接手世界生成的复制人（不打印），退出后以玩家 B（`ONI_TOGETHER_PLAYER_KEY`）重进并认领第一颗空母星 → 每次认领后两边的复制人 NetId、是否在打印舱旁、已发现的星球、`claims` 逐项一致，暂停后逐对象 diff → 拒绝路径（客户端本地拒绝、`claim … force` 让主机拒绝、主机认领别人的星和第二颗）→ `save` → 退出 → 主机读档、玩家 A 重进（自动认领仍开着）：认领、母星、复制人都在且没有重复打印，逐对象 diff → 3 倍速跑 `-RunMinutes` 分钟（两颗母星上都有复制人）→ 时钟、清单、逐对象 diff（全部星球）、两边各两次 `toggle`；产物存到 `D:\oni-test\runs\<时间>-universe\`（每个阶段的 `harness\` 和 `Player.log`） |
| `scenario_claim_ui.ps1` | 选母星界面（`[-Seed 424242] [-Server] [-Crew cards\|random] [-StoryTraits <设置>]`）：新建宇宙（监听主机拥有起始世界 / `-Server` 起始世界空闲，结果行 `dedicated=`、`stories=`）→ 客户端**不带**自动认领加入：界面自己打开，6 行与客户端 `claims` 一致，主客 `stories` 一致 → 真实按钮：稍后、暂停菜单「母星」、Esc（关列表，不开暂停菜单）→ 监听：`-Crew cards` 打开卡片、重掷、返回、再打开、Esc 回列表、再打开、改名、确认（打印出的名字与卡片一致）/ `-Crew random` 主机掷；`-Server`：接手起始世界（不打印）→ 界面关闭、相机切到母星、不能再认领 → 客户端退出重进：有母星的玩家不弹界面，菜单仍可打开；截图 `shot_homes/crew/home/hashome.png`，产物存到 `D:\oni-test\runs\<时间>\` |
| `scenario_immigration.ps1` | 每颗母星独立打印舱（`[-Seed 424244] [-Server] [-SharedImmigration] [-SkipReload] [-SkipSwitch] [-OldSave <存档>]`，`immigration` 命令）：新建宇宙 → 每颗母星一个打印舱和一份计时、起始世界接过原版计时、未认领的停表、`SCHEDULE` 记下原版间隔表 → 客户端认领第一颗空母星（`first,random`）并照抄主机每颗星的值 → 只给客户端母星出可打印项：通知只给母星主人和正在看那颗星的玩家（`immigration view` 切换主机视角），打印舱的状态项人人都有 → 客户端和主机同时在两颗星上开打印界面、两套选项 → 客户端打印只消耗自己母星、主机打印起始世界、客户端全部拒绝，两边新复制人数一致，逐对象 diff → 留着可打印项存档、读档：存档里每颗星的值等于存档前、不再迁移 → 客户端重进拿到每颗星的状态并打印留下的可打印项，逐对象 diff → 切到原版共用计时（`ONI_TOGETHER_PER_WORLD_IMMIGRATION=0`：从起始世界继续，打印一次所有打印舱都关）再切回每星独立（起始世界接过共用计时，其他母星不变）；`-SharedImmigration`：新宇宙直接用共用计时；`-OldSave`：每星独立之前的共享宇宙存档（用副本）先按原版读出全局计时，再按每星独立读档（起始世界继承它、其他母星从首个间隔开始）、客户端加入、存档读档后不再迁移（专用服务器的存档配 `-Server`，空服暂停，计时不动）；产物存到 `D:\oni-test\runs\<时间>-immigration\` |
| `scenario_commands.ps1` | M3 命令管线（`[-Radius 12] [-Burst 6] [-Universe] [-Seed 424244]`，2026-11-30 起在 188 上运行）：暂停；主机放虚拟障碍（`commands obstacle add`）、一块只在主机上的砖和一个只在主机上的储物箱（`commands obstacle build …`，储物箱经实体对账到客户端）；客户端**连发**（一组命令一次写进 `commands.txt`，同一帧执行，成为一条批量命令）：挖掘（含障碍格和空中）、梯子（含两个障碍和岩石里）、电线路径、单格电线 / 液体管 / 气体管、优先级、拖地、拆除 + 取消、菜单拆除 + 取消、菜单拆除（保留）、取消自己的挖掘、收获关 / 开、挖掘工具拖过植物（拔除跟着挖掘命令走）、储物箱的过滤 / 容量 / 只拿清扫、空格子上的设置、不存在的设置；检查无待确认、无超时、`lost=0`、`sent = accepted + partial + rejected + abandoned`、主机恰好执行客户端发出的条数、拒绝恰好是故意造的那几条（挖掘 `Partial 1`、建造 `Partial 2`、两条无效设置），两边区域导出逐格一致（连发前就不同的格子单独列出、不计）、被拒的格子在客户端已撤销、逐对象 diff 0；最后 `commands mode off` 走旧包挖掘、建造、单格电线（仓库存档主机也拉一格电线）再切回。打印舱周围没有足够的空格和岩石时区域翻倍（最多 40）。`-Universe`：新宇宙，客户端认领第一颗空母星后在自己母星上做同样的事，主机一直看着起始世界（镜头不动；移动镜头会切换主机的活动星球），核对主机查看的星球没变。开头保存、结尾恢复屏幕设置，仓库存档结束时恢复；产物在 `D:\oni-test\runs\<时间>-commands\` |
| `scenario_netsync.ps1` | 网络同步测量（M5 高频同步，`[-RunMinutes 5] [-SampleSeconds 60] [-Legacy] [-NoDupeInterest] [-NoCellInterest] [-TempK K] [-MassRel R] [-Budget 字节/秒] [-ViewportMs/-WorldMs/-OtherMs 毫秒] [-DupeHz] [-SyncCfg 'key=value ...'] [-ClientWorld N] [-NoCellDiff] [-Universe [-Seed]] [-Server]`）：主机启动后用 `synccfg` 设开关（不写配置文件）→ 客户端加入（`-ClientWorld N` 让客户端看第 N 颗星；`-Universe` 新建共享宇宙，客户端认领第一颗空母星并看着它）→ 3 倍速运行，每个采样周期两边各写一次 `netstats`（每类包 × 通道 × 方向的消息数/字节数和速率、每个对端的合计、RTT、位置包从主机发出到客户端应用的时间、M5 状态），再暂停做一次 `cells` / `celldiff`（元素直方图不一致的区块比例、质量误差、质量加权温度误差、最差区块、按星球汇总）→ 最后打印整段运行的每类包带宽和每次采样的漂移；产物在 `D:\oni-test\runs\<时间>-netsync\` |
| `scenario_hud.ps1` | 同步面板与帧率上限（`[-Server] [-ProbeSeconds 20] [-NoVsyncProbe] [-TargetFps 60]`，仓库存档）：主客加入、3 倍速后两边 `hud on`（与 Shift+F3 同一个开关），面板文字要有标题、主机 8 行以上 / 客户端 11 行，数值合理（主机实测 tick/s 在 5 到设定值之间、客户端下行流量 > 0、位置更新 > 0 且显示滞后 100–700 ms、同机时钟偏差 ≤ 2 s），截图 `shot_hud_host.png` / `shot_hud_client.png`（`ScreenCapture`，含 IMGUI 面板），`hud off` / `toggle` 切换；然后 `fps` 两边报告帧率上限，按启动时的设置测 `-ProbeSeconds` 秒的 `frameMs` / `serverTicksPerSec` / 位置样本（`PROBE caps1`），再把主机改成关垂直同步、`targetFrameRate=-TargetFps` 测一次（`PROBE caps2`）；产物在 `D:\oni-test\runs\<时间>-hud\` |
| `scenario_death.ps1` | 复制人死亡同步（仓库存档，监听模式）：主客加入对比初期 `dupes` → 客户端先 `kill X` 应被拦截（`Blocked >= 1`，主客仍存活）→ 主机 `kill X` 等主机 `dead=true`、`live=false` → 客户端 15s 内同步死亡、存活数减 1、`Applied >= 1` → 客户端退出重连仍见目标已死且存活数一致 → 运行等待 >35s 验证主机周期补发尸体名单（`RosterSent >= 1`）无错误；结束恢复 `warehouse.sav` 和 `mods.json`，产物在 `D:\oni-test\runs\<时间>-death\` |

**日志错误检查（所有场景）**：ONI 把任何记进日志的错误都显示成崩溃画面，以前没有场景看日志，客户端 `KComponentManager.CleanUp` 的 `[ERROR]` 因此漏过。现在每个场景在 `Clear-OniTest` 之后调用 `Start-OniLogWatch`（记下两个实例 `Player.log` 当前的字节偏移，之前运行留下的内容不算）；`Start-OniInstance` 每次启动前先读完这个实例上一次会话的日志（新进程会重写 `Player.log`；若 Unity 把它轮换成 `Player-prev.log`，就从原偏移读完那个文件）；`finally` 里两个实例都退出后，`Assert-OniLogClean` 读完剩下的部分。只要有一行含区分大小写的字面量 `[ERROR]`，就打印每个实例最多前 10 行（`LOGERROR <实例> launch N: …`），并经场景自己的 `Check` 记一条 `FAIL no [ERROR] in the <实例> Player.log`，计入 `RESULT failures=`。有失败或中止时，场景的退出码为 1（`scenario_smoke.ps1` 和 `scenario_netsync.ps1` 的 `RESULT` 行因此也加了 `failures=`）。已知无害的行用 `-AllowErrorPattern '<正则>'` 放行：按 PowerShell `-match` 匹配，放行的行计为 `allowed=N`；`-File` 传不了数组，多个模式请用 `|` 合成一个正则。默认不放行任何行。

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
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_immigration.ps1 -Seed 424244'   # 每颗母星独立打印舱；-Server、-SharedImmigration、-SkipReload、-SkipSwitch；旧存档：-OldSave D:\oni-test\save-backup\universe-pre-immigration\OTUniverseTest.sav -Server
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_netsync.ps1 -Legacy -RunMinutes 5'   # M5 之前的行为（基线）
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_netsync.ps1 -RunMinutes 5'           # M5 默认开关
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_hud.ps1 -Server'          # 同步面板 + 帧率上限（之后 restore_save_m4.ps1 恢复仓库存档）
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_death.ps1'                  # 复制人死亡同步（自动备份恢复仓库存档）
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
- 选母星界面命令：`picker`（一行状态）、`picker state NAME`（写 `picker_NAME.json`）、`open` / `menu`（暂停菜单的「母星」项）/ `close` / `later`、`select W`、`crew` / `claim`、`reroll I`、`rename I 名字`（卡片自己的改名按钮、输入、回车）、`confirm` / `back`、`esc`（经 `KScreenManager` 的 Esc 键，结果里有 `pauseMenu=`）、`shot NAME`（`ScreenCapture`，写 `shot_NAME.png`；全屏 D3D 用 GDI 截图是白的，要用这个）。按钮一律 `KButton.SignalClick`，置灰的按钮返回 `button disabled`。`stories`：本局的故事特质（`StoryManager` 里的故事、所在星球、状态，随存档保存，主客可比）和新游戏设置。`dialogs [close]`：游戏的确认对话框（标题和第一行），`close` 按它们自己的"好的"——新部署开发版后第一次读档会弹出"模组情况"对话框，它在所有界面之上，会先吃掉 Esc。`resolution [W H]`：窗口大小或改成 W×H 窗口模式（游戏开机时按自己的设置恢复分辨率，188 上是 2560×1440，`launch_instance.ps1` 的 `-screen-width/-height` 不起作用；截图前用它切到 1024×576）。
- 打印舱命令（每星独立打印舱）：`immigration [NAME]`（一行状态；带 NAME 写 `immigration_NAME.json`：模式、角色、起始世界、是否迁移、本机母星 `localHome`、当前查看的星球 `activeWorld`、读档时的原版全局计时 `loadedGlobal`、存档里本组件的数据 `saved`（新游戏和每星独立之前的存档为 null）、原版间隔表；每颗星的时间、可打印、打印次数、是否参与、是否在走、锁定的选项，以及打印舱的状态项 `status`（`NewDuplicantsAvailable`；不带通知的副本是 `NewDuplicantsAvailable:quiet`）、它的"有新的可打印项"通知数 `notified` 和规则的答案 `notifies`）；`immigration time W 秒`（仅主机，测试用）、`open W`（侧边栏"查看可打印项"，不可点时返回 `button disabled`）、`cards`、`pick I`（选卡并按确认）、`reject`（主机还会确认对话框）、`close`、`view W`（`ClusterManager.SetActiveWorld`，切换当前查看的星球）。主机读档时 `[SharedUniverse] Printing pods: …` 一行记下模式、是否迁移、间隔表和 `loadedGlobal`。每星独立之前的共享宇宙存档备份在 `D:\oni-test\save-backup\universe-pre-immigration\`（`OTUniverseTest.sav` 是专用服务器宇宙，w0、w1 已认领）。
- 188 上游戏语言是简体中文：界面和暂停菜单项都是中文（`zh.po`），场景按按钮动作而不是英文文字判断。
- 命令管线（M3）：`commands [NAME]` 打印本实例的计数（客户端：`pending` / `accepted` / `partial` / `rejected` / `timedOut` / `lost` / 最老待确认时长 / 最近拒绝；主机：每个玩家的期望序号、重复、丢失序号、拒绝格数），`NAME` 另写 `commands_NAME.json`；`commands mode on|off|config`（主机实时切换客户端走命令还是旧包）；`commands obstacle add 格…|clear|list|build 预制体 格 元素`（主机专用障碍）；`commands setting 格 设置名 值 [NetId]`（原始侧边栏命令）；`commands tool mop|dig|prioritize|harvest|menudecon|menucancel 格 [参数]`（`dig` 是挖掘工具自己的拖拽，带"拔除植物"层，`nouproot` 关掉；`dig 格` 只调 `PlaceDig`）；`commands flush`。区域导出 `dumpc` / `dump` 也列出拖地标记层 `MopPlacer`、电线/管道的瓦片层（工地在那一层）、植物的 `uproot` / `harvest`、储物建筑的 `cap` / `water`（过滤里有没有 Water）/ `sweepOnly`。主机端开关的环境变量 `ONI_TOGETHER_COMMAND_PIPELINE=0/1`（写进 `D:\oni-test\host\env.txt`，控制机脚本 `set_env.ps1`）。
- M5 高频同步命令：`netstats [NAME [reset]]`（写 `netstats_NAME.json`：自上次清零以来按包类型 × 通道 × 方向、按对端的消息数/字节数和速率，分片单独计；RTT、LiteNetLib 丢包率或 Steam 队列；客户端位置包年龄的分位数；复制人兴趣和格子同步的状态；当前开关），`netstats reset` 清零；`synccfg [legacy|m5] [key=value ...]`（只改内存，键：`dupeInterest`、`dupeHz`、`cellInterest`、`viewportMs`、`worldMs`、`otherMs`、`budget`、`tempK`、`massRel`；`legacy` 关掉全部 M5 行为，`m5` 恢复默认）；`world N`（切到第 N 颗星，等同玩家点星球列表）；`cells TAG`（只读：按星球 × 16×16 区块算元素直方图哈希、固体布局哈希、总/气/液质量和质量加权平均温度，分几帧做完，结果行 `cells TAG done` 出现后才有 `cells_TAG.json`）；`celldiff 主机JSON 客户端JSON NAME [WORST]`（写 `celldiff_NAME.json` 并返回一行摘要）。
- 同步面板与帧率（`fix/playtest-1` 合并）：`hud`（面板是否显示和当前文字，各行用 ` | ` 连接）、`hud on|off|toggle`（与 Shift+F3 同一个开关）；`fps [N [VSYNC]]` 报告并可改 `Application.targetFrameRate` / `QualitySettings.vSyncCount`，同时给出刷新率、是否全屏、窗口大小、是否有焦点和当前帧时间。188 的远程桌面会话显示器刷新率是 32 Hz（`screen_prefs.ps1 -Mode show` 的 `RefreshRateNumerator=32`），游戏默认开垂直同步，所以两个实例都是约 31 fps；同步 tick 每帧最多一次，`netstats` 的 `serverTicksPerSec` 因此约 31，与设定的 60 TPS 无关。`netstats` 另有 `entitySync`（客户端：位置样本、快照、重同步请求/生效、停顿、外推、时钟重置、延后的视觉事件）、`anims`、`lookupFailures`（按包类型）、`pendingRemovals`、`serverTicksPerSec`。
- 测试工具写出的 JSON 是无 BOM 的 UTF-8；在 Windows PowerShell 5.1 里要按 UTF-8 读（`Get-OniJson` 已这样做），否则中文的世界名和复制人名会让 `ConvertFrom-Json` 报错。
