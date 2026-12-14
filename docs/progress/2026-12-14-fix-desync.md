# 2026-12-14 客机剩余失步排查（`fix/desync`）

- 基线：`liweijin` @ `11adb7b1`（协议 30，188 专服"至冬"c309–c314，本机客机 jlw / w4）。
- 证据：本机 `Player.log`（11adb7b1，04:47–05:02 UTC 约 15 分钟）与 `Player-prev.log`（9697c316，03:48–04:37）；188 `Player.log` / `Player-prev.log`（只读拷贝）；
  服务端存档 `zhd_c295.sav` / `zhd_1226.sav`（c305）/ `tmp_squirrel_cp.sav`（c313）。
- 存档离线解析：一次性 Python 脚本（不在仓库）解压 KSAV、按 `SaveLoadRoot` 布局切对象，读出每个对象的 prefab、坐标、所在存储与
  `NetworkIdentity.NetId`。确定性 NetId 公式已在离线环境复现：`Hash.SDBMLower(prefab) ^ cell ^ ObjectLayer`（建筑），
  `cell ^ prefab ^ element ^ FNV("Pickupable") (+breakoff)`（散装物品；元素块 prefab==element 相互抵消，所以全部矿块/气液块的 NetId =
  `0x6FC3FCD3 ^ cell`，日志里 `1875xxxxxx` 都是它）。
- 门禁（最终提交 `4cd6452d`，8ka `DOTNET_ROLL_FORWARD=Major`）：Release 编译 0 错误；Core Tests **487/487**（基线 474 + 本分支 13）；
  Cecil 审计 `AUDIT_ERRORS=0`（协议 30、1216/1216 HarmonyPatch、mod 内 10176 个游戏成员引用 0 未解析）。
  `ONI_Together.dll` 7,713,280 bytes，SHA-256 `c0c2117fc9bd439af9ad55b0359f6d2864073ee4fc866a5e916d74bb3c8fb0a1`。
- 未做任何运行时测试（按要求不碰 188 与本机游戏）。

## 一、告警分类表

计数 = 客机 `[Registry] lookup failures` 汇总里该包的累计次数（当前会话 / 上一会话）。

| 告警 | 次数 | 对象（存档反查） | 根因 | 状态 |
| :--- | :--- | :--- | :--- | :--- |
| `SyncVarPacket`（1875167217、1875175506 …） | 2425 / 7506 | 全是**存储里的元素块**：GasPump 的 Oxygen/Hydrogen、LiquidPump 的 Water、WaterPurifier 的 DirtyWater、Desalinator、EthanolDistillery、SteamTurbine2、LiquidConditioner，及小人背包里的 Dirt | `StatusItemsSyncer` 挂在所有带 KSelectable 的物品上，存储里的块每个泵周期新建/合并，主机还在给它们发状态 blob；客机早已合并或消耗了对应块。存储内物品的状态在客机任何地方都看不到 | **已修**（`1ea1e9a1`：存储内物品不再同步 StatusItems） |
| `GroundItemPickedUpPacket` 1875115219..30 | 576 / 401（其中大部分） | 气压服里的 **CO₂ 块**（随穿戴的服装在 cell 0，breakoff 0..11） | 装备内容由 SuitTankSync 无 NetId 镜像，主机仍按"地面移除"广播 | **已修**（`f9caa24b`） |
| `GroundItemPickedUpPacket` 1875504514.. / `[PendingPickup]` | 见上；pending 578（consumed 401, expired 24）/ 494（411, 81） | w4 地表陨石落点（Cuprite/Ice/Algae/Phosphorite）、泵/净水器格子 | **真实可见 Bug**：确定性 NetId 会被同格下一个物体复用。客机排队的"未知物体移除"在 60 s 内会把**下一个同 NetId 的新物体**销毁，或在 `CreateFromStorePacket` 里拒绝把新块放进存储。"consumed by a late spawn 401"绝大多数就是误删 → 客机缺物品/存储空，靠 Entity/StorageReconciler 数秒后补（日志里 `GasPump spawned=1 (host=1, local=0)` 反复出现） | **已修**（`147ebe4b`：只有 DeferredDrops 暂存中的生成才会被移除抵消；新生成会作废旧条目，计为 superseded） |
| `DuplicantCarryItemPacket` | 330 / 2288 | 被搬运的普通物品（BeanPlantSeed、Fertilizer、Dirt …） | 包里只为判断"是不是活体小动物"去查 PickupableNetId；普通物品在客机搬起时就销毁了，查不到是设计如此，不影响画面 | **已修**（`b1b4e14a`，先 `Exists` 不计失败） |
| `CritterRemovedPacket`（2092145735、-454020147 …） | 26 / 52 | 18 个 NetId 都不在任何"死亡同步"记录里 | 幼崽长大：`BabyMonitor.SpawnAdult` 已用 `GroundItemPickedUpPacket` 删掉幼崽，其 `OnCleanUp` 又排了一次 `CritterRemovedPacket` | **已修**（`a22d5d58`） |
| `AnimSyncPacket`（1049387349、1049404639、-1802998210）+ `[AnimResyncRequest] netIds=8..19` | 0 / 4930 | InsulatedGasConduit (1129,278)/(1129,287)、InsulatedLiquidConduit (1105,242) | 客机注册表里这些**活着的建筑**查不到：①原地替换（换材质）的建筑先生成继任者（同一确定性 NetId），旧的晚一帧销毁；继任者注册不进去，旧的清理又把槽位删掉 → 继任者直到重新读档都"不存在"；②下条的错链。重新读档后消失，所以 11adb7b1 会话里为 0 | **已修**（`0d3ba6d8` 影子槽位接管；`303979d7`） |
| `BuildingConfigPacket` 2127206937 / 2127213381，`Could not find workable of type Storage / Constructable on 运输轨道` | 2 / 60；workable 15 条（04:10:28–56） | SolidConduit (164,193)、(166,198)… | 04:10:24 `[Commands] Linking SolidConduitComplete … -> host 9039389` ×7：主机 9039389 = **SolidConduitUnderConstruction 的公式**。主机在格里有替换工地，客机只有成品；`FindLocal` 找到成品，把工地的 NetId 给了成品 → 主机的施工/送料打到成品上（Storage/Constructable 找不到），成品自身的包全部失败直到读档 | **已修**（`303979d7`：只在"工地↔工地 / 成品↔成品"之间链接；收敛时补放替换工地） |
| 主机存档里的 **NetId 冲突**（服务端 `2 objects share a NetId`） | 2 对 | LiquidConduit+GasConduit @ (157,225) 共用 GasConduit 的 NetId；GasConduit+InsulatedLiquidConduit @ (147,204) 共用后者的 NetId | `BuildingConfigPacket` 按格回退时把**客户端的 NetId** 写给了同格里另一根管道（主机侧也执行）；每对里有一根对所有客机永久失联 | **已修**（`e12a48f9` 主机永不改自己的 NetId；`4cd6452d` 读档时冲突的建筑取回自己的确定性 NetId，主客按同一存档同序注册，结果一致） |
| `ClusterMapHazardPacket`（101082881 / -127385547） | 1 / 2 | 星图流星雨 | 无人在线时生成的流星雨在存档里没有 NetId，加入快照时主机才给 → 客机找不到就**另造一个**，存档里那个孤儿留在星图上不再更新 | **已修**（`1f41045a` 客机接管同 prefab、同目的地、无 NetId 的本地副本） |
| `PrioritizeStatePacket` -1257686318 | 0 / 9 | 主机自己也查不到（server-prev 同一 NetId） | 对象已被移除后的优先级命令，先后顺序竞态 | 未修（无可见差异） |
| `BuildingConfigPacket FAILED … at Cell N`（prev 8 条） | — | 刚 `DeconstructCompletePacket` 的格子 | 拆除完成后才到的设置包 | 未修（无可见差异） |
| `ClientRpcPacket` / `(no packet)` / `WorkableProgressPacket` / `StandardWorker_WorkingState_Packet` | 35+152+23+6（prev） | 多为上述失联建筑/错链工地 | 同上两条根因的连带 | 随上面修复 |
| `SuitTankSyncPacket`（205307862..73、-176965326..33）、`AssignmentPacket` 205307862.. | 982 / 3990 | SuitLocker 格 444150 (1078,224) 处的 Atmo_Suit，NetId = 该格确定性 workable id + breakoff | breakoff 依赖各端注册表现状，主客不同 → 同一件服装两端 NetId 不同 | **未改**（属 `fix/suits`，已在下文转交） |
| `Cell N already has a utility network endpoint/connector … will stomp` | 13 / 6（服务端 6） | InsulatedGasConduit 与 TilePOI / MassiveHeatSink 同格（存档本身） | 世界生成/原版行为，读档时出现 | 不需修 |

## 二、其他发现的失步/问题（未在本分支修）

1. **运输轨道内容不同步**：`ConduitFlowSyncer` 明确写着 SolidConduitFlow 不在范围内，轨道上的物品由客机自行模拟，只靠装载/卸载两端的存储包对齐。
   业主基地大量用运输轨道，这是最可能被肉眼看到的剩余差异之一。需要一个按轨道段的内容摘要 + 定期校正。
2. **建筑存储持续震荡**：StorageReconciler 每几秒就修一次 GasPump/LiquidPump/EthanolDistillery/Desalinator/FlushToilet/ColdBreather/WashSink
   （15 分钟内 300+ 次）。一半是上面的误删（已修），另一半是客机本地的 ElementConverter/泵/抽水马桶仍在改自己的存储（`host=0, local=1`）。
   建议下一步在客机上冻结这些建筑的存储写入，只接收主机包。
3. **188 服务端日志刷屏**：`Couldn't get trait [sunlight*/cosmicRadiation*/northernLightsOn/largeImpactorFragmentsAllowed]` 约 2000 条/会话
   （24C/共享宇宙的 fixedTraits 被当作 world trait 查询，疑似 Web 面板目录/预览），`GourmetCookingStation … material needs cached, but no open fetches` 304 条。
   不影响客机，但会淹没诊断。
4. 05:00 前后朋友（w0）三分钟内重抽打印舱 209 次（约 0.8 s 一次，`Server: Refreshed 4 options after reshuffle`），看起来是手动连点；若玩家反馈"选项自己变"，再查是否回环。

**给 `fix/suits` 的线索**：服装 NetId 来自"所在格的确定性 workable id + breakoff"（穿在身上时在 cell 0，CO₂ 块也在 cell 0，同格 breakoff 0..11），
breakoff 由各端注册表当时的占用决定，主客天然不一致；`SuitTankSyncPacket`/`AssignmentPacket 205307862..73` 失败正是这个。建议服装改用主机下发的 NetId（或按储物柜+槽位定位）。
本分支已让主机不再为装备内的气体块发 `GroundItemPickedUpPacket`，不影响 SuitTankSync 的镜像。

## 三、线协议

- **无包格式变化**，无新包，`PacketRegistry` 指纹不变，协议号保持 30（未改）。
- 主机行为变化（新主机 + 旧客机可共存）：不再给存储内物品发 StatusItems SyncVar；不再为装备内容发 `GroundItemPickedUpPacket`；幼崽长大不再补发 `CritterRemovedPacket`；
  `BuildingConfigPacket` 回退时主机不再改自己的 NetId。客机行为变化：pending 移除只抵消 DeferredDrops 暂存的生成；建造链接校验工地/成品；接管星图危险物副本；读档时修复冲突 NetId。
  新旧版本混连不会出错，但客机侧修复只有新客机才有；建议合并时随批次统一升协议号，保证主客同版。

## 四、给部署代理的实机检查

1. 读档时（主机与客机各一次）应各出现 2 条 `[NetworkIdentity] … held NetId … moving it to its own …`（(157,225) 与 (147,204) 的管道），之后服务端不再有 `objects share a NetId`。
2. 客机 30 s 汇总：`SyncVarPacket` 从约 100/30 s 降到个位数；`GroundItemPickedUpPacket` 不再出现 1875115219..30；`DuplicantCarryItemPacket`、`CritterRemovedPacket` 基本消失。
3. `[PendingPickup]` 汇总出现 `superseded by a newer object N`，`consumed by a late spawn` 只剩个位数（只在陨石/挖掘掉落进实心格时）。
4. StorageReconciler 的 `GasPump/LiquidPump … spawned=1 (host=1, local=0)` 明显减少；泵、净水器、蒸馏器的储量/状态不再闪烁。
5. 在已有运输轨道上拖一条换材质的轨道：客机应出现替换工地；若主客不一致只会打印 `Not linking … different kind`，不应再有 `Could not find workable of type Storage/Constructable on 运输轨道`，
   之后改这些轨道的设置不再出现 `BuildingConfigPacket` 查找失败。
6. 有流星雨在星图上时让一位玩家重新加入：客机日志 `[ClusterMapHazardPacket] Adopted the loaded …`，星图上同一目的地只有一个流星雨。
7. 幼崽长大成成体时客机无 `CritterRemovedPacket` 失败，成体正常出现、幼崽消失。
