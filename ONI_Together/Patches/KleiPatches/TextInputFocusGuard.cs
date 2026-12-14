using System.Collections.Generic;
using System.Reflection;
using System.Text;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using Shared.UI;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;
using UIEventSystem = UnityEngine.EventSystems.EventSystem;
using UnityEngine.UI;

namespace ONI_Together.Patches.KleiPatches
{
	/// <summary>
	/// Keeps the keyboard in the text field the player is typing in.
	/// <para>
	/// Root cause of "typing keeps getting interrupted on clients": the host re-sends the game speed to every client
	/// every 2 s (<c>GameSpeedSyncer.Update</c> -> <c>RpcApplySpeed</c>), and the client applies it with
	/// <c>SpeedControlScreen.SetSpeed</c>, which calls <c>KToggle.Select()</c> on the speed button. <c>Select()</c> moves the
	/// EventSystem selection, so the focused <c>TMP_InputField</c> / <c>KInputTextField</c> (rename bars, schedule names,
	/// Codex search, ...) gets <c>OnDeselect</c> -> <c>DeactivateInputField</c>: the field closes (a rename is committed
	/// half-typed), <c>Input.imeCompositionMode</c> drops back to Auto and Moono's IME bridge cancels the composition and
	/// detaches the IME, so the next keys go to the game's hotkeys. <c>Unpause</c> and every speed packet take the same path.
	/// </para>
	/// Player clicks never use <c>Select()</c> (pointer events set the selection directly), so blocking programmatic
	/// <c>Select()</c> of non-text selectables while a text field owns the keyboard changes nothing else.
	/// </summary>
	internal static class TextInputFocusGuard
	{
		private static readonly DiagRateLimiter BlockLog = new DiagRateLimiter(3, 60);
		private static int _blockedTotal;

		internal static int BlockedTotal => _blockedTotal;

		[HarmonyPatch(typeof(Selectable), nameof(Selectable.Select))]
		internal static class Selectable_Select_Patch
		{
			[HarmonyPriority(Priority.First)]
			public static bool Prefix(Selectable __instance)
			{
				try
				{
					if (__instance == null)
						return true;
					var es = UIEventSystem.current;
					if (es == null)
						return true;
					var selected = es.currentSelectedGameObject;
					bool targetIsText = __instance is TMP_InputField || __instance is InputField;
					bool already = selected != null && selected == __instance.gameObject;
					if (targetIsText || already)
						return true;
					if (!TextInputFocusRules.ShouldBlockProgrammaticSelect(ONI_Together.Misc.Utils.IsAnyTextInputFocused(), targetIsText, already))
						return true;

					_blockedTotal++;
					if (BlockLog.TryPass(Time.realtimeSinceStartup, out int suppressed))
					{
						DebugConsole.LogWarning(
							$"[TextInputGuard] kept the keyboard in '{TextInputDiagnostics.Describe(selected)}': blocked a programmatic Select() of " +
							$"'{TextInputDiagnostics.Describe(__instance.gameObject)}' ({__instance.GetType().Name}); blocked={_blockedTotal} (+{suppressed} since last log) " +
							$"packets500ms=[{TextInputDiagnostics.RecentPackets()}] via {TextInputDiagnostics.ShortStack(1)}");
					}
					return false;
				}
				catch (System.Exception)
				{
					return true;
				}
			}
		}
	}

	/// <summary>
	/// Low-noise evidence for the next play test: one rate-limited warning when a focused text field loses the keyboard
	/// without the player doing it, when its text is rewritten from outside, or when the IME composition is thrown away.
	/// Each line carries the call stack, the packets / RPCs dispatched in the last 500 ms, the top KScreens and the selection.
	/// </summary>
	internal static class TextInputDiagnostics
	{
		private const double PacketWindowSeconds = 0.5;

		private static readonly RecentNameRing Recent = new RecentNameRing(128);
		private static readonly DiagRateLimiter FocusLog = new DiagRateLimiter(5, 10);
		private static readonly DiagRateLimiter TextLog = new DiagRateLimiter(3, 30);
		private static readonly DiagRateLimiter ImeLog = new DiagRateLimiter(3, 30);
		private static readonly Dictionary<System.Type, Dictionary<int, string>> RpcNames = new Dictionary<System.Type, Dictionary<int, string>>();

		private static int _lastCompositionLength;
		private static GameObject _pendingSelect;
		private static int _pendingSelectFrame = -1;
		private static int _lastFocusLossFrame = -1000;
		private static AccessTools.FieldRef<KScreenManager, List<KScreen>> _screenStack;
		private static bool _screenStackResolved;

		internal static string RecentPackets()
		{
			try { return Recent.Summarize(Time.realtimeSinceStartup, PacketWindowSeconds); }
			catch (System.Exception) { return "?"; }
		}

		internal static void NoteDispatch(string name)
		{
			Recent.Add(Time.realtimeSinceStartup, name);
		}

		/// <summary>Per frame from <c>KInputManagerPatch.Prefix</c>: notices a composition the game threw away.</summary>
		internal static void Tick()
		{
			try
			{
				string comp = Input.compositionString;
				int len = comp != null ? comp.Length : 0;
				bool on = Input.imeCompositionMode == IMECompositionMode.On;
				if (TextInputFocusRules.IsCompositionDropped(_lastCompositionLength, len, on)
					&& ImeLog.TryPass(Time.realtimeSinceStartup, out int suppressed))
				{
					var es = UIEventSystem.current;
					DebugConsole.LogWarning(
						$"[TextInputDiag] ime-composition-dropped: compLen {_lastCompositionLength}->0 ime={Input.imeCompositionMode} " +
						$"focusLostFramesAgo={Time.frameCount - _lastFocusLossFrame} selected='{Describe(es != null ? es.currentSelectedGameObject : null)}' " +
						$"top=[{TopScreens()}] {SessionTag()} packets500ms=[{RecentPackets()}] (+{suppressed} suppressed)");
				}
				_lastCompositionLength = len;
			}
			catch (System.Exception) { }
		}

		internal static bool UserInitiated()
		{
			bool keys = Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter)
				|| Input.GetKeyDown(KeyCode.Escape) || Input.GetKeyDown(KeyCode.Tab);
			bool mouse = false;
			for (int b = 0; b < 3 && !mouse; b++)
				mouse = Input.GetMouseButtonDown(b) || Input.GetMouseButtonUp(b) || Input.GetMouseButton(b);
			return TextInputFocusRules.IsUserInitiated(keys, mouse, Application.isFocused);
		}

		internal static string Describe(GameObject go)
		{
			if (go == null)
				return "null";
			var t = go.transform;
			string path = go.name;
			for (int i = 0; i < 2 && t != null && t.parent != null; i++)
			{
				t = t.parent;
				path = t.name + "/" + path;
			}
			return path;
		}

		private static string FieldKind(TMP_InputField field) => field is KInputTextField ? "KInputTextField" : field.GetType().Name;

		private static string SessionTag()
			=> $"inSession={MultiplayerSession.InActiveSession} isHost={MultiplayerSession.IsHost} frame={Time.frameCount} dtMs={Time.unscaledDeltaTime * 1000f:F0}";

		internal static string TopScreens()
		{
			try
			{
				if (!_screenStackResolved)
				{
					_screenStackResolved = true;
					if (AccessTools.Field(typeof(KScreenManager), "screenStack") != null)
						_screenStack = AccessTools.FieldRefAccess<KScreenManager, List<KScreen>>("screenStack");
				}
				var manager = KScreenManager.Instance;
				if (manager == null || _screenStack == null)
					return "?";
				var stack = _screenStack(manager);
				if (stack == null || stack.Count == 0)
					return "empty";
				var sb = new StringBuilder();
				for (int i = stack.Count - 1, n = 0; i >= 0 && n < 3; i--)
				{
					var screen = stack[i];
					if (screen == null || !screen.isActiveAndEnabled)
						continue;
					if (n++ > 0)
						sb.Append(", ");
					sb.Append(screen.GetType().Name);
				}
				return sb.Length > 0 ? sb.ToString() : "none-active";
			}
			catch (System.Exception)
			{
				return "?";
			}
		}

		/// <summary>"Owner.Method &lt; Caller.Method &lt; ..." without the diagnostic / guard frames.</summary>
		internal static string ShortStack(int skip)
		{
			try
			{
				var st = new System.Diagnostics.StackTrace(skip + 1, false);
				var sb = new StringBuilder();
				int shown = 0;
				for (int i = 0; i < st.FrameCount && shown < 14; i++)
				{
					MethodBase m = st.GetFrame(i)?.GetMethod();
					if (m == null)
						continue;
					var declaring = m.DeclaringType;
					if (IsOwnFrame(declaring))
						continue;
					string owner = declaring != null ? declaring.Name : "?";
					if (shown++ > 0)
						sb.Append(" < ");
					sb.Append(owner).Append('.').Append(m.Name);
				}
				return sb.ToString();
			}
			catch (System.Exception)
			{
				return "?";
			}
		}

		private static bool IsOwnFrame(System.Type type)
		{
			for (var t = type; t != null; t = t.DeclaringType)
				if (t == typeof(TextInputDiagnostics) || t == typeof(TextInputFocusGuard))
					return true;
			return false;
		}

		private static void OnFocusEnding(TMP_InputField field)
		{
			_lastFocusLossFrame = Time.frameCount;
			if (UserInitiated())
				return;
			if (!FocusLog.TryPass(Time.realtimeSinceStartup, out int suppressed))
				return;
			var es = UIEventSystem.current;
			string newSel = _pendingSelectFrame == Time.frameCount ? Describe(_pendingSelect) : "-";
			string comp = Input.compositionString;
			DebugConsole.LogWarning(
				$"[TextInputDiag] focus-lost (not by the player): field='{Describe(field.gameObject)}' ({FieldKind(field)}) textLen={(field.text ?? string.Empty).Length} " +
				$"compLen={(comp != null ? comp.Length : 0)} ime={Input.imeCompositionMode} newSel='{newSel}' selected='{Describe(es != null ? es.currentSelectedGameObject : null)}' " +
				$"top=[{TopScreens()}] {SessionTag()} packets500ms=[{RecentPackets()}] (+{suppressed} suppressed) stack={ShortStack(2)}");
		}

		private static void OnTextWrite(TMP_InputField field, string value)
		{
			if (UserInitiated())
				return;
			if (!TextLog.TryPass(Time.realtimeSinceStartup, out int suppressed))
				return;
			DebugConsole.LogWarning(
				$"[TextInputDiag] text-rewritten while focused: field='{Describe(field.gameObject)}' ({FieldKind(field)}) len {(field.text ?? string.Empty).Length}->{(value ?? string.Empty).Length} " +
				$"top=[{TopScreens()}] {SessionTag()} packets500ms=[{RecentPackets()}] (+{suppressed} suppressed) stack={ShortStack(2)}");
		}

		[HarmonyPatch(typeof(TMP_InputField), nameof(TMP_InputField.DeactivateInputField), new[] { typeof(bool) })]
		internal static class TMP_InputField_DeactivateInputField_Diag
		{
			public static void Prefix(TMP_InputField __instance)
			{
				try
				{
					if (__instance != null && __instance.isFocused)
						OnFocusEnding(__instance);
				}
				catch (System.Exception) { }
			}
		}

		[HarmonyPatch]
		internal static class TMP_InputField_SetText_Diag
		{
			private static MethodBase _target;

			public static bool Prepare()
			{
				_target = AccessTools.Method(typeof(TMP_InputField), "SetText", new[] { typeof(string), typeof(bool) });
				return _target != null;
			}

			public static MethodBase TargetMethod() => _target;

			public static void Prefix(TMP_InputField __instance, string __0)
			{
				try
				{
					if (__instance != null && __instance.isFocused && !string.Equals(__0 ?? string.Empty, __instance.text ?? string.Empty, System.StringComparison.Ordinal))
						OnTextWrite(__instance, __0);
				}
				catch (System.Exception) { }
			}
		}

		[HarmonyPatch(typeof(UIEventSystem), nameof(UIEventSystem.SetSelectedGameObject), new[] { typeof(GameObject), typeof(BaseEventData) })]
		internal static class EventSystem_SetSelectedGameObject_Diag
		{
			public static void Prefix(GameObject __0)
			{
				_pendingSelect = __0;
				_pendingSelectFrame = Time.frameCount;
			}
		}

		[HarmonyPatch]
		internal static class PacketHandler_Dispatch_Diag
		{
			private static MethodBase _target;

			public static bool Prepare()
			{
				_target = AccessTools.Method(typeof(PacketHandler), "Dispatch", new[] { typeof(IPacket), typeof(string) });
				return _target != null;
			}

			public static MethodBase TargetMethod() => _target;

			public static void Prefix(string __1)
			{
				try { NoteDispatch(__1); }
				catch (System.Exception) { }
			}
		}

		[HarmonyPatch(typeof(Shared.OxySync.NetworkBehaviour), nameof(Shared.OxySync.NetworkBehaviour.InvokeClientRpc), new[] { typeof(int), typeof(byte[]) })]
		internal static class NetworkBehaviour_InvokeClientRpc_Diag
		{
			public static void Prefix(Shared.OxySync.NetworkBehaviour __instance, int __0) => NoteRpc(__instance, __0, false);
		}

		[HarmonyPatch(typeof(Shared.OxySync.NetworkBehaviour), nameof(Shared.OxySync.NetworkBehaviour.InvokeTargetRpc), new[] { typeof(int), typeof(byte[]) })]
		internal static class NetworkBehaviour_InvokeTargetRpc_Diag
		{
			public static void Prefix(Shared.OxySync.NetworkBehaviour __instance, int __0) => NoteRpc(__instance, __0, true);
		}

		private static void NoteRpc(Shared.OxySync.NetworkBehaviour behaviour, int methodHash, bool target)
		{
			try
			{
				if (behaviour == null)
					return;
				var type = behaviour.GetType();
				if (!RpcNames.TryGetValue(type, out var byHash))
					RpcNames[type] = byHash = new Dictionary<int, string>();
				if (!byHash.TryGetValue(methodHash, out string name))
				{
					var methods = target ? behaviour.TargetRpcs : behaviour.ClientRpcs;
					string method = methods != null && methods.TryGetValue(methodHash, out var cached) && cached.Info != null
						? cached.Info.Name
						: methodHash.ToString();
					byHash[methodHash] = name = "Rpc:" + type.Name + "." + method;
				}
				NoteDispatch(name);
			}
			catch (System.Exception) { }
		}
	}
}
