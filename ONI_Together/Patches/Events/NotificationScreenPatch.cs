using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Events;
using Shared.Profiling;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Patches.Events
{
	[HarmonyPatch(typeof(NotificationScreen), "AddNotification")]
	public static class NotificationScreenPatch
	{
		private static readonly List<Notification> SingleScratch = new List<Notification>(1);

		public static void Postfix(Notification notification)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHostInSession || NotificationPacket.IsApplying) return;
			if (notification == null) return;
			if (notification.Type == NotificationType.Tutorial || notification.Type == NotificationType.Custom) return;

			// StatusItem-backed notifications on synced entities (e.g. Suffocating, Starving, Scalding,
			// Entombed, Overheated) are driven directly on clients by StatusItemsSyncer with live add/remove
			// lifecycle and per-world filtering; skip sending a duplicate NotificationPacket for them.
			if (notification.tooltipData is StatusItem si)
			{
				if (si.Id == "NewDuplicantsAvailable")
					return;
				if (notification.Notifier != null && notification.Notifier.GetComponent<StatusItemsSyncer>() != null)
					return;
			}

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

			int worldId = -1;
			int entityNetId = 0;
			GameObject sourceGo = notification.clickFocus != null
				? notification.clickFocus.gameObject
				: (notification.Notifier != null ? notification.Notifier.gameObject : null);

			if (sourceGo != null)
			{
				int w = sourceGo.GetMyWorldId();
				if (w >= 0 && w != byte.MaxValue)
					worldId = w;
				var netId = sourceGo.GetExistingNetIdentity();
				if (netId != null && netId.NetId != 0)
					entityNetId = netId.NetId;
			}

			var packet = new NotificationPacket
			{
				Title = title,
				Text = text,
				TypeName = typeName,
				WorldId = worldId,
				EntityNetId = entityNetId,
			};

			PacketSender.SendToAllClients(packet);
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
}
