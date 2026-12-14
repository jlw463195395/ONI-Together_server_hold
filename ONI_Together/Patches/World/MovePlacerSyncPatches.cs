using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components.Tools;
using Shared.Profiling;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Keeps the "relocate here" marker (MovePickupablePlacer / CancellableMove) in step with the host:
	/// the host tells clients when its marker goes away, and clients track theirs for the safety sweep in
	/// <see cref="MoveToLocationToolSyncer"/>.
	/// </summary>
	internal static class MovePlacerSyncPatches
	{
		[HarmonyPatch(typeof(CancellableMove), "OnSpawn")]
		internal static class CancellableMove_OnSpawn_Patch
		{
			public static void Postfix(CancellableMove __instance)
			{
				try
				{
					if (MultiplayerSession.InActiveSession && MultiplayerSession.IsClient && __instance != null && __instance.gameObject != null)
						MoveToLocationToolSyncer.TrackPlacer(__instance);
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[MovePlacerSync] OnSpawn tracking failed: {ex.Message}");
				}
			}
		}

		[HarmonyPatch(typeof(CancellableMove), "OnCleanUp")]
		internal static class CancellableMove_OnCleanUp_Patch
		{
			public static void Prefix(CancellableMove __instance)
			{
				using var _ = Profiler.Scope();
				try
				{
					if (__instance == null)
						return;
					MoveToLocationToolSyncer.UntrackPlacer(__instance);
					if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHostInSession)
						return;
					if (App.IsExiting || Game.IsQuitting() || Game.Instance == null || KMonoBehaviour.isLoadingScene)
						return;
					MoveToLocationToolSyncer.NotifyPlacerRemoved(Grid.PosToCell(__instance));
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[MovePlacerSync] OnCleanUp broadcast failed: {ex.Message}");
				}
			}
		}
	}
}
