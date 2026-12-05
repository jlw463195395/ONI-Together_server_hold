using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.SharedUniverse;
using System;
using System.Collections.Generic;
using System.IO;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.Packets.Events
{
	// Host -> Client: Syncs non-StatusItem notifications like "Duplicant Died", "Research Complete", etc.
	// Protocol 18 appends WorldId (-1 = global) and EntityNetId (0 = none) for per-world filtering and click-to-focus.
	public class NotificationPacket : IPacket
	{
		private const int MaxPendingNotifications = 100;
		private static readonly Queue<NotificationPacket> PendingNotifications = new Queue<NotificationPacket>();
		internal static bool IsApplying;

		public string Title;
		public string Text;
		public string TypeName;
		public int WorldId = -1;
		public int EntityNetId = 0;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(Title ?? string.Empty);
			writer.Write(Text ?? string.Empty);
			writer.Write(TypeName ?? "Bad");
			writer.Write(WorldId);
			writer.Write(EntityNetId);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			Title = reader.ReadString();
			Text = reader.ReadString();
			TypeName = reader.ReadString();
			WorldId = reader.ReadInt32();
			EntityNetId = reader.ReadInt32();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost) return;

			if (NotificationScreen.Instance == null)
			{
				if (PendingNotifications.Count >= MaxPendingNotifications)
					PendingNotifications.Dequeue();
				PendingNotifications.Enqueue(this);
				return;
			}

			Apply();
		}

		public static void FlushPending()
		{
			if (NotificationScreen.Instance == null)
				return;

			while (PendingNotifications.Count > 0)
				PendingNotifications.Dequeue().Apply();
		}

		private void Apply()
		{
			using var _ = Profiler.Scope();

			// Show notifications for own home world + all non-other-player-home worlds (outer asteroids, rockets, global).
			if (WorldId >= 0 && !PerPlayerOwnership.IsWorldRelevantToLocalPlayer(WorldId))
				return;

			NotificationType type = NotificationType.Bad;
			try
			{
				type = (NotificationType)System.Enum.Parse(typeof(NotificationType), TypeName);
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[NotificationPacket] Error parsing notification type '{TypeName}': {ex.Message}");
				type = NotificationType.Bad;
			}

			// Plain Notification instances cannot satisfy MessageNotification casts on click or Custom prefab lookups.
			if (type == NotificationType.Messages || type == NotificationType.Custom)
				type = NotificationType.Neutral;

			Transform clickFocus = null;
			string notifierLabel = null;
			if (EntityNetId != 0 && NetworkIdentityRegistry.TryGet(EntityNetId, out var entityId) && entityId != null)
			{
				clickFocus = entityId.transform;
				notifierLabel = entityId.gameObject.GetProperName();
				if (string.IsNullOrEmpty(notifierLabel))
					notifierLabel = entityId.gameObject.name;
			}

			Notification.ClickCallback customClick = null;
			if (clickFocus == null && WorldId >= 0)
			{
				int targetWorld = WorldId;
				var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(targetWorld) : null;
				if (string.IsNullOrEmpty(notifierLabel) && world != null)
					notifierLabel = world.GetComponent<ClusterGridEntity>()?.Name;
				customClick = _ =>
				{
					if (ClusterManager.Instance != null && ClusterManager.Instance.GetWorld(targetWorld) != null)
						ClusterManager.Instance.SetActiveWorld(targetWorld);
				};
			}

			if (string.IsNullOrEmpty(notifierLabel))
				notifierLabel = Title ?? string.Empty;

			string tooltipText = string.IsNullOrEmpty(Text) ? (Title ?? string.Empty) : Text;
			var notification = new Notification(
				Title ?? string.Empty,
				type,
				(List<Notification> n, object d) => tooltipText,
				null,
				expires: true,
				delay: 0f,
				custom_click_callback: customClick,
				custom_click_data: null,
				click_focus: clickFocus,
				volume_attenuation: true,
				clear_on_click: false,
				show_dismiss_button: true);

			// Critical: NotifierName MUST be non-null because NotificationExtensions.ReduceMessages
			// indexes a Dictionary by notification.NotifierName when notifications share a titleText.
			notification.NotifierName = "• " + notifierLabel;

			// Stamp Time/GameTime explicitly so NotificationScreen.Update does not expire it on the next frame.
			notification.Time = KTime.Instance != null ? KTime.Instance.UnscaledGameTime : 0f;
			notification.GameTime = UnityEngine.Time.time;

			IsApplying = true;
			try
			{
				// Route through NotificationManager when available so clicking the dismiss (X) button removes it cleanly.
				if (NotificationManager.Instance != null)
					NotificationManager.Instance.AddNotification(notification);
				else
					NotificationScreen.Instance?.AddNotification(notification);
			}
			finally
			{
				IsApplying = false;
			}
		}
	}
}
