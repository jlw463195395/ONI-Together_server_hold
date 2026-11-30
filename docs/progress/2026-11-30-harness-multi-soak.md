# 2026-11-30 测试工具：多实例、测试根参数、快速回归、三人场景与长跑场景（分支 `harness/multi-soak`）

基于 `integration/20261130` @ `fb86d87e`（协议 11）。只改 `tools/runtime-harness/` 和文档，没有 C# 改动（不需要 8ka 构建）。

## 1. 改了什么

- **任意个实例**：`oni_ctl.ps1` 新增 `Set-OniInstances`（默认 `host,client`），`Stop-OniTest`、`Save-OniArtifacts`、`Start-OniLogWatch` / `Assert-OniLogClean` 都按这个列表；`Start-OniInstance` 启动一个不在列表里的实例时自动开始看它的日志。两个实例时输出与原来逐字相同（`LOGCHECK watching both Player.logs …`）。`launch_instance.ps1` / `oni_task.ps1` 本来就按实例名工作（计划任务 `oni-test-<实例>`），客户端都连 `127.0.0.1:8090`；每个实例有自己的 `harness\`、Klei 根和 `player_key.txt`（第一次启动生成，所以是不同的玩家）。
- **`setup_188.ps1 -Instance client2,client3`**：只建这些目录（exe 副本 + 三个 junction + `harness\` + `klei\…\save_files`），不重新镜像游戏数据；不带 `-Instance` 时与原来相同。`-File` 传不了数组，所以是一个逗号分隔的字符串。
- **测试根参数**：`ONI_TEST_ROOT`，否则脚本所在 `scripts` 文件夹的上一级，否则 `D:\oni-test`。所有场景改为 `. "$PSScriptRoot\oni_ctl.ps1"`，路径一律 `$script:OniRoot\…`；`oni_task.ps1` 把根传给 `launch_instance.ps1 -Root`（计划任务不继承环境变量）；`oni_mods.ps1` 的备份、`screen_prefs.ps1` 的存储在根下；`setup_188.ps1 -GameDir`。188 上的行为不变。
- **`scenario_rocket.ps1` 的错误**（顺带修）：`Invoke-Oni` 返回整行 `[时间] 命令 => 结果`，原来的 `-match '^pad='`、`'^built craft='`、`'^stored'`、`'^done crew'`、`'^requested'`、`'^done'` 永远不匹配，切片 1 和 `-Flight` 的这 13 个检查在 188 上必然 FAIL；改为 `'=> pad='` 等。
- 新文件：`oni_multi.ps1`（多客户端公共函数）、`quick_regression.ps1`、`scenario_three_players.ps1`、`scenario_soak.ps1`。

## 2. 内存预算

188（2026-11-30 只读查询）：32 GB 内存，i5-11600K 6 核 12 线程，RTX 3070 Laptop；页面文件 16 GB（C:），提交上限 47.8 GB；D: 剩 20.7 GB。**不开 ONI 时可用物理内存约 16.9 GB**（房主的后台程序：`pythonw` 3.3 GB、ChatGPT、MsMpEng 等合计约 15 GB），提交余量约 27 GB。

ONI 实例（188 已有日志 `ws_mb`，3 倍速跑 3 分钟后）：16 星宇宙主机工作集 2.6–3.1 GB、客户端 3.3–4.0 GB；仓库存档 4.0–4.4 GB。私有提交每个约 5–6 GB（刚读完档的主机 5.2 GB）。

| 机器 | 限制 | 能同时跑 |
| :--- | :--- | :--- |
| 188 | 提交：27 GB ÷ 5.5–6 GB | **4 个实例（专用服务器 + 3 客户端）**，第 5 个会超出提交上限。物理内存：4 个宇宙实例约 13–15 GB 工作集，放得下；4 个仓库存档实例约 17 GB，略有分页 |
| 房主电脑 | 64 GB 内存、39 GB 空闲、提交上限 67.8 GB | 6 个以上；三人场景建议放在这里 |

场景在每次启动实例前调用 `Assert-OniMemory`：提交余量低于 `-MinCommitGB`（默认 7）就中止，物理内存低于 4 GB 时只警告。三人场景和长跑场景默认把游戏窗口设成 1024×576 窗口模式（`-Window`，结束时用 `screen_prefs.ps1` 恢复），四个全屏 2560×1440 会多占显存。`Format-OniMemory` 的 `MEM` 行记录每个实例的工作集 / 私有字节 / 句柄。

## 3. 快速回归（`quick_regression.ps1`）

一台测试床上依次运行一组场景（每个场景自己的 `[ERROR]` 检查和逐对象 diff 都保留），短参数、按影响挑选；两台测试床各跑一半。每个场景的完整输出在 `<根>\runs\quick-<时间>-<床>-<级别>\<id>.log`，控制台只有 FAIL / ABORT / LOGERROR / RESULT 和每个场景的分钟数，最后一张表（也写 `summary.csv`）和 `QUICK RESULT scenarios=N failed=M`，有失败时退出码 1；结束时 `oni_mods.ps1 -Mode restore`。

188 上 2026-11-30 的实测时长（运行文件夹的创建到最后写入；冒烟和暂停的文件夹只在结尾创建，按相邻运行的间隔估）：`scenario_universe.ps1` 监听 7.5 min、`-Server` 8.5 min，`scenario_identity.ps1` 3.5 min，`scenario_immigration.ps1` 6.6–7.0 min（`-SharedImmigration` 2.1、`-OldSave` 2.9），`scenario_commands.ps1` 1.5–2.8 min，冒烟约 2.5 min，`scenario_pause.ps1 -Server` 约 1.5 min，`scenario_netsync.ps1 -RunMinutes 5` 约 7.3 min。

| 床 | 场景（快速参数） | 估计 |
| :--- | :--- | :--- |
| A（仓库存档，建议 188） | `smoke -RunSeconds 30`、`pause -Server -RunSeconds 10`、`identity`、`storage -RunSeconds 60 -ReconcileSeconds 45 -Spawns 4`、`commands`、`rocket -SkipReload`（切片 1） | 15 min |
| B（共享宇宙，建议房主电脑） | `universe -Server -RunMinutes 1`、`immigration -Server -SkipSwitch`、`commands -Universe`、`rocket -Flight` | 21 min |

`-Level full` 再加：冒烟第二次、`storage -NoStorageReconcile`、三个 `netsync`（默认、`-Resync off -Inject`、`-Resync on -Inject`）、`universe` 监听、`claim_ui` 与 `-Server`、`immigration` 监听全量、两个 `host_flow`、`three_players`（各约 143 min，两台各一半约 70 min）。

```powershell
# 188（A），经 SSH
ssh Administrator@192.168.0.188 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\quick_regression.ps1 -Bed A'
# 房主电脑（B），本机桌面会话
powershell -NoProfile -ExecutionPolicy Bypass -File E:\oni-test\scripts\quick_regression.ps1 -Bed B
# 只看计划 / 只跑几个 / 跳过 / 第一个失败就停
... quick_regression.ps1 -Bed B -List
... quick_regression.ps1 -Only smoke,identity
... quick_regression.ps1 -Bed A -Skip rocket -StopOnFail
```

两台同时跑之前：**两台共用 Steam 账号 `jlw463195395`**，同时启动 ONI 会互相冲突；并行时把其中一台的 Steam 切到离线模式（188：`steam_offline.ps1 offline`，跑完 `online`）。还没做的提速：现有的宇宙场景每个都自己生成世界（约 1–1.5 min）；模板存档目前只在三人场景里（§4），其他场景要用需要把"新宇宙"一步改成可读模板，并处理它们对 `auto new:` 结果行的检查。

快速回归的 B 组还没有在任何一台机器上按快速参数完整跑过，上表是估计；第一次两台并行运行后用 `summary.csv` 的分钟数更新这里。

## 4. 三人场景（`scenario_three_players.ps1`，M4）

- 默认：专用服务器、种子 424242、6 母星布局、三个客户端 `client,client2,client3`、跑 3 分钟、火箭、读档重进。`-Clients client` 只用一个客户端（火箭从它的母星飞到起始世界），`-SkipRun` / `-SkipRocket` / `-SkipReload` 跳过阶段，`-Homes 4|5` 用小布局，`-ClientPairs` 额外做客户端之间的逐对象 diff（`entdiff` 把第一个文件当主机：只在第一份里的被搬运物品算"在途"，所以客户端之间只作参考）。
- 认领路径：第一个客户端走选母星界面（`picker select W` + `picker claim`，随机乘员），第二个 `ONI_TOGETHER_AUTO_CLAIM=W`（界面不能打开），第三个在界面打开时 `claim W force`（主机接受后 `HomePickerScreen.OnClaimStateChanged` 关闭界面并把镜头移到母星）。三颗都是新母星（不是起始世界），所以每颗都打印 3 个复制人。
- `-Template auto`：第一次运行把世界生成后立即写出的存档复制到 `<根>\templates\three-<DLL SHA-256 前 16 位>-s<种子>-h<母星数>.sav`；同一构建、同一种子再跑时直接读这个存档（专用服务器读档后起始世界仍然空着），省掉世界生成（188 上 53–90 s）。
- 预计时长：世界生成 1.5 min（模板 0.5 min）+ 三次加入各 1–1.5 min + 每次认领后的暂停 diff 0.5–1 min + 运行 3 min + 火箭 4–6 min（登舱、快进、下船各等最多 `-BoardSeconds`）+ 读档重进 4 min ≈ **20–25 min**。

## 5. 长跑场景（`scenario_soak.ps1`，M2）

- 默认：仓库存档的副本（`save_files\OTSoak\OTSoak.sav`，`warehouse.sav` 不动，结束时核对哈希），专用服务器 3 倍速 2 小时，客户端 `client,client2` 各在线 25 min、离线 5 min，错开半个周期；每 5 min 一组挖掘 + 取消（命令管线），每 10 min 采样，每 30 min 暂停比对和存档。`-Universe` 改为新宇宙（客户端第一次加入时 `ONI_TOGETHER_AUTO_CLAIM=first`，之后要求母星不变）。
- 产物（`<根>\runs\<时间>-soak\`）：`samples.csv`（每次采样每个在线实例一行：游戏时间、速度、暂停、玩家数、网络对象数、工作集、私有字节、句柄、线程、CPU 秒、fps、帧时间 p50/p95/p99/max、收发字节率、RTT、丢包、命令计数、主机的应用 / 重复 / 丢失序号、玩家名单人数、打印舱、`[ERROR]` 数、可用内存、提交余量、磁盘）、`diffs.csv`（每次比对每个在线客户端：时钟差、漂移比例、逐对象 diff、普查、打印舱差异）、`events.csv`（加入 / 离开 / 强杀 / 存档 / 停止及耗时）、`summary.txt`、`console.log`（`Start-Transcript`，SSH 断开后仍有记录）、`sessions\<客户端>-<n>\`（每次会话的 `harness\` 和 `Player.log`）、`saves\`（第一次和最近六次自动存档 + 最后的存档）。
- 提前停止：进程消失（崩溃）、任何 `Player.log` 出现 `[ERROR]`、主机 `status` 两次无响应、D: 剩余低于 `-MinFreeDiskGB`（默认 3 GB；188 只剩 20.7 GB）、提交余量低于 1 GB、加入失败达到 `-MaxJoinFailures`。停止后仍然采样一次、保存所有产物并恢复。
- 汇总检查：跑完全程、每次加入成功、每次存档成功、每次比对逐对象 diff 0、时钟一致、命令无丢失 / 超时 / 未结算、主机无丢失序号和重复、所有客户端都加入过之后玩家名单人数不变、（`-Universe`）打印舱一致、结束时读档后复制人相同且 diff 0；内存、句柄、帧时间和漂移只报告趋势（每小时斜率、首尾三分之一）。
- 预计时长：`-Hours` + 世界生成或读档 1–2 min + 结束时读档重进约 3 min。24 小时：`-Hours 24`，磁盘约 0.5–1 GB（会话日志、netstats JSON、存档副本；没有差异时比对用的 `entities` / `cells` 大文件会删掉，`-KeepDumps` 保留）。长跑期间不要在同一台机器上启动别的场景（`Clear-OniTest` 会结束它）。

## 6. 房主电脑测试床（`E:\oni-test`）

已做（2026-11-30 19:2x–19:4x）：

- 游戏版本一致：`E:\oni-test\shared\OxygenNotIncluded_Data\Managed\Assembly-CSharp.dll`、`OxygenNotIncluded.exe`、`UnityPlayer.dll` 与 `F:\steam\steamapps\common\OxygenNotIncluded` 的 SHA-256 相同（U60-764961，`appmanifest` buildid 26935396）。
- 本机：64 GB 内存（39 GB 空闲）、提交上限 67.8 GB、E: 2 TB 空闲；会话 1、用户 Administrator（桌面会话，`/IT` 计划任务可用）。
- 脚本复制到 `E:\oni-test\scripts\`，`setup_188.ps1 -GameDir F:\steam\steamapps\common\OxygenNotIncluded` 跑过一次（镜像无变化、`boot.config` 无 `single-instance`）。
- `F:\Documents\Klei\OxygenNotIncluded\mods\mods.json`（2026-07-29 最后修改，所有 Mod 都关着，没有开发版条目）原样备份为 `E:\oni-test\mods.json.original`，SHA-256 `84BB2EEDFC597302D9187C2BB77C5BEC582CCF60FCBF65897DFFC80EF82A0DA4`，与现在的文件相同。
- 集成构建 `763cae234c749ab4424e6baf90185cd72e07c92710b12aebb38193a47466df77`（8ka `~/oni-build/mod-output-m4/ONI_Together_dev`，`0.8.1-alpha`、`minimumSupportedBuild: 764025`）暂存在 `E:\oni-test\deploy\763cae23\ONI_Together_dev`。
- `E:\oni-test\host` 有 `warehouse.sav`（1.6 MB，较早的副本）；两个实例都还没有 `player_key.txt`。

**没做：开发版登记、部署和冒烟。** 两个阻碍：

1. 部署要覆盖房主真实资料里的 `F:\Documents\Klei\OxygenNotIncluded\mods\Dev\ONI_Together_dev`（现在是 18:04 部署的 `535f7115…`），`oni_mods.ps1 enable` 和 `discover_188.ps1` 要改真实的 `mods.json`；这一步被本会话的权限审核拒绝了，需要房主本人放行（或自己运行下面的命令）。
2. 两台机器共用 Steam 账号 `jlw463195395`；查询时 188 的 Steam 在线（`WantsOfflineMode 0`，18:49 登录）并且一直在跑回归（19:20–19:40 每次都有 ONI 进程），这时在本机启动 ONI 会与 188 冲突。

房主放行后（188 空闲或其 Steam 离线时）的步骤：

```powershell
Copy-Item F:\Documents\Klei\OxygenNotIncluded\mods\Dev\ONI_Together_dev E:\oni-test\deploy\previous-535f7115\ -Recurse   # 可选：留一份旧构建
powershell -NoProfile -ExecutionPolicy Bypass -File E:\oni-test\scripts\deploy_mod.ps1 -Source E:\oni-test\deploy\763cae23\ONI_Together_dev -Expected 763cae234c749ab4424e6baf90185cd72e07c92710b12aebb38193a47466df77
powershell -NoProfile -ExecutionPolicy Bypass -File E:\oni-test\scripts\discover_188.ps1      # 无测试工具启动一次，让 KMod 登记开发版
powershell -NoProfile -ExecutionPolicy Bypass -File E:\oni-test\scripts\oni_mods.ps1 -Mode restore   # 必须打印 restored identical=True
powershell -NoProfile -ExecutionPolicy Bypass -File E:\oni-test\scripts\scenario_smoke.ps1 -RunSeconds 30
```

`oni_mods.ps1 enable` 在备份里没有开发版条目时会自己补上，所以 `discover_188.ps1` 不是必需的，但第一次在新资料上启动最好照 188 的做法走一遍。每个场景结束都会 `restore`，输出必须是 `restored identical=True`；`save_files` 不会被碰（测试实例的存档在 `E:\oni-test\<实例>\klei\` 下）。

## 7. 验证

- 语法：`[Parser]::ParseFile` 对 `tools/runtime-harness/*.ps1`（23 个文件），Windows PowerShell 5.1.22621 与 PowerShell 7.6.9 都是 0 个错误。脚本全部是 ASCII（5.1 按 ANSI 读无 BOM 文件）。
- `quick_regression.ps1 -List`（只打印计划）在本机跑过，A 组 15 min、B 组 21 min（估计）。
- 三人场景、长跑场景、快速回归、多实例和测试根的改动**都只做过语法检查，没有在任何机器上运行**（188 正被另一组回归占用，本机见 §6）。第一次运行时先跑一遍 `scenario_smoke.ps1`，确认 `$PSScriptRoot` 推出的根和 `oni_task.ps1 -Root` 在 188 上与原来一致。
