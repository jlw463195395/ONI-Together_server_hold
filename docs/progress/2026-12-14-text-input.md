# 2026-12-14 客机打字被打断（fix/text-input）

分支 `fix/text-input`，基于 `origin/liweijin`（`15c4195a`，协议 32）。线格式未改，协议号不变。

## 结论

客机上，所有 TMP 输入框（小人/建筑重命名、日程名、Codex 搜索、聊天）每约 2 秒就被踢掉一次焦点。原因是游戏速度同步：

1. 主机（含 188 专服）`GameSpeedSyncer.Update` 每 `FORCE_SYNC_INTERVAL = 2.0` 秒向全部客机发一次 `RpcApplySpeed(当前速度)`，速度没变也照发（`GameSpeedSyncer.cs:40`、`:435-457`）。
2. 客机 `RpcApplySpeed` 在未暂停时无条件调用 `SpeedControlScreen.SetSpeed(speed)`（`GameSpeedSyncer.cs:420-425`；旧的 `SpeedChangePacket.cs:69` 同理）。
3. 原版 `SpeedControlScreen.SetSpeed` 对当前速度按钮调用 `KToggle.Select()`；`Unpause` 末尾也会调 `SetSpeed(speed)`。
4. `Selectable.Select()` 会调用 `EventSystem.SetSelectedGameObject(速度按钮)`，正在输入的 `TMP_InputField` 收到 `OnDeselect`，然后执行 `DeactivateInputField`：
   - 输入框关闭（重命名以半截文字提交）；
   - `Input.imeCompositionMode` 回到 `Auto`。
5. Moono 的 IME 桥（`OniMoono.Desktop.Win32Ime.Apply`，每帧在 `GlfwPlatform.PollEvents` 开头调用）只在 `imeCompositionMode == On` 时挂接 IME。下一帧变成 Auto 后：
   - 调 `ImmNotifyIME(CPS_CANCEL)` 丢掉拼音组合串；
   - 调 `ImmAssociateContext(hwnd, 0)` 摘掉 IME。

   之后再按的字母直接变成游戏快捷键。

这是联机专有问题，并且只在客机上出现（主机只在有人改速度时调 `SetSpeed`）。单机下 `SetSpeed` 只在玩家亲手改速度时调用，而打字时快捷键已被屏蔽，所以单机不受影响。原版 Mono 客机同样会被抢焦点，并非 Moono 特有；Moono 只是额外把组合串一起丢掉。

## 证据（逐条假设）

| # | 假设 | 结论 | 代码证据 |
|---|---|---|---|
| 1 | Mod 自己的 UI 周期性抢焦点 | 排除 | 详见下方第 1 条 |
| 2 | 同步包触发 UI 重建 | **证实：速度同步** | 详见下方第 2 条 |
| 3 | Mod 快捷键用 `Input.GetKeyDown` 抢输入 | 排除 | 详见下方第 3 条 |
| 4 | 输入法补丁副作用 | 不是根因，保留 | 详见下方第 4 条 |
| 5 | 主线程卡顿丢键 | 无证据 | 详见下方第 5 条 |
| 6 | 其他机制 | 两处新发现 | 详见下方第 6 条 |

1. **Mod UI 抢焦点：排除。**
   - Mod 代码里没有任何 `SetSelectedGameObject`。
   - `ActivateInputField`/`Select` 只出现在聊天框 `FInputField2.OnShow/OnEditStart`（`FInputField2.cs:137,164-165`），只在玩家打开聊天时触发。
   - `KScreenManager.RefreshStack` 只给屏幕栈排序，不动选中对象（反编译 `KScreenManager.RefreshStack`）。
   - `UnityChatBoxUI.Update` 只读状态（`UnityChatBoxUI.cs:326-330`）。
   - `WorldTimelineUi.OnGUI` 是 IMGUI，但 Moono 的 `InputEvents.Add` 把事件分别放进 `pending`（给 `Event.PopEvent`）和 `forGUI` 两个队列，OnGUI 拿不走 TMP 的按键。
2. **同步触发 UI 重建：证实（速度同步），见上文。**
   - 其余路径都已有防护：
     - 名字同步走 `RefreshIfSelected`，被 `IsAnyTextInputFocused` 挡住（`Utils.cs:313`）；
     - DetailsScreen 的 `Refresh/UpdateTitle/RefreshTitle` 有守卫（`DetailsScreen_Patches.cs:74-106`）；
     - 日程有 `HasActiveRenameInput`；
     - `BuildingConfigPacket.cs:374`、`InteractionAndDlcHandler.cs:143`、`SettingCommands.cs:185` 各有守卫。
   - Mod 从不碰 `CodexScreen`。Codex 搜索也被打断，说明根因必须是全局机制，速度同步正好符合。
   - 游戏里其他会程序化 `Select()` 的地方，这次的全局守卫一并覆盖：
     - `PriorityScreen.RefreshButton`
     - `ToolMenu.SetToggleState`
     - `KIconButtonMenu`
     - `KTabMenuHeader`
3. **Mod 快捷键抢输入：排除。**
   - 所有 `Input.GetKeyDown` 都是 修饰键+F 键组合：
     - `DebugMenu` Shift+F2、`NetworkStatisticsMenu` Shift+F1、`SyncHud` Shift+F3；
     - `NetworkingOverlayPatches` Shift+F5；
     - `WorldTimelineUi` / `QuickCheckpointService` 的 Ctrl+F9，带输入守卫。
   - 其余只是读取：`PingManager` 读 Ctrl，`CursorManager` 读 DragStraight。
   - Moono 的 `InputState.KeyDown` 是只读查询，不消费事件。
4. **输入法补丁副作用：不是根因，保留。**
   - `OnUpdateSelected` Postfix 的 `eventData.Use()` 只拦 StandaloneInputModule 的导航和 Submit。
   - `OnSubmit` 只拦事件驱动、且输入框已聚焦时的提交。
   - `KeyPressed` 只改组合结束 1 帧内的 Return/Enter/Escape。
   - Moono 用的 GLFW 是 3.5.1（`glfw3.dll` 版本串），被 IME 处理的键是 `VK_PROCESSKEY`，GLFW 直接丢弃，组合期间这些键不会到 TMP。上屏文字走 `InputStateFeed.Text`，变成只带字符的 KeyDown，补丁不碰这类事件。
   - 这些补丁单机也生效，而单机没有问题。
5. **主线程卡顿丢键：无证据。**
   - `Player.log` 里没有卡顿记录。
   - Moono 的事件按顺序排队，`InputEvents.EndFrame` 在 TMP 取完事件后才清队列，卡顿只会延迟，不会丢键。
   - 新诊断里带了 `dtMs`，用来间接佐证。
6. **其他发现：**
   - **旧 `[RenameDiag]` 为什么 0 次。** `DebugConsole.Log` 走 `Debug.Log`，会写进 `Player.log`（本机 log 里 `[ONI_Together]` 有 4161 行）。但焦点是在 `EventSystem.SetSelectedGameObject` 内部被抢走的，执行 deselect 时 `currentSelectedGameObject` 还是重命名框本身（反编译 `EventSystem.SetSelectedGameObject` 先 Execute deselect、后赋值）。旧过滤条件 `selected == inputField && compLen == 0` 因此把每次抢焦点都当成正常回车，直接 return。本机已装的 DLL（12-14 15:32）确实包含这个探针。
   - **Moono 下失焦会连带丢组合串。** 原因见 `Win32Ime.Apply`。

## 修复（提交 `fix/text-input`）

- `ONI_Together/Patches/KleiPatches/TextInputFocusGuard.cs`（新增）
  - `Selectable.Select` 前缀：当文本框占着键盘（`Utils.IsAnyTextInputFocused()`），且目标不是文本框、也不是当前选中对象时，跳过这次程序化 `Select()`，打 `[TextInputGuard]`（前 3 条，之后每 60 秒最多 1 条，附累计数）。玩家点击走指针事件，直接 `SetSelectedGameObject`，不经过 `Select()`，所以点击行为不受影响。
  - `TextInputDiagnostics`：
    - `TMP_InputField.DeactivateInputField(bool)` 前缀：已聚焦、且本帧没有 回车/Esc/Tab/鼠标/切窗口 时，打 `[TextInputDiag] focus-lost (not by the player)`；
    - `TMP_InputField.SetText` 前缀：已聚焦时被外部改文字，打 `[TextInputDiag] text-rewritten while focused`；
    - 每帧检查（挂在 `KInputManagerPatch.Prefix`）：组合串从非空变空，且 `imeCompositionMode != On`，打 `[TextInputDiag] ime-composition-dropped`。
    - 每条都带：调用栈、最近 500 ms 分发过的包和 RPC 名、KScreenManager 栈顶 3 个屏幕、当前选中对象和新选中对象、`inSession/isHost/frame/dtMs`。
    - 限频：失焦前 5 条，之后每 10 秒 1 条；改文字和组合串各前 3 条，之后每 30 秒 1 条。
    - 包和 RPC 名通过只读前缀采集，挂在 `PacketHandler.Dispatch` 和 `Shared.OxySync.NetworkBehaviour.InvokeClientRpc/InvokeTargetRpc` 上。**同步包文件一行没改**，只加了这些运行时只读钩子。
- `ONI_Together/Patches/InterfacePatches/DetailsScreen_Patches.cs`：删掉失效的 `[RenameDiag]` 探针，换成上面的通用诊断。
- `ONI_Together/Patches/KleiPatches/KInputManagerPatch.cs`：每帧调用 `TextInputDiagnostics.Tick()`。
- `Shared/UI/TextInputFocusRules.cs`（新增，纯逻辑）：
  - `ShouldBlockProgrammaticSelect`
  - `IsUserInitiated`
  - `IsCompositionDropped`
  - `DiagRateLimiter`
  - `RecentNameRing`
- `tests/ONI_Together.Core.Tests/TextInputFocusTests.cs`：9 条用例，已挂进 csproj 和 `Program.cs`。

## 门禁（8ka，`~/oni-build/wt-text`，`DOTNET_ROLL_FORWARD=Major`）

| 项 | 结果 |
|---|---|
| `gen_shared_universe_layouts.py --check` | `layouts up to date` |
| `ONI_Together` Release | 0 错误 |
| `ONI_Together_API` Release | 0 错误 |
| `ONI_Together_DedicatedServer` Release | 0 错误 |
| Core.Tests | `RESULT 523 passed, 0 failed`（基线 514，新增 9） |
| Cecil 审计 `/tmp/oni-audit-text` | 协议 32；1223 个 `[HarmonyPatch]` 类 0 未解析；10461 个成员引用 0 未解析；`AUDIT_ERRORS=0` |

DLL（由 `4d936361` 构建，之后只改了文档）：`~/oni-build/mod-output-text/ONI_Together_dev/ONI_Together.dll`
- SHA-256 `cd3192003f82d65ebbe2d957dba93f34af3123a6dd2b813c9965ae25b5abd8c9`
- 大小 7819776 字节
- Shared 已合并进这个 DLL，输出目录里只有它一个 DLL。

## 实机验证步骤（客机连专服，游戏保持运行、不暂停）

1. 装 `mod-output-text` 的 DLL，客机进游戏。先确认 `Player.log` 里出现 `[ONI_Together] [ONI_Together] Loaded`，并且没有 Harmony 报错。
2. **小人重命名**：选中一个小人，点标题旁的铅笔，用拼音连续输入 20 秒以上（例如反复打“测试名字”并删掉）。
   - 预期：输入框一直保持焦点，拼音候选不会消失，按字母不会触发快捷键。
   - `Player.log` 里约每 60 秒最多出现 1 条 `[TextInputGuard] kept the keyboard in '…/EditableTitleBar…': blocked a programmatic Select() of '…SpeedButton…' (KToggle)`。`via` 一段应包含 `SpeedControlScreen.SetSpeed`，`packets500ms` 应包含 `Rpc:GameSpeedSyncer.RpcApplySpeed`。
3. **建筑重命名**（例如储物箱）和**日程重命名**（日程界面点日程名）：预期同上。
4. **Codex 搜索**：打开数据库，在搜索框连续输入 20 秒中文。预期同上，`[TextInputGuard]` 中的字段路径是 Codex 的搜索框。
5. **聊天框**：打开聊天输入框，连续输入 20 秒。预期同上。
6. 按回车提交、按 Esc 取消、点别处：都应正常结束编辑，并且**不**出现 `[TextInputDiag] focus-lost`（这些算玩家操作）。
7. 如果仍被打断：在 `Player.log` 里搜 `[TextInputDiag] focus-lost`、`text-rewritten`、`ime-composition-dropped`。
   - `stack=` 一段直接给出元凶调用链；
   - `packets500ms=` 给出同一时刻分发的包和 RPC；
   - `dtMs` 很大说明当时卡帧。

## 未决

- 本机和 8ka 都没跑游戏运行时（规则禁止在本机启停游戏，8ka 没有图形运行时），补丁能否正常生效需要靠上面的实机验证。审计已确认补丁目标全部能解析。
- Moono 下 TMP 在组合期间收不到任何按键事件（GLFW 丢弃 `VK_PROCESSKEY`），而 `Win32Ime` 把 IME 自己的组合窗口隐藏了。所以输入框内可能看不到拼音组合串，只能看到候选框。这是 Moono+TMP 的表现，不是 Mod 造成的，这次没改。
- 主机每 2 秒无条件 `SetSpeed` 的行为本身没改（属于同步文件，另一个 agent 正在改同步）。守卫已让它对输入无害；以后可以在 `RpcApplySpeed` 里加“速度未变就跳过”。
