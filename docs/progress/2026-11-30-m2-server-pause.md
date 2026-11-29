# M2 切片：服务器暂停策略（2026-11-30）

计划：`docs/plans/2026-11-30-server-mode-shared-universe.md` §1.3、§1.5、§3（M2 行的"无人在线自动暂停；暂停计数清零"）。

## 1. 根因（188 / 本机实测 + 8ka 只读反编译 U60-764961，未存盘）

- `SpeedControlScreen` 用私有字段 `pauseCount` 计数：`Pause()` 加一（只有 0→1 时真正暂停），`Unpause()` 减一到 0 为止（减到 0 时调用 `SetSpeed(speed)` 再恢复），`TogglePause()` 按 `IsPaused` 选其中一个，所以一次切换只去掉一层暂停。
- `Game.OnSpawn` 在每次读档后 `Pause()` 一次（读档暂停）。
- Mod 自己在开服（`StartRawServer`、Steam `StartSteamServer`）、收到存档请求（`SaveFileRequestPacket`）、Hard Sync（`GameServerHardSync`）时各 `Pause()` 一次，从不 `Unpause()`（`AllClientsReadyPacket.cs:39` 的恢复被上游 `8f702120 Disabled auto unpausing` 注释掉了）。
- 188 基线因此是：读档 + 开服 + 存档请求 = 3 层；测试脚本先发的 `speed 2` 经 `SetSpeed_Postfix → GameSpeedSyncer.ApplyAndBroadcast → TogglePause` 去掉一层，剩下两层要两次 `unpause`。
- 客户端同理：`RpcApplySpeed` 也用 `TogglePause`，多层暂停时要等下一次 2 s 强制广播才继续减。

## 2. 设计决定

1. **纯逻辑 `Shared/ServerMode/PauseHold.cs`**（无 Unity/ONI 类型，核心测试覆盖）。Mod 的暂停原因 `Starting` / `Joining` / `HardSync` / `Empty` 共用一层暂停：第一个原因出现时 `Pause` 一次，最后一个原因清除时交还一次。
   - `Acquire` 是事件：玩家在上一个原因期间手动恢复后，新的加入或 Hard Sync 会再暂停一次。
   - `Set(Empty, …)` 是条件：只在"空服"开始或结束时动作，玩家手动恢复空服后不会被立刻再暂停。
   - 最后一个原因清除时：期间玩家主动暂停过 → `Unpause` 一次（保留玩家的暂停）；否则 `Resume`（一直减到运行，把读档暂停这类残留一起清掉）；`ResumeWhenAllReady=false` → 不恢复，留下一层普通暂停，按一次就能继续。
   - 玩家的切换：暂停 → 记为 `PlayerPaused`；想恢复但切换后仍在暂停 → `Resume`，一次按键必定恢复，并且覆盖 hold。
2. **适配层 `ONI_Together/ServerMode/MultiplayerPauseHold.cs`**（新目录，少改上游热点文件）：只在主机上持有状态；按 `SpeedControlScreen` 实例识别新世界并重置；`Unpause` 到 0 由现有 `SetSpeed_Postfix` 广播。
   - Harmony：`TogglePause` 前缀记下切换前状态，后缀（`Priority.First`，先于上游广播补丁）调用 `OnToggled`；`Unpause` 后缀在计数到 0 时 `OnRunning`（hold 和玩家的暂停都没了）。切换规则对客户端也生效（无状态版 `ResolveToggle`），客户端收到 Normal 时一次恢复。单机（不在会话中）完全不介入。
   - `Pause` 前缀/后缀（`2a7fe43a`，见 §4 冒烟）：主机上计数 0→1 时立即 `GameSpeedSyncer.RequestSetSpeed(Paused)` 广播（`GameSpeedSyncer` 自己在应用状态时跳过）。原来只有切换和 `SetSpeed` 立即广播，hold、ESC 菜单、ONI 剧情这类直接 `Pause()` 要等 2 s 强制广播，3 倍速下客户端最多多跑 6 s 游戏时间。客户端自己的本地暂停不上报。
   - 读 `pauseCount` 用 `AccessTools.FieldRefAccess`，读不到时返回 -1（只用于日志、`status` 和会话结束时的判断）。
3. **调用点**：开服两处 → `OnServerStarted()`（重置后 `Acquire(Starting)`，启用时再 `Set(Empty)`）；`SaveFileRequestPacket` → `Acquire(Joining)`；`PerformHardSync` → `Acquire(HardSync)`；`AllClientsReadyPacket.ProcessAllReady`（原注释处）→ `OnAllClientsReady()`：有远端玩家且 `IsEveryoneReady()` → 释放全部原因；没人了（`RefreshReadyState` 的"只剩主机"分支）→ 先 `Set(Empty)`（启用时），再释放 `Joining|HardSync`，`Starting` 保留到第一次有人就绪；`NetworkConfig.Stop()` → `OnSessionEnded()`（hold 仍持有且计数 > 1 时交还一次，然后清空）。
4. **配置**（`Configuration.cs` → `Host.Server`，只加 JSON 字段，不加选项界面，避免改 `STRINGS` 热点文件）：
   - `ResumeWhenAllReady`，默认 `true`：只在主机上交还 Mod 自己的暂停，恢复到加入前的状态，从不取消玩家的暂停；上游关掉自动恢复是因为旧代码在客户端也 `Unpause`，客户端先跑起来，这个原因已不存在。设为 `false` 回到上游行为（加入后保持暂停），但只需按一次。
   - `PauseWhileEmpty`，默认 `false`：服务器用，无人连接时暂停。
   - 环境变量 `ONI_TOGETHER_SERVER=1` 强制两者开启（`launch_instance.ps1 -Server`）。
5. **未改**：上游选项 `PauseSimOnPlayerDisconnect`（`Utils.PauseSimOnPlayerLeft` 走 `TogglePause`，会被记成玩家暂停，hold 不会替它恢复，符合"有人离开就停下等人手动继续"的原意）。
6. **TestHarness**：`status` 增加 `pauses= hold= holdOwned= playerPaused= resumeReady= emptyPause=`；新命令 `toggle`（等同空格）。`pause` / `unpause` 仍是原始计数操作。

## 3. 改动文件

- 新增：`Shared/ServerMode/PauseHold.cs`、`ONI_Together/ServerMode/MultiplayerPauseHold.cs`、`tools/runtime-harness/scenario_pause.ps1`、`tools/runtime-harness/deploy_mod.ps1`。
- 上游文件（每处 1–5 行）：`NetworkConfig.cs`、`SaveFileRequestPacket.cs`、`GameServerHardSync.cs`、`AllClientsReadyPacket.cs`、`Configuration.cs`、`TestHarness.cs`、`SaveHelper.cs`（见 §5，创意工坊安装后自动重启）。
- 测试：`tests/ONI_Together.Core.Tests/Program.cs`（15 个新用例，带一个按 ONI 语义实现的假暂停计数器）、`.csproj` 链接 `PauseHold.cs`。
- 脚本：`launch_instance.ps1` / `oni_task.ps1`（`-Server`）、`oni_ctl.ps1`（`Clear-OniTest`、`Start-OniInstance`、`Assert-OniSingle`、`Wait-OniReady`、`Stop-OniTest`、`Stop-OniProcesses`）、`scenario_smoke.ps1`（同样的护栏，先看状态再数 `unpause`）、`discover_188.ps1`（也结束 `Restarter`）、`oni_mods.ps1`（协调者修复：只开开发版、补回缺失的开发版条目）、`README.md`。
- 提交：`699a0ed4`（hold）→ `5c0f0863`（安装重启修复 + 脚本）→ `2a7fe43a`（主机暂停立即广播）→ 文档与护栏脚本。

## 4. 验证

### 8ka（`699a0ed4`）

```text
head=699a0ed4 feat(server): one multiplayer pause hold instead of stacked pauses
warnings=530            # grep -c 的原始行数，同一警告出现两次；去重后 265，与基线一致，改动文件里没有新警告
BUILD_EXIT=0
410f1395d0169333c9346326db93b158ff0304b54bfed502aa257254473fd19a  /home/jlw/oni-build/mod-output/ONI_Together_dev/ONI_Together.dll
minimumSupportedBuild: 764025 / version: 0.8.1-alpha / APIVersion: 2
RESULT 35 passed, 0 failed
TESTS_EXIT=0
```

命令：`git bundle create m2-pause-1.bundle ba169957..liweijin` → `scp` 到 `8ka:/tmp/` → `bash /tmp/oni_build_test_8ka.sh /tmp/m2-pause-1.bundle`。

### 8ka（`5c0f0863`，加了 Mod 安装重启修复）

```text
head=5c0f0863 fix(mods): restart after a Workshop install only during a host mod sync
warnings=530 (去重 265)   BUILD_EXIT=0
945267f2194aabf9f4f932ae4f22c15c4d7db64039326f2c431f0a4f3a6656cb  ONI_Together.dll
RESULT 35 passed, 0 failed   TESTS_EXIT=0
```

### 8ka（`2a7fe43a`，主机暂停立即广播）

```text
head=2a7fe43a fix(sync): broadcast every host pause at once, not only toggles
warnings=530 (去重 265)   BUILD_EXIT=0
1e99946c76bc9cf4669f6247c5973613dd24041bbe211fce9c0afea864039ed8  ONI_Together.dll
RESULT 35 passed, 0 failed   TESTS_EXIT=0
```

### 188

部署：8ka → `data/oni-together/runtime/mod/` → 188 `D:\oni-test\deploy\<commit>\` → `deploy_mod.ps1 -Expected <sha256>`；`699a0ed4`（`410f1395…19a`）、`5c0f0863`（`945267f2…56cb`）、`2a7fe43a`（`1e99946c…9ed8`）的哈希都一致。前三次运行因测试环境问题中止（见 §5），下面是 `5c0f0863` 加护栏脚本后的结果。

服务器模式（`scenario_pause.ps1 -Server -RunSeconds 20`，主机 `ONI_TOGETHER_SERVER=1`）：**11/11 PASS，`RESULT failures=0 aborted=False`，`restored identical=True`**

```text
HOST READY after 15s: … inSession=True … paused=True pauses=2 hold=Starting+Empty holdOwned=True
CLIENT READY after 19s
PASS host resumes after the join without an unpause :: +0.8s paused=False pauses=0 hold=None
PASS client runs after the join :: +0.4s paused=False pauses=0
PASS one host toggle pauses :: paused=True pauses=1 playerPaused=True   （客户端 +0.4s 跟随）
PASS one host toggle resumes :: paused=False pauses=0                   （客户端 +0.8s 跟随）
PASS one client toggle pauses the host :: +0.4s host paused=True pauses=1 playerPaused=True
PASS one client toggle resumes the host :: +0.4s host paused=False pauses=0
CLOCK host=22635.6 client=22636.0 paused host=True client=True          （基线：客户端领先 4.9 s）
CENSUS ids host=4169 client=4151                                        （基线 −21；实体分叉不在本切片范围）
PASS host pauses once the last client left :: paused=True pauses=1 hold=Empty holdOwned=True（客户端退出后 0 s 内）
```

主机日志（`[PauseHold]`）：`server started: Pause (pauses 1 -> 2, reasons=Starting)` → `all players ready: Resume (pauses 2 -> 0, reasons=None)` → 3 次 `player paused (pauses=1)` → `server empty: Pause (pauses 0 -> 1, reasons=Empty)`。两边日志都没有 `Restarting` 或 `safe mode`。

默认配置（listen server，`scenario_pause.ps1 -RunSeconds 20`，不设环境变量）：**11/11 PASS，`RESULT failures=0 aborted=False`，`restored identical=True`**

```text
HOST READY after 15s: … paused=True pauses=2 hold=Starting holdOwned=True … emptyPause=False
CLIENT READY after 19s
PASS host resumes after the join without an unpause :: +0.4s paused=False pauses=0 hold=None
PASS 主机 / 客户端各一次 toggle 暂停和恢复（4 项，均 +0.4s 内跟随）
CLOCK host=22635.9 client=22636.1
CENSUS ids host=4166 client=4151
PASS listen host keeps running after the client left :: paused=False pauses=0 hold=None
```

冒烟（`scenario_smoke.ps1 -RunSeconds 45`，`5c0f0863`）：`HOST AFTER JOIN … paused=False pauses=0 hold=None`，**`UNPAUSE commands needed: 0`**（基线 2），`RESULT aborted=False`；但 `CLOCK host=22742.9 client=22748.7`，客户端领先 5.8 s，而暂停场景只差 0.2–0.4 s。区别在于冒烟用原始 `pause`（直接 `Pause()`），主机暂停要等 2 s 强制广播才到客户端，3 倍速下客户端多跑约 6 s；基线里"客户端时钟领先 5–9 s"大部分就是这个。`2a7fe43a` 让主机上每次暂停都立即广播（见 §2.2）。

`2a7fe43a` 复测（最终构建）：

```text
scenario_pause.ps1 -Server：11/11 PASS，RESULT failures=0 aborted=False，restored identical=True
  HOST READY after 15s … pauses=2 hold=Starting+Empty；加入后 +0.4s paused=False pauses=0
  CLOCK host=22634.4 client=22634.7；CENSUS ids host=4170 client=4153；客户端退出后 0 s：paused=True pauses=1 hold=Empty
scenario_smoke.ps1 -RunSeconds 45：RESULT aborted=False，restored identical=True
  UNPAUSE commands needed: 0
  CLOCK host=22742.6 client=22742.6 paused host=True client=True   （5c0f0863：领先 5.8 s；基线：4.9 s）
  CENSUS ids host=4171 client=4143（DIFF 前几名：InsulationTile −9、ZincOre −7、SiltStone −5，与基线同类，留给 M3/M5）
```

每轮结束后 188 上没有 ONI、`Restarter.exe` 或场景脚本进程，`mods.json` 与备份逐字节一致（`state_188.ps1`）。

## 5. 踩坑

- 8ka 工作区停在 `ba169957`（没有 `053b7801`），bundle 要从 `ba169957` 起算，否则 `git fetch` 报缺少前置提交。
- 188 第一次运行无效：`mods.json.original` 早于 discover，`restore` 会删掉开发版条目，`enable` 只改已有条目 → 开机时 KMod 把开发版当成新 Mod 注册并禁用（`enabled=false`、`dlc=[]`），harness 不启动，游戏停在主菜单的 Mod 对话框。协调者已修 `oni_mods.ps1`；场景脚本加了 90 s 快速中止。
- 188 第二次运行无效：两个主机进程同时启动，后一个绑定 8090 失败（`Bind exception`）。原因是上游 Bug：`SaveHelper.Manager_Install_Patch`（`KMod.Manager.Install` 后缀）在没有任何 Mod 同步等待时，每装一个创意工坊 Mod 就 `App.instance.Restart()` 一次。188 的 `mods.json` 每次恢复成 7 月的备份，开机时"ONI Together"创意工坊版和 Better Info Cards 都会重装 → 一次启动调用两次 Restart → 两个 `Restarter.exe` → 两个新实例（环境变量照样继承，都会自动开服）。修复 `5c0f0863`：只对主机同步正在等待的 Mod 生效。对普通玩家也有用：创意工坊更新 Mod 后游戏不会再自己重启。
  - 日志证据：`Installing mod: … / Successfully installed.` 之后 4 ms 就是 `Restarting`，正好是这个 `Install` 后缀；装上 `5c0f0863` 后客户端照样重装了 Better Info Cards，但不再重启。协调者另把测试期间的其他 Mod 全部关掉（包括会更新创意工坊 Mod 的 Mod Updater），两者互补。
- 第三次运行：主机单实例、暂停策略正常；客户端在主机开机之后启动，读到主机改写过的 `mods.json`（`mod_load_in_progress`）进入 Mod 安全模式，开发版没加载。现在每次启动前都重新 `enable`（`Start-OniInstance`）。
- 强制结束游戏时要先结束 `Restarter.exe`，否则它在父进程退出后又拉起新实例（第二次中止后出现了 3 个残留主机和 6 个 `Restarter`）；`Stop-OniProcesses` 已处理。场景开头 `Clear-OniTest` 清掉残留实例和别的场景脚本，运行中 `Assert-OniSingle` 发现同一路径有第二个进程就中止。
- SSH 断开后远端的场景脚本仍在运行，必须 `Stop-Process`，否则会往下一轮的 `commands.txt` 写旧命令。
- 188 的 SSH 默认 shell 是 PowerShell 7（报错带颜色），场景脚本用 Windows PowerShell 5.1 跑；带引号的命令一律写成脚本再 `-File` 运行。
- 测试版 `TestHarness` 的 `speed N` 在联机时会恢复运行（上游 `ApplyAndBroadcast` 的语义），检查自动恢复时要在发 `speed` 之前看状态。

## 6. 下一步

- 未实测：Steam 大厅路径（`StartSteamServer`、大厅成员离开 → `Empty`）、Hard Sync（`Acquire(HardSync)` 到全员就绪）、多个客户端交错加入、加入中途断线（`OnAllClientsReady` 的"没人了"分支只在最后一人退出时跑过）。下一轮可在 `scenario_pause.ps1` 里加 `hardsync` 和第二个客户端。
- 实体清单仍有 −17～−28 的差异（保温砖、锌矿、粉砂岩等），时钟已对齐，说明剩下的是事件丢失而不是时间差，归 M3（命令/对账）和 M5（局部重同步）。
- 待做（M2 其余项）：服务器启动配置、自动加载/新建、无本地玩家、定时存档与备份、加入时不长时间冻结全服。
- 可选：把 `ResumeWhenAllReady` / `PauseWhileEmpty` 加进 PLib 选项界面（需要 `STRINGS` 条目）。
- 可选：只允许已就绪的客户端改速度（加入中的客户端若因本地 `SetSpeed` 发出速度命令，会覆盖 hold；本轮 188 日志里没有出现）。
- 测试环境：188 的 `mods.json.original` 早于开发版注册，每次 `restore` 后创意工坊 Mod 都会在下次开机重装；现在有 `enable` 的补救和本次的重启修复，但若要彻底消除，可以在 owner 同意后换一份包含开发版条目的备份。
