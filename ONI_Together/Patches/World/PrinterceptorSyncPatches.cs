using HarmonyLib;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// DLC4 HijackedHeadquarters (Printerceptor) client routing, client suppression,
	/// and host authoritative printing/state sync.
	/// </summary>
	internal static class PrinterceptorSyncPatches
	{
		private static readonly FieldInfo ScreenPrintButtonField =
			AccessTools.Field(typeof(PrinterceptorScreen), "printButton");

		private static void SendClientAction(HijackedHeadquarters.Instance smi, PrinterceptorActionKind action, string selectedTag = "")
		{
			if (smi == null || smi.gameObject == null)
				return;

			var nid = smi.gameObject.AddOrGet<NetworkIdentity>();
			if (nid.NetId == 0)
				nid.RegisterIdentity();

			PacketSender.SendToHost(new PrinterceptorActionPacket
			{
				NetId = nid.NetId,
				Cell = Grid.PosToCell(smi.gameObject),
				Action = (byte)action,
				SelectedTag = selectedTag ?? string.Empty,
			});
		}

		[HarmonyPatch(typeof(HijackedHeadquarters.Instance), nameof(HijackedHeadquarters.Instance.Intercept))]
		public static class HijackedHeadquarters_Intercept_Patch
		{
			static bool Prefix(HijackedHeadquarters.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.InActiveSession || PrinterceptorStatePacket.IsApplying)
					return true;

				if (MultiplayerSession.IsClient)
				{
					SendClientAction(__instance, PrinterceptorActionKind.Intercept);
					return false;
				}
				return true;
			}

			static void Postfix(HijackedHeadquarters.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && !PrinterceptorStatePacket.IsApplying)
					PrinterceptorSyncManager.BroadcastState(__instance);
			}
		}

		[HarmonyPatch(typeof(HijackedHeadquarters.Instance), nameof(HijackedHeadquarters.Instance.UnlockPrinterceptor))]
		public static class HijackedHeadquarters_UnlockPrinterceptor_Patch
		{
			static bool Prefix(HijackedHeadquarters.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.InActiveSession || PrinterceptorStatePacket.IsApplying)
					return true;

				if (MultiplayerSession.IsClient)
				{
					SendClientAction(__instance, PrinterceptorActionKind.Unlock);
					return false;
				}
				return true;
			}

			static void Postfix(HijackedHeadquarters.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && !PrinterceptorStatePacket.IsApplying)
					PrinterceptorSyncManager.BroadcastState(__instance);
			}
		}

		[HarmonyPatch(typeof(HijackedHeadquarters.Instance), nameof(HijackedHeadquarters.Instance.CompleteStory))]
		public static class HijackedHeadquarters_CompleteStory_Patch
		{
			static bool Prefix(HijackedHeadquarters.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.InActiveSession || PrinterceptorStatePacket.IsApplying)
					return true;

				if (MultiplayerSession.IsClient)
				{
					SendClientAction(__instance, PrinterceptorActionKind.CompleteStory);
					return false;
				}
				return true;
			}

			static void Postfix(HijackedHeadquarters.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession && !PrinterceptorStatePacket.IsApplying)
					PrinterceptorSyncManager.BroadcastState(__instance);
			}
		}

		[HarmonyPatch(typeof(HijackedHeadquarters.Instance), nameof(HijackedHeadquarters.Instance.ApplyMaxCapacity))]
		public static class HijackedHeadquarters_ApplyMaxCapacity_Patch
		{
			static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(HijackedHeadquarters.Instance), nameof(HijackedHeadquarters.Instance.ConsumeDatabanksForSelectedEntity))]
		public static class HijackedHeadquarters_ConsumeDatabanks_Patch
		{
			static bool Prefix(HijackedHeadquarters.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsClient)
					return false;

				if (MultiplayerSession.IsHostInSession
					&& PrinterceptorSyncManager.TryPeekPendingPrintTag(__instance, out Tag overrideTag))
				{
					var storage = __instance.gameObject.GetComponent<Storage>();
					if (storage != null)
					{
						int count = 0;
						if (__instance.printCounts != null)
							__instance.printCounts.TryGetValue(overrideTag, out count);
						storage.ConsumeIgnoringDisease(DatabankHelper.ID, HijackedHeadquartersConfig.GetDataBankCost(overrideTag, count));
					}
					return false;
				}
				return true;
			}
		}

		[HarmonyPatch(typeof(HijackedHeadquarters.Instance), nameof(HijackedHeadquarters.Instance.PrintSelectedEntity))]
		public static class HijackedHeadquarters_PrintSelectedEntity_Patch
		{
			static bool Prefix(HijackedHeadquarters.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsClient)
					return false;

				if (MultiplayerSession.IsHostInSession
					&& PrinterceptorSyncManager.TryConsumePendingPrintTag(__instance, out Tag overrideTag))
				{
					__instance.sm.interceptCharges.Set(0, __instance, false);
					var prefab = Assets.GetPrefab(overrideTag);
					if (prefab != null)
					{
						Vector3 pos = Grid.CellToPosCCC(Grid.PosToCell(__instance.gameObject), Grid.SceneLayer.Ore) + Vector3.up * 1.5f;
						SpawnUtils.KNetInstantiate(prefab, pos, isActive: true);
					}

					if (__instance.printCounts == null)
						__instance.printCounts = new Dictionary<Tag, int>();
					if (!__instance.printCounts.ContainsKey(overrideTag))
						__instance.printCounts[overrideTag] = 0;
					__instance.printCounts[overrideTag] = __instance.printCounts[overrideTag] + 1;

					PrinterceptorSyncManager.BroadcastState(__instance);
					return false;
				}
				return true;
			}

			static void Postfix(HijackedHeadquarters.Instance __instance)
			{
				using var _ = Profiler.Scope();
				if (MultiplayerSession.IsHostInSession)
					PrinterceptorSyncManager.BroadcastState(__instance);
			}
		}

		/// <summary>
		/// Intercept client printButton click on PrinterceptorScreen so clients forward the
		/// selectedEntityTag to the host instead of triggering local 1816718186.
		/// </summary>
		[HarmonyPatch(typeof(PrinterceptorScreen), nameof(PrinterceptorScreen.SetTarget))]
		public static class PrinterceptorScreen_SetTarget_Patch
		{
			static void Postfix(PrinterceptorScreen __instance, HijackedHeadquarters.Instance target)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsClient || __instance == null || target == null)
					return;

				var printButton = ScreenPrintButtonField?.GetValue(__instance) as KButton;
				if (printButton == null)
					return;

				printButton.ClearOnClick();
				printButton.onClick += () =>
				{
					if (__instance == null || target == null)
						return;
					Tag chosen = __instance.selectedEntityTag;
					if (chosen.IsValid)
						SendClientAction(target, PrinterceptorActionKind.Print, chosen.Name);
					__instance.Show(false);
				};
			}
		}
	}
}
