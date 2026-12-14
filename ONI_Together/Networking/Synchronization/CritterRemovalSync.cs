using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.World;

namespace ONI_Together.Networking.Synchronization
{
	/// <summary>
	/// Synchronizes host-side critter removals (aging, starvation, deletion) to clients.
	/// EntityReconciler skips CreatureBrain entities so removed critters otherwise remained on clients.
	/// </summary>
	internal static class CritterRemovalSync
	{
		private static readonly HashSet<int> Pending = new HashSet<int>();

		internal static int Sent, Applied, Missing;

		internal static string Describe() => $"sent={Sent} applied={Applied} missing={Missing}";

		internal static void Reset() => Pending.Clear();

		internal static void QueueHostRemoval(int netId)
		{
			if (netId == 0)
				return;
			Pending.Add(netId);
		}

		internal static void FlushHost()
		{
			if (Pending.Count == 0)
				return;
			try
			{
				if (!MultiplayerSession.IsHostInSession
					|| !MultiplayerSession.SessionHasPlayers
					|| App.IsExiting
					|| Game.IsQuitting()
					|| GameServerHardSync.IsHardSyncInProgress
					|| Grid.WidthInCells <= 0
					|| !Utils.IsInGame())
				{
					Pending.Clear();
					return;
				}

				var packet = new CritterRemovedPacket
				{
					NetIds = new List<int>(Pending)
				};
				Pending.Clear();
				PacketSender.SendToAllClients(packet, PacketSendMode.Reliable);
				Sent += packet.NetIds.Count;
			}
			catch (System.Exception ex)
			{
				Pending.Clear();
				DebugConsole.LogWarning($"[CritterRemovalSync] FlushHost failed: {ex.Message}");
			}
		}

		internal static void ApplyOnClient(CritterRemovedPacket packet)
		{
			if (packet == null || packet.NetIds == null || !Utils.IsInGame())
				return;

			for (int i = 0; i < packet.NetIds.Count; i++)
			{
				try
				{
					int netId = packet.NetIds[i];
					// Usually already gone here: the death the host synced (DuplicantDeathSync) ran its own course on this
					// client, which destroyed the corpse before the host's removal arrived. Counted in Missing, not as a registry failure.
					if (netId == 0 || !NetworkIdentityRegistry.Exists(netId) || !NetworkIdentityRegistry.TryGet(netId, out var identity) || identity == null)
					{
						Missing++;
						continue;
					}

					var go = identity.gameObject;
					bool isRemovable = go.GetComponent<CreatureBrain>() != null
						|| go.GetComponent<RemoteWorker>() != null
						|| go.GetComponent<RemoteWorkerSM>() != null
						|| go.GetComponent<RoverModifiers>() != null
						|| (go.TryGetComponent<KPrefabID>(out var kpid) && kpid.HasTag(GameTags.Creature));
					if (!isRemovable)
						continue;

					if (go.TryGetComponent<RemoteWorkerSM>(out var rw) && rw.HomeDepot != null && rw.HomeDepot.RemoteWorker == rw)
						rw.HomeDepot.RemoteWorker = null;

					Util.KDestroyGameObject(go);
					Applied++;
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[CritterRemovalSync] ApplyOnClient failed at index {i}: {ex.Message}");
				}
			}
		}
	}
}
