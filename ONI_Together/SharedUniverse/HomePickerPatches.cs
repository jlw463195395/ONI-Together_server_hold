using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.DebugTools;
using UnityEngine.Events;

namespace ONI_Together.SharedUniverse
{
	internal static class HomePickerPatches
	{
		/// <summary>
		/// "Home World" in the pause menu, right after the mod's "Multiplayer" entry (PauseScreenPatch adds that one with
		/// default priority; this runs after it). PauseScreen.OnShow calls ConfigureButtonInfos every time, so the entry
		/// follows the session state.
		/// </summary>
		[HarmonyPatch(typeof(PauseScreen), "ConfigureButtonInfos")]
		internal static class PauseScreen_ConfigureButtonInfos_HomeWorld_Patch
		{
			[HarmonyPriority(Priority.Low)]
			public static void Postfix(PauseScreen __instance)
			{
				try
				{
					if (__instance == null || __instance.buttons == null || !HomePickerScreen.MenuAvailable)
						return;
					string label = STRINGS.UI.SHARED_UNIVERSE.MENU.HOME_WORLD;
					var list = new List<KButtonMenu.ButtonInfo>(__instance.buttons);
					if (list.Exists(b => b != null && b.text == label))
						return;
					string multiplayer = STRINGS.UI.PAUSESCREEN.MULTIPLAYER.LABEL;
					int at = list.FindIndex(b => b != null && b.text == multiplayer) + 1;
					if (at <= 0)
						at = list.Count > 0 ? 1 : 0;
					list.Insert(at, new KButtonMenu.ButtonInfo(label, new UnityAction(OnHomeWorld)));
					__instance.buttons = list.ToArray();
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogError($"[SharedUniverse] Home World pause-menu entry failed: {ex}", false);
				}
			}

			private static void OnHomeWorld()
			{
				var pause = PauseScreen.Instance;
				if (pause != null && pause.gameObject.activeSelf)
					pause.Show(false);
				HomePickerScreen.Open("pause menu");
			}
		}
	}
}
