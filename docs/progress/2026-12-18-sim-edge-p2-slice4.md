# Sim-Edge P2 Slice 4：B0 客户端原生镜像 + 温度/辐射补同步 + 极限工程验收

分支 `feat/sim-edge-p2`，协议号 39（未发版，新增包改指纹），未合并、未推送、未打朋友包。

## 结论

（收尾时填写）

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
