using HarmonyLib;
using ONI_Together.UI;
using Shared.Profiling;
using TMPro;
using UnityEngine;
using UnityEngine.EventSystems;

[HarmonyPatch(typeof(KInputManager), nameof(KInputManager.Update))]
public static class KInputManagerPatch
{
	private static int _lastImeCompositionFrame = -100;

	internal static bool IsImeCompositionRecent()
	{
		if (!string.IsNullOrEmpty(Input.compositionString))
		{
			_lastImeCompositionFrame = Time.frameCount;
			return true;
		}
		return Time.frameCount - _lastImeCompositionFrame <= 1;
	}

	static bool Prefix()
	{
		using var _ = Profiler.Scope();

		if (!string.IsNullOrEmpty(Input.compositionString))
			_lastImeCompositionFrame = Time.frameCount;

		ONI_Together.Patches.KleiPatches.TextInputDiagnostics.Tick();

		// Suppress ONI hotkey/controller processing while typing in chat or any focused text input.
		if (UnityChatBoxUI.IsFocused() || ONI_Together.Misc.Utils.IsAnyTextInputFocused())
		{
			return false; // Skip Update() entirely
		}

		// Recovery guard: if a previous rename/input exited via focus loss without clearing
		// DisableUserCameraControl, pressing Escape with no focused input restores camera/controls.
		if (Input.GetKeyDown(KeyCode.Escape) && CameraController.Instance != null && CameraController.Instance.DisableUserCameraControl)
		{
			CameraController.Instance.DisableUserCameraControl = false;
		}

		return true; // Allow input through
	}
}

/// <summary>
/// Prevents StandaloneInputModule's Submit button (Space / Return) and Chinese IME commits
/// from falsely submitting and deactivating a focused TMP_InputField (Codex search, rename bars, etc.).
/// </summary>
internal static class TextInputImePatches
{
	[HarmonyPatch(typeof(TMP_InputField), nameof(TMP_InputField.OnUpdateSelected))]
	internal static class TMP_InputField_OnUpdateSelected_Patch
	{
		public static void Postfix(TMP_InputField __instance, BaseEventData eventData)
		{
			if (__instance == null || eventData == null || eventData.used)
				return;

			// Always mark the event used while an input field is focused so StandaloneInputModule.Process
			// never falls through to SendMoveEventToSelectedObject / SendSubmitEventToSelectedObject
			// (which maps Space to "Submit" and calls OnSubmit -> DeactivateInputField on IME commits).
			if (__instance.isFocused || KInputManagerPatch.IsImeCompositionRecent())
				eventData.Use();
		}
	}

	[HarmonyPatch(typeof(TMP_InputField), nameof(TMP_InputField.OnSubmit))]
	internal static class TMP_InputField_OnSubmit_Patch
	{
		public static bool Prefix(TMP_InputField __instance, BaseEventData eventData)
		{
			// StandaloneInputModule.SendSubmitEventToSelectedObject always passes a non-null BaseEventData.
			// Real Return/Enter keys are already handled inside TMP_InputField.OnUpdateSelected -> KeyPressed;
			// letting OnSubmit fire while already focused causes Space ("Submit") during IME typing to act
			// like an automatic Enter press and kick focus out of the field.
			// Programmatic submits (e.g. FInputField2.OnKeyDown calling inputField.OnSubmit(null)) keep working.
			if (eventData != null && __instance != null && __instance.isFocused)
			{
				eventData.Use();
				return false;
			}
			return true;
		}
	}

	[HarmonyPatch(typeof(TMP_InputField), "KeyPressed")]
	internal static class TMP_InputField_KeyPressed_Patch
	{
		public static void Prefix(TMP_InputField __instance, Event evt)
		{
			if (__instance == null || evt == null)
				return;
			if ((evt.keyCode == KeyCode.Return || evt.keyCode == KeyCode.KeypadEnter || evt.keyCode == KeyCode.Escape)
				&& KInputManagerPatch.IsImeCompositionRecent())
			{
				// Return/Escape pressed while Windows/Moono Chinese IME is composing commits or cancels
				// the IME candidate window and must not finish/abort the input field. Clearing
				// keyCode/character makes KeyPressed naturally return EditState.Continue.
				evt.keyCode = KeyCode.None;
				evt.character = '\0';
			}
		}
	}
}
