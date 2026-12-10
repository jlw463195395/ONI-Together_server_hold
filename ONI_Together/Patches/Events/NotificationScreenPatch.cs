using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Events;
using ONI_Together.SharedUniverse;
using Shared.Profiling;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Patches.Events
{
	[HarmonyPatch(typeof(NotificationScreen), "AddNotification")]
	public static class NotificationScreenPatch
	{
		private static readonly List<Notification> SingleScratch = new List<Notification>(1);

		internal static void ResolveNotificationSource(Notification notification, out int worldId, out int entityNetId)
		{
			worldId = -1;
			entityNetId = 0;
			if (notification == null)
				return;

			GameObject sourceGo = null;
			if (notification.clickFocus != null)
				sourceGo = notification.clickFocus.gameObject;
			else if (notification.Notifier != null)
			{
				int nw = notification.Notifier.gameObject.GetMyWorldId();
				if (nw >= 0 && nw != byte.MaxValue)
					sourceGo = notification.Notifier.gameObject;
			}

			if (sourceGo == null && notification is MessageNotification mn && mn.message is TargetMessage tm)
			{
				var target = tm.GetTarget();
				if (target != null)
				{
					var sel = target.GetSelectable();
					if (sel != null)
					{
						sourceGo = sel.gameObject;
					}
					else
					{
						int cell = Grid.PosToCell(target.GetPosition());
						if (Grid.IsValidCell(cell))
						{
							int w = Grid.WorldIdx[cell];
							if (w >= 0 && w != byte.MaxValue)
								worldId = w;
						}
					}
				}
			}

			if (sourceGo == null)
			{
				if (notification.tooltipData is Component comp && comp != null)
					sourceGo = comp.gameObject;
				else if (notification.tooltipData is GameObject go && go != null)
					sourceGo = go;
			}

			if (sourceGo != null)
			{
				int w = sourceGo.GetMyWorldId();
				if (w >= 0 && w != byte.MaxValue)
					worldId = w;
				var netId = sourceGo.GetExistingNetIdentity();
				if (netId != null && netId.NetId != 0)
					entityNetId = netId.NetId;
			}
		}

		private static bool ShouldBroadcastToClients(Notification notification)
		{
			if (notification.Type == NotificationType.Tutorial || notification.Type == NotificationType.Custom)
				return false;

			// StatusItem-backed notifications on synced entities (e.g. Suffocating, Starving, Scalding,
			// Entombed, Overheated) are driven directly on clients by StatusItemsSyncer with live add/remove
			// lifecycle and per-world filtering; skip sending a duplicate NotificationPacket for them.
			if (notification.tooltipData is StatusItem si)
			{
				if (si.Id == "NewDuplicantsAvailable")
					return false;
				if (notification.Notifier != null && notification.Notifier.GetComponent<StatusItemsSyncer>() != null)
					return false;
			}

			return true;
		}

		public static bool Prefix(Notification notification)
		{
			using var _ = Profiler.Scope();

			if (notification == null)
				return true;

			ResolveNotificationSource(notification, out int worldId, out int entityNetId);

			// Host must broadcast to clients BEFORE applying the host's own local display filter,
			// otherwise other players would miss events originating on their claimed home worlds.
			if (MultiplayerSession.IsHostInSession && !NotificationPacket.IsApplying && ShouldBroadcastToClients(notification))
			{
				string title = notification.titleText ?? string.Empty;
				string typeName = notification.Type.ToString();
				string text = title;
				if (notification.ToolTip != null)
				{
					try
					{
						SingleScratch.Clear();
						SingleScratch.Add(notification);
						string evaluated = notification.ToolTip(SingleScratch, notification.tooltipData);
						if (!string.IsNullOrEmpty(evaluated))
							text = evaluated;
					}
					catch
					{
						text = title;
					}
					finally
					{
						SingleScratch.Clear();
					}
				}

				PacketSender.SendToAllClients(new NotificationPacket
				{
					Title = title,
					Text = text,
					TypeName = typeName,
					WorldId = worldId,
					EntityNetId = entityNetId,
				});
			}

			// Local HUD filter (Host + Client): show own home + all outer/unclaimed worlds & rockets,
			// suppress notifications originating from other players' claimed home worlds.
			if (worldId >= 0 && PerPlayerOwnership.IsOtherPlayersHome(worldId))
				return false;

			return true;
		}
	}

	[HarmonyPatch(typeof(NotificationScreen), nameof(NotificationScreen.OnSpawn))]
	public static class NotificationScreenPendingPatch
	{
		public static void Postfix()
		{
			if (MultiplayerSession.IsClient)
				NotificationPacket.FlushPending();
		}
	}

	[HarmonyPatch(typeof(NotificationExtensions), nameof(NotificationExtensions.ReduceMessages))]
	public static class NotificationExtensions_ReduceMessages_Patch
	{
		public static void Prefix(List<Notification> notifications)
		{
			if (notifications == null)
				return;
			for (int i = 0; i < notifications.Count; i++)
			{
				var n = notifications[i];
				if (n != null && n.NotifierName == null)
					n.NotifierName = "• " + (n.titleText ?? string.Empty);
			}
		}
	}

	/// <summary>
	/// Top-right ManagementMenu badge filter (e.g. Skills earned on another player's home duplicants).
	/// </summary>
	[HarmonyPatch(typeof(ManagementMenuNotificationDisplayer), "ShouldDisplayNotification")]
	public static class ManagementMenuNotificationDisplayer_FilterPatch
	{
		public static void Postfix(Notification notification, ref bool __result)
		{
			if (!__result || notification == null)
				return;
			NotificationScreenPatch.ResolveNotificationSource(notification, out int worldId, out _);
			if (worldId >= 0 && PerPlayerOwnership.IsOtherPlayersHome(worldId))
				__result = false;
		}
	}

	/// <summary>
	/// Right / top-right WorldSelector alert filter: keep own home + outer asteroids/rockets loud and clear,
	/// silence alarm sounds, bouncing slide-outs, and red/yellow indicators for other players' claimed homes.
	/// </summary>
	[HarmonyPatch(typeof(WorldSelector), nameof(WorldSelector.TriggerVisualNotification))]
	public static class WorldSelector_TriggerVisualNotification_Patch
	{
		public static bool Prefix(int worldID)
		{
			return !PerPlayerOwnership.IsOtherPlayersHome(worldID);
		}
	}

	[HarmonyPatch(typeof(WorldSelector), nameof(WorldSelector.Sim4000ms))]
	public static class WorldSelector_Sim4000ms_Patch
	{
		public static void Postfix(WorldSelector __instance)
		{
			if (__instance == null || __instance.worldRows == null || !MultiplayerSession.InActiveSession)
				return;
			foreach (var worldRow in __instance.worldRows)
			{
				if (!PerPlayerOwnership.IsOtherPlayersHome(worldRow.Key) || worldRow.Value == null)
					continue;
				var refs = worldRow.Value.GetComponent<HierarchyReferences>();
				var indicator = refs != null ? refs.GetReference("Indicator") : null;
				if (indicator != null)
					ColonyDiagnosticScreen.SetIndication(ColonyDiagnostic.DiagnosticResult.Opinion.Normal, indicator.gameObject);
			}
		}
	}

	[HarmonyPatch(typeof(WorldSelector), "RefreshWorldStatus")]
	public static class WorldSelector_RefreshWorldStatus_Patch
	{
		public static void Postfix(WorldSelector __instance)
		{
			if (__instance == null || __instance.worldRows == null || !MultiplayerSession.InActiveSession)
				return;
			Color normalColor = ColonyDiagnosticScreen.GetDiagnosticIndicationColor(ColonyDiagnostic.DiagnosticResult.Opinion.Normal);
			foreach (var worldRow in __instance.worldRows)
			{
				if (!PerPlayerOwnership.IsOtherPlayersHome(worldRow.Key) || worldRow.Value == null)
					continue;
				var refs = worldRow.Value.GetComponent<HierarchyReferences>();
				var statusLabel = refs != null ? refs.GetReference<LocText>("StatusLabel") : null;
				if (statusLabel != null)
				{
					statusLabel.SetText(string.Empty);
					statusLabel.color = normalColor;
				}
			}
		}
	}

	[HarmonyPatch(typeof(AlertVignette), "Update")]
	public static class AlertVignette_Update_Patch
	{
		public static bool Prefix(AlertVignette __instance)
		{
			if (__instance == null || !PerPlayerOwnership.IsOtherPlayersHome(__instance.worldID))
				return true;
			if (__instance.image != null && __instance.image.color != Color.clear)
				__instance.image.color = Color.clear;
			return false;
		}
	}

	/// <summary>
	/// Scope AlertStateManager's audio cues and Vignette.Instance.Reset() to the locally viewed world
	/// so Player B entering/clearing Red or Yellow Alert on Asteroid 2 cannot blast alert sirens or
	/// wipe Player A's active alert vignette on Asteroid 1.
	/// </summary>
	[HarmonyPatch(typeof(AlertStateManager), nameof(AlertStateManager.InitializeStates))]
	public static class AlertStateManager_InitializeStates_Patch
	{
		public static void Postfix(AlertStateManager __instance)
		{
			if (__instance == null)
				return;

			GuardActions(
				__instance.on?.exitActions,
				name => name == "VignetteOff",
				smi =>
				{
					if (!MultiplayerSession.InActiveSession)
						return true;
					var cm = ClusterManager.Instance;
					if (cm == null || smi == null)
						return true;
					return smi.GetMyWorldId() == cm.activeWorldId;
				});

			System.Func<string, bool> isAlertSound = name =>
				name == "SoundsOnRedAlert" || name == "SoundsOffRedAlert" || name == "SoundsOnYellowAlert" || name == "SoundsOffYellowAlert";
			System.Func<AlertStateManager.Instance, bool> allowSound = smi =>
			{
				if (!MultiplayerSession.InActiveSession)
					return true;
				var cm = ClusterManager.Instance;
				if (cm == null || smi == null)
					return true;
				int worldId = smi.GetMyWorldId();
				return worldId == cm.activeWorldId && !PerPlayerOwnership.IsOtherPlayersHome(worldId);
			};

			GuardActions(__instance.on?.red?.enterActions, isAlertSound, allowSound);
			GuardActions(__instance.on?.red?.exitActions, isAlertSound, allowSound);
			GuardActions(__instance.on?.yellow?.enterActions, isAlertSound, allowSound);
			GuardActions(__instance.on?.yellow?.exitActions, isAlertSound, allowSound);
		}

		private static void GuardActions(
			List<StateMachine.Action> actions,
			System.Func<string, bool> nameMatch,
			System.Func<AlertStateManager.Instance, bool> allow)
		{
			if (actions == null)
				return;
			for (int i = 0; i < actions.Count; i++)
			{
				var action = actions[i];
				if (!nameMatch(action.name))
					continue;
				if (action.callback is AlertStateManager.State.Callback original)
				{
					AlertStateManager.State.Callback wrapped = smi =>
					{
						if (allow(smi))
							original(smi);
					};
					action.callback = wrapped;
					actions[i] = action;
				}
			}
		}
	}

	[HarmonyPatch(typeof(Vignette), nameof(Vignette.Refresh))]
	public static class Vignette_Refresh_Patch
	{
		public static bool Prefix(Vignette __instance)
		{
			if (__instance == null || !MultiplayerSession.InActiveSession || ClusterManager.Instance == null)
				return true;
			if (!PerPlayerOwnership.IsOtherPlayersHome(ClusterManager.Instance.activeWorldId))
				return true;
			__instance.Reset();
			return false;
		}
	}

	[HarmonyPatch(typeof(ColonyDiagnosticScreen.DiagnosticRow), "CheckAllowVisualNotification")]
	public static class ColonyDiagnosticRow_VisualNotification_Patch
	{
		public static bool Prefix(ColonyDiagnosticScreen.DiagnosticRow __instance, ref bool __result)
		{
			if (__instance != null && PerPlayerOwnership.IsOtherPlayersHome(__instance.worldID))
			{
				__result = false;
				return false;
			}
			return true;
		}
	}
}
