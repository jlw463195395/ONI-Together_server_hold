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
| `oni_mods.ps1` | `enable` / `restore` / `show` `mods.json` |
| `oni_task.ps1` / `launch_instance.ps1` | 在桌面会话里启动 `host` 或 `client` 实例 |
| `oni_ctl.ps1` | `Invoke-Oni`（写 `commands.txt`、等 `results.txt`）、`Get-OniJson` |
| `scenario_smoke.ps1` | 加入 → 3 倍速运行 → 暂停稳定 → 对比时钟和实体清单 → 退出 → 恢复 `mods.json` |

路径按测试机 188 写死（游戏在 `D:\steam\steamapps\common\OxygenNotIncluded`，测试副本在 `D:\oni-test`），换机器时修改脚本顶部的变量。

```bash
H=Administrator@<test-host>
scp tools/runtime-harness/*.ps1 "$H:D:/oni-test/scripts/"
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\setup_188.ps1'
# 8ka 构建产物 mod-output/ONI_Together_dev -> Documents/Klei/OxygenNotIncluded/mods/Dev/
# 测试存档 -> D:/oni-test/host/klei/OxygenNotIncluded/save_files/warehouse/warehouse.sav
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\discover_188.ps1'   # 只需首次
ssh $H 'powershell -NoProfile -ExecutionPolicy Bypass -File D:\oni-test\scripts\scenario_smoke.ps1 -RunSeconds 45'
```

注意：

- 每次启动前要清空 `harness\` 目录（`scenario_smoke.ps1` 会做），否则 `commands.txt` 里旧的 `quit` 会在新进程启动时被重放。
- 远端默认 shell 是 PowerShell：不要在 SSH 命令里再套一层 `powershell -Command "..."`，变量会被外层展开；一律上传脚本后用 `-File` 运行。
- 测试机的 Steam 账号如果同时在别的电脑上玩 ONI，会互相冲突。
- `speed` 的取值是 0 / 1 / 2（2 = 3 倍速）；主机开服后的暂停是叠加计数的，可能需要多次 `unpause`。
