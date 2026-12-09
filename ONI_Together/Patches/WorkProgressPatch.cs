using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Synchronization;
using Shared.Profiling;
using Shared.Sync;
using System.Collections.Generic;
using UnityEngine;

[HarmonyPatch(typeof(Workable), nameof(Workable.WorkTick))]
public static class WorkProgressPatch
{
	private static readonly Dictionary<int, float> nextSendTime = new Dictionary<int, float>();
	private static readonly List<int> pruneScratch = new List<int>();
	private static float nextPruneTime;
	private const float SEND_INTERVAL = 0.5f;
	private const float PRUNE_INTERVAL = 60f;

	public static void Postfix(Workable __instance)
	{
		using var _ = Profiler.Scope();

		if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || MultiplayerSession.ConnectedPlayers.Count == 0)
			return;

		if (__instance.IsNullOrDestroyed())
			return;

		// Fast O(1) throttle check by instance ID before any component lookup, progress calc, or type string work.
		int instanceId = __instance.GetInstanceID();
		float now = Time.unscaledTime;
		if (nextSendTime.TryGetValue(instanceId, out float next) && now < next)
			return;

		if (ShouldSkip(__instance))
		{
			nextSendTime[instanceId] = now + 5f;
			return;
		}

		float workTime = __instance.GetWorkTime();
		if (workTime <= 0f || float.IsNaN(workTime))
			return;

		float percentComplete = __instance.GetPercentComplete();
		if (float.IsNaN(percentComplete) || float.IsInfinity(percentComplete))
			return;

		var identity = __instance.GetExistingNetIdentity();
		if (identity == null || identity.NetId == 0)
			return;

		nextSendTime[instanceId] = now + SEND_INTERVAL;

		if (now >= nextPruneTime)
		{
			nextPruneTime = now + PRUNE_INTERVAL;
			PruneStale(now);
		}

		var packet = new WorkableProgressPacket(__instance);
		int worldId = __instance.gameObject.GetMyWorldId();
		if (worldId < 0 || worldId == byte.MaxValue)
		{
			PacketSender.SendToAllClients(packet, PacketSendMode.Unreliable);
			return;
		}

		// Only send unreliable progress bar updates to clients viewing this world (or unknown active world).
		foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
		{
			if (player == null || player.PlayerId == MultiplayerSession.HostUserID || player.Connection == null || !player.ProtocolVerified)
				continue;
			if (ViewerTier.FullRate(WorldViewRegistry.GetActiveWorld(player.PlayerId), worldId))
				PacketSender.SendToPlayer(player.PlayerId, packet, PacketSendMode.Unreliable);
		}
	}

	private static void PruneStale(float now)
	{
		if (nextSendTime.Count < 128)
			return;
		pruneScratch.Clear();
		float cutoff = now - 15f;
		foreach (var kv in nextSendTime)
			if (kv.Value < cutoff)
				pruneScratch.Add(kv.Key);
		for (int i = 0; i < pruneScratch.Count; i++)
			nextSendTime.Remove(pruneScratch[i]);
		pruneScratch.Clear();
	}

	public static void ClearTracking()
	{
		using var _ = Profiler.Scope();

		nextSendTime.Clear();
		nextPruneTime = 0f;
	}

	private static bool ShouldSkip(Workable workable)
	{
		return workable is DefragmentationZone
			|| workable.GetType().Name == "RancherWorkable"
			|| workable is LiquidPumpingStation
			|| workable is Edible
			|| workable is Pickupable;
	}
}
