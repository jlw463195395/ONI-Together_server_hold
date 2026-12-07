using HarmonyLib;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.UI;
using ONI_Together.UI.lib;
using System;
using System.Collections.Generic;
using System.Text;
using UnityEngine;
using UnityEngine.UI;

namespace ONI_Together.Patches.InterfacePatches
{
	internal class DetailsScreen_Patches
	{

		static GameObject LinkInChatButton = null;
		[HarmonyPatch(typeof(DetailsScreen), nameof(DetailsScreen.OnPrefabInit))]
        public class DetailsScreen_OnPrefabInit_Patch
        {
            public static void Postfix(DetailsScreen __instance)
			{
				if (LinkInChatButton != null)
					UnityEngine.Object.Destroy(LinkInChatButton);

				var chatLinkBtn = Util.KInstantiateUI<KButton>(__instance.CodexEntryButton.gameObject, __instance.CodexEntryButton.transform.parent.gameObject);
				//SkinButton.rectTransform().SetInsetAndSizeFromParentEdge(RectTransform.Edge.Right, 20, 33f);
				chatLinkBtn.ClearOnClick();
				chatLinkBtn.name = "LinkInChatButton";
				UIUtils.AddSimpleTooltipToObject(chatLinkBtn.transform, STRINGS.UI.MP_CHATBOX.LINK_IN_CHAT.TOOLTIP, true, onBottom: true);
				if (chatLinkBtn.transform.Find("Image").TryGetComponent<Image>(out var image))
				{
					image.sprite = ResourceLoader.LoadEmbeddedSprite("ONI_Together.Assets.oni_together_link_chat.png", out _);
				}
				chatLinkBtn.onClick += () =>
				{
					LinkItemInChat(__instance);
				};
				LinkInChatButton = chatLinkBtn.gameObject;
			}
        }


		static void LinkItemInChat(DetailsScreen instance)
		{
			if (instance.target == null)
				return;

			var name = global::STRINGS.UI.StripLinkFormatting(instance.target.GetProperName());
			string id = instance.CodexEntryButton_GetCodexId();
			var linkText = global::STRINGS.UI.FormatAsLink(name, id);
			UnityChatBoxUI.AddLinkToChatInput(linkText);
		}

		[HarmonyPatch(typeof(DetailsScreen), nameof(DetailsScreen.CodexEntryButton_Refresh))]
		public class DetailsScreen_CodexEntryButton_Refresh_Patch
		{
			public static void Postfix(DetailsScreen __instance)
			{
				string text = __instance.CodexEntryButton_GetCodexId();
				LinkInChatButton.SetActive(MultiplayerSession.InActiveSession);
				LinkInChatButton.GetComponent<KButton>().isInteractable = text != "";
			}
		}

		internal static bool IsEditingTabTitle(DetailsScreen instance)
		{
			if (instance == null || !instance.gameObject.activeInHierarchy)
				return false;
			var title = instance.TabTitle;
			return title != null && title.inputField != null && title.inputField.gameObject.activeInHierarchy;
		}

		[HarmonyPatch(typeof(DetailsScreen), nameof(DetailsScreen.Refresh))]
		public class DetailsScreen_Refresh_GuardEditing_Patch
		{
			public static bool Prefix(DetailsScreen __instance, GameObject go)
			{
				// Do not rebuild side screens or title bar for the same target while the player is renaming it.
				if (go != null && go == __instance.target && IsEditingTabTitle(__instance))
					return false;
				return true;
			}
		}

		[HarmonyPatch(typeof(DetailsScreen), nameof(DetailsScreen.UpdateTitle))]
		public class DetailsScreen_UpdateTitle_GuardEditing_Patch
		{
			public static bool Prefix(DetailsScreen __instance)
			{
				if (__instance.target != null && IsEditingTabTitle(__instance))
					return false;
				return true;
			}
		}

		[HarmonyPatch(typeof(DetailsScreen), nameof(DetailsScreen.RefreshTitle))]
		public class DetailsScreen_RefreshTitle_GuardEditing_Patch
		{
			public static bool Prefix(DetailsScreen __instance)
			{
				if (IsEditingTabTitle(__instance))
					return false;
				return true;
			}
		}

		[HarmonyPatch(typeof(EditableTitleBar), "OnEndEdit")]
		public class EditableTitleBar_OnEndEdit_DiagPatch
		{
			public static void Prefix(EditableTitleBar __instance, string finalStr)
			{
				if (!MultiplayerSession.InActiveSession || Game.Instance == null || __instance == null)
					return;

				bool userCommitOrCancel =
					Input.GetKeyDown(KeyCode.Return) || Input.GetKey(KeyCode.Return)
					|| Input.GetKeyDown(KeyCode.KeypadEnter) || Input.GetKey(KeyCode.KeypadEnter)
					|| Input.GetKeyDown(KeyCode.Escape) || Input.GetKey(KeyCode.Escape)
					|| Input.GetMouseButtonDown(0) || Input.GetMouseButton(0)
					|| Input.GetMouseButtonDown(1) || Input.GetMouseButton(1)
					|| Input.GetMouseButtonDown(2) || Input.GetMouseButton(2);
				if (userCommitOrCancel)
					return;

				var es = UnityEngine.EventSystems.EventSystem.current;
				var selectedGo = es != null ? es.currentSelectedGameObject : null;
				int compLen = Input.compositionString != null ? Input.compositionString.Length : 0;
				bool spacePressed = Input.GetKeyDown(KeyCode.Space) || Input.GetKey(KeyCode.Space);
				// Normal Return submit via TMP_InputField.OnUpdateSelected keeps the input field selected
				// with compLen==0 even after Unity consumes KeyDown; log genuine mid-IME, Space-triggered, or focus-stolen exits.
				if (compLen == 0 && !spacePressed && __instance.inputField != null && selectedGo == __instance.inputField.gameObject)
					return;
				string selectedName = selectedGo != null ? selectedGo.name : "null";
				string stack = new System.Diagnostics.StackTrace(1, false).ToString();
				if (stack.Length > 400)
					stack = stack.Substring(0, 400);
				ONI_Together.DebugTools.DebugConsole.Log(
					$"[RenameDiag] Unexpected EditableTitleBar.OnEndEdit on '{__instance.name}' text='{finalStr}' compLen={compLen} selected='{selectedName}' stack={stack.Replace('\n', ' ').Replace('\r', ' ')}");
			}
		}
	}
}
