using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Patches.KleiPatches;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Shared.Profiling;
using UnityEngine;

public class PlayAnimPacket : IPacket
{

	public PlayAnimPacket() { }
	public PlayAnimPacket(int targetNetId, HashedString[] anims, bool queue, KAnim.PlayMode mode, float speed, float offset)
	{
		using var _ = Profiler.Scope();

		NetId = targetNetId;
		AnimHashes = anims;
		IsQueue = queue;
		Mode = mode;
		Speed = speed;
		TimeOffset = offset;
		TimeStamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
	}

	public int NetId;
	public long TimeStamp;
	public HashedString[] AnimHashes = [];
	public KAnim.PlayMode Mode;
	public float Speed;
	public float TimeOffset;
	public bool IsQueue; // Supports Queue()
	/// <summary>perf/net M3: clear the anim queue first (host ClearQueue); with no anims it is a bare ClearQueue.
	/// Carried in bit 8 of Mode (Shared.Perf.AnimSendRules.ClearQueueFlag): wire change.</summary>
	public bool ClearQueueFirst;
	bool MultipleAnims => AnimHashes.Count() > 1;

    public void Serialize(BinaryWriter writer)
	{
		using var _ = Profiler.Scope();

		writer.Write(NetId);
		writer.Write(TimeStamp);
		writer.Write(Shared.Perf.AnimSendRules.EncodeMode((int)Mode, ClearQueueFirst));
		writer.Write(Speed);
		writer.Write(TimeOffset);
		writer.Write(IsQueue);

		writer.Write(AnimHashes.Count());
		foreach (var hashedString in AnimHashes)
			writer.Write(hashedString.HashValue);
	}

	public void Deserialize(BinaryReader reader)
	{
		using var _ = Profiler.Scope();

		NetId = reader.ReadInt32();
		TimeStamp = reader.ReadInt64();
		Mode = (KAnim.PlayMode)Shared.Perf.AnimSendRules.DecodeMode(reader.ReadInt32(), out ClearQueueFirst);
		Speed = reader.ReadSingle();
		TimeOffset = reader.ReadSingle();
		IsQueue = reader.ReadBoolean();

		int count = reader.ReadInt32();
		AnimHashes = new HashedString[count];
		for (int i = 0; i < count; i++)
			AnimHashes[i] = new HashedString(reader.ReadInt32());
	}

	private static readonly Dictionary<int, long> LastIdUpdates = [];
	private static readonly Dictionary<int, float> LastReceiveTimes = [];

	// Invariant #6: bound long-lived collections. Prune per-entity entry on cleanup,
	// clear the whole map on session teardown via NetworkIdentityRegistry.Clear().
	public static void ForgetNetId(int netId)
	{
		LastIdUpdates.Remove(netId);
		LastReceiveTimes.Remove(netId);
		KAnimControllerBase_Patches.ForgetNetId(netId);
	}

	public static void ClearState()
	{
		LastIdUpdates.Clear();
		LastReceiveTimes.Clear();
		KAnimControllerBase_Patches.ClearSendState();
	}

	/// <summary>
	/// Client: a PlayAnimPacket for the entity arrived less than <paramref name="seconds"/> ago. The periodic,
	/// unreliable state packets (DuplicantStatePacket, AnimSyncPacket) must not override the reliable,
	/// ordered anim stream then: they were sampled at another moment and restarted or replaced anims
	/// (clearing ONI's anim queue), one source of the play test's wrong client animations.
	/// </summary>
	public static bool ReceivedRecently(int netId, float seconds) =>
		LastReceiveTimes.TryGetValue(netId, out var time) && Time.unscaledTime - time < seconds;

	public void OnDispatched()
	{
		using var _ = Profiler.Scope();

		if (MultiplayerSession.IsHost)
			return;

		if (!NetworkIdentityRegistry.TryGet(NetId, out var go) || go == null)
			return; // also a destroyed identity the registry still lists

		// Keep the last event time per entity so older anim packets cannot rewind newer state.
		if (LastIdUpdates.TryGetValue(NetId, out var lastTimeStamp) && lastTimeStamp > TimeStamp)
		{
			Shared.Sync.AnimSyncCounters.PlayStale++;
			return;
		}
		LastIdUpdates[NetId] = TimeStamp;
		LastReceiveTimes[NetId] = Time.unscaledTime;

		if (!AnimHashes.Any() && !ClearQueueFirst)
		{
			DebugConsole.LogWarning("emtpy anim list dispatched for " + go.name);
			return;
		}

		if (!go.TryGetComponent(out KBatchedAnimController kbac))
			return;

		// Duplicants and critters are drawn a buffer behind the host (snapshot interpolation); the anim waits
		// for the same host time so it starts when the body gets there, not 150-300 ms early.
		if (go.TryGetComponent(out ONI_Together.Networking.OxySync.Components.OxySyncEntityPositionHandler handler))
			handler.DeferVisual(TimeStamp, () => Apply(kbac));
		else
			Apply(kbac);
	}

	private void Apply(KBatchedAnimController kbac)
	{
		if (kbac == null)
			return; // destroyed while the anim was held back

		if (ClearQueueFirst)
		{
			kbac.ClearQueue(); // host TransitionDriver: ClearQueue + Queue(loop); stale queued anims must not play first
			if (AnimHashes.Length == 0)
				return;
		}

		// perf/net M1: the same anim restarted while it was still playing is a visible replay.
		if (!IsQueue && AnimHashes.Length > 0 && kbac.currentAnim == AnimHashes[0] && kbac.GetElapsedTime() > 0.2f)
			NetPerf.RecordAnimRx(kbac.gameObject, AnimRxKind.Replay);
		NetPerf.RecordAnimRx(kbac.gameObject, AnimRxKind.Applied);

		if (MultipleAnims)
		{
			KAnimControllerBase_Patches.AllowAnims();
			try
			{
				kbac.Play(AnimHashes, Mode);
			}
			finally
			{
				KAnimControllerBase_Patches.ForbidAnims();
			}
		}
		else
		{
			KAnimControllerBase_Patches.AllowAnims();
			try
			{
				if (IsQueue)
					kbac.Queue(AnimHashes.FirstOrDefault(), Mode, Speed, TimeOffset);
				else
					kbac.Play(AnimHashes.FirstOrDefault(), Mode, Speed, TimeOffset);
			}
			finally
			{
				KAnimControllerBase_Patches.ForbidAnims();
			}
		}
		// Force updates for animation to tick properly
		ForceAnimUpdate(kbac);
		Shared.Sync.AnimSyncCounters.PlayApplied++;
		if (kbac.TryGetComponent<AnimStateSyncer>(out var syncer))
			syncer.MarkSnapshotReceived();
	}

	private void ForceAnimUpdate(KBatchedAnimController kbac)
	{
		using var _ = Profiler.Scope();

		try
		{
			kbac.SetVisiblity(true);
			kbac.forceRebuild = true;
			kbac.SuspendUpdates(false);
			kbac.ConfigureUpdateListener();
		}
		catch (Exception ex)
		{
			DebugConsole.LogError($"[PlayAnimPacket] Failed to force anim update for NetId {NetId}: {ex}");
		}

	}
}
