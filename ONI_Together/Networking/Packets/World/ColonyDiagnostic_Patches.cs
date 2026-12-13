using HarmonyLib;
using ONI_Together.Networking.Packets.Events;
using System.Collections.Generic;
using Shared.Profiling;
using Shared.Time;
using UnityEngine;
using static ColonyDiagnostic;

namespace ONI_Together.Networking.Packets.World
{
	/// <summary>
	/// Colony diagnostics (the top-left "Idle", "Breathability", ... rows) on clients show the host's results.
	/// Clients run no duplicant AI, so their own evaluation is meaningless.
	///
	/// Play test 2026-11-30: on the same asteroid the host showed "Idle" and the client "Breathability". Every
	/// world has its own diagnostic objects, but the host sent each Evaluate() result keyed by class name only,
	/// so on the client the last world evaluated (any of the 16 asteroids) set the result of that diagnostic on
	/// every world; the per-chore-group diagnostics also collapsed onto one entry. It also sent every evaluation,
	/// ~140 reliable packets/s. Now:
	/// - host: ColonyDiagnostic.SetResult (the final LatestResult, after subclass overrides) is sent as
	///   (world, ColonyDiagnostic.id) when it changed, and again every RefreshSeconds so late joiners catch up;
	/// - client: the result is cached per (world, id), applied to that diagnostic at once, and substituted
	///   whenever the client's own Sim4000ms sets a result; no data yet shows ONI's "no data" result.
	/// </summary>
	internal class ColonyDiagnostic_Patches
	{
		private const double RefreshSeconds = 30.0;

		private struct Sent
		{
			public DiagnosticResult.Opinion Opinion;
			public string Message;
			public int TargetNetId;
			public double Time;
		}

		private static readonly Dictionary<(int World, string Id), DiagnosticResult> CachedResults = new Dictionary<(int, string), DiagnosticResult>();
		private static readonly Dictionary<(int World, string Id), Sent> LastSent = new Dictionary<(int, string), Sent>();

		internal static void ClearState()
		{
			CachedResults.Clear();
			LastSent.Clear();
		}

		internal static void OnPacketReceived(DiagnosticPacket packet)
		{
			using var _ = Profiler.Scope();

			var result = packet.ToResult();
			CachedResults[(packet.WorldId, packet.DiagnosticId)] = result;

			var utility = ColonyDiagnosticUtility.Instance;
			if (utility == null || ClusterManager.Instance == null || ClusterManager.Instance.GetWorld(packet.WorldId) == null)
				return;
			try
			{
				utility.GetDiagnostic(packet.DiagnosticId, packet.WorldId)?.SetResult(result);
			}
			catch (KeyNotFoundException)
			{
				// The world's diagnostics are not created yet; the cache applies at its first Sim4000ms.
			}
		}

		private static bool TryGetCached(ColonyDiagnostic diagnostic, out DiagnosticResult result) =>
			CachedResults.TryGetValue((diagnostic.worldID, diagnostic.id), out result);

		[HarmonyPatch(typeof(ColonyDiagnostic), nameof(ColonyDiagnostic.Evaluate))]
		public class ColonyDiagnostic_Evaluate_Patch
		{
			// Client: skip the local evaluation (the result is replaced in SetResult anyway).
			public static bool Prefix(ColonyDiagnostic __instance, ref DiagnosticResult __result)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsClient)
					return true;
				__result = TryGetCached(__instance, out var cached) ? cached : ColonyDiagnosticUtility.NoDataResult;
				return false;
			}
		}

		[HarmonyPatch(typeof(ColonyDiagnostic), nameof(ColonyDiagnostic.SetResult))]
		public class ColonyDiagnostic_SetResult_Patch
		{
			public static void Prefix(ColonyDiagnostic __instance, ref DiagnosticResult result)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsClient)
					return;
				result = TryGetCached(__instance, out var cached) ? cached : ColonyDiagnosticUtility.NoDataResult;
			}

			public static void Postfix(ColonyDiagnostic __instance, DiagnosticResult result)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.HasRemotePlayers)
					return;

				var key = (__instance.worldID, __instance.id);
				double now = MonotonicClock.Seconds;
				string message = result.Message ?? string.Empty;
				var targetGo = result.clickThroughTarget?.second;
				var targetIdentity = targetGo != null ? targetGo.GetExistingNetIdentity() : null;
				int targetNetId = targetIdentity != null ? targetIdentity.NetId : 0;
				if (LastSent.TryGetValue(key, out var last) && last.Opinion == result.opinion
					&& last.Message == message && last.TargetNetId == targetNetId && now - last.Time < RefreshSeconds)
					return;

				LastSent[key] = new Sent { Opinion = result.opinion, Message = message, TargetNetId = targetNetId, Time = now };
				PacketSender.SendToAllClients(new DiagnosticPacket(__instance.worldID, __instance.id, result));
			}
		}
	}
}
