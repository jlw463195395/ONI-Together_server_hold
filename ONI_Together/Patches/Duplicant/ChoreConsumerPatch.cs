using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.DuplicantActions;
using Shared.Profiling;
using System.Collections.Generic;

namespace ONI_Together.Patches.Duplicant
{
	// Sync personal priorities (the 0-9 matrix)
	[HarmonyPatch(typeof(ChoreConsumer), "SetPersonalPriority")]
	public static class ChoreConsumerPatch
	{
		public static void Postfix(ChoreConsumer __instance, ChoreGroup group, int value)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession) return;

			// Check if we are currently applying a packet to avoid loops
			if (DuplicantPriorityPacket.IsApplying) return;

			if (__instance.TryGetComponent<MinionIdentity>(out var minion) && !minion.addToIdentityList)
				return;

			var identity = __instance.GetComponent<NetworkIdentity>();
			if (identity != null && identity.NetId == 0)
			{
				// A duplicant the host is still printing (claim crew, printing pod): ONI sets its priorities
				// before NetworkIdentity.OnSpawn registers it. Sent with NetId 0 these reached clients as
				// bursts of "[DuplicantPriorityPacket] NetId 0 not found" (play test 2026-11-30). Send the
				// value it has once it has a NetId instead.
				if (MultiplayerSession.IsHost)
				{
					var consumer = __instance;
					var choreGroup = group;
					SendWhenRegistered.Schedule(identity, "priority:" + group.Id, () =>
						PacketSender.SendToAllClients(new DuplicantPriorityPacket
						{
							NetId = identity.NetId,
							ChoreGroupId = choreGroup.Id,
							Priority = consumer.GetPersonalPriority(choreGroup)
						}));
				}
				return;
			}
			if (identity != null)
			{
				var packet = new DuplicantPriorityPacket
				{
					NetId = identity.NetId,
					ChoreGroupId = group.Id,
					Priority = value
				};

				if (MultiplayerSession.IsHost)
				{
					PacketSender.SendToAllClients(packet);
				}
				else
				{
					PacketSender.SendToHost(packet);
				}

				DebugConsole.Log($"[ChoreConsumerPatch] Sent priority update for {identity.name}: {group.Id} = {value}");
			}
		}
	}

	/// <summary>
	/// Host: runs a send once a NetworkIdentity has a NetId (checked every frame for up to ~10 s), one pending
	/// send per identity and key; the send reads the current value, so later changes are not lost.
	/// </summary>
	internal static class SendWhenRegistered
	{
		private const int MaxFrames = 600;
		private static readonly HashSet<(int, string)> Pending = new HashSet<(int, string)>();

		public static void ResetOnLevelLoad()
		{
			Pending.Clear();
		}

		public static void Schedule(NetworkIdentity identity, string key, System.Action send)
		{
			if (identity == null || Game.Instance == null) return;
			var token = (identity.GetInstanceID(), key);
			if (!Pending.Add(token)) return;
			// A coroutine, not GameScheduler: that one does not run while the game is paused.
			Game.Instance.StartCoroutine(Wait(identity, token, send));
		}

		private static System.Collections.IEnumerator Wait(NetworkIdentity identity, (int, string) token, System.Action send)
		{
			for (int frame = 0; frame < MaxFrames; frame++)
			{
				yield return null;
				if (identity == null || !MultiplayerSession.IsHostInSession)
					break;
				if (identity.NetId != 0)
				{
					Pending.Remove(token);
					send();
					yield break;
				}
			}
			Pending.Remove(token);
		}
	}
}
