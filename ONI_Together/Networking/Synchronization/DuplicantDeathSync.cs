using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.DuplicantActions;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
	/// <summary>
	/// Synchronizes duplicant deaths from host to clients.
	/// Clients disable ChoreDriver/ChoreConsumer, so DieChore never runs locally.
	/// </summary>
	internal static class DuplicantDeathSync
	{
		private const float RosterIntervalSeconds = 30f;

		internal static int Sent, RosterSent, Applied, Skipped, Missing, Blocked;

		private static float _nextRoster;
		private static GameObject _runner;

		internal static string Describe() =>
			$"sent={Sent} roster={RosterSent} applied={Applied} skipped={Skipped} missing={Missing} blocked={Blocked}";

		internal static void EnsureRunner()
		{
			if (_runner != null) return;
			_runner = new GameObject("ONI_Together_DuplicantDeathSync");
			Object.DontDestroyOnLoad(_runner);
			_runner.AddComponent<Runner>();
		}

		internal static void OnDeathApplied(DeathMonitor.Instance smi)
		{
			try
			{
				if (!MultiplayerSession.IsHostInSession || smi == null || !smi.IsDuplicant)
					return;

				var identity = smi.gameObject.GetExistingNetIdentity();
				int netId = identity != null ? identity.NetId : 0;
				if (netId == 0)
					return;

				string deathId = smi.sm.death.Get(smi)?.Id ?? Db.Get().Deaths.Generic.Id;
				var packet = new DuplicantDeathPacket();
				packet.NetIds.Add(netId);
				packet.DeathIds.Add(deathId);

				PacketSender.SendToAllClients(packet);
				Sent++;
				DebugConsole.Log($"[DuplicantDeathSync] {smi.gameObject.GetProperName()} netId={netId} died ({deathId})");
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[DuplicantDeathSync] OnDeathApplied failed: {ex.Message}");
			}
		}

		private static void HostTick()
		{
			try
			{
				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || Grid.WidthInCells <= 0 || !Utils.IsInGame())
					return;

				float now = Time.unscaledTime;
				if (now < _nextRoster)
					return;

				_nextRoster = now + RosterIntervalSeconds;

				var packet = new DuplicantDeathPacket();
				foreach (var minion in global::Components.MinionIdentities.Items)
				{
					if (minion == null) continue;
					var go = minion.gameObject;
					if (!go.HasTag(GameTags.Dead)) continue;

					var identity = go.GetExistingNetIdentity();
					if (identity == null || identity.NetId == 0) continue;

					var smi = go.GetSMI<DeathMonitor.Instance>();
					string deathId = smi != null
						? (smi.sm.death.Get(smi)?.Id ?? Db.Get().Deaths.Generic.Id)
						: Db.Get().Deaths.Generic.Id;

					packet.NetIds.Add(identity.NetId);
					packet.DeathIds.Add(deathId);
				}

				if (packet.NetIds.Count > 0)
				{
					PacketSender.SendToAllClients(packet);
					RosterSent++;
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[DuplicantDeathSync] HostTick failed: {ex.Message}");
			}
		}

		internal static void ApplyOnClient(DuplicantDeathPacket packet)
		{
			if (packet == null || packet.NetIds == null || !Utils.IsInGame())
				return;

			int count = packet.NetIds.Count;
			for (int i = 0; i < count; i++)
			{
				try
				{
					int netId = packet.NetIds[i];
					string deathId = (packet.DeathIds != null && i < packet.DeathIds.Count)
						? packet.DeathIds[i]
						: string.Empty;

					if (!NetworkIdentityRegistry.TryGet(netId, out var identity) || identity == null)
					{
						Missing++;
						DebugConsole.Log($"[DuplicantDeathSync] Missing minion netId={netId}");
						continue;
					}

					var go = identity.gameObject;
					if (go.GetComponent<MinionIdentity>() == null)
						continue;

					var smi = go.GetSMI<DeathMonitor.Instance>();
					if (smi == null || smi.IsDead())
					{
						Skipped++;
						continue;
					}

					var death = (!string.IsNullOrEmpty(deathId) ? Db.Get().Deaths.TryGet(deathId) : null)
						?? Db.Get().Deaths.Generic;

					smi.sm.death.Set(death, smi, true);
					smi.GoTo(smi.sm.die);
					Applied++;
					DebugConsole.Log($"[DuplicantDeathSync] Applied death to {go.GetProperName()} netId={netId} ({death.Id})");
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[DuplicantDeathSync] ApplyOnClient failed at index {i}: {ex.Message}");
				}
			}
		}

		private sealed class Runner : MonoBehaviour
		{
			private void Update()
			{
				HostTick();
				CritterRemovalSync.FlushHost();
			}
		}
	}

	[HarmonyPatch]
	internal static class DuplicantDeathPatches
	{
		[HarmonyPatch(typeof(DeathMonitor.Instance), nameof(DeathMonitor.Instance.Kill))]
		[HarmonyPrefix]
		private static bool PrefixKill(DeathMonitor.Instance __instance)
		{
			if (MultiplayerSession.IsClient && MultiplayerSession.InActiveSession && __instance != null && __instance.IsDuplicant)
			{
				DuplicantDeathSync.Blocked++;
				return false;
			}
			return true;
		}

		[HarmonyPatch(typeof(DeathMonitor.Instance), nameof(DeathMonitor.Instance.ApplyDeath))]
		[HarmonyPostfix]
		private static void PostfixApplyDeath(DeathMonitor.Instance __instance)
		{
			DuplicantDeathSync.OnDeathApplied(__instance);
		}
	}
}
