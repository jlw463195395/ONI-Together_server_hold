# Slice 4c：极限工程运行时测试台（rigs）— 进度

## 结论（2026-12-19，阶段 1）

- 分支 `feat/s4c-rigs`（基于 `feat/sim-edge-p2@e46889a1`）：6 个测试台 + 测量/比较命令 + `scenario_extreme.ps1`，第 7、8 类复用现有场景加 `-NativeMirror`。只加测试工具，不改同步行为，协议仍为 39，无 Harmony 补丁。
- 8ka 门禁：见文末「验证」。
- **全部运行时行为尚未在 188 验证**（阶段 2）。纯比较逻辑有 core tests（`RigCompareTests`，10 项）。

## 文件

| 文件 | 内容 |
|---|---|
| `ONI_Together/DebugTools/RigHarness.cs` | `rig` 命令分发；找空地、封箱、刷格、即时建造、物品、门、定时器 |
| `ONI_Together/DebugTools/RigLayouts.cs` | 6 个测试台的地图与零件；`rig make` |
| `ONI_Together/DebugTools/RigProbe.cs` | `RigRuntime`（每帧计数：门、液滴）；`rig watch/dump/compare` |
| `Shared/Sync/RigCompareRules.cs` | 纯比较逻辑与评审限值（无游戏类型） |
| `tests/ONI_Together.Core.Tests/RigCompareTests.cs` | core tests |
| `tools/runtime-harness/scenario_extreme.ps1` | A/B 场景 |
| 共享文件（最小改动） | `TestHarness.cs` 一个 `case "rig"`；`Program.cs`、测试 csproj 各一行；`scenario_logic_tick.ps1`、`scenario_conduit_freeze.ps1` 加 `-NativeMirror`（默认 -1 不变） |

## 机制

- **封箱**：主机 `SimMessages.ReplaceElement`（沙盒笔刷同一调用）刷 Unobtanium 墙（不可破坏、导热 0）与真空内部。`rig find` 用前缀和找世界内无任何对象、无 Unobtanium、不在顶部边界带的矩形，真空天空优先（代价：真空 0、气体 1、液体/固体 8），从上往下取第一个代价 0 的；已登记的测试台外扩 2 格避让。
- **即时建造**：主机 `BuildingDef.Build`（与 `RocketCommands.BuildPad` 相同）+ 已完工工地会发的 `BuildCompletePacket`；客户端照包 `def.Build`，不校验位置（避免格子还没同步到时建失败）。电线/逻辑线/管道按集合内相邻格设连接（`KAnimGraphTileVisualizer.Connections`，同 `Constructable.FinishConstruction`），连接标志随包发出。
- **物品**：`KInstantiate` 后、激活前设温度，主机 `Pickupable.OnSpawn` 的通告带质量与温度；`rig make` 1.5 s 后再放（格子已存在）。
- **门计数**：每帧采样 `Door.IsOpen()` 与控制状态（门两次变化至少隔 0.5 s 关门延迟），不挂钩；客户端门被重建时按格子重新绑定。
- **液滴计数**：每帧读 `FallingWater.physics`；粒子只受重力、x 终生不变，上一帧没有的 x 即新粒子；同帧同列的新粒子算 1 个事件（一次 `AddParticle` 会拆成多个粒子，主机与客户端拆法随机，故比质量与事件数，不比粒子数）。
- **测量**：主机 `toggle` 暂停，两端都 `paused=True` 后等 2 s，两端 `rig dump`，主机 `rig compare`，再取消暂停。门/液滴计数只在 end（定时器保持关闭并等待 `-SettleSeconds` 后）检查，mid 只打印。
- **4b 建筑温度流检测**：比较时带上 t0 的两端 dump；主机板温变化 > 0.5 K 而客户端变化 < 0.05 K → `stream=absent`，板温检查记 SKIP（Slice 4b 未合入时的预期）；客户端跟随 → `present`，按 0.5 K 检查。物品同理：主机温度变了而客户端没变的物品不计冷藏级别不一致，单独 SKIP 提示需要 4b。

## 命令（格子可写索引或 `x,y`）

```
rig find W H [WORLD]                         空矩形 -> rect=X0,Y0,X1,Y1
rig box X0 Y0 X1 Y1 [WALL] [TEMPK]           封箱：边框 WALL（默认 Unobtanium），内部真空
rig paint X0 Y0 X1 Y1 ELEMENT KG [TEMPK]     逐格刷元素/质量/温度
rig item CELL PREFAB [TEMPK] [UNITS]         放物品（食物等）
rig place PREFAB CELL ELEMENT [ORIENT] [TEMPK]   即时建造
rig wire PREFAB ELEMENT CELL CELL ...        相连的 Wire / LogicWire / LiquidConduit
rig door CELL auto|open|locked               QueueStateChange（门补丁同步）
rig timer CELL ON OFF                        定时传感器开/关秒数
rig make KIND [X Y] [as=NAME] [world=W] [on=S] [off=S] [force]   整台（定时器保持关闭）-> rig_NAME.json
rig run NAME [ON OFF] | rig hold NAME | rig list | rig info NAME
rig watch X0 Y0 X1 Y1 | off                  两端：每帧门与液滴计数（重置）
rig dump TAG X0 Y0 X1 Y1                     两端：格子、建筑、门、物品/腐烂、管道、液滴 -> rigdump_TAG.json
rig compare HOST_JSON CLIENT_JSON TAG [phase=t0|mid|end] [base=H0,C0]   -> rigcmp_TAG.json + 一行摘要
```

## 六个测试台（`U` 墙，`.` 真空，`D`/`T` 门/砖下的格子；y 从下往上，左下为原点）

### 1 vacuumfood（15×7）真空库 / CO2 库
```
UUUUUUUUUUUUUUU
U.....UcccccccU   c = CO2 1.5 kg 270 K
U.....UcccccccU
U.....UcccccccU
U.....UcccccccU
UF.F.FUcFcFcFcU   F：MushBar 240 K、Meat 266 K、CookedMeat 300 K（两库各一套，x=1,3,5 / 8,10,12）
UUUUUUUUUUUUUUU
```
限值：主机真空而客户端非真空的格数 = 0；每件食物 `Rottable.RefrigerationLevel` 与 `AtmosphereQuality` 两端相同；CO2 库气体质量 1 %；主机真空库无气体（两模式）。

### 2 liquidlock（17×8）液封
```
UUUUUUUUUUUUUUUUU
UoooooooUhhhhhhhU   o = O2 1 kg，h = H2 0.5 kg
...（共 5 行）
U12345UabcU67890U   1-5：水 50/150/300/450/700 g；6-0：石油 700…50 g；a b c：坑中水滴 15/30/45 g（墙下的 3 格坑）
UUUUUUUUUUUUUUUUU
```
限值：元素 0 差；液体每格质量误差 ≤ max(1 g, 2 %)；液封不破：left 区无非 O2 气体、right 区无非 H2 气体（主机：两模式；客户端：mirror）。

### 3 doorcompress（12×9）门压缩封闭腔
```
UUUUUUUUUUUU
UccccccccccU   c = CO2 2 kg
UccccccccccU
UccccccccccU
UUDDUUUDDUUU   两扇横向气闸（PressureDoor R90，钢）
UooooDoooooU   o = O2 1 kg；中间竖向气闸（立在水里）
UwwwwDwwwwwU   w = 水 400 kg
UwwwwUwwwwwU
UUUUUUUUUUUU
```
一个定时器（1.5/1.5 s，铜）经逻辑线驱动三扇门，DevGenerator 供电。限值：封闭腔（内部全部）流体总质量与主机差 ≤ 1 %；每扇门开/关次数相等（end）；主机门在动（两模式）。

### 4 magmadrip（7×12）0.4 s 岩浆滴落 + 换热
```
UUUUUUU
UmmmmmU   m = 岩浆 600 kg 2000 K（3 行）
UUDDUUU   横向气闸 R90（钢，1900 K 建造，防止冷门冻住岩浆）
U.....U   竖井 5 格（定时器 (5,6)、DevGenerator (5,5)，钢线穿过滴落列）
U.....U
U.....U
U.....U
U.....U   (2,2)(3,2)：导热板 ThermalBlock（钢）
UUTTUUU   (2,1)(3,1)：钢砖 MetalTile
UUUUUUU
```
定时器 0.4 s 开 / 4 s 关（门关延迟 0.5 s，关得太短门不会关）。限值：门计数相等；液滴（质量 5 %、事件 max(1, 10 %)）；元素 0 差（岩浆/火成岩）；板与砖温差 ≤ 0.5 K（4b 缺失时 SKIP）；主机有滴落（两模式）。

### 5 pump（14×9）液泵 / 单元素分离
```
UUUUUUUUUUUUUU
U......T.....U   T：钢砖，管道从这里穿过隔墙
U......U.....U
UppppppU.....U   p = 石油 500 kg
UppppppU.....U
UwwwwwwU.....U   w = 水 600 kg；液泵 2×2 在池底 (2,1)
UwwwwwwU.....U
UwwwwwwU..V..U   V：液体出口 (10,1)
UUUUUUUUUUUUUU
```
限值：出口管道每格元素 0 差；pool / outlet 两腔质量 1 %；主机出口腔在进液（两模式）。

### 6 boiler（9×12）高频相变锅炉
```
UUUUUUUUU
UoooooooU   O2 气袋：定时器 (1,10)、DevGenerator (2,10)
UwwwwwwwU   水 500 kg 300 K
UwwwwwwwU
UUUDDUUUU   横向气闸 R90，0.2 s 开 / 1.0 s 关
U.......U   蒸汽室（初始真空）
...（共 5 行）
UIIIIIIIU   铁 1000 kg 1000 K
UUUUUUUUU
```
限值：元素不一致 ≤ 0.1 % 非墙格（小箱子即 0）；距相变点 3 K 内的格子 |ΔT| ≤ 0.3 K；主机 netstats `cellSync.clients[].reliableLatest` 的 ch0 / ch3 队列深度 P95 ≤ 8；主机有蒸汽（两模式）。

## 7、8 类

- `scenario_logic_tick.ps1 -NativeMirror N`：客户端进游戏后主机 `synccfg nativemirror=N` 并等客户端生效，其余不变。
- `scenario_conduit_freeze.ps1 -NativeMirror N`：同上；结束前暂停，`rig dump` 移动最多的 16×16 块周围 ±10 格的管道，检查每格管道元素相同、精细管道格（温度传感器/恒温器附近）|ΔT| ≤ 0.1 K；没有精细格则 SKIP。
- `scenario_extreme.ps1 -Steps rigs,logictick,conduitfreeze`：测试台会话结束后在同一进程依次跑（各自起实例、查日志、存产物）；mirror=0 的结果只打印（对照）。

## 用法

```
scenario_extreme.ps1 [-Rigs vacuumfood,pump] [-Seconds 60] [-NativeMirror 1|0|both] [-Server] [-Save PATH [-Claim]]
                     [-Steps rigs,logictick,conduitfreeze] [-World N] [-SettleSeconds 5] [-AllowErrorPattern ...]
```
输出：`MAKE`、`RIG <name> mirror=<n> <phase> :: <指标>`、逐项 `PASS/FAIL/SKIP/INFO`、`QUEUE`、`NOTES`（前 16 个不一致），最后 `RESULT failures=N`；任一 Player.log 出现 `[ERROR]` 即失败。

## 尚未验证（阶段 2 在 188 上做）

1. 天空里是否找得到空矩形；Unobtanium 墙在客户端是否正确出现（单元流 + 结构写入）。
2. 客户端照 `BuildCompletePacket` 建门/砖/线/泵后网络是否连通（逻辑线、电线、管道连接标志）；DevGenerator 供电、定时器保持/运行。
3. 液滴计数假设（x 不变）与事件数在两端的一致程度；10 % 容差是否够。
4. end 阶段门计数是否严格相等（保持 + 5 s 是否足够收敛）。
5. 岩浆是否在门上方或竖井里过早凝固堵住；气闸 1900 K 建造是否被客户端照样建出（包里带温度）。
6. `-Server`（专用服）下暂停是否被策略放掉（会打 WARN 并在线测量）。
7. CO2 库里 240 K 的 MushBar 升温跨越 255.15 K：4b 之前预期 SKIP「需要 4b」，4b 合入后应 PASS。
8. 第 8 类：存档里移动最多的块附近是否有精细管道格。

## 验证（8ka）

`gate-s3.sh s3c feat/s4c-rigs`，代码最终提交 `d1945e69`（之后只改了脚本与文档）：

- BUILD ONI_Together / ONI_Together_API / ONI_Together_DedicatedServer：exit 0，errors 0，NEWWARN 0 / 0 / 0
- core tests：766 passed, 0 failed（新增 `RigCompareTests` 10 项）
- Harmony/Cecil 审计：1355 个 `[HarmonyPatch]` 类 0 unresolved，11838 处游戏成员引用 0 unresolved，`AUDIT_ERRORS=0`
- web panel：typecheck / build / test exit 0，pass 9 fail 0
- `ONI_Together.dll` sha256 `3d34a337667c74b7e2484b9a1e7f3cca3c7128e6170a4ac4d5bb013850459996`（8348160 字节）
- 三个 `.ps1` 用 PowerShell 解析器检查语法：0 错误（只做了静态解析，未运行）。
