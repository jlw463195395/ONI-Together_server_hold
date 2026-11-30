# 复制人死亡同步修复（hotfix/friends-1，协议 14）

## 1. 根因
- 在 ONI（U60-764961）反编译 `DeathMonitor` 中，`Instance.Kill(Death)` 只设置参数 `sm.death.Set(death, smi)`，触发 `alive → dying_duplicant` 并在其上挂载 `DieChore`。只有当 `DieChore` 完成并进入 `die` 状态再进入 `dead` 时，才会排队 `DeathMessage`、触发 `GameHashes.Died`、调用 `ApplyDeath()`、挂上 `GameTags.Dead` / `GameTags.Corpse`，并通过 `MinionIdentity.OnDied` 将复制人移出 `Components.LiveMinionIdentities`。
- 客户端在 `MinionMultiplayerInitializer.InitializeClient` 禁用了 `ChoreDriver`、`ChoreConsumer`、`MinionBrain` 与 `Sensors`，因此客户端上的 `DieChore` 永远不会运行。
- 原有代码中没有任何复制人死亡同步逻辑，且 `EntityReconciler` 会显式跳过 `MinionIdentity`，导致主机上的复制人死亡后客户端仍显示为存活（不会干活的“假活人”）。

## 2. 设计与实现
- **包与协议**：新增 `ONI_Together/Networking/Packets/DuplicantActions/DuplicantDeathPacket.cs`（由 `AutoRegisterPackets` 自动注册），携带 `NetIds` 与 `DeathIds` 列表，反序列化时校验条数在 `0..4096` 范围内。`ProtocolCompatibility.CurrentProtocolVersion` 升至 **`14`**。
- **主机即时广播与周期名单补发**：新增 `ONI_Together/Networking/Synchronization/DuplicantDeathSync.cs`，在 `DeathMonitor.Instance.ApplyDeath` 的 Postfix 中向所有客户端可靠广播单条 `DuplicantDeathPacket`（`Sent++`）；同时在 `EntityReconcilerPatches.GameSpawned` 启动 `DuplicantDeathSync.EnsureRunner()`，有玩家在线且在局内时每 30 秒遍历 `Components.MinionIdentities.Items` 中带 `GameTags.Dead` 的复制人补发全量名单（`RosterSent++`），防止偶发丢包或后续加入的竞态。
- **客户端应用与防本地误杀**：
  - 客户端收到 `DuplicantDeathPacket` 后，按 NetId 查找 `MinionIdentity`，若存在且 `!smi.IsDead()`，则以 `silenceEvents: true` 调用 `smi.sm.death.Set(death, smi, true)`，再直接 `smi.GoTo(smi.sm.die)`（`Applied++`）。由此本地完整触发原版 `DeathMessage`、声音、`GameHashes.Died`、`ApplyDeath()`、`GameTags.Dead` / `GameTags.Corpse`、移出 `LiveMinionIdentities` 以及尸体循环动画，无需运行 `DieChore`；若已死则计数 `Skipped++` 幂等跳过。
  - 在 `DeathMonitor.Instance.Kill` 的 Prefix 中，当客户端处于会话且对象为复制人时直接拦截并返回 `false`（`Blocked++`），确保死亡只由主机权威决定。
- **调试与测试命令**：`TestHarness.cs` 为 `dupes` 每条记录新增 `dead`、`dying`、`live` 字段（保持 JSON 数组结构不变），并新增 `kill NETID|NAME [DEATH_ID]` 与 `deaths` 命令。新增测试场景 `tools/runtime-harness/scenario_death.ps1`（执行前备份并在结束时自动恢复 `warehouse.sav` 与 `mods.json`）。

## 3. 验证结果（提交 `b60e1631`、`27480837`）
- **8ka 构建与核心测试**（`~/oni-build/Oxygen_Not_Included_Together`）：
  - `BUILD_EXIT=0`，0 error，去重警告 `265`（改动文件 0 警告）；
  - 核心测试：`RESULT 210 passed, 0 failed`（`TESTS_EXIT=0`）；
  - `ONI_Together.dll` SHA-256：`849ca39064c4f799f5c664e503c7aa92945359c55737fadf979908d51f692106`（`minimumSupportedBuild: 764025`）。
- **188 双实例运行时验证**（Steam 保持离线模式）：
  - `scenario_death.ps1`：全部 PASS（`RESULT failures=0 aborted=False`），产物目录 `D:\oni-test\runs\20261130-222844-death`：
    - 初始 `live` 数量 host=8、client=8，NetId 集合一致；
    - 客户端执行 `kill` 被拦截（`blocked=1`，主客均维持 `live=True`、`dead=False`）；
    - 主机 `kill` 后 `+2.0s` 死亡（`dead=True live=False`），客户端 `+0.4s` 同步死亡（`applied=1`），双方在世数量同步降至 7；
    - 客户端重启重连后仍见目标死亡且双方 `live=7`；
    - 等待 >35s 后主机 `roster=3`（`sent=1 roster=3`）、客户端 `skipped=2` 无报错；
    - `warehouse.sav` 与 `mods.json` 均已逐字节恢复（`save restored identical=True`、`restored identical=True`），主客 `Player.log` `[ERROR]` 均为 0。
  - `scenario_smoke.ps1 -RunSeconds 45`：`ENTDIFF divergent=0`（`internal=12`），`RESULT failures=0 aborted=False`，主客 `[ERROR]`=0，`restored identical=True`。
  - `scenario_pause.ps1 -Server`：全部 PASS，`RESULT failures=0 aborted=False`，主客 `[ERROR]`=0，`restored identical=True`。

## 4. 已知限制
- 尸体被搬运或埋入墓碑时，客户端走的是既有的拾取与存储同步路径（`GraveStateSyncer` / `StorageItemPacket`），本次未做专项搬运与埋葬实测；
- DGSM 运行时编辑与沙盒破坏/删除复制人不在本次修复范围内；
- 目前仅合在 `hotfix/friends-1`，后续需合入 `liweijin`、`integration/20261130b` 及 `m6/*` 分支（下一次合并时协议号取最大号 + 1）。
