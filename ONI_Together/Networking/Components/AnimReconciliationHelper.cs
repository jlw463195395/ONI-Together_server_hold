using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Patches.KleiPatches;
using System;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
	/// <summary>
	/// Static helper for setting animation elapsed time via reflection.
	/// Used by DuplicantStatePacket for continuous animation reconciliation.
	/// Resolves SetElapsedTime method or elapsedTime field once, then caches.
	/// </summary>
	internal static class AnimReconciliationHelper
	{
		private const float DriftThreshold = 0.6f;
		// The reliable PlayAnimPacket stream is authoritative; a periodic state packet only fills in when the
		// stream has been quiet this long (entity spawned or joined late, anim lost while unregistered).
		private const float RecentAnimSeconds = 2f;
		// perf/net M3 (A-F10): a building whose own state machine switched anims less than this ago keeps its anim
		// until the host confirms the mismatch (AnimSync's confirmation ~1.5 s later), instead of flip-flopping.
		private const float LocalSettleSeconds = 0.5f;
		private static readonly System.Collections.Generic.HashSet<int> PendingBuildingMismatch = new System.Collections.Generic.HashSet<int>();

		internal static void Reconcile(KBatchedAnimController kbac, HashedString animHash, KAnim.PlayMode playMode, float animSpeed, float elapsedTime, string source, int netId = 0)
		{
			try
			{
				if (netId != 0 && (PlayAnimPacket.ReceivedRecently(netId, RecentAnimSeconds)
					|| (kbac.TryGetComponent(out ONI_Together.Networking.OxySync.Components.OxySyncEntityPositionHandler handler) && handler.HasPendingVisuals)))
				{
					Shared.Sync.AnimSyncCounters.ReconcileSkipped++;
					return;
				}

				if (kbac.currentAnim != animHash)
				{
					if (netId != 0 && source == "AnimSyncPacket" && kbac.GetComponent<BuildingComplete>() != null)
					{
						bool seenBefore = PendingBuildingMismatch.Remove(netId);
						if (Shared.Perf.AnimSendRules.DeferBuildingOverride(kbac.GetElapsedTime(), LocalSettleSeconds, seenBefore))
						{
							if (PendingBuildingMismatch.Count > 4096)
								PendingBuildingMismatch.Clear();
							PendingBuildingMismatch.Add(netId);
							Shared.Sync.AnimSyncCounters.ReconcileSkipped++;
							return;
						}
					}
					Shared.Sync.AnimSyncCounters.ReconcileOverrides++;
					NetPerf.RecordAnimRx(kbac.gameObject, AnimRxKind.ReconcileRestart);
					KAnimControllerBase_Patches.AllowAnims();
					try
					{
						kbac.Play(animHash, playMode, animSpeed, 0f);
					}
					finally
					{
						// Invariant #10: a throw in Play must not leak globally-allowed anims.
						KAnimControllerBase_Patches.ForbidAnims();
					}
					ForceAnimUpdate(kbac, source);
					TrySetElapsedTime(kbac, elapsedTime);
                    return;
				}

				if (netId != 0)
					PendingBuildingMismatch.Remove(netId);

				// Looping animations (walk, climb, work) play smoothly on their own;
				// frequent elapsed-time rewinds from RTT lag cause visible leg/body twitching.
				if (playMode == KAnim.PlayMode.Loop)
					return;

				float localElapsed = kbac.GetElapsedTime();
				// perf/net M3: the interpolation delay is that many more anim seconds at 2x / 3x speed.
				if (Mathf.Abs(localElapsed - elapsedTime) > Shared.Perf.AnimSendRules.RewindThreshold(DriftThreshold, Time.timeScale))
				{
					Shared.Sync.AnimSyncCounters.ReconcileElapsedFixes++;
					if (elapsedTime < localElapsed - 0.1f)
						NetPerf.RecordAnimRx(kbac.gameObject, AnimRxKind.Rewind);
                    TrySetElapsedTime(kbac, elapsedTime);
				}
            }
            catch (Exception ex)
			{
				DebugConsole.LogWarning($"[{source}] Anim reconciliation failed: {ex}");
			}
		}

		internal static void TrySetElapsedTime(KBatchedAnimController kbac, float elapsedTime)
		{
			try
			{
                kbac.SetElapsedTime(elapsedTime);
            } catch(Exception e)
			{
				DebugConsole.LogWarning("[AnimReconciliationHelper] Something went wrong setting elapsed time");
			}
		}

		internal static void ForceAnimUpdate(KBatchedAnimController kbac, string source)
		{
			try
			{
				kbac.SetVisiblity(true);
				kbac.forceRebuild = true;
				kbac.SuspendUpdates(false);
				kbac.ConfigureUpdateListener();
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[{source}] ForceAnimUpdate failed: {ex}");
			}
		}
	}
}
