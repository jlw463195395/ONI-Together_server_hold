# Sim-Edge P2 Slice 4：B0 客户端原生镜像 + 温度/辐射补同步 + 极限工程验收

分支 `feat/sim-edge-p2`，协议号 39（未发版，新增包改指纹），未合并、未推送、未打朋友包。

## 结论

- **Slice 4 完成，待终审**。
  - 代码最后一次 8ka 全量门禁在 `43b385c2`，之后只改了测试脚本和文档。
  - 协议仍为 39（新增 `ThermalSyncPacket`，改了指纹）。
  - 未合并、未推送、未打朋友包。
- **8ka 门禁（`43b385c2`）全绿**：
  - 3 个工程 0 错误，新增警告 0 / 0 / 0；
  - 核心测试 780 / 780；
  - 协议 39，1357 个补丁类和 11934 处成员引用 0 未解析，`AUDIT_ERRORS=0`；
  - Web 面板 9 / 9；
  - DLL sha256 `b3d0a624…80b7`。
- **188 最终回归（`43b385c2`）**：
  - **全部通过**：`smoke`、`commands` 36 / 36、`native_mirror` 33 / 33、`world_timeline` 47 / 47。`world_timeline` 里两次单星回档都走 live swap，B0、逻辑合包、热量流的换星挂钩都实测生效。
  - **`sim_edge` 跑了两轮，各有 1 项失败，都是检查方法的问题**：第 1 轮是带宽比的是瞬时预算，重跑未复现；第 2 轮是专服守卫拦了暂停。你列的验收项（B0 延迟、刷新耗时、ch0 / ch3 P95 ≤ 8、带宽 ≤ 预算、0 个 `[ERROR]`）在第 2 轮全部通过。
  - **大档**：修好场景脚本后，你点名的检查全部通过（真空、冷藏、建筑和物品温度、日光、辐射、0 个 `[ERROR]`）。我加的 3x 队列检查没过，但镜像关时更糟（72 对 32），根源是主机帧率低。
  - **B0 在大档上的收益很明显**：3x 时客户端 51.3 fps，镜像关只有 14.7 fps。
- **极限工程 8 类（mirror=1）**：
  - 第 7、8 类 0 失败。
  - 6 个测试台里只有 2 项门计数失败（短脉冲气闸）。这不是本分支带进来的回归，线上 `liweijin` 也有。
  - 砖温走 2 K 格子阈值，间歇性超过 0.5 K。
  - 两处都没有放宽限值，处理方案待你决定。
- 已知限制和 10 条需要复审的决定见文末。测试床已还原，线上专服 PID 15892 全程未动。

## 范围

- Slice 3 复审两处补漏：`LogicTickBundleSync` 接上 LiveWorldSwap；`AirConditioner` 精细格反注册。
- 4a：B0 客户端原生镜像（`SyncFeature.ClientNativeMirror`，`synccfg nativemirror=0/1`，本分支默认 1）+ 中央 `SimMessages` 写白名单（`ClientSimWriteFilter`）。
- 4b：建筑温度、物品/食物温度、DLC1 辐射场三条视口级 1 Hz 补同步流（仅镜像开启时运行）。
- 4c：全量门禁、8 类极限工程 188 实机对照、真实大档（`至冬.sav` 副本）冒烟。

## Slice 3 复审补漏（`b0c4bbc0`）

1. **逻辑合包 × 热回档**：
   - `LogicTickBundleSync.OnWorldLiveSwapped(worldId, rect, isHost)` 接在 `LiveWorldSwapService.Phase5RebuildDerivedSystems` 的最前面，早于 Phase 5 第 1 步的 `ForceRebuildNetworks`。若放在 Phase 5 末尾，第 1 步触发的重建会先跑 `ResyncSendersFromHost`，把回档前的旧值写回去。
   - 客户端按星矩形清掉 `Replayer.HostValues` 和该星门的控制时间戳。时间戳改为 `DoorControlOrder`，每扇门记下自己所在的格子。
   - 主机在 `OnHostReceivedClientAck` 成功分支里把这个客户端标记为需要关键帧（`LogicTickPeerSet.OnLiveSwapAck`），下一帧补发一份最新逻辑关键帧。原来的 `Synced` 集合抽成了纯逻辑类 `LogicTickPeerSet`，以便单测。
   - netstats `logicTickBundle` 新增 `liveSwapKeyframes`、`liveSwaps`、`liveSwapValuesForgotten`、`liveSwapDoorsForgotten`、`doorStamps`。
2. **`AirConditioner` 精细格反注册**：
   - U60 反编译确认 `AirConditioner` 没有自己声明的 `OnCleanUp`。按原方案写 `[HarmonyPatch(typeof(AirConditioner), "OnCleanUp")]`，AccessTools 会解析到 `KMonoBehaviour.OnCleanUp`，等于给所有组件的销毁打补丁。
   - 改为在 `BuildingComplete.OnCleanUp` 前置里查找 `AirConditioner` 再反注册。用前置是因为后置时组件可能已被 Unity 置空。`ConduitSensor` 自己声明了 `OnCleanUp`，原补丁不动。
   - `ConduitFineCellRegistry.Unregister` 改用引用判空，同一次销毁里已被置空的对象也能移出。
   - `ConduitFlowSyncer.OnWorldLiveSwapped` 无条件 `MarkDirty()`。
3. 单测 `LogicTickLiveSwapTests`（3 条）。

## U60 反编译核查（8ka `/tmp/dc-s3c/full`，`Assembly-CSharp.dll` U60-764961）

1. **建筑温度（`StructureTemperatureComponents`）**
   - 读：`PrimaryElement.Temperature` → `getTemperatureCallback = OnGetTemperature` → `Game.Instance.simData.buildingTemperatures[handleIndex].temperature`。旁路建筑读 `Grid.Temperature`；无句柄时读 `InternalTemperature`。
   - `simData.buildingTemperatures = ptr->buildingTemperatures` 每次 `Game.StepTheSim` 都重新指向原生缓冲（`PrepareGameData`），直接写缓冲会在下一帧被冲掉。B0 下原生不演化，建筑温度停在最后一次写入值。
   - **安全写法**：`primaryElement.Temperature = T` → `OnSetTemperature`：`InternalTemperature = T`，置 `dirty`。
     - 非活动建筑立即 `UpdateSimState` → `SimMessages.ModifyBuildingHeatExchange(..., temperature: InternalTemperature, ...)`。
     - 活动建筑在下一次 `StructureTemperatureComponents.Sim200ms` 发出。
   - 原生帧是双缓冲的（Phase 0 G1），第 2 次原生调用后可见。
   - 客户端本地的放热：`ExhaustHeat` → `ModifyEnergy`（格子），`ProduceEnergy` → `ModifyBuildingEnergy`。两者都要被写白名单拦住，否则会叠加在主机温度之上。
   - 建成瓷砖（`SimCellOccupier.doReplaceElement`）的温度就是格子温度，走格子流，不走建筑温度流。
2. **物品/食物温度（`SimTemperatureTransfer`、`PrimaryElement`）**
   - 读：`elementChunks[handleIndex].temperature`。`simData.elementChunks` 同样每帧重新指向。B0 下原生不演化，地上和非保温存储里的食物温度冻住。冰箱的 `SimulatedTemperatureAdjuster` 也是原生按 dt 调温，同样冻住。
   - **安全写法**：`primaryElement.Temperature = T` → `SimTemperatureTransfer.OnSetTemperature` → `SimMessages.SetElementChunkData(handle, T, heatCapacity)`，同时写当前缓冲。无句柄（保温存储）时只写 `InternalTemperature`。
   - `Rottable.RefrigerationLevel`：非真空格取 `min(Grid.Temperature[cell], 物品温度)`。低于 255.15 K 为深冻，低于 277.15 K 或在通电冰箱里为冷藏。
   - `Rottable.AtmosphereQuality`：看本格和上一格的 `Grid.Element`。
   - 两者都在 `RefreshModifiers` 和 `SetStatusItems` 里用。所以"状态 100% 一致"不仅取决于物品温度，还取决于临界点附近的格子温度。
3. **辐射场（`Grid.radiation`、`SimMessages`）**
   - `Grid.radiation = ptr->radiation` 每帧重新指向，直接写同样会丢。
   - 唯一安全的写口是 `SimMessages.ModifyRadiationOnCell(cell, delta)`，按差量写，第 2 次原生调用后可见。
   - 辐射源有三类：
     - 原生发射器（`RadiationEmitter` → `AddRadiationEmitter`，按 dt 发射）；
     - C# 的 `RadiationGridEmitter.Emit`：`Game.RefreshRadiationLoop` 每 1 s 调一次，沿射线调 `ModifyRadiationOnCell`；
     - 宇宙辐射（区域的 `currentCosmicRadiationIntensity`）。
   - B0 下原生发射与衰减都停。C# 发射器每秒的差量会被写白名单拦住，否则客户端辐射只增不减。
4. **太空日光（`Grid.exposedToSunlight`、`PropertyTextures.externalExposedToSunlight`）**
   - 两者都是 `StepTheSim` 里重新指向的原生属性纹理 `ptr->propertyTextureExposedToSunlight`。
   - `Grid.LightIntensity[i] = exposedToSunlight[i] / 255 × world.currentSunlightIntensity + LightCount[i]`。
   - `currentSunlightIntensity` 由 C# 的 `TimeOfDay` 按时刻写入 `WorldContainer`，与 B0 无关；`LightCount` 是 C# 灯光网格。太阳能板读 `Grid.LightIntensity`。
   - B0 保留真实活动区域，每帧区域照常带着 `currentSunlightIntensity` 发出（只有 elapsed 为 0）。
   - 暴露度在 elapsed 0 下会不会随格子重算，静态看不出来，由 188 实测（`scenario_native_mirror` 的盖顶/拆顶对比）。

**188 实测确认**（`scenario_native_mirror`，warehouse 存档，它是 DLC1 存档）：
- **日光（第 4 项）**：取主机日光暴露最密的 16×16 区块周围固定矩形（841 格），主客暴露度哈希在三个时刻都相同：
  - 初始 799 格，哈希 `DD2B7E37`；
  - 主机用 sandbox 在上方盖 7 格花岗岩后 673 格，哈希 `12F14C83`；
  - 拆掉后回到 799 格，哈希 `DD2B7E37`。

  结论：B0 下原生每帧照样按格子重算 `exposedToSunlight`，太阳能板和植物读到的 `Grid.LightIntensity` 与主机只差 `TimeOfDay` 的时钟偏差（光照合计差 1–3%），**不需要额外补同步**。
- **辐射（第 3 项）**：同一矩形内主机 841 格有辐射，合计 100135，最大 125 rad；B0 客户端只有 51 格，合计 1385。20 s 内主客两边都不变。辐射不存进存档，要靠原生按 dt 步进才算得出来，B0 客户端从加载起就基本是空的。所以 4b 的辐射流是必需的，不是优化。

另外核实的细节：
- 原生回调句柄：
  - `ModifyCell`/`Dig` 用 `Game.callbackManager`。原生回报进 `Game.callbackInfo`，由 `World.UpdateCellInfo` 逐个 `Release()`，之后清空列表。若在遍历中追加会被清掉，所以不能在那时直接加。
  - `ConsumeMass` 用 `massConsumedCallbackManager`，回报时 `Release` 再回调。
  - `EmitMass` 用 `massEmitCallbackManager`，只 `GetItem` 回调，不释放。
  - 门：`Door.SetSimState` 的 `Dig` 和 `ReplaceAndDisplaceElement` 都带回调（`OnSimDoorOpened`/`OnSimDoorClosed`），门的状态机等这两个回调。
- `SimMessages.AddRemoveSubstance`、`ModifyMass`、`ReplaceElement`、`ReplaceAndDisplaceElement` 最终都调 `ModifyCell`，`replace_type` 分别为 None、None、Replace、ReplaceAndDisplace。写白名单在 `ModifyCell` 一处按 `replace_type` 区分，不用给这几个包装方法打补丁，也就不必担心它们被 JIT 内联。

## 4a 设计（`29a058fb`、`48ab37ae`、`e46889a1`、`80cfa52b`）

### 开关

- `SyncFeature.ClientNativeMirror = 32`，并入 `All`。
- 主机 `synccfg nativemirror=0/1`（`HighTickSettings.NativeMirror`，本分支默认 1，运行时可切、不存盘），经 `SyncFeatureFlagsPacket` 推给所有客户端。
- `ONI_TOGETHER_SYNC_OFF=nativemirror` 只关本机。
- `ClientNativeMirror.Active` = 开关开 && 本机是会话中的客户端；`HostStreams` = 开关开 && 主机有玩家（4b 用）。
- 主机在会话中打开开关时，对每个客户端调用 `CellDeltaSyncer.ForceViewportCatchUpForPlayer`，重发它们的视口。客户端在关闭期间本地演化出的差异会被冻住，视口外靠 CellResync 摘要修复。
- 关闭时客户端立即恢复原生步进，并把待处理的回调句柄一次交付，无需重启。

### B0 原生冻结（`ClientNativeMirrorPatches.SimMessages_NewGameFrame_NativeMirrorPatch`）

- `SimMessages.NewGameFrame` 前置，`Priority.Last`，排在 `WorldTimelineSimPatches` 之后：它先拿掉暂停星的区域，所以区域集合与主机一致，然后这里把 elapsed 置 0。真实区域原样保留，`currentSunlightIntensity`/`currentCosmicRadiationIntensity` 照常带上。
- 以下情况不介入：elapsed 已经是 0（`ClientSimFlush`、LiveWorldSwap 自己的 0 s 帧）；`LiveWorldSwapGuard.IsSwapping`（换星期间普通帧按真实 elapsed 放行）；Phase 0 的 `synccfg mirror=b1/g5` 测试模式。
- 计数见 netstats `nativeMirror`：`framesFrozen`、`framesZero`、`framesDuringSwap`、`framesTestMode`。
- 约 120 个按系统写的客户端守卫原样保留，所以 `nativemirror=0` 的回退链路不变。

### 中央写白名单（`ClientSimWriteFilter`，纯规则在 `Shared/Sync/MirrorWriteRules.cs`）

- **拦截点**：`SimMessages` 的
  - `ModifyCell`，按 `replace_type` 分为 `cellAdd`、`cellReplace`、`cellReplaceDisplace`；
  - `Dig`；
  - 两个 `ConsumeMass`；
  - `EmitMass`；
  - `ModifyEnergy`；
  - `ModifyDiseaseOnCell`；
  - `ModifyRadiationOnCell`；
  - `ModifyBuildingEnergy`；
  - `ModifyElementChunkEnergy`。

  前置都是 `Priority.First`，关闭或在主机上时只多读一个静态值。
- **放行规则**：

  | 作用域（`MirrorWriteScope`） | 放行的写 | 打开位置 |
  |---|---|---|
  | `HostCells` | 全部 | `WorldUpdatePacket.OnDispatched`（格子流与 CellChunkResync）、`ChunkData.Apply`（WorldDataPacket、舱内重同步）、`DigCompletePacket`、`BuildPacket`、`BuildCommands.BuildNow` |
  | `LiveSwap` | 全部 | `LiveWorldSwapGuard.InSyncWorkScope`，或换星进行中且格子在被换星的矩形内 |
  | `Structural` | 替换、替换并挤开、Dig | `SimCellOccupier.OnSpawn`/`DestroySelf`；`Door.SetWorldState`（经 `DoorPatches` 用 AccessTools 注册，遵守"不能用特性直接 patch Door"） |
  | `Thermal` | 辐射、建筑能量、元素块能量 | 4b 的客户端写入 |
  | `Test` | 全部 | `resync inject`、`simprobe modify` |

  任何作用域之外，`ReplaceElement` 和 `ReplaceAndDisplaceElement` 按消息种类视为结构性写放行；`SetCellProperties`、`ClearCellProperties`、`SetInsulation`、`SetStrength` 从不拦截。其余一律丢弃，结果由主机格子流带来。
- **回调句柄（防挂死）**：被丢弃的调用如果带回调句柄，在下一次原生帧时补交付，时机与原生一致。挂点是 `BackwallManager.UpdateFromSim` 后置，它在 `StepTheSim` 内、本帧回调处理之前。
  - 格子句柄放进 `Game.callbackInfo`，由 `World.UpdateCellInfo` 释放；已被拥有者手动释放或版本失效的跳过。
  - `massConsumed` 句柄先 `Release`，再以 0 kg 回调。
  - `massEmitted` 句柄以"未排出"回调，句柄仍归拥有者。
  - 交付时又被丢弃的调用等到下一帧（`MirrorCallbackQueue.Drain` 有预算）。每个句柄只交付一次。
- **诊断**：按种类统计放行、结构性放行、丢弃、带回调的丢弃；按作用域统计放行；采样丢弃调用的调用方（前 64 次，之后每 1024 次一次，最多 48 个名字）；`unbalancedPops`。
- TestHarness：
  - `nativemirror [NAME|reset]`；
  - `fields [TAG [X0 Y0 X1 Y1]]`：输出区域内辐射、日光暴露、光照的合计与哈希，带 TAG 时导出逐格 JSON；
  - `fields find [W]`：找日光和辐射最密的 16×16 区块。
- 单测 `MirrorWriteFilterTests`（6 条）。

### 4a 实测（188，vanilla 主机 + 无头 Moono 客户端，warehouse 存档）

- **`scenario_native_mirror` 28/28**：
  - 1x 下 20 s 内客户端冻结帧 104 个（每游戏秒 5 个 200 ms 步）、0 s 帧 343 个；主机冻结帧 0、拦截 0。
  - 格子流走 `HostCells` 作用域放行，20 s 约 10.8 万次。`Structural` 作用域放行 4 次（瓷砖、门）；作用域外按种类放行的结构性写为 0。
  - 被丢弃的写只有三类：小动物体温 `CreatureSimTemperatureTransfer.Sim200ms` → `ModifyElementChunkEnergy`；冰箱放热 `RefrigeratorController` 和建筑产热 `StructureTemperatureComponents.ProduceEnergy` → `ModifyBuildingEnergy`。
  - 带回调的丢弃为 0；回调错误 0；作用域不平衡 0。
  - `nativemirror=0` 后客户端恢复自己步进、不再拦截；`=1` 后恢复镜像。
- **回归**：`scenario_smoke` 0 失败；`scenario_commands` 0 失败；`scenario_sim_edge -Server -SkipGates -SkipExtras -MirrorAB` 0 失败（Sim-Edge、管道 tick 边、逻辑合包、热格快车道、ch0/ch3 队深都在里面）。两端 0 个 `[ERROR]`，存档哈希不变。
- **B0 对照**（`-MirrorAB`，流水线刷新）：
  - **0 s 刷新耗时**：1x 时 P50/P95/最大值由 0.079/4.37/14.4 ms 降到 0.051/0.35/1.54 ms；3x 时由 0.233/3.30/9.93 ms 降到 0.055/0.39/0.75 ms。
  - **视口延迟**：初测时 B0 下"收包到可见"的 P50 多出一帧（3x 33.3 ms 对 16.7 ms）。原因是 `ClientSimFlush` 按 `UnsafeSim200ms` 的入参 dt 把 B0 帧当成"原生步进帧"跳过刷新（3x 跳过 287 次，关闭镜像时 121 次）。`ae3a1882` 改用 `ClientNativeMirror.LastFrameFrozen` 判断后，B0 下跳过 0 次，P50 回到 17.9 ms。
  - 修复后 3x 视口总延迟：镜像关 28.7/38.3 ms，B0 开 33.0/46.9 ms（P50/P95）。可见段 P95 约 35 ms 的情况两种模式在不同轮次都出现过（第 3 轮镜像关也是 34.3 ms）。它来自"包在本帧游戏原生调用之后才到"时多等一帧，这条跳过规则是为了不在同一帧调两次原生（G4：立即模式每次 6–7 ms），保留不改。
  - **单人格子带宽**（主机估算字节/窗口时长）：
    - 1x：镜像关 29.2 KB/s，开 30.6 KB/s，预算 48 KiB/s；
    - 3x：镜像关 71.4/72.6 KB/s，开 74.0/72.7 KB/s，预算 96 KiB/s，有一个窗口调节后为 77 KiB/s。

    都在预算内。B0 本身不增加格子流量。

## 4b 设计（子代理在 `feat/s4b-thermal` 写，`e3d01aa5`..`03a7a74f` 拣入；细节见 `2026-12-18-sim-edge-p2-slice4-4b.md`）

- 主机在 `ClientNativeMirror.HostStreams` 时运行三条扫描，各 1 Hz，错开 1/3 s，挂在 `LogicStateSyncer.LateUpdate`。范围是每个 Ready 客户端的视口外扩 8 格，与该客户端的影子比较，变化超过阈值才发，不可靠发送。
  - **建筑**：用场景分区器 `completeBuildings` 取建筑，只要有结构温度的，瓷砖和 bypass 的门走格子流。阈值 1.0 K；热格上和控温建筑 0.2 K。控温建筑共 14 种，ID 逐个对照反编译的 `*Config.ID`。
  - **物品**：散落物用 `EntityReconciler.Counts` 过滤，有 NetId，排除小动物、复制人、穿戴物；另加存储里的食物。阈值 1.0 K；食物在 255.15/277.15 K ±2 K 内 0.2 K，跨阈值必发。Rottable 附带主机的冷藏等级和大气质量，状态一变就发。
  - **辐射**（仅 DLC1）：视口格子，|ΔR| > max(5, 5%) 或 0↔>0 时发。每个客户端有一张"已确认"位图，从没发过的格子连 0 也发，用游程编码。缩得很远时每次最多 32768 格，按行轮转。
- 客户端在 `ClientNativeMirror.Active` 时应用，全部写在 `Thermal` 作用域里：
  - 建筑和物品：`PrimaryElement.Temperature = T`；
  - 辐射：最初按 `ModifyRadiationOnCell(cell, 目标 − 期望)` 写差量；188 实测不生效，已改为覆盖层（见下文"4b 合入后的修正"第 1 条），差量写法连同 `RadiationExpectation` 一并删除；
  - 腐坏状态：`Rottable.RefrigerationLevel`/`AtmosphereQuality` 两个静态方法在持有主机状态时直接返回主机值（4b 设计决定，见"需要复审的决定"）。
- 包：`ThermalSyncPacket`，一个流类型字节、扫描序号和记录数，正文 ≤ 900 B。
  - 建筑：每条约 3 B，键为 layer<<25|cell 的升序差分，温度为 0.05 K 步。
  - 物品：每条 6 B，食物 7 B。
  - 辐射：每条约 3 B，0.1 rad 步，零值做游程编码。
- 暂停、换星、老化：
  - 分世界暂停时该世界 0 流量。
  - 全局暂停只放行游戏跑过之后的第一次扫描，之后 0 流量。
  - LiveWorldSwap Phase 5 第 7 步：主机清掉每个客户端该星的影子；客户端未 ACK 前不给它发该星；客户端清掉矩形内的辐射覆盖层和腐坏状态。
  - 影子 30 次扫描老化重发一次（修复不可靠丢包），64 次未再发就剪掉。
  - 每客户端每秒上限：建筑 384、物品 256、辐射 768，按变化大小排优先级。
- 单测 `TempRadCodecAndDeltaTests`（14 条）。门禁见下文"进度"。

### 4b 合入后的修正（188 实测发现）

1. **辐射改为覆盖层**（`b9bbc8e5`）：
   - 现象：elapsed 为 0 的原生帧不会把 `ModifyRadiationOnCell` 的差量合进辐射场。实测客户端对主机 125 rad 的格子写了 228 次差量，格子值始终是 0；这些差量很可能挂在原生侧，等下一次真实步进时才生效。
   - 改法：客户端用 `RadiationOverlay` 保存主机下发的值，收到包时立即写入当前 `Grid.radiation`，每次 `StepTheSim` 重新指向缓冲后再写一遍（`BackwallManager.UpdateFromSim` 后置），不再发差量。
   - 覆盖层规则：主机发 0 而原生仍是旧值时也保留；90 s 未刷新移除；换星时清掉对应矩形；上限 131072 格。
   - 单测加 1 条覆盖层测试，删掉 1 条已无用的期望值测试，热量测试仍为 14 条。
2. **活动建筑立即写入原生**（`e86cef0d`）：
   - 现象：有自发热的建筑在 `OnSetTemperature` 里只置 dirty，要等下一次 `Sim200ms` 才写进原生，暂停时这一步不跑。实测暂停时一台加热器差 3.5 K。
   - 改法：写入后立即调用原版 `UpdateSimState`，计数 `activeFlushes`。修后暂停时建筑最大差 0.21–0.36 K。
3. **客户端上报的视口**（`075475c6`）：
   - 现象：`CursorManager` 和 `WorldStateSyncer.TryGetLocalViewport` 用的是 `Camera.main.ViewportToWorldPoint(x, y, 0)`。在无头 OniMoono 客户端上，它给出离相机很远的一列宽矩形（`159,219..159,244`），而游戏自己的 `GridVisibleArea` 是 `0,220..31,246`。主机于是只按这一列给它推视口层（格子、管道、4b），客户端画面里的辐射一直没补上。
   - 改法：两处都改用 `GridVisibleArea.GetVisibleArea()`，也就是 `Game.MainCamera` 加相机自身的 z，即游戏实际渲染的区域；取不到时才退回旧算法。原版带窗口客户端上两者是同一台相机，行为不变。
   - **影响**：Slice 2/3 以来用无头客户端测得的"视口层"延迟和流量，视口层都只是这条窄带。最终验收用修复后的版本重测，新旧差异如实列出。

### 4b 实测（`075475c6`，`scenario_native_mirror` 33/33）

| 项目 | B0 + 4b | 镜像关（对照，客户端自己步进） |
|---|---|---|
| 辐射（客户端视野 864 格） | 0↔非 0 不一致 0，超 max(5, 5%) 的 0 | — |
| 建筑温度（基地 383 座） | 超 1 K 的 0，最大差 0.36 K | 超 1 K 的 0，最大差 0.7 K |
| 物品/食物温度（约 480 件） | 超 1 K 的 0，最大差 0.14 K | 超 1 K 的 2 件，最大差 2.12 K |
| 腐坏状态（冷藏等级 + 大气） | 7 份全部一致 | 4 份全部一致 |
| 日光暴露（盖顶前后） | 三个时刻哈希相同 | — |

## 最终门禁（8ka，`43b385c2`，`gate-simedge2.sh`）

- 3 个工程 exit 0、errors 0；警告 270 / 14 / 7，与基线相比 NEWWARN 0 / 0 / 0。
- 核心测试 `RESULT 780 passed, 0 failed`。比 4b 时的 781 少 1 条，因为删掉了无用的 `RadiationExpectedTracking`。
- Cecil 审计：协议 39；1357 个 `[HarmonyPatch]` 类 0 未解析；11934 处游戏成员引用 0 未解析；`AUDIT_ERRORS=0`。
- Web 面板 typecheck、build、test 都是 exit 0，9 / 9 通过。
- `ONI_Together.dll` sha256 `b3d0a624a88811980e0b34fb7b4a54f0072103d40cbf932a126a6635210980b7`（8393728 B），安装包 `se-43b385c2.tgz`。

## 188 最终回归（`43b385c2`，原版主机 + 无头 Moono 客户端）

| 场景 | 结果 | 要点 |
|---|---|---|
| `scenario_smoke` | 0 失败 | 逐实体 `divergent=0`，匹配 4162 个；census 4172 / 4160，差的是运输中和搬运中的物品 |
| `scenario_commands` | 36 / 36 | 22 条指令全部有结论（接受 18、部分接受 2、拒绝 2），0 丢失；2401 格 0 不一致；`divergent=0` |
| `scenario_sim_edge -Server -SkipGates -SkipExtras -MirrorAB -LossTest -HotAB` | 1 失败（见下） | 其余全部通过 |
| `scenario_native_mirror -ProbeSeconds 20` | 33 / 33 | 辐射 864 格 0 不一致；建筑 383 座最大差 0.32 K；物品 483 件最大差 0.62 K；腐坏状态 7 份一致；日光三个时刻哈希相同；`nativemirror` 0 / 1 往返正常 |
| `scenario_world_timeline`（共享宇宙存档，守护） | 47 / 47 | 两次单星回档都走 live swap，Slice 3 / 4 的换星挂钩全部生效；暂停星 0 热量流量（见下） |
| `scenario_bigsave`（至冬副本，守护） | 第 1 轮 5 失败（脚本缺陷）；修脚本后第 2 轮仅 1 失败（3x 队列，非验收项） | 你点名的检查全部通过（见下） |
| `scenario_sim_edge` 重跑（`r188-s4f-7`） | 1 失败（丢包漂移对照，检查前提不成立） | 带宽 4 项全过，第 1 轮那项未复现（见下） |

每个场景两端 `Player.log` 都是 0 个 `[ERROR]`，存档守护确认存档未变，线上专服 PID 15892 未受影响。

### `sim_edge`：视口修复后重测（`r188-s4f-2`）

| 项目 | 镜像关 | B0 开 | 修复前的旧数字（无头客户端只覆盖一列） |
|---|---|---|---|
| 视口总延迟 1x（P50 / P95） | 29.8 / 38.4 ms | 31.2 / 38.3 ms | — |
| 视口总延迟 3x（P50 / P95） | 40.9 / 47.6 ms（p99 706 ms） | 29.6 / 37.2 ms | 28.7 / 38.3 对 33.0 / 46.9 ms |
| 可见段 3x（P50 / P95） | 32.9 / 35.4 ms | 16.8 / 18.5 ms | — |
| 0 s 刷新耗时 3x（P50 / P95 / 最大值） | 0.26 / 4.58 / 9.57 ms | 0.05 / 0.37 / 0.66 ms | 0.233 / 3.30 / 9.93 对 0.055 / 0.39 / 0.75 ms |
| 单人格子带宽 1x | 37.0 KB/s | 33.6 KB/s | 29.2 / 30.6 KB/s |
| 单人格子带宽 3x | 79.2 KB/s | 78.5 KB/s | 71.4–74.0 KB/s |

- 视口改成真实可见区域后，带宽高了约 10–25%，仍在名义预算内：1x 48 KiB/s，3x 96 KiB/s。
- B0 不增加格子流量，3x 时视口延迟反而更低：镜像关时客户端自己步进，`ClientSimFlush` 跳过了 283 帧。
- 其余通过的项：
  - 3x 队列深度 P95：ch0 4、ch3 0；
  - 热格快车道只用了预算的 25 % 以内；
  - 10 % 丢包时恢复耗时 P95 48.6 ms，在一个 RTO 以内；
  - 10 % 丢包下格子漂移，reliable-latest 开时为 6.22 %、关时为 8.40 %，质量误差 0.002 %。
- **唯一失败**：3x、nativemirror=1 时，"单人格子带宽不超过预算"一项是 78540 B/s 对 68795 B/s。
  - 流量本身与镜像关时相同（79172 B/s）。
  - 检查拿整个窗口的平均值，去比窗口结束那一刻调速器的预算。
  - 这个窗口里主机有一帧卡了 165.9 ms，另一窗口最长 98.3 ms。确认包因此晚于 100 ms 的 RTO，被误判丢包 12 个，重发 884 格。
  - ch0 队列随之冲到 35，调速器按严重拥塞降到 0.65 倍，窗口结束时回到 0.70 倍。
  - 令牌桶保证实际发送量不会超过当时的预算，所以这是检查方法的缺陷，加上一次卡顿引起的连锁降速，不是 B0 多发数据。
  - 检查没有放宽，重跑结果见下。

### `sim_edge` 重跑（`r188-s4f-7`）

- **带宽 4 项全过**，governed 预算都是满额：

  | 速度 | 镜像关 | B0 开 | 预算 |
  |---|---|---|---|
  | 1x | 31.6 KB/s | 35.9 KB/s | 48 KiB/s |
  | 3x | 77.0 KB/s | 71.8 KB/s | 96 KiB/s |

  第 1 轮那项失败没有复现。
- **新的 1 项失败**："reliable latest 在 10 % 丢包后漂移不多于 rl=0 对照"。这一轮 rl=1 有 58 个区块元素不一致，rl=0 有 35 个；第 1 轮正好相反（40 对 54，通过）。
  - 原因是检查的前提在 `-Server` 下不成立。主机日志里两次 `[DedicatedModalGuard] Blocked unauthorized SpeedControlScreen.Pause ... <- TestHarness.Execute`：专服守卫拦掉了测试工具在主机上的暂停。两份格子摘要里也都是 `paused=false`，主机和客户端的游戏时间相差 0.6 s。
  - 所以这一项比较的是两张运行中的快照，结果随机。Slice 2 注释里"rl=1 和 rl=0 都是约 30 个区块"很可能也是这个原因。
  - 建议修法（未做）：`-Server` 下改由客户端发暂停请求，走 `GameSpeedSyncer` 的授权路径；比较前检查两端确实已暂停；排空时间加长到不短于最慢一档的间隔（5 s）。
- 同一主机日志：`DedicatedHealth` 的每分钟最大帧 926.7 ms，`gcHeapMB` 约 2000–2100。第 1 轮那次 166 ms 卡顿和这里的长帧都可能是 GC 停顿。

### 大档冒烟（`至冬.sav` 副本 `D:\oni-test\...\zhidong\zhidong.sav`，原版主机监听模式 + 无头客户端，守护存档）

- **第 1 轮（`r188-s4f-3`）的 5 项失败，有 4 项来自脚本缺陷**：
  - 副本保留了线上的分星暂停状态：w4 被离线自动冻结（`worldpause status` 显示 `w4:p=True(Offline)`）。所以 1x/3x 两个窗口量的是一颗冻住的星，4b 流按设计为 0。
  - 共享宇宙里空格（`toggle`）只暂停或恢复当前星。场景以为自己在"全局暂停"，实际把 w4 恢复了，于是定点对比是在 w4 以 1x 运行、两端导出相差 0.4 s 的情况下做的。
  - 修法（`5bc73083`，只改脚本）：测量窗口前先 `worldpause resume` 被测星，并检查它确实在跑；定点对比用 `worldpause global`，即共享宇宙下真正的全局暂停，并检查两端都已暂停；`-NativeMirror 0` 用来做对照。
- **第 2 轮（`r188-s4f-4`，B0 开，w4 运行中）**：
  - 两端 0 个 `[ERROR]`，存档未变。
  - 全局暂停后的定点对比全部通过：
    - 元素 625 格 0 不一致，真空格一致；
    - 建筑 1154 座最大差 0.97 K；物品 504 件最大差 0.77 K；
    - 冷藏等级和大气 11 件全部一致；
    - 辐射 41 格 0 不一致；
    - 日光一致。
  - 4b 三条流合计每客户端约 0.7–0.8 KB/s。辐射流被每秒 768 格的上限卡住（46 次扫描里 `capped` 共 23380），大档上收敛慢一些。
- **B0 对照（第 2 轮对 `r188-s4f-5`，nativemirror=0，两轮主机帧率相同）**：

  | 项目 | B0 开 | 镜像关 |
  |---|---|---|
  | 主机 fps 1x / 3x | 18.5 / 9.8 | 18.4 / 9.8 |
  | 客户端 fps 1x / 3x | 58.5 / 51.3 | 49.8 / **14.7** |
  | 客户端帧 P95 1x / 3x | 26 / 33 ms | 61 / 87 ms |
  | 客户端原生调用 3x（每次平均） | 8.9 ms（0 s 帧） | 48.6 ms（真实步进） |
  | 0 s 刷新 1x（P50 / P95） | 5.4 / 12.8 ms | 11.7 / 54.1 ms |
  | ch0 队列 P95 1x / 3x | 4 / 32 | 4 / 72 |

  - 在线上同款大档上，B0 让 3x 下的客户端从 14.7 fps 回到 51.3 fps。原因是客户端不再自己步进这 16 颗星的原生 sim。
  - 3x 下 ch0 队列 P95 超过 8 是两种模式都有的问题，B0 开时反而更低。这项检查是我加在大档场景里的，不在你的验收清单上。
  - 它和主机帧率有关：本机主机 3x 只有约 10 fps，第 1 轮 188 负载更重时只有 4–5 fps，那时 P95 到了 117。每帧攒下的一批可靠包被采样成队列深度，调速器把它当作拥塞，降速到 0.79 倍。

### `world_timeline`（共享宇宙存档 `OTImmigrationTest.sav`，16 颗星，守护存档，`r188-s4f-6`）

- 47 / 47 通过，两端 0 个 `[ERROR]`，存档未变。
- 两次单星回档都走 **live swap**（Protocol 37），没有回落到 spliced reload：
  - 客户端母星 w1：主机 1423 ms，客户端 611 ms；
  - 主机母星 w0：主机 1016 ms，客户端 357 ms。
- 每次换星后的检查全部通过：
  - B0 在换星期间让路（`framesDuringSwap` +6），换完重新冻结（+53 / +54）；
  - 换星自身的写入走 `LiveSwap` 作用域放行（+53750 / +44408），回调 0 错误，作用域进出平衡；
  - 逻辑合包：客户端丢掉该星的主机值和门时间戳（w1：`valuesForgotten` +1、`doorsForgotten` +1），主机在 ACK 后补关键帧（`liveSwapKeyframes` +1、`keyframeSends` +1）；
  - 热量流：两端都清掉了该星（主机 `swapForgotten` +1972，客户端 +551 / +387），0 错误；
  - 被换星的格子与主机一致：w1 198 个区块、w0 180 个区块，元素 0 不一致，质量误差 0.0 %。
- **暂停星 0 流量**：客户端看着自己暂停的母星 w1，主机 3 倍速跑 10 s，三条流的发送数为 0 / 0 / 0，计为暂停跳过的有 44 / 60 / 21571（建筑 / 物品 / 辐射），期间建筑扫描 11 次。

## 4c 极限工程测试台（子代理在 `feat/s4c-rigs`、`feat/s4c-rigs2` 写，拣入到 `43b385c2`；细节见 `2026-12-18-sim-edge-p2-slice4-4c-rigs.md`）

- 最终一轮 `r188-s4c2-7`：代码 `a3b1cfd8`，同步代码与 `075475c6` 相同，只多了测试工具。原版主机 + 无头 Moono 客户端，仓库存档，每台 60 s，nativemirror 1、0 各跑一轮。
- 结果（end 阶段；t0 和 mid 两个阶段 mirror=1 列没有 FAIL）：

| 类 | mirror=1（判定） | mirror=0（对照，客户端自己步进） |
|---|---|---|
| 1 vacuumfood：真空库、CO2 库、腐坏状态 | 全 PASS。MushBar 240 → 256.83 / 256.75 K，两端同时由 Frozen 变 Refrigerated；CO2 质量差 0.008 % | t0 CO2 差 7.4 %（BAD），mid、end ok |
| 2 liquidlock：液封、薄液 | 全 PASS。元素差 0/83，薄液最大差 1.45 g | ok |
| 3 doorcompress：1.5 s 门压缩封闭腔 | 全 PASS。流体差 0.000 %，3 扇门 378 / 378 次 | ok |
| 4 magmadrip：0.4 s 岩浆滴落 + 换热 | 门计数 **FAIL**（主机 42 次、客户端 43 次）。液滴 473 / 473 个、946 / 946 kg，元素差 0，板、砖最大差 0.242 K | mid 板温差 0.996 K（BAD） |
| 5 pump：液泵 + 第 8 类精细格 | 全 PASS。管道元素差 0/19，精细格 3/3，最大差 0.022 K | ok（0.019 K） |
| 6 boiler：0.2 s 高频相变锅炉 | 门计数 **FAIL**（主机 73 次、客户端 135 次）。元素差 0，相变点附近差 0.005 K，ch0/ch3 队列 P95 2 / 0 | 门 65 / 129 次、相变点附近差 0.81 K，均 BAD |
| 7 逻辑 tick（`scenario_logic_tick`） | failures=0。各窗口上升沿按主机 tick 完全一致，慢窗门冲突 0 | failures=0 |
| 8 管道冻结（`scenario_conduit_freeze`） | failures=0。相位冲突 0，视野内 49 格管道元素全同，最大差 0.025 K | failures=0 |

- 测试工具在 188 上发现并修了 7 处问题，都不改同步行为。主要的几处：
  - 天空是太空区，原生步进会把箱内气体和液体全删掉，改为把箱子设成 zone 0；
  - 砖温改取所在格子的温度；
  - 0.4 s 气闸漏不下岩浆，改加滴落器；
  - `powershell -File` 不会把逗号参数拆成数组。

### 两处真实分歧（没有放宽限值）

1. **短脉冲气闸的开门次数**（boiler 0.2 s、magmadrip 0.4 s；1.5 s 的 doorcompress 每轮都相等）。
   - 两端闩锁完全相同（boiler 312 / 312，magmadrip 86 / 86），即 Slice 3c 的闩锁事件都到了，每个只用一次。
   - 但门自己的状态机在两端各自决定一个短脉冲能不能开门：locked → unlocking 动画 → closed → opening 动画 → open，下一个闩锁在动画中途到达时这次就不开。
   - 主机的 `DoorOpenState` 只在主机门真正开或关时发送（`Door_SetWorldState_Patch`）。主机这次没开，就没有任何包去纠正客户端。
   - **与 B0 无关，也不是本分支带进来的回归**：mirror=0 同样（65 / 129）。线上 `liweijin@a6ebaf72` 的 `DoorHandler` 用的是同一套独立状态机加主机纠正，而且那时客户端的闩锁也是自己算的。
   - mirror=1 下的影响：客户端门动画多开一次；门格子在客户端被挖开、关门时再填回。客户端原生不步进，流体不会流动，测试台验证了格子、元素、质量两端一致。
   - 建议的修法（未做，需要你决定）：冻结模式下客户端门的开关只听主机的 `DoorOpenState`，状态机不再自己决定开门。这会改到所有门的行为，包括复制人通行和手动门，不在合并前塞进来。
2. **砖温度就是格子温度，走单元流普通阈值 2 K**。
   - Slice 3a 的 Fine 档只覆盖相变点 3 K 内、薄液和薄气；Hot 档只覆盖液滴落点周围一圈。B0 下客户端格子温度只靠单元流更新，所以其余固体格最多可差 2 K。
   - `r188-s4c2-6` mirror=1：mid 主机 631.17 K、客户端 630.20 K（0.97 K），end 0.68 K，超过评审的 0.5 K。导热板走 4b 的 0.2 K 档，同期只差 0.016–0.024 K。最终一轮差 0.242 K，通过。所以是间歇性超限。
   - 影响：F3 温度图和悬停提示。客户端上读格子温度的玩法判定都在主机，或已被覆盖（传感器走逻辑合包，腐坏状态走 4b 覆盖）。
   - 是否收紧阈值（视口内的固体格改用 1 K 或 0.5 K，换一些带宽）需要你决定。

## 已知限制

- **B0 下仍冻结、本切片不补的温度**：小动物、植物、复制人体温，以及存储里的非食物物品。客户端显示停在冻结时的值，玩法判定都在主机。
- **格子温度**（含瓷砖）走单元流 2 K 阈值，见上文分歧 2。
- **短脉冲门**：见上文分歧 1。
- **无头客户端视口**：`075475c6` 之前，用无头客户端测的视口层延迟和带宽只覆盖一列窄带。最终数字是修复后重测的，见"188 最终回归"。
- **测试台没跑 `-Server`**。分世界暂停在仓库存档上是 SKIP，改由 `scenario_world_timeline` 在共享宇宙存档上覆盖。
- **大档上客户端的 0 s 刷新不便宜**：
  - 至冬副本上 P50 5.4 ms、P95 12.8 ms，每秒 16–20 次，约占客户端帧时间的 10 %。仓库存档上只有 0.05 / 0.37 ms。
  - 这仍比镜像关时客户端自己步进便宜得多（3x 时 14.7 fps 对 51.3 fps）。
  - 还能再省（建议，未做）：客户端的 0 s 帧只带它正在看的星的区域。
- **低帧率主机**（大档上 4–10 fps）：
  - 每帧攒下的一批可靠包被采样成队列深度，调速器当作拥塞降速；
  - 主机长帧（可能是 GC，堆约 2 GB）让确认包晚于 RTO，被误判丢包后重发并降速。
  - 建议（未做）：队列深度按时间平均或在传输层发出后再采样；RTO 计入主机自己的帧时间。
- **两项检查方法有缺陷**（未改，结论里如实计为失败）：
  - `sim_edge` 带宽检查拿窗口平均去比窗口结束那一刻的调速器预算；
  - `-Server` 下丢包漂移对照的暂停被专服守卫拦掉。

## 需要复审的决定

1. **腐坏状态由主机决定**：`Rottable.RefrigerationLevel`、`AtmosphereQuality` 两个静态方法加前缀。在镜像客户端上，只要持有主机下发的状态就直接返回主机值。
   - 状态的失效条件：物体销毁、45 s 未刷新、换星、读档、镜像关闭。
   - 不这样做的话，状态取决于临界点附近的格子温度，最多差 2 K，就做不到"100 % 一致"。
2. **辐射改为覆盖层**（`RadiationOverlay`）：客户端直接写当前 `Grid.radiation`，每次 `StepTheSim` 重新指向缓冲后再写一遍，不再发 `ModifyRadiationOnCell` 差量。原因是 elapsed 为 0 的原生帧不会合入差量，188 实测确认。
3. **`AirConditioner` 精细格反注册挂在 `BuildingComplete.OnCleanUp` 前置上**：`AirConditioner` 没有自己声明的 `OnCleanUp`，直接 patch 会落到 `KMonoBehaviour.OnCleanUp`，也就是所有组件。
4. **客户端上报的视口改用 `GridVisibleArea`**：会影响所有视口层（格子、管道、4b）和带宽。原版带窗口客户端上两者是同一台相机，行为不变；无头客户端从一列窄带变成真实可见区域。
5. **活动建筑写温度后立即 `UpdateSimState`**：原版要等下一次 `Sim200ms`，暂停时这一步不跑。计数为 `activeFlushes`。
6. **写白名单拦住客户端本地放热**（`ModifyEnergy`、`ModifyBuildingEnergy`、`ModifyElementChunkEnergy`）：客户端建筑和物品的温度只来自 4b。代价是限制第 1 条里的那些温度冻住。
7. **`nativemirror` 在本分支默认开**。运行时可用 `synccfg nativemirror=0` 回退，约 120 个原有客户端守卫保留不动。
8. **`scenario_world_timeline` 改为接受 live swap 或回落到 spliced reload**：Protocol 37 之后母星单星回档走 live swap，原脚本一直在等 `LoadScreen.DoLoad`，这条路径此前没有运行时覆盖。
9. **两处分歧都不在本切片修**：门建议放到下一切片；格子温度阈值保持 2 K，是否收紧待你决定。
10. **`scenario_bigsave` 的修正**（`5bc73083`）：先恢复被测星，并用 `worldpause global` 做全局暂停。上面的大档结论用的是修正后的第 2 轮，第 1 轮的失败和原因都已列出。
