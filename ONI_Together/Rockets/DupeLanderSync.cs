using HarmonyLib;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.States;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using Shared.Profiling;
using Shared.Rockets;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// Host -> Client batch announcement of escape pods spawned by WorldContainer.SpacePodAllDupes
	/// when a rocket habitat is destroyed in space. Clients instantiate matching EscapePods under
	/// the host's exact pod NetIds, source/destination hexes, and stored MinionIdentities.
	/// </summary>
	public class EscapePodBatchPacket : IPacket
	{
		public int SourceR;
		public int SourceQ;
		public int ElementHash;
		public int[] PackedPods = System.Array.Empty<int>();

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(SourceR);
			writer.Write(SourceQ);
			writer.Write(ElementHash);
			int len = PackedPods != null ? System.Math.Min(PackedPods.Length, EscapePodBatchCodec.MaxPodsPerBatch * EscapePodBatchCodec.IntsPerPod) : 0;
			writer.Write(len);
			for (int i = 0; i < len; i++)
				writer.Write(PackedPods[i]);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			SourceR = reader.ReadInt32();
			SourceQ = reader.ReadInt32();
			ElementHash = reader.ReadInt32();
			int len = reader.ReadInt32();
			int maxLen = EscapePodBatchCodec.MaxPodsPerBatch * EscapePodBatchCodec.IntsPerPod;
			if (len < 0 || len > maxLen)
				throw new InvalidDataException($"[EscapePodBatchPacket] Invalid packed length: {len}");
			PackedPods = new int[len];
			for (int i = 0; i < len; i++)
				PackedPods[i] = reader.ReadInt32();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient || PackedPods == null || PackedPods.Length == 0)
				return;

			var entries = EscapePodBatchCodec.Unpack(PackedPods);
			if (entries.Count == 0)
				return;

			var prefab = Assets.GetPrefab(EscapePodConfig.ID);
			if (prefab == null)
				return;

			var source = new AxialI(SourceR, SourceQ);
			for (int i = 0; i < entries.Count; i++)
			{
				var e = entries[i];
				if (NetworkIdentityRegistry.Exists(e.PodNetId))
					continue;
				if (!NetworkIdentityRegistry.TryGetComponent<MinionIdentity>(e.MinionNetId, out var minion) || minion == null)
				{
					DebugConsole.LogWarning($"[EscapePodBatchPacket] Missing minion #{e.MinionNetId} for pod #{e.PodNetId}");
					continue;
				}

				var pod = Util.KInstantiate(prefab, new Vector3(-1f, -1f, 0f));
				if (pod.TryGetComponent<PrimaryElement>(out var pe) && pe != null)
					pe.SetElement((SimHashes)ElementHash);
				pod.SetActive(true);

				var nid = pod.AddOrGet<NetworkIdentity>();
				nid.OverrideNetId(e.PodNetId);
				pod.AddOrGet<DupeLanderSyncer>();

				if (pod.TryGetComponent<MinionStorage>(out var storage) && storage != null)
					storage.SerializeMinion(minion.gameObject);

				var lander = pod.GetSMI<TravellingCargoLander.StatesInstance>();
				if (lander != null)
				{
					lander.StartSM();
					lander.Travel(source, new AxialI(e.DestR, e.DestQ));
				}
			}
		}
	}

	/// <summary>
	/// OxySync behaviour for landers that carry and release a duplicant (EscapePod & PioneerLander).
	/// Keeps the host's landing cell authoritative, holds client touchdown until host releases the dupe,
	/// and hands the host's newly deserialized MinionIdentity NetId to clients inside MinionStorage.CopyMinion.
	/// </summary>
	[SkipSaveFileSerialization]
	[FixedInterestGroup]
	public class DupeLanderSyncer : NetworkBehaviour, ISim200ms
	{
		private const int Reliable = (int)PacketSendMode.Reliable;
		private const float HoldOffset = 0.01f;

		[SyncVar(SendMode = Reliable)]
		private int _landCell = -1;

		[SyncVar(SendMode = Reliable)]
		private int _released;

		/// <summary>Currently executing lander inside CargoDropperMinion.JettisonCargo / PodLander.ReleaseAstronaut.</summary>
		public static DupeLanderSyncer Releasing;

		/// <summary>True while a client lander is replaying a host-directed dupe release (unblocks MinionStorage.DeserializeMinion).</summary>
		public static bool ClientReleasing => Releasing != null && Releasing.releasingHere;

#pragma warning disable CS0649
		[MyCmpGet]
		private MinionStorage storage;
#pragma warning restore CS0649

		private bool askedHost;
		private bool releasingHere;
		private int releaseNetId;

		public bool ClientMayRelease => releasingHere;
		private bool HoldsDupe => storage != null && storage.GetStoredMinionInfo().Count > 0;

		public override void OnSpawn()
		{
			var identity = gameObject.AddOrGet<NetworkIdentity>();
			if (identity.NetId == 0)
				identity.RegisterIdentity();
			InterestGroup = -1;
			base.OnSpawn();
			SyncInterval = 0.25f;
		}

		public void Sim200ms(float dt)
		{
			if (!inSession || isServer || GameClient.State != ClientState.InGame)
				return;

			if (!askedHost)
			{
				askedHost = true;
				CallCommand(nameof(CmdResend));
				return;
			}

			if (_released != 0 && _landCell >= 0 && HoldsDupe)
				Release(_released);
		}

		[Command]
		private void CmdResend() => MarkAllDirty();

		public void OnLandingTick(TravellingCargoLander.StatesInstance pod)
		{
			if (pod == null)
				return;
			if (isServer)
			{
				_landCell = Grid.PosToCell(gameObject);
				return;
			}

			FollowLanding(pod);
			if (pod.flightAnimOffset < HoldOffset && HoldsDupe)
			{
				pod.flightAnimOffset = HoldOffset;
				pod.ResetAnimPosition();
			}
		}

		private void FollowLanding(TravellingCargoLander.StatesInstance pod)
		{
			if (_landCell < 0 || !Grid.IsValidCell(_landCell) || Grid.PosToCell(gameObject) == _landCell)
				return;
			if (pod.animController != null)
				transform.SetPosition(Grid.CellToPosCBC(_landCell, pod.animController.sceneLayer));
		}

		public void HostReleases(MinionIdentity minion)
		{
			if (minion == null)
				return;
			int minionNetId = minion.GetNetId();
			int cell = Grid.PosToCell(gameObject);
			_released = minionNetId;
			_landCell = cell;
			CallClientRpc(nameof(RpcReleased), minionNetId, cell);
		}

		[ClientRpc]
		private void RpcReleased(int minionNetId, int landCell)
		{
			_landCell = landCell;
			Release(minionNetId);
		}

		public void ClientReleases(MinionIdentity minion)
		{
			if (minion == null || releaseNetId == 0)
				return;
			minion.gameObject.AddOrGet<NetworkIdentity>().OverrideNetId(releaseNetId);
		}

		private void Release(int minionNetId)
		{
			if (!HoldsDupe)
				return;

			var dropper = gameObject.GetSMI<CargoDropperMinion.StatesInstance>();
			var podLander = gameObject.GetComponent<PodLander>();
			if (dropper == null && podLander == null)
				return;

			CatchUp();
			releasingHere = true;
			releaseNetId = minionNetId;
			Releasing = this;
			try
			{
				if (dropper != null)
					dropper.JettisonCargo(null);
				else
					podLander.ReleaseAstronaut();
			}
			finally
			{
				if (ReferenceEquals(Releasing, this))
					Releasing = null;
				releasingHere = false;
				releaseNetId = 0;
			}
		}

		private void CatchUp()
		{
			var pod = gameObject.GetSMI<TravellingCargoLander.StatesInstance>();
			if (pod == null)
				return;

			if (pod.IsInsideState(pod.sm.travel))
			{
				var entity = GetComponent<ClusterGridEntity>();
				var selector = GetComponent<ClusterDestinationSelector>();
				if (entity != null && selector != null)
					entity.Location = selector.GetDestination();
				if (pod.IsInsideState(pod.sm.travel))
					pod.GoTo(pod.sm.travel.transferWorlds);
			}
			if (pod.IsInsideState(pod.sm.landing.landing))
			{
				FollowLanding(pod);
				pod.flightAnimOffset = 0f;
			}
		}
	}

	/// <summary>
	/// Host-side escape pod capture helper invoked around WorldContainer.SpacePodAllDupes.
	/// </summary>
	internal static class EscapePodHostCapture
	{
		internal struct State
		{
			public Dictionary<int, int> MinionsByInstanceId;
			public AxialI Source;
			public SimHashes Element;
		}

		internal static State Begin(WorldContainer world, AxialI source, SimHashes element)
		{
			var state = new State
			{
				Source = source,
				Element = element,
			};
			if (!MultiplayerSession.IsHostInSession || world == null)
				return state;

			var map = new Dictionary<int, int>();
			foreach (var minion in global::Components.MinionIdentities.GetWorldItems(world.id))
			{
				if (minion != null && minion.TryGetComponent<KPrefabID>(out var kpid) && kpid != null)
					map[kpid.InstanceID] = minion.GetNetId();
			}
			state.MinionsByInstanceId = map;
			return state;
		}

		internal static void End(State state)
		{
			if (!MultiplayerSession.IsHostInSession || state.MinionsByInstanceId == null || state.MinionsByInstanceId.Count == 0)
				return;

			var entries = new List<EscapePodEntry>();
			foreach (var storage in global::Components.MinionStorages.Items)
			{
				if (storage == null || !storage.TryGetComponent<DupeLanderSyncer>(out _))
					continue;
				var infos = storage.GetStoredMinionInfo();
				if (infos == null)
					continue;
				for (int i = 0; i < infos.Count; i++)
				{
					var stored = infos[i].serializedMinion?.Get();
					if (stored == null || !state.MinionsByInstanceId.TryGetValue(stored.InstanceID, out int minionNetId))
						continue;
					var nid = storage.gameObject.AddOrGet<NetworkIdentity>();
					if (nid.NetId == 0)
						nid.RegisterIdentity();
					var selector = storage.GetComponent<ClusterDestinationSelector>();
					var dest = selector != null ? selector.GetDestination() : state.Source;
					entries.Add(new EscapePodEntry(minionNetId, nid.NetId, dest.r, dest.q));
				}
			}

			if (entries.Count > 0)
			{
				PacketSender.SendToAllClients(new EscapePodBatchPacket
				{
					SourceR = state.Source.r,
					SourceQ = state.Source.q,
					ElementHash = (int)state.Element,
					PackedPods = EscapePodBatchCodec.Pack(entries),
				}, PacketSendMode.Reliable);
			}
		}
	}

	internal static class EscapePodAndDupeLanderPatches
	{
		[HarmonyPatch(typeof(EscapePodConfig), nameof(EscapePodConfig.CreatePrefab))]
		public static class EscapePodConfig_CreatePrefab_Patch
		{
			public static void Postfix(GameObject __result)
			{
				if (__result == null) return;
				__result.AddOrGet<NetworkIdentity>();
				__result.AddOrGet<DupeLanderSyncer>();
			}
		}

		[HarmonyPatch(typeof(PioneerLanderConfig), nameof(PioneerLanderConfig.CreatePrefab))]
		public static class PioneerLanderConfig_CreatePrefab_Patch
		{
			public static void Postfix(GameObject __result)
			{
				if (__result == null) return;
				__result.AddOrGet<NetworkIdentity>();
				__result.AddOrGet<DupeLanderSyncer>();
			}
		}

		[HarmonyPatch(typeof(ScoutLanderConfig), nameof(ScoutLanderConfig.CreatePrefab))]
		public static class ScoutLanderConfig_CreatePrefab_Patch
		{
			public static void Postfix(GameObject __result)
			{
				if (__result == null) return;
				__result.AddOrGet<NetworkIdentity>();
			}
		}

		[HarmonyPatch(typeof(TravellingCargoLander.StatesInstance), nameof(TravellingCargoLander.StatesInstance.LandingUpdate), new[] { typeof(float) })]
		public static class TravellingCargoLander_LandingUpdate_Patch
		{
			public static void Postfix(TravellingCargoLander.StatesInstance __instance)
			{
				if (MultiplayerSession.InActiveSession && __instance != null && __instance.gameObject != null
					&& __instance.gameObject.TryGetComponent<DupeLanderSyncer>(out var pod))
				{
					pod.OnLandingTick(__instance);
				}
			}
		}

		[HarmonyPatch(typeof(CargoDropperMinion.StatesInstance), nameof(CargoDropperMinion.StatesInstance.JettisonCargo), new[] { typeof(object) })]
		public static class CargoDropperMinion_JettisonCargo_Patch
		{
			public static bool Prefix(CargoDropperMinion.StatesInstance __instance)
			{
				if (__instance == null || __instance.gameObject == null || !__instance.gameObject.TryGetComponent<DupeLanderSyncer>(out var lander))
					return true;
				if (MultiplayerSession.IsClient && !lander.ClientMayRelease)
					return false;
				if (MultiplayerSession.InActiveSession)
					DupeLanderSyncer.Releasing = lander;
				return true;
			}

			public static void Finalizer() => DupeLanderSyncer.Releasing = null;
		}

		[HarmonyPatch(typeof(PodLander), nameof(PodLander.ReleaseAstronaut))]
		public static class PodLander_ReleaseAstronaut_Patch
		{
			public static bool Prefix(PodLander __instance)
			{
				if (__instance == null || __instance.gameObject == null || !__instance.gameObject.TryGetComponent<DupeLanderSyncer>(out var lander))
					return !MultiplayerSession.IsClient;
				if (MultiplayerSession.IsClient && !lander.ClientMayRelease)
					return false;
				if (MultiplayerSession.InActiveSession)
					DupeLanderSyncer.Releasing = lander;
				return true;
			}

			public static void Finalizer() => DupeLanderSyncer.Releasing = null;
		}

		[HarmonyPatch(typeof(MinionStorage), "CopyMinion", new[] { typeof(StoredMinionIdentity), typeof(MinionIdentity) })]
		public static class MinionStorage_CopyMinion_Patch
		{
			public static void Prefix(MinionIdentity dest_id)
			{
				if (dest_id == null || !MultiplayerSession.InActiveSession)
					return;
				if (MultiplayerSession.IsHostInSession)
				{
					var nid = dest_id.gameObject.AddOrGet<NetworkIdentity>();
					if (nid.NetId == 0)
						nid.RegisterIdentity();
					DupeLanderSyncer.Releasing?.HostReleases(dest_id);
					RocketSeatSyncer.Releasing?.HostReleases(dest_id);
				}
				else if (MultiplayerSession.IsClient)
				{
					DupeLanderSyncer.Releasing?.ClientReleases(dest_id);
					RocketSeatSyncer.Releasing?.ClientReleases(dest_id);
				}
			}
		}
	}
}
