# Slice 4b：建筑 / 物品温度、腐坏状态、辐射场三条热量流（2026-12-19，`feat/s4b-thermal`，基于 `feat/sim-edge-p2@48ab37ae`，协议仍为 39）

## 结论

- 3 个代码提交：`d098340b`（纯逻辑 + 14 个核心测试）、`4cf9ce0f`（主机扫描 / 客户端应用 / Rottable 前缀 / 挂钩）、`63f1d38a`（netstats + TestHarness）。新包 `ThermalSyncPacket`，协议号不变（`ProtocolCompatibility` 已加一行注记）。
- 8ka 门禁（`63f1d38a`）全部通过：3 个工程 0 错误、`NEWWARN 0`，核心测试 770 / 770（基线 756 + 新增 14），Cecil 审计 1357 个补丁类 0 未解析、`AUDIT_ERRORS=0`，web panel 9 / 9。188 运行时未测（归 lead），检查项列在末尾。

## 设计

- **为什么**：4a 的 B0 让客户端原生帧 elapsed=0，建筑温度、物品温度和 DLC1 辐射场只有主机的原生步在动，所以主机按客户端视口推送。
- **主机**（`ClientNativeMirror.HostStreams`）：`LogicStateSyncer.LateUpdate` 里三条扫描各 1 Hz、错开 1/3 s（`ThermalScanClock`，每帧最多一条），对每个 Ready 客户端的视口外扩 8 格，与该客户端的影子比较（`ThermalPeerShadow` / `ThermalCollector`），不可靠发送。
  - 建筑：`GameScenePartitioner.completeBuildings`；只取有结构温度的（`Def.UseStructureTemperature`，排除瓦片的 `TileTemperature` 和 bypass 的门，它们就是格子温度，格子流已覆盖）；键 = 原点格 + `ObjectLayer`（与 `EntityReconciler` 的建筑键一致）；> 1.0 K 发，热格子（`HotCells`）和控温建筑 0.2 K。控温建筑 ID 全部取自反编译 `*Config.ID` 并逐个核对：`AirConditioner`、`LiquidConditioner`、`LogicTemperatureSensor`、`Gas/Liquid/SolidConduitTemperatureSensor`、`TemperatureControlledSwitch`、`ThermalBlock`、`SpaceHeater`、`LiquidHeater`、`IceCooledFan`、`IceMachine`、`LiquidCooledFan`、`Refrigerator`。
  - 物品：`pickupablesLayer` 的散落物（`EntityReconciler.Counts`：有 NetId，排除小动物 / 复制人 / 穿戴物）加 `storedPickupablesLayer` 里的食物（Rottable 或 Edible）；键 = NetId；> 1.0 K，食物任一值在 255.15 / 277.15 K ±2 K 内用 0.2 K，跨越阈值必发；Rottable 附带主机的 `RefrigerationLevel` / `AtmosphereQuality`（1 字节），状态变化不看 ΔT 必发。
  - 辐射（仅 `DlcManager.IsExpansion1Active()`）：视口格子；|ΔR| > max(5, 5 %) 或 0 ↔ >0；缩得很远时每客户端每次最多读 32768 格，按行轮转。
- **客户端**（`ClientNativeMirror.Active`），全部在 `ClientSimWriteFilter.Enter(MirrorWriteScope.Thermal)` 里：建筑 `Grid.Objects[cell, layer]` → `PrimaryElement.Temperature = T`（`StructureTemperatureComponents.OnSetTemperature`：非活动建筑立即 `ModifyBuildingHeatExchange`，活动建筑下一次 `Sim200ms`）；物品 `NetworkIdentityRegistry.TryGetQuiet` → `PrimaryElement.Temperature = T`（`SetElementChunkData`）；辐射 `ModifyRadiationOnCell(cell, target − expected)`。写入后 `ClientSimFlush.MarkApplied`，两次原生调用后可见。正在换世界的矩形内的记录丢弃（`swapHeld`）。
- **Rottable 前缀**：`Rottable.RefrigerationLevel` / `AtmosphereQuality`（静态、Rottable 自己声明）在镜像客户端、且持有主机状态时直接返回主机值，所以保鲜 / 冷藏 / 深冻状态、状态栏和腐坏修正 100 % 跟主机。物体销毁、45 s（客户端非暂停时间）未刷新、换世界、读档、镜像关闭时丢弃。

## 包格式（`ThermalCodec`，正文 ≤ 900 B）

- 头：byte 流类型 + varuint 该流扫描序号 + varuint 记录数。客户端丢弃比上次旧的扫描（同一扫描的分包都收；回退 ≥ 1000 视为主机重启）。
- 建筑：键 = layer << 25 | cell，升序差分 varuint + varint 0.05 K 步（≤ 819 K 两字节）：一排相邻建筑约 3 B / 条。
- 物品：int32 NetId + varint（温度步 << 1 | 有腐坏状态）[+ 1 字节状态]：6 B / 条，食物 7 B。
- 辐射：升序格子差分 varuint + varint 0.1 rad 步；0 值后跟游程长度：约 3 B / 条，一行 0 约 3-4 B（一整屏 80 行 0 约 320 B）。

## 关键决定

1. **辐射的「未知」不等于 0**：客户端的辐射场来自存档（或镜像打开前自己算的），所以每个客户端有一张 confirmed 位图：从没告诉过它的格子连 0 也发（零通道单独限 8192 格 / 次，游程编码很便宜）；0 在老化时重发一次后遗忘，之后默认 0 成立；被剪枝的格子和换世界矩形内的格子重新变成未知。
2. **老化按扫描次数**：30 次（≈30 s）重发一次修复不可靠丢包，64 次没再发（出视口）就剪掉，暂停世界的条目不剪；全局暂停时不扫描，老化也不走。
3. **暂停**：分世界暂停严格 0 流量（不发、不老化、影子不动，`Hold` 只计数）；全局暂停只放行「游戏跑过之后的第一次扫描」（覆盖暂停前最后不到 1 s 的变化和短暂恢复），之后 0 流量。
4. **上限**：建筑 384、物品 256、辐射 768 条 / 客户端 / 秒，超了按优先级留：状态变化 / 跨阈值 / 0↔>0 = 100 + |Δ|，Δ 超阈值 = |Δ|，未知 = 4，老化 = 0.01 + |Δ|；被裁掉的不进影子，下一秒再来。
5. **影子**：只有交给传输层成功的条目才进影子；客户端断开或非 Ready、镜像关闭、读档时整份清空；`LiveWorldSwapService` Phase 5 第 7 步 `ThermalSync.OnWorldLiveSwapped`：主机清掉每个客户端该世界的条目和该矩形的 confirmed 位，客户端清掉矩形内的辐射覆盖层和腐坏状态；客户端没 ACK 前主机对它不发该世界。
6. ~~**辐射期望值**（`RadiationExpectation`）~~：已被 `RadiationOverlay` 取代并删除。188 实测 elapsed 为 0 的原生帧不会合入 `ModifyRadiationOnCell` 差量，客户端改为直接写 `Grid.radiation`，见总文档 `2026-12-18-sim-edge-p2-slice4.md`「4b 合入后的修正」。

## 共享文件挂钩点（便于 cherry-pick）

- `ONI_Together/Networking/Components/LogicStateSyncer.cs:105`（`ResetOnLevelLoad`）、`:180`（`LateUpdate`）。
- `ONI_Together/SharedUniverse/LiveWorldSwapService.cs:1706`（Phase 5 第 7 步，`ConduitFlowSyncer.OnWorldLiveSwapped` 之后）。
- `ONI_Together/DebugTools/NetStats.cs:177`（reset）、`:322`（`report["thermalSync"]`）。
- `ONI_Together/DebugTools/TestHarness.cs:416-419`（`case "thermal":`）。
- `ONI_Together/Networking/ProtocolCompatibility.cs:244`（协议 39 注记一行）。
- `tests/ONI_Together.Core.Tests/ONI_Together.Core.Tests.csproj:64-65`、`Program.cs:68`。

## 验证（8ka）

- 传输：`git bundle create /tmp/c188/s4b.bundle dcd51dca..feat/s4b-thermal` → `scp` → `~/oni-build/wt-s3b` 里 `git fetch` + `git checkout -B feat/s4b-thermal`。
- 门禁：`bash ~/oni-build/gate-s3.sh s3b feat/s4b-thermal > ~/oni-build/gate-s4b.log`，结果：
  - `BUILD ONI_Together exit=0 errors=0 warnings=270`，`NEWWARN ONI_Together: 0`；API `errors=0`、`NEWWARN 0`；DedicatedServer `errors=0`、`NEWWARN 0`。
  - `RESULT 770 passed, 0 failed`。
  - `Audited 1357 [HarmonyPatch] classes -> 0 unresolved`，`mod member refs into game assemblies = 11781, unresolved = 0`，`AUDIT_ERRORS=0`。
  - `WEBPANEL typecheck / build / test exit=0`，`# pass 9`、`# fail 0`。
  - `ONI_Together.dll` sha256 `be6f0a060f0e4b60cd915a4dc994f3acd0ee47ad87f46b10dd5a3d481cdb38e5`（8324608 B）。
- 反编译核对（8ka `/tmp/dc-s3c/full`）：`Rottable.RefrigerationLevel(IRottable rottable)` / `AtmosphereQuality(IRottable rottable)` 是 Rottable 自己声明的静态方法；瓦片 `UseStructureTemperature = false` 且用 `TileTemperature`；`Door` 关门时 `StructureTemperatures.Bypass`；控温建筑 ID 见上。

## 未完成 / 风险

- 运行时（188）全部未验证。
- 不在 4b 范围、B0 下客户端仍会冻结的温度：小动物、植物、复制人体温、存储里的非食物物品。
- 活动建筑（有自发热）要等客户端下一次 `Sim200ms` 才进原生；若同帧 `OnActiveChanged` 用旧原生值覆盖 InternalTemperature，靠 30 s 老化修复。
- `OnSetTemperature` 对非活动建筑会在 Thermal 作用域里顺带发出 `pendingEnergyModifications`（正常为 0）。
- 新客户端首屏：建筑 / 物品首次全部按「未知」发，受上限约束要几秒才填满；辐射零通道 8192 格 / 秒。

## 188 运行时检查项

1. `netstats`：主机 `thermalSync` 三条流 `scans` ≈ 1 / s，`entriesSent` / `bytes` / `capped`；客户端 `applied` 增长，`notFound`、`stale`、`invalid` ≈ 0，`errors` = 0。
2. 同一镜头区域主机 / 客户端各跑 `thermal TAG`，对比 buildings / items / radiation：|ΔT| ≤ 1 K（控温建筑、热格子 ≤ 0.2 K），`held = true` 的食物 level / atmosphere 完全一致。
3. 客户端 F3 温度覆盖层、建筑 / 物品温度提示随主机变化（加热器、液冷机、冰箱）。
4. 冰箱内食物、-18 °C / 4 °C 附近的食物：客户端的「冷藏 / 深冻 / 无菌大气」状态与主机一致。
5. 暂停一个世界：该世界 `skippedPaused` 增长、该世界无流量；全局暂停：`pausedScans` 增长、一次扫描后 `bytes` 不再增长。
6. 单星回滚（live swap）：主机 `swapForgotten`、客户端 `swapHeld`；ACK 后该世界按 `unknown` 重发。
7. `synccfg nativemirror=0`：主机 `resets` +1、流停止；再开：重新从未知开始。
8. DLC 辐射：`fields TAG` 主客 radSum / hash 一致；帧时间无 >2 ms 的扫描尖峰；稳态带宽每客户端应 < 1-2 KB/s。
