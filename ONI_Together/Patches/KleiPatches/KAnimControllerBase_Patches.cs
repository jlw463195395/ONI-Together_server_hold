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



		///Play() has internal calls to "Queue", prevent duplicate entries
		static bool LockAnimSending = false;
		static void Unlock() => LockAnimSending = false;
		static void SendToViewingWorld(KAnimControllerBase instance, PlayAnimPacket packet)
		{
			var kind = packet.AnimHashes.Length > 1 ? AnimSendKind.PlayRange : packet.IsQueue ? AnimSendKind.Queue : AnimSendKind.Play;
			int bytes = 33 + 4 * packet.AnimHashes.Length;
			int worldId = instance.gameObject.GetMyWorldId();
			if (worldId < 0 || worldId == byte.MaxValue)
			{
				PacketSender.SendToAllClients(packet);
				NetPerf.RecordAnimSend(instance.gameObject, kind, MultiplayerSession.RemotePlayerCount, bytes);
				return;
			}

			byte[] cachedBytes = null;
			int recipients = 0;
			foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
			{
				if (player == null || player.PlayerId == MultiplayerSession.HostUserID || !player.ProtocolVerified || player.Connection == null || player.readyState != ONI_Together.Networking.States.ClientReadyState.Ready)
					continue;
				int activeWorld = ONI_Together.Networking.Synchronization.WorldViewRegistry.GetActiveWorld(player.PlayerId);
				if (activeWorld >= 0 && activeWorld != worldId)
					continue;
				PacketSender.SendPreSerializedToPlayer(player, packet, ref cachedBytes, PacketSendMode.Reliable);
				recipients++;
			}
			NetPerf.RecordAnimSend(instance.gameObject, kind, recipients, bytes);
		}

		/// <summary>
		/// Host: when a client switches active worlds, immediately push current loop/work animations for
		/// live duplicants and critters on that world so world-culled PlayAnimPackets never leave stale poses.
		/// </summary>
		internal static void SendCurrentWorldAnimsToPlayer(ulong playerId, int worldId)
		{
			if (!MultiplayerSession.IsHostInSession || worldId < 0)
				return;
			var player = MultiplayerSession.GetPlayer(playerId);
			if (player == null || player.PlayerId == MultiplayerSession.HostUserID || !player.ProtocolVerified || player.Connection == null || player.readyState != ONI_Together.Networking.States.ClientReadyState.Ready)
				return;

			var minions = global::Components.LiveMinionIdentities?.Items;
			if (minions != null)
			{
				for (int i = 0; i < minions.Count; i++)
				{
					var minion = minions[i];
					if (minion == null || minion.gameObject == null || minion.gameObject.GetMyWorldId() != worldId)
						continue;
					SendCurrentAnimSnapshot(playerId, minion.gameObject);
				}
			}

			var brains = global::Components.Brains?.Items;
			if (brains != null)
			{
				for (int i = 0; i < brains.Count; i++)
				{
					var brain = brains[i];
					if (brain == null || !(brain is CreatureBrain) || brain.gameObject == null || brain.gameObject.GetMyWorldId() != worldId)
						continue;
					SendCurrentAnimSnapshot(playerId, brain.gameObject);
				}
			}
		}

		private static void SendCurrentAnimSnapshot(ulong playerId, UnityEngine.GameObject go)
		{
			var identity = go.GetExistingNetIdentity();
			if (identity == null || identity.NetId == 0)
				return;
			if (!go.TryGetComponent<KAnimControllerBase>(out var kbac) || kbac == null || kbac.CurrentAnim == null)
				return;
			HashedString current = kbac.currentAnim;
			if (current.hash == 0)
				return;
			PacketSender.SendToPlayer(playerId, new PlayAnimPacket(identity.NetId, new[] { current }, false, kbac.mode, kbac.playSpeed, kbac.GetElapsedTime()), PacketSendMode.Reliable);
		}

		static void SendSingleAnimPacketToClients(KAnimControllerBase __instance, bool queueing, HashedString anim, KAnim.PlayMode mode = KAnim.PlayMode.Once, float speed = 1f, float time_offset = 0f)
		{
			if (!MultiplayerSession.InActiveSession || MultiplayerSession.IsClient || LockAnimSending)
				return;
			if (__instance.gameObject.IsNullOrDestroyed() || !__instance.gameObject.TryGetComponent<KPrefabID>(out var id))
				return;
			bool isDoor = __instance.GetComponent<Door>() != null;
			if (!id.HasTag(GameTags.BaseMinion) && !id.HasTag(GameTags.Creature) && !isDoor)
				return;

			int netId = isDoor ? (__instance.GetExistingNetIdentity()?.NetId ?? 0) : __instance.GetNetId();
			if (netId == 0 && isDoor)
				return;
			if (netId == 0)
			{
				if (DebugConsole.VerboseEnabled)
					DebugConsole.LogVerbose("no netId found on " + __instance.GetProperName());
				return;
			}

			LockAnimSending = true;
			SendToViewingWorld(__instance, new PlayAnimPacket(netId, [anim], queueing, mode, speed, time_offset));
		}

		static void SendAnimPacketToClients(KAnimControllerBase __instance, bool queueing, HashedString[] anims, KAnim.PlayMode mode = KAnim.PlayMode.Once, float speed = 1f, float time_offset = 0f)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession || MultiplayerSession.IsClient || LockAnimSending)
				return;
			if (__instance.gameObject.IsNullOrDestroyed() || !__instance.gameObject.TryGetComponent<KPrefabID>(out var id))
				return;

			bool isDoor = __instance.GetComponent<Door>() != null;
			if (!id.HasTag(GameTags.BaseMinion) && !id.HasTag(GameTags.Creature) && !isDoor) // Allow BaseMinion, Creature and Doors
				return;

			int netId = isDoor ? (__instance.GetExistingNetIdentity()?.NetId ?? 0) : __instance.GetNetId();
			if (netId == 0 && isDoor)
				return;
			if (netId == 0)
			{
				if (DebugConsole.VerboseEnabled)
					DebugConsole.LogVerbose("no netId found on " + __instance.GetProperName());
				return;
			}

			LockAnimSending = true;
			SendToViewingWorld(__instance, new PlayAnimPacket(netId, anims, queueing, mode, speed, time_offset));
		}

		[HarmonyPatch(typeof(KAnimControllerBase), nameof(KAnimControllerBase.Play), [typeof(HashedString), typeof(KAnim.PlayMode), typeof(float), typeof(float)])]
		public class KAnimControllerBase_Play_Patch
		{
			public static bool Prefix(KAnimControllerBase __instance, HashedString anim_name, KAnim.PlayMode mode, float speed, float time_offset)
			{
				using var _ = Profiler.Scope();

				try
				{
					if (!MultiplayerSession.InActiveSession)
						return true;
					if (__instance.IsNullOrDestroyed() || !__instance.enabled) return CanPlayAnims;

					if(MultiplayerSession.IsHost)
						SendSingleAnimPacketToClients(__instance, false, anim_name, mode, speed, time_offset);
					return CanPlayForInstance(__instance);
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[KAnimControllerBase_Play_Patch.Prefix] {ex}");
					return true;
				}
			}

			public static void Finalizer() => Unlock();
		}

		[HarmonyPatch(typeof(KAnimControllerBase), nameof(KAnimControllerBase.Play), [typeof(HashedString[]), typeof(KAnim.PlayMode)])]
		public class KAnimControllerBase_PlayRange_Patch
		{
			public static bool Prefix(KAnimControllerBase __instance, HashedString[] anim_names, KAnim.PlayMode mode)
			{
				using var _ = Profiler.Scope();

				try
				{
					if (!MultiplayerSession.InActiveSession)
						return true;
					if (__instance.IsNullOrDestroyed() || !__instance.enabled) return CanPlayAnims;
					if (MultiplayerSession.IsHost)
						SendAnimPacketToClients(__instance, false, anim_names, mode);
					return CanPlayForInstance(__instance);
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[KAnimControllerBase_PlayRange_Patch.Prefix] {ex}");
					return true;
				}
			}

			public static void Finalizer() => Unlock();
		}

		[HarmonyPatch(typeof(KAnimControllerBase), nameof(KAnimControllerBase.Queue))]
		public class KAnimControllerBase_Queue_Patch
		{
			public static bool Prefix(KAnimControllerBase __instance, HashedString anim_name, KAnim.PlayMode mode, float speed, float time_offset)
			{
				using var _ = Profiler.Scope();

				try
				{
					if (!MultiplayerSession.InActiveSession)
						return true;
					if (__instance.IsNullOrDestroyed() || !__instance.enabled) return CanPlayAnims;
					if (MultiplayerSession.IsHost)
						SendSingleAnimPacketToClients(__instance, true, anim_name, mode, speed, time_offset);
					return CanPlayForInstance(__instance);
				}
				catch (Exception ex)
				{
					DebugConsole.LogError($"[KAnimControllerBase_Queue_Patch.Prefix] {ex}");
					return true;
				}
			}

			public static void Finalizer() => Unlock();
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