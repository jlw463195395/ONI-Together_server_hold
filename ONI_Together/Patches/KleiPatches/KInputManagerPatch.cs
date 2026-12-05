using HarmonyLib;
using ONI_Together.UI;
using Shared.Profiling;

[HarmonyPatch(typeof(KInputManager), nameof(KInputManager.Update))]
public static class KInputManagerPatch
{
	static bool Prefix()
	{
		using var _ = Profiler.Scope();

		// Suppress ONI hotkey/controller processing while typing in chat or any rename/text input (including Chinese IME).
		if (UnityChatBoxUI.IsFocused() || ONI_Together.Misc.Utils.IsAnyTextInputFocused())
		{
			return false; // Skip Update() entirely
		}

		return true; // Allow input through
	}
}
