# M3 切片 1：实体分叉（2026-11-30）

计划：`docs/plans/2026-11-30-server-mode-shared-universe.md` §1.1（同步路径）、§1.5（实机基线）、§3（M3 行："建成和掉落事件的对账"，"§1.5 的实体差异归零"）。上一切片：`docs/progress/2026-11-30-m2-server-pause.md`（时钟已对齐，剩下的差异是事件丢失）。

## 0. 起点

- 冒烟（`scenario_smoke.ps1 -RunSeconds 45`，`2a7fe43a`）：`CENSUS ids host=4171 client=4143`，差异前几名 InsulationTile −9、ZincOre −7、SiltStone −5、Coquina −3、SaltySticksFood −1、Mucus −2、SaltWater/DirtyWater/Water −1。
- census 只数 `NetworkIdentityRegistry` 里的条目，看不出"对象没了"和"对象还在但注册表丢了它"的区别，也看不出来源。

## 1. 诊断工具（`410f62b0`、`f01d939b`）

- `TestHarness` 新命令 `entities NAME`：遍历场景里所有带 `NetworkIdentity` 的对象（含未注册、含仓储里的非激活对象，排除没有 NetId 也没 spawn 的预制体模板），每个对象记 NetId、实例 id、预制体、格子、世界、类别（building / construction / item / stored / carried / plant / creature / minion / dig / other）、是否被注册表解析到自己、质量、温度、所在仓储的 NetId 和预制体、建筑朝向和材料；同时导出本实例的实体日志和各类包的发送/丢弃计数，写到 `harness\entities_NAME.json`。
- 实体日志（`DebugTools/EntityJournal.cs`，只在 `ONI_TOGETHER_TEST_DIR` 下由 `TestHarness.Init` 手动打补丁，普通玩家不运行）：
  - S：主机 `PacketSender.SendToAll` 发出的生命周期包（生成、建成、拆除、拾取、入库、搬运、挖掘、掉落）；
  - R：本实例派发的生命周期包（给所有包的 `OnDispatched` 打前缀，嵌套的批量包和转发包也能看到）；
  - X：`PacketHandler.HandleIncoming` 因 `readyToProcess=false` 或"还没有世界"丢掉的包（批量包拆开记）；
  - A / O / C / D：世界加载完成后 `NetworkIdentity` 注册、NetId 被覆盖、注册时 NetId 已被别的对象占用、清理，带当时正在派发的包名；A 另记一段调用栈。
- `entdiff HOST_JSON CLIENT_JSON NAME [DETAIL]`：纯逻辑在 `Shared/Diagnostics/`（核心测试 10 个），先按 NetId 配对，再按"预制体 + 位置（仓储或格子）"配对（id 不同），再把同一格的建筑/工地配对（主机已建成、客户端还是工地），剩下的是单边对象；每条差异按两边日志给出可能来源（"主机发了、客户端没派发"、"客户端被某包删掉"、"主机生成但没发包"、"客户端本地生成"、"注册表条目被另一个对象释放"……）。报告写到 `harness\entdiff_NAME.txt`，按预制体汇总，后面是逐条明细。
- `scenario_smoke.ps1` 在 census 之后导出两边、做 per-entity diff 并打印报告；结束后把两边的 `harness\` 和 `Player.log` 复制到 `D:\oni-test\runs\<时间>\`。

## 2. 各路径的发现（188 实测，日志证据见 `D:\oni-test\runs\<时间>\`，控制机副本在 `data/oni-together/runs/`）

第一次可用的导出（`f01d939b`，`runs\20261130-035342`）：`ENTDIFF divergent=30`，注册表两边都是 `unregistered=0`，也就是说 census 的差异都是"对象真的没了/多了"，不是注册表丢条目。`b44c6f3c` 加上"谁要求销毁"（K）和"谁写了瓷砖格"（T）之后（`runs\20261130-041022`，divergent=34），每一条都能落到具体调用链：

1. **瓷砖被客户端自己拆掉（InsulationTile 9/9）**：主机替换瓷砖时（`Constructable.OnCompleteWork` → 旧砖 `SimCellOccupier.DestroySelf` → 格子 Vacuum → 回调里 `FinishConstruction`），格子有几帧是空的；`WorldStateSyncer` 的扫描在这期间把 Vacuum 发出去。客户端此时已经按 `BuildCompletePacket` 建好新砖，`WorldUpdatePacket` 只挡"固体元素覆盖瓷砖"，不挡非固体，于是 `ModifyCell Vacuum` 写进新砖的格子，`SimCellOccupier.OnSolidElementChanged` 看到格子不再是固体就 `KDestroyGameObject` 自己。日志：`9x tile cell overwritten on client (InsulationTile ModifyCell Vacuum in WorldUpdatePacket), then removed: by TracesExtesions.DeleteObject<Util.KDestroyGameObject<SimCellOccupier.OnSolidElementChanged`。下一轮主机再发 Coquina 时客户端已经没有瓷砖，就成了一块天然岩石。
2. **瓷砖上的东西掉下去并在下面合并（SiltStone 5、ZincOre 2、Mucus 2、Sand 1；moved=64～75 里的非生物几乎都是这一类）**：拆旧砖掉出的材料落在 134 行（新砖上面），客户端因为第 1 条砖没了，物品掉到 129～132 行，再被 `Pickupable.OnCellChange → TryAbsorb → Absorb` 并进下面的堆（客户端本地合并，主机不合并）。
3. **挖掘掉落被埋（Corallium 等）**：主机在 `WorldDamage.OnDigComplete` 回调里先发掉落（`WorldDamageSpawnResourcePacket`，下一帧 `Pickupable.OnSpawn` 再发一次 `SpawnPrefabPacket`），`Diggable.OnStopWork` 才发 `DigCompletePacket`。客户端在格子还是固体时生成掉落 → `Pickupable.HandleSolidCell` 标记为被埋 → `EntombedItemManager.Sim33ms` 把质量加回格子并销毁对象。日志：`removed on client: by TracesExtesions.DeleteObject<Util.KDestroyGameObject<EntombedItemManager.Sim33ms`。是否丢失取决于客户端 Sim 先处理挖掘还是先跑 `Sim33ms`，所以每轮只丢一部分。
4. **在仓储里诞生的物品从不通告（Coquina 200 kg 等）**：复制人拿走一部分时拆分出的新堆、`storeProduced` 的制造品，在 `Pickupable.OnSpawn`（下一帧的 `Start`）时已经在仓储里，`PickupableOnSpawnPatch` 跳过；之后复制人把它放到地上（`Storage.Drop` → `MakeWorldActive`）也没有任何包，客户端永远不知道。客户端已知的物品被整堆拿走后，客户端那一份留在原地（主机只发搬运视觉包）。
5. **冰箱等同步仓储的重建（SaltySticksFood、MusselTongue）**：`StorageSyncer` → `BuildingUtils.RebuildFromBlob` 用 `Store(go, hide_popups: true, block_events: true)`，`block_events` 同时跳过了物品自己的 `OnStore`，`pickupable.storage` 一直是 null：重建出来的食物在客户端是"地上的散物"，躺在冰箱格子里，还会互相合并（客户端 24.3 kg 一堆，主机 16 + 2.7 kg 两份在冰箱里）。
6. **客户端本地模拟生成物品（RotPile、ToxicSand、WoodLog、ColdWheatSeed，修完 1～5 后剩下的大头）**：`Rottable` 的 Spoiled 状态由主机同步过来，客户端进入该状态时自己 `Scenario.SpawnPrefab("RotPile")`；`RotPile.ConvertToElement` 在客户端把烂堆变成污染土；作物状态机在客户端调用 `Crop.SpawnConfiguredFruit`。主机同样生成并通告，客户端于是多一份。
7. **按设计不复制的内部仓储（internal）**：碎石机的原料、液泵/除盐器/洗手池的缓冲、小动物胃里的气体、工地里的材料，只在主机上；客户端收到 `StorageItemPacket` 时直接销毁物品。导出里单独计为 `internal`，不算世界分叉（见 §6）。
8. 已排除：`PacketHandler.readyToProcess=false` 和"还没有世界"丢包——整轮只丢了 1～8 个 `PlayerCursorPacket` / `DuplicantStatePacket` / `DiggingStatePacket`，没有一个生命周期包；可靠包在 LiteNetLib 上是 `ReliableOrdered`；`BuildCompletePacket` 在客户端没有失败（census 里的建成全部"Finalized"），问题都在之后。

## 3. 修复

- `d2b4fbc2`：
  - `WorldUpdatePacket`：格子里有已建成的实心瓷砖（`SimCellOccupier.doReplaceElement`）时不再写入任何元素；瓷砖是否存在由建成/拆除包决定（第 1、2 条）。
  - `DeferredDrops`（`Networking/Synchronization/`，纯逻辑 `Shared/Sync/CellGatedQueue.cs`）：客户端收到的元素掉落（`WorldDamageSpawnResourcePacket`、带元素数据的 `SpawnPrefabPacket`）如果目标格在本地仍是固体，就排队到格子打开再派发；最多 512 条，3 s 后仍是固体就放到上方第一个空格（第 3 条）。
  - `ItemAnnouncementPatches.cs`（新文件）：主机在 `Storage.MakeWorldActive`（所有掉落路径的终点）后通告该物品；`Pickupable.Absorb` 后通告吸收方的新质量；客户端不再自己合并地上的散物（`TryAbsorb` 前缀，两边都不在仓储里时）；客户端收到已知散物的 `SpawnPrefabPacket` 时按包里的位置和质量更新（第 2、4 条）。
  - `BuildingUtils.RebuildFromBlob`：`Store` 之后补调物品的 `OnStore(storage)`（第 5 条）。
- `b7a2ffdd`：
  - 客户端不再执行 `Crop.SpawnConfiguredFruit` / `Crop.SpawnSomeFruit` / `RotPile.ConvertToElement`，本地 `Scenario.SpawnPrefab("RotPile")` 的结果在本帧末销毁；主机在部分拿取（`Pickupable.Take` 后剩余 > 0）后通告剩下那堆的质量（第 6 条及质量漂移）。
  - 有界对账 `EntityReconciler`（见 §4）。协议版本 2 → 3（新增 3 个包，已知散物的再通告语义变了）。

- `7ecd1204`：`WorldDamageSpawnResourcePacket` 遇到客户端已有的 NetId 不再生成（对账在掉落排队期间重建了它，迟到的掉落又生成一个并抢走 NetId）；`StorageSyncer` 在只有质量变化时也重发（部分拿取不触发仓储事件，客户端冰箱 24.3 kg、主机 18.7 kg）。
- `e3ddb079`：`BuildCompletePacket` 只删除建筑和工地，不再删除占着该层的植物；图层查不到的工地按格子和 def 找出来删掉。这就是 M2 基线里"主机已建成、客户端还是 `LadderUnderConstruction`"：SeaLettuce 长进梯子所在格，客户端删了植物、留下工地（日志：`removed on client: in BuildCompletePacket` + `removal dispatched on client (BuildCompletePacket), object kept`）。

## 4. 有界对账（`b7a2ffdd`，`Networking/Synchronization/EntityReconciler*.cs`，纯逻辑 `Shared/Sync/EntityDigest.cs`）

- 主机每 2 s（不受暂停影响）发一份 48 个区块（16×16 格）的摘要：已建成建筑（锚点格、预制体、朝向、层）和地上散物（NetId、预制体、格子、约 19 % 一档的质量）各算一个与顺序无关的 64 位和。最近有变化、且已静止 2 s 的区块优先，预算的 1/4 始终按顺序扫全图（本存档 874 块，约 2 分半一轮），所以只在客户端发生的变化也能发现。
- 客户端算同样的摘要，不一致的区块请求一次状态：每份摘要最多 4 块，每块 10 s 冷却。主机回该区块的建筑（材料、朝向、温度、外观、连接）和散物（NetId、元素或预制体、位置、质量、温度、病菌）。客户端：缺的建筑走 `BuildCompletePacket` 的路径按主机数据建（不是 `BuildingSyncer` 的默认材料/朝向/293.15 K），多的删掉；缺的散物按主机 NetId 生成，已有的按主机位置和质量更新，多的删掉。
- 不管：工地、仓储里的物品、生物、复制人、火箭舱内世界（`IsModuleInterior`）、`RocketModuleCluster`。
- `TestHarness` 的 `recon` 命令打印计数（`d主机发/客户端查-mm不一致-req请求-st发/收-built-removed-spawned-moved`），`recon off` 关掉主机侧对账，`scenario_smoke.ps1 -NoReconcile` 用它测"只靠事件"的分叉。
- 实测（`e3ddb079` 两轮）：客户端查了 36～37 份摘要，17～21 块不一致，请求 9～12 次，修补 built 3～4、removed 2、spawned 1、moved 7～9，大多发生在刚加入、客户端还在追积压包的几秒里。

## 5. 验证

### 8ka（每次提交都跑 `oni_build_test_8ka.sh`，bundle 从 `2a7fe43a` 起算）

| 提交 | 内容 | 结果 |
| :--- | :--- | :--- |
| `410f62b0` / `f01d939b` / `b44c6f3c` | 诊断工具 | 0 错误，`warnings=530`（去重 265，与基线相同，新文件无警告），核心测试 45/45 |
| `d2b4fbc2` | 瓷砖、掉落、散物、冰箱重建 | 0 错误，50/50 |
| `b7a2ffdd` | 对账 + 本地生成 | 0 错误，56/56 |
| `ed09a41e` / `7ecd1204` | diff 按质量比同步仓储；重复掉落、仓储质量 | 0 错误，57/57 |
| `e3ddb079`（最终代码） | 建成不删植物 | `BUILD_EXIT=0`，`warnings=530`，`RESULT 57 passed, 0 failed`，`ONI_Together.dll` `d3a9f1b9b201784c868003f6ec3daeaba0be92eccdf3ea3b5dbf9e6a97506ea9`，`minimumSupportedBuild: 764025` |

### 188（`scenario_smoke.ps1 -RunSeconds 45`，仓库存档，主机 + 客户端，每轮结束 `restored identical=True`、无残留进程）

| 构建 | 对账 | census（主机/客户端） | ENTDIFF divergent | inFlight | internal | 备注 |
| :--- | :--- | :--- | :--- | :--- | :--- | :--- |
| `2a7fe43a`（基线） | — | 4171 / 4143（−28） | — | — | — | InsulationTile −9、ZincOre −7、SiltStone −5… |
| `f01d939b` | — | 4167 / 4142 | 30 | 1 | — | 第一次逐对象导出 |
| `b44c6f3c` | — | 4166 / 4135 | 34 | 1 | — | 加上 K/T 事件，每条都有调用链 |
| `d2b4fbc2` | — | 4169 / 4165 | 6 | 1 | 7 | 剩下的是客户端本地生成（RotPile、作物果实、ToxicSand）和冰箱 |
| `b7a2ffdd` | 关（`-NoReconcile`） | 4169 / 4157 | **1** | 1 | 10 | 只靠事件；剩冰箱质量（`7ecd1204` 修） |
| `ed09a41e` | 开 | 4170 / 4162 | 6 | 1 | 9 | 重复掉落（Corallium）、冰箱质量、SleepLocator |
| `7ecd1204` | 开 | 4169 / 4157 | 2 | 3 | 8 | 梯子工地 + SeaLettuce（`e3ddb079` 修） |
| `e3ddb079` 第 1 轮 | 开 | 4172 / 4165 | **0** | 1 | 13 | `runs\20261130-045011` |
| `e3ddb079` 第 2 轮 | 开 | 4170 / 4162 | **0** | 2 | 11 | `runs\20261130-045300` |

- 最终两轮的 inFlight 都是复制人手里搬着的东西（ZincOre 100 kg、Dirt 135 kg、Coquina）；internal 是碎石机原料、工地材料、液泵/除盐器/洗手池/马桶的缓冲、小动物胃里的气体和 3 个 SleepLocator（客户端的 `SleepChoreMonitor` 自己建的不可见睡眠点）。census 剩下的 −7/−8 全部是这两类。
- 时钟：暂停稳定后两边相差 0.1–0.7 s；`UNPAUSE commands needed: 0`。
- 散物质量不一致从 38～46 降到 22～25（对账关）；开对账时 53～57，因为对账按约 19 % 一档比较质量，档内的差别不修（见 §7）。moved 61～67 里几乎全是生物（20 Hz 位置同步，暂停时的插值差）。

## 6. 踩坑

- 有 `NetworkIdentity` 但没有 `KPrefabID` 的对象上 `PrefabID()` 直接抛 NRE，第一次导出因此失败（`f01d939b` 修复）；日志钩子一律自己吞异常，不能把异常带进游戏调用。
- 从控制机经 Git Bash 给 188 传带反斜杠的路径时，`"...\\$c"` 会把 `$` 转义掉，路径要用单引号拼接。
- `scp -r dir host:D:/x/` 在目标已存在时会把目录内容直接铺进 `x`，暂存目录不要预先创建。
- `NetworkIdentity` 在 `Start` 里注册（下一帧），注册时的调用栈只看得到 `KMonoBehaviour.Start`；创建者要在 `Util.KInstantiate` 后缀里记，销毁者要在 `TracesExtesions.DeleteObject`（ONI 的 `DeleteObject` 扩展）前缀里记，`OnCleanUp` 在帧末运行，调用栈没有信息。
- 冒烟里主机在客户端读档时已经恢复运行（hold 在客户端上报就绪时释放），刚加入的几秒客户端在追积压包，对账在这段时间会做一些修补；不影响最终结果，但看计数时要知道。
- 分支 `m4/foundations`（另一个工作流）也把协议升到了 3，包集合不同；两边合并时要再升一次版本。
- 8ka 工作区现在停在 `e3ddb079`（文档提交没在 8ka 上构建），下一个 bundle 从 `e3ddb079` 起算。188 的 `D:\oni-test\scripts` 已是本次的脚本版本，`mods\Dev\ONI_Together_dev` 是 `e3ddb079` 的构建（`d3a9f1b9…a6ea9`）。

## 7. 下一步

- 工地（ghost）不在对账里：客户端缺工地时要走 `BuildPacket` 的放置路径，多出来的工地要避开客户端刚放下、主机还没确认的那些（`RecentPlacementTracker` 的宽限期），留给 M3 的命令管线。
- 仓储内容只有 `StorageSyncer` 覆盖的几类（储物箱、口粮箱、冰箱、货舱、发电机燃料）在客户端有镜像；工地、制造机、建筑缓冲、生物胃的内容只在主机上（客户端收到 `StorageItemPacket` 就销毁物品）。若要让客户端的详情面板显示这些内容，需要让客户端真正存入目标仓储并通告拆分出来的堆（M5）。
- 对账按约 19 % 一档比较质量，档内的质量差别要靠再通告（部分拿取、合并已处理）；液体/气体瓶、会挥发的物品的质量变化还没有通告。
- 客户端仍在本地跑 `SleepChoreMonitor` 等差事监视器（建不可见的 SleepLocator）；如果以后发现别的本地生成，用 `entities`/`entdiff` 的 A 事件调用栈定位即可。
- 对账只在冒烟这一种存档、单客户端、LAN 上测过；Steam 传输下 `EntityChunkStatePacket` 的大小（密集区块几 KB）、多客户端、Hard Sync 之后的表现未测。
- 主机侧扫描在瓷砖替换的空档发出 Vacuum 这一点本身没改（客户端已不受影响）；可以考虑让 `WorldStateSyncer` 跳过格子里有建造中/刚完成瓷砖的格子，省掉无用的可靠包。
