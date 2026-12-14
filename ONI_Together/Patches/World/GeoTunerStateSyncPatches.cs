using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Host -> client mirror of the geotuner state machine parameters that only the host can change.
	/// <para>
	/// A geotuner tunes its geyser in the <c>broadcasting</c> state, which it reaches only after a duplicant finishes
	/// the switch-geyser chore (<c>AssignGeyser</c>) and the research work (<c>OnResearchCompleted</c> sets
	/// <c>hasBeenWorkedByResearcher</c>). Chores and work only run on the host, so a client's geotuner never left
	/// "research needed": its geyser kept no modification, and the geyser card showed 0 geotuners and the untuned
	/// average output. The client now gets the assigned geyser, the worked flag and the expiration timer, and its
	/// own state machine applies the tuning locally (<c>Toggle("Tuning", ApplyTuning, RemoveTuning)</c>).
	/// </para>
	/// Only the host sends; the matching <see cref="Networking.Packets.World.Handlers.GeoTunerHandler"/> entries apply
	/// on clients only. A joining client gets the same parameters from the save (the state machine serializes them).
	/// </summary>
	internal static class GeoTunerStateSyncPatches
	{
		internal static readonly int AssignedGeyserHash = Shared.Helpers.DeterministicHash.Hash32("GeoTunerAssignedGeyser");
		internal static readonly int WorkedHash = Shared.Helpers.DeterministicHash.Hash32("GeoTunerWorked");
		internal static readonly int TimerHash = Shared.Helpers.DeterministicHash.Hash32("GeoTunerTimer");

		private static bool CanSend(GeoTuner.Instance smi)
			=> smi != null && smi.gameObject != null && MultiplayerSession.IsHostInSession && !BuildingConfigPacket.IsApplyingPacket;

		private static void Send(GeoTuner.Instance smi, int hash, float value, string what)
		{
			try
			{
				var identity = smi.gameObject.AddOrGet<NetworkIdentity>();
				identity.RegisterIdentity();
				PacketSender.SendToAllClients(new BuildingConfigPacket
				{
					NetId = identity.NetId,
					Cell = Grid.PosToCell(smi.gameObject),
					ConfigHash = hash,
					Value = value,
					ConfigType = BuildingConfigType.Float,
				});
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[GeoTunerSync] Could not send {what}: {ex.Message}");
			}
		}

		[HarmonyPatch(typeof(GeoTuner.Instance), nameof(GeoTuner.Instance.AssignGeyser))]
		internal static class GeoTuner_AssignGeyser_Patch
		{
			public static void Postfix(GeoTuner.Instance __instance, Geyser geyser)
			{
				using var _ = Profiler.Scope();
				if (!CanSend(__instance))
					return;
				int geyserCell = geyser != null ? Grid.PosToCell(geyser.gameObject) : -1;
				Send(__instance, AssignedGeyserHash, geyserCell, "assigned geyser");
			}
		}

		[HarmonyPatch(typeof(GeoTuner), nameof(GeoTuner.OnResearchCompleted))]
		internal static class GeoTuner_OnResearchCompleted_Patch
		{
			public static void Postfix(GeoTuner.Instance smi)
			{
				using var _ = Profiler.Scope();
				if (!CanSend(smi))
					return;
				// Worked first: on the client it moves the state machine into broadcasting (resetting the timer locally),
				// then the host's timer value lands on top.
				Send(smi, WorkedHash, 1f, "worked flag");
				Send(smi, TimerHash, GeoTuner.GetRemainingExpiraionTime(smi), "expiration timer");
			}
		}

		[HarmonyPatch(typeof(GeoTuner), "ForgetWorkDoneByDupe")]
		internal static class GeoTuner_ForgetWorkDoneByDupe_Patch
		{
			public static void Postfix(GeoTuner.Instance smi)
			{
				using var _ = Profiler.Scope();
				if (!CanSend(smi))
					return;
				Send(smi, WorkedHash, 0f, "worked flag");
			}
		}
	}
}
