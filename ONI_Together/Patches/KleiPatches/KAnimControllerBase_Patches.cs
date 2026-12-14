using HarmonyLib;
using Klei.AI;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Animation;
using ONI_Together.Networking.Packets.Core;
using ONI_Together.Networking.Packets.DuplicantActions;
using System;
using System.Linq;
using Shared.Profiling;
using Shared.Perf;
using static STRINGS.UI.CLUSTERMAP.ROCKETS;

namespace ONI_Together.Patches.KleiPatches
{
	class KAnimControllerBase_Patches
	{
		/// Playing Overrides

		static bool _allowedToPlayAnims = false;
		public static void AllowAnims() => _allowedToPlayAnims = true;
		public static void ForbidAnims() => _allowedToPlayAnims = false;
		public static bool CanPlayAnims => true;

		private static bool CanPlayForInstance(KAnimControllerBase instance)
		{
			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
				return true;
			if (_allowedToPlayAnims)
				return true;
			if (instance != null && instance.gameObject != null &&
				instance.gameObject.TryGetComponent<KPrefabID>(out var id) &&
				id.HasTag(GameTags.BaseMinion))
				return false;
			return true;
		}



		/// perf/net M3 (B-F5): Play() and Play(array) call Queue() internally; only the outermost call per controller
		/// sends. The old global bool was cleared by the first inner Queue's finalizer (Play(array) then re-sent every
		/// later anim as a queue packet: the client replayed the tail) and it swallowed other controllers' Plays that
		/// Stop() callbacks fire while it was set.
		private static readonly KAnimControllerBase[] _scope = new KAnimControllerBase[32];
		private static int _scopeDepth;

		private static bool InScope(KAnimControllerBase instance)
		{
			int n = Math.Min(_scopeDepth, _scope.Length);
			for (int i = 0; i < n; i++)
				if (ReferenceEquals(_scope[i], instance))
					return true;
			return false;
		}

		private static bool EnterScope(KAnimControllerBase instance)
		{
			bool nested = InScope(instance);
			if (_scopeDepth < _scope.Length)
				_scope[_scopeDepth] = instance;
			_scopeDepth++;
			return nested;
		}

		private static void ExitScope()
		{
			if (_scopeDepth <= 0)
				return;
			_scopeDepth--;
			if (_scopeDepth < _scope.Length)
				_scope[_scopeDepth] = null;
		}

		private struct LastPlay
		{
			public int Anim, Mode, SpeedKey;
			public bool WasPlay;
		}

		// Last PlayAnim intent per NetId (dedupe of repeated loop Plays, B-F5).
		private static readonly System.Collections.Generic.Dictionary<int, LastPlay> LastPlays = new System.Collections.Generic.Dictionary<int, LastPlay>();
		// A ClearQueue waits for the same controller's next Queue (TransitionDriver: ClearQueue + Queue(loop)) and rides
		// on it as a flag; one nobody followed goes out alone at the end of the frame (FlushPendingClears).
		private static readonly System.Collections.Generic.Dictionary<KAnimControllerBase, int> PendingClears = new System.Collections.Generic.Dictionary<KAnimControllerBase, int>();
		private static readonly System.Collections.Generic.List<KAnimControllerBase> _pendingClearScratch = new System.Collections.Generic.List<KAnimControllerBase>();

		internal static void ForgetNetId(int netId) => LastPlays.Remove(netId);

		internal static void ClearSendState()
		{
			LastPlays.Clear();
			PendingClears.Clear();
		}

		static void SendToViewingWorld(KAnimControllerBase instance, PlayAnimPacket packet, bool viewportFiltered)
		{
			var kind = packet.AnimHashes.Length == 0 ? AnimSendKind.ClearQueue
				: packet.AnimHashes.Length > 1 ? AnimSendKind.PlayRange
				: packet.IsQueue ? AnimSendKind.Queue : AnimSendKind.Play;
			int bytes = 33 + 4 * packet.AnimHashes.Length;
			int worldId = instance.gameObject.GetMyWorldId();
			PlayAnimInterest.NotePlayAnimSent(packet.NetId);
			if (worldId < 0 || worldId == byte.MaxValue)
			{
				PacketSender.SendToAllClients(packet);
				NetPerf.RecordAnimSend(instance.gameObject, kind, MultiplayerSession.RemotePlayerCount, bytes);
				return;
			}

			byte[] cachedBytes = null;
			int recipients = 0;
			bool culled = false;
			foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
			{
				if (player == null || player.PlayerId == MultiplayerSession.HostUserID || !player.ProtocolVerified || player.Connection == null || player.readyState != ONI_Together.Networking.States.ClientReadyState.Ready)
					continue;
				int activeWorld = ONI_Together.Networking.Synchronization.WorldViewRegistry.GetActiveWorld(player.PlayerId);
				if (activeWorld >= 0 && activeWorld != worldId)
					continue;
				// Off-screen viewers get the current anim as a snapshot once the entity is within the margin.
				if (viewportFiltered && !PlayAnimInterest.ShouldSend(player.PlayerId, packet.NetId))
				{
					culled = true;
					continue;
				}
				PacketSender.SendPreSerializedToPlayer(player, packet, ref cachedBytes, PacketSendMode.Reliable);
				recipients++;
			}
			NetPerf.RecordAnimSend(instance.gameObject, kind, recipients, bytes);
			if (culled)
				NetPerf.RecordAnimSkip(instance.gameObject, AnimSendKind.Culled);
		}

		/// <summary>
		/// Host: a client switched active worlds. Its viewport interest starts over; entities of the new world get their
		/// current anim as soon as they are within the client's view (PlayAnimInterest), not all at once.
		/// </summary>
		internal static void SendCurrentWorldAnimsToPlayer(ulong playerId, int worldId)
		{
			if (!MultiplayerSession.IsHostInSession || worldId < 0)
				return;
			PlayAnimInterest.ResetPlayer(playerId);
		}

		internal static void SendCurrentAnimSnapshot(ulong playerId, UnityEngine.GameObject go)
		{
			var identity = go.GetExistingNetIdentity();
			if (identity == null || identity.NetId == 0)
				return;
			if (!go.TryGetComponent<KAnimControllerBase>(out var kbac) || kbac == null || kbac.CurrentAnim == null)
				return;
			HashedString current = kbac.currentAnim;
			if (current.hash == 0)
				return;
			// playSpeed already includes the PlaySpeedMultiplier (KAnimControllerBase.StartQueuedAnim).
			PacketSender.SendToPlayer(playerId, new PlayAnimPacket(identity.NetId, new[] { current }, false, kbac.mode, kbac.playSpeed, kbac.GetElapsedTime()), PacketSendMode.Reliable);
			NetPerf.RecordAnimSend(go, AnimSendKind.Snapshot, 1, 37);
		}

		private static bool TryResolveTarget(KAnimControllerBase instance, out int netId, out bool isDoor)
		{
			netId = 0;
			isDoor = false;
			if (!MultiplayerSession.InActiveSession || MultiplayerSession.IsClient)
				return false;
			if (instance.gameObject.IsNullOrDestroyed() || !instance.gameObject.TryGetComponent<KPrefabID>(out var id))
				return false;
			isDoor = instance.GetComponent<Door>() != null;
			if (!id.HasTag(GameTags.BaseMinion) && !id.HasTag(GameTags.Creature) && !isDoor) // Allow BaseMinion, Creature and Doors
				return false;

			netId = isDoor ? (instance.GetExistingNetIdentity()?.NetId ?? 0) : instance.GetNetId();
			if (netId == 0)
			{
				if (!isDoor && DebugConsole.VerboseEnabled)
					DebugConsole.LogVerbose("no netId found on " + instance.GetProperName());
				return false;
			}
			return true;
		}

		static void SendSingleAnimPacketToClients(KAnimControllerBase __instance, bool queueing, HashedString anim, KAnim.PlayMode mode = KAnim.PlayMode.Once, float speed = 1f, float time_offset = 0f)
		{
			if (!TryResolveTarget(__instance, out int netId, out bool isDoor))
				return;

			float effectiveSpeed = AnimSendRules.EffectiveSpeed(speed, __instance.PlaySpeedMultiplier);
			int speedKey = AnimSendRules.SpeedKey(effectiveSpeed);
			bool clearFirst = PendingClears.Remove(__instance) && queueing; // a Play's own Stop() clears the queue anyway
			bool hasLast = LastPlays.TryGetValue(netId, out var last);
			if (!clearFirst && AnimSendRules.IsRedundantLoopPlay(hasLast, last.Anim, last.Mode, last.SpeedKey, last.WasPlay,
					anim.HashValue, (int)mode, speedKey, queueing, (int)KAnim.PlayMode.Loop))
			{
				NetPerf.RecordAnimSkip(__instance.gameObject, AnimSendKind.Deduped);
				return;
			}
			LastPlays[netId] = new LastPlay { Anim = anim.HashValue, Mode = (int)mode, SpeedKey = speedKey, WasPlay = !queueing };

			SendToViewingWorld(__instance, new PlayAnimPacket(netId, [anim], queueing, mode, effectiveSpeed, time_offset) { ClearQueueFirst = clearFirst }, viewportFiltered: !isDoor);
		}

		static void SendAnimPacketToClients(KAnimControllerBase __instance, bool queueing, HashedString[] anims, KAnim.PlayMode mode = KAnim.PlayMode.Once, float speed = 1f, float time_offset = 0f)
		{
			using var _ = Profiler.Scope();

			if (anims == null || anims.Length == 0 || !TryResolveTarget(__instance, out int netId, out bool isDoor))
				return;
			PendingClears.Remove(__instance);
			LastPlays[netId] = new LastPlay { Anim = anims[anims.Length - 1].HashValue, Mode = (int)mode, SpeedKey = AnimSendRules.SpeedKey(speed), WasPlay = false };
			SendToViewingWorld(__instance, new PlayAnimPacket(netId, anims, queueing, mode, speed, time_offset), viewportFiltered: !isDoor);
		}

		/// <summary>Host, end of frame (AnimSyncCoordinator.LateUpdate): ClearQueue calls that no Queue picked up.</summary>
		internal static void FlushPendingClears()
		{
			if (PendingClears.Count == 0)
				return;
			_pendingClearScratch.Clear();
			foreach (var kv in PendingClears)
				_pendingClearScratch.Add(kv.Key);
			PendingClears.Clear();
			for (int i = 0; i < _pendingClearScratch.Count; i++)
			{
				var instance = _pendingClearScratch[i];
				try
				{
					if (instance.IsNullOrDestroyed() || !TryResolveTarget(instance, out int netId, out bool isDoor))
						continue;
					LastPlays.Remove(netId);
					SendToViewingWorld(instance, new PlayAnimPacket(netId, Array.Empty<HashedString>(), true, KAnim.PlayMode.Once, 1f, 0f) { ClearQueueFirst = true }, viewportFiltered: !isDoor);
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning($"[KAnimControllerBase_Patches] ClearQueue flush failed: {ex.Message}");
				}
			}
			_pendingClearScratch.Clear();
		}

		[HarmonyPatch(typeof(KAnimControllerBase), nameof(KAnimControllerBase.ClearQueue))]
		public class KAnimControllerBase_ClearQueue_Patch
		{
			public static void Prefix(KAnimControllerBase __instance)
			{
				try
				{
					if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost || !MultiplayerSession.HasRemotePlayers)
						return;
					if (__instance == null || InScope(__instance) || !TryResolveTarget(__instance, out _, out _))
						return;
					PendingClears[__instance] = UnityEngine.Time.frameCount;
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning($"[KAnimControllerBase_ClearQueue_Patch.Prefix] {ex.Message}");
				}
			}
		}

		[HarmonyPatch(typeof(KAnimControllerBase), nameof(KAnimControllerBase.Play), [typeof(HashedString), typeof(KAnim.PlayMode), typeof(float), typeof(float)])]
		public class KAnimControllerBase_Play_Patch
		{
			public static bool Prefix(KAnimControllerBase __instance, HashedString anim_name, KAnim.PlayMode mode, float speed, float time_offset)
			{
				using var _ = Profiler.Scope();
				bool nested = EnterScope(__instance);

				try
				{
					if (!MultiplayerSession.InActiveSession)
						return true;
					if (__instance.IsNullOrDestroyed() || !__instance.enabled) return CanPlayAnims;

					if (MultiplayerSession.IsHost && !nested)
						SendSingleAnimPacketToClients(__instance, false, anim_name, mode, speed, time_offset);
					return CanPlayForInstance(__instance);
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[KAnimControllerBase_Play_Patch.Prefix] {ex}");
					return true;
				}
			}

			public static void Finalizer() => ExitScope();
		}

		[HarmonyPatch(typeof(KAnimControllerBase), nameof(KAnimControllerBase.Play), [typeof(HashedString[]), typeof(KAnim.PlayMode)])]
		public class KAnimControllerBase_PlayRange_Patch
		{
			public static bool Prefix(KAnimControllerBase __instance, HashedString[] anim_names, KAnim.PlayMode mode)
			{
				using var _ = Profiler.Scope();
				bool nested = EnterScope(__instance);

				try
				{
					if (!MultiplayerSession.InActiveSession)
						return true;
					if (__instance.IsNullOrDestroyed() || !__instance.enabled) return CanPlayAnims;
					if (MultiplayerSession.IsHost && !nested)
						SendAnimPacketToClients(__instance, false, anim_names, mode);
					return CanPlayForInstance(__instance);
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[KAnimControllerBase_PlayRange_Patch.Prefix] {ex}");
					return true;
				}
			}

			public static void Finalizer() => ExitScope();
		}

		[HarmonyPatch(typeof(KAnimControllerBase), nameof(KAnimControllerBase.Queue))]
		public class KAnimControllerBase_Queue_Patch
		{
			public static bool Prefix(KAnimControllerBase __instance, HashedString anim_name, KAnim.PlayMode mode, float speed, float time_offset)
			{
				using var _ = Profiler.Scope();
				bool nested = EnterScope(__instance);

				try
				{
					if (!MultiplayerSession.InActiveSession)
						return true;
					if (__instance.IsNullOrDestroyed() || !__instance.enabled) return CanPlayAnims;
					if (MultiplayerSession.IsHost && !nested)
						SendSingleAnimPacketToClients(__instance, true, anim_name, mode, speed, time_offset);
					return CanPlayForInstance(__instance);
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[KAnimControllerBase_Queue_Patch.Prefix] {ex}");
					return true;
				}
			}

			public static void Finalizer() => ExitScope();
		}

		/// Kanim Overrides

		private static bool TogglingOverrideFromPacket = false;
		internal static void AddKanimOverride(KAnimControllerBase kbac, string kanim, float priority)
		{
			using var _ = Profiler.Scope();

			TogglingOverrideFromPacket = true;
			try
			{
				if (Assets.TryGetAnim(kanim, out var anim))
					kbac.AddAnimOverrides(anim, priority);
				else
					DebugConsole.LogWarning("could not find anim " + kanim);
			}
			finally
			{
				TogglingOverrideFromPacket = false;
			}
		}

		internal static void RemoveKanimOverride(KAnimControllerBase kbac, string kanim)
		{
			using var _ = Profiler.Scope();

			TogglingOverrideFromPacket = true;
			try
			{
				if (Assets.TryGetAnim(kanim, out var anim))
					kbac.RemoveAnimOverrides(anim);
				else
					DebugConsole.LogWarning("could not find anim " + kanim);
			}
			finally
			{
				TogglingOverrideFromPacket = false;
			}
		}


		[HarmonyPatch(typeof(KAnimControllerBase), nameof(KAnimControllerBase.AddAnimOverrides))]
		public class KAnimControllerBase_AddAnimOverrides_Patch
		{
			public static bool Prefix(KAnimControllerBase __instance, KAnimFile kanim_file, float priority = 0f)
			{
				using var _ = Profiler.Scope();

				try
				{
					if (!MultiplayerSession.InActiveSession) return kanim_file != null;

					//leave to minions for now, potentially remove later
					if (!__instance.HasTag(GameTags.BaseMinion))
						return kanim_file != null;

					if (MultiplayerSession.IsClient)
						return TogglingOverrideFromPacket;

					PacketSender.SendToAllClients(new ToggleAnimOverridePacket(__instance.gameObject, kanim_file, priority));
					return kanim_file != null;
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[KAnimControllerBase_AddAnimOverrides_Patch.Prefix] {ex}");
					return kanim_file != null;
				}
			}
		}

		[HarmonyPatch(typeof(KAnimControllerBase), nameof(KAnimControllerBase.RemoveAnimOverrides))]
		public class KAnimControllerBase_RemoveAnimOverrides_Patch
		{
			public static bool Prefix(KAnimControllerBase __instance, KAnimFile kanim_file)
			{
				using var _ = Profiler.Scope();

				try
				{
					if (!MultiplayerSession.InActiveSession) return kanim_file != null;

					//leave to minions for now, potentially remove later
					if (!__instance.HasTag(GameTags.BaseMinion))
						return kanim_file != null;

					if (MultiplayerSession.IsClient)
						return TogglingOverrideFromPacket;

					PacketSender.SendToAllClients(new ToggleAnimOverridePacket(__instance.gameObject, kanim_file));
					return kanim_file != null;
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[KAnimControllerBase_RemoveAnimOverrides_Patch.Prefix] {ex}");
					return kanim_file != null;
				}
			}
		}

		/// Symbol Visibility

		[HarmonyPatch(typeof(KAnimControllerBase), nameof(KAnimControllerBase.SetSymbolVisiblity))]
		public class KAnimControllerBase_SetSymbolVisiblity_Patch
		{
			public static void Prefix(KAnimControllerBase __instance, KAnimHashedString symbol, bool is_visible)
			{
				using var _ = Profiler.Scope();

				try
				{
					if (!Utils.IsHostMinion(__instance) || __instance.GetNetId() == 0)
						return;

					PacketSender.SendToAllClients(new SymbolVisibilityTogglePacket(__instance, symbol, is_visible));
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[KAnimControllerBase_SetSymbolVisiblity_Patch.Prefix] {ex}");
				}
			}
		}
	}
}