using HarmonyLib;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.States;
using Shared.Helpers;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using Shared.Rockets;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// Base-game (Spaced Out off) Spacecraft mission syncer on CommandModule / RoboPilotCommandModule.
	/// </summary>
	[SkipSaveFileSerialization]
	[FixedInterestGroup]
	public class SpacecraftSyncer : NetworkBehaviour, IRender200ms
	{
		private const int Reliable = (int)PacketSendMode.Reliable;

		public static bool Applying { get; private set; }

		[SyncVar(Hook = nameof(OnHostState), SendMode = Reliable)]
		private int _state;

		[SyncVar(Hook = nameof(OnHostState), SendMode = Reliable)]
		private int _destinationId = -1;

		[SyncVar(Hook = nameof(OnHostClock), SendMode = Reliable)]
		private float _duration;

		[SyncVar(Hook = nameof(OnHostClock), SendMode = Reliable)]
		private float _boostLeft;

		[SyncVar(Hook = nameof(OnHostName), SendMode = Reliable)]
		private string _name = string.Empty;

		[SyncVar(Hook = nameof(OnHostClock), SendMode = Reliable, Epsilon = SpacecraftClockRules.ClockStepSeconds)]
		private float _elapsed;

#pragma warning disable CS0649
		[MyCmpReq] private NetworkIdentity identity;
		[MyCmpReq] private LaunchConditionManager conditions;
		[MyCmpReq] private LaunchableRocket launchable;
#pragma warning restore CS0649

		private bool askedHost;
		private bool hostStateChanged;

		private Spacecraft Craft => SpacecraftManager.instance != null
			? SpacecraftManager.instance.GetSpacecraftFromLaunchConditionManager(conditions)
			: null;

		public override void OnSpawn()
		{
			if (identity != null && identity.NetId == 0)
				identity.RegisterIdentity();
			InterestGroup = -1;
			base.OnSpawn();
			SyncInterval = 0.25f;
		}

		public void Render200ms(float dt)
		{
			if (!inSession)
				return;
			var craft = Craft;
			if (craft == null)
				return;

			if (isServer)
			{
				_state = (int)craft.state;
				if (!SpacecraftManager.instance.savedSpacecraftDestinations.TryGetValue(craft.id, out int destinationId))
					destinationId = -1;
				_destinationId = destinationId;
				_elapsed = craft.missionElapsed;
				_duration = craft.missionDuration;
				_boostLeft = SpacecraftClockRules.QuantizeBoostSeconds(craft.controlStationBuffTimeRemaining);
				_name = craft.rocketName ?? string.Empty;
				return;
			}

			if (!askedHost && GameClient.State == ClientState.InGame)
			{
				askedHost = true;
				CallCommand(nameof(CmdResend));
			}
			if (hostStateChanged)
				hostStateChanged = !Follow(craft);
		}

		[Command]
		private void CmdResend() => MarkAllDirty();

		private void OnHostState(int oldValue, int newValue) => hostStateChanged = true;
		private void OnHostClock(float oldValue, float newValue) => hostStateChanged = true;
		private void OnHostName(string oldName, string newName) => hostStateChanged = true;

		private bool Follow(Spacecraft craft)
		{
			Applying = true;
			try
			{
				if (!string.IsNullOrEmpty(_name) && craft.rocketName != _name)
					craft.SetRocketName(_name);

				var manager = SpacecraftManager.instance;
				bool sameDest = manager.savedSpacecraftDestinations.TryGetValue(craft.id, out int destId) && destId == _destinationId;
				if (_destinationId >= 0 && !sameDest)
				{
					var destination = StarmapSyncer.FindDestination(_destinationId);
					if (destination != null)
						manager.SetSpacecraftDestination(conditions, destination);
				}

				craft.missionElapsed = _elapsed;
				craft.missionDuration = _duration;
				craft.controlStationBuffTimeRemaining = _boostLeft;
				return Step(craft);
			}
			finally
			{
				Applying = false;
			}
		}

		private bool Step(Spacecraft craft)
		{
			if (launchable == null || launchable.smi == null || !launchable.smi.IsRunning())
				return false;
			var smi = launchable.smi;
			var ng = smi.sm.not_grounded;

			if (SpacecraftClockRules.ShouldClientLaunch(_state, (int)craft.state))
			{
				if (!smi.IsInsideState(smi.sm.grounded))
					return false;
				gameObject.Trigger((int)GameHashes.DoLaunchRocket);
				return true;
			}
			if (SpacecraftClockRules.ShouldClientComplete(_state, (int)craft.state))
			{
				if (!smi.IsInsideState(ng.launch_loop) && !smi.IsInsideState(ng.space))
					return false;
				craft.CompleteMission();
			}
			return true;
		}

		public void RequestLaunch() => CallCommand(nameof(CmdLaunch));

		[Command]
		private void CmdLaunch()
		{
			var craft = Craft;
			if (craft == null || SpacecraftManager.instance == null)
				return;
			var destination = SpacecraftManager.instance.GetSpacecraftDestination(craft.id);
			if (destination != null)
				conditions.Launch(destination);
		}

		public void RequestDestination(int destinationId) => CallCommand(nameof(CmdDestination), destinationId);

		[Command]
		private void CmdDestination(int destinationId)
		{
			var craft = Craft;
			var destination = StarmapSyncer.FindDestination(destinationId);
			if (craft == null || destination == null || craft.state != Spacecraft.MissionState.Grounded)
				return;
			SpacecraftManager.instance.SetSpacecraftDestination(conditions, destination);
		}

		public void RequestName(string name) => CallCommand(nameof(CmdName), name);

		[Command]
		private void CmdName(string name)
		{
			var craft = Craft;
			if (craft != null && !string.IsNullOrEmpty(name))
				craft.SetRocketName(name);
		}
	}

	/// <summary>
	/// Base-game pilot/tourist seat syncer on CommandModule and TouristModule.
	/// </summary>
	[SkipSaveFileSerialization]
	[FixedInterestGroup]
	public class RocketSeatSyncer : NetworkBehaviour, IRender200ms
	{
		private const int Reliable = (int)PacketSendMode.Reliable;

		public static RocketSeatSyncer Releasing { get; private set; }
		public static bool ClientReleasing => Releasing != null && Releasing.followingHost;

		[SyncVar(Hook = nameof(OnHostSeatFlag), SendMode = Reliable)]
		private bool _occupied;

		[SyncVar(Hook = nameof(OnHostSeatFlag), SendMode = Reliable)]
		private bool _releaseFlag;

		[SyncVar(Hook = nameof(OnHostSeatDupe), SendMode = Reliable)]
		private int _boarded;

		[SyncVar(Hook = nameof(OnHostSeatDupe), SendMode = Reliable)]
		private int _released;

#pragma warning disable CS0649
		[MyCmpReq] private NetworkIdentity identity;
		[MyCmpReq] private MinionStorage storage;
		[MyCmpGet] private CommandModule commandModule;
		[MyCmpGet] private TouristModule touristModule;
#pragma warning restore CS0649

		private bool askedHost;
		private bool hostSeatChanged;
		private bool followingHost;
		private int releaseNetId;

		private bool Holds => storage != null && storage.GetStoredMinionInfo().Count > 0;

		public override void OnSpawn()
		{
			if (identity != null && identity.NetId == 0)
				identity.RegisterIdentity();
			InterestGroup = -1;
			base.OnSpawn();
			SyncInterval = 0.25f;
		}

		public void Render200ms(float dt)
		{
			if (!inSession)
				return;
			if (isServer)
			{
				_occupied = Holds;
				return;
			}
			if (!askedHost && GameClient.State == ClientState.InGame)
			{
				askedHost = true;
				CallCommand(nameof(CmdResend));
			}
			if (hostSeatChanged)
				hostSeatChanged = !Follow();
		}

		[Command]
		private void CmdResend() => MarkAllDirty();

		public void HostBoarded(int minionNetId) => _boarded = minionNetId;

		public bool BeginRelease(bool flag)
		{
			if (!inSession)
				return true;
			if (isClient && !followingHost)
				return false;
			Releasing = this;
			if (isServer)
				_releaseFlag = flag;
			return true;
		}

		public static void EndRelease() => Releasing = null;

		public void HostReleases(MinionIdentity minion)
		{
			if (minion != null)
				_released = minion.GetNetId();
		}

		public void HostDeconstructed()
		{
			if (!Holds)
				return;
			int last = _released;
			ReleaseAstronaut(false);
			if (_released != last)
				CallClientRpc(nameof(RpcReleased), _released);
		}

		[ClientRpc]
		private void RpcReleased(int minionNetId)
		{
			if (Holds)
				Release(minionNetId, false);
		}

		private void OnHostSeatFlag(bool oldValue, bool newValue) => hostSeatChanged = true;
		private void OnHostSeatDupe(int oldNetId, int newNetId) => hostSeatChanged = true;

		private bool Follow()
		{
			if (_occupied && !Holds)
			{
				if (_boarded == 0 || !NetworkIdentityRegistry.TryGetComponent<MinionIdentity>(_boarded, out var minion) || minion == null)
					return true;
				if (minion.TryGetComponent<WorkerBase>(out var worker) && worker.GetWorkable() != null)
					worker.StopWork();
				storage.SerializeMinion(minion.gameObject);
				return true;
			}
			if (!_occupied && Holds)
			{
				if (_released == 0)
					return true;
				if (gameObject.HasTag(GameTags.RocketNotOnGround))
					return false;
				Release(_released, _releaseFlag);
			}
			return true;
		}

		private void Release(int minionNetId, bool flag)
		{
			followingHost = true;
			releaseNetId = minionNetId;
			Releasing = this;
			try
			{
				ReleaseAstronaut(flag);
			}
			finally
			{
				if (ReferenceEquals(Releasing, this))
					Releasing = null;
				followingHost = false;
				releaseNetId = 0;
			}
		}

		private void ReleaseAstronaut(bool flag)
		{
			if (commandModule != null)
				commandModule.ReleaseAstronaut(flag);
			else if (touristModule != null)
				touristModule.ReleaseAstronaut(null, flag);
		}

		public void ClientReleases(MinionIdentity minion)
		{
			if (minion == null || releaseNetId == 0)
				return;
			minion.gameObject.AddOrGet<NetworkIdentity>().OverrideNetId(releaseNetId);
			releaseNetId = 0;
		}
	}

	/// <summary>
	/// Base-game starmap analysis target, analysis scores, and destination research rolls (Spaced Out off).
	/// </summary>
	[SkipSaveFileSerialization]
	[FixedInterestGroup]
	public class StarmapSyncer : NetworkBehaviour, IRender200ms
	{
		private const int Reliable = (int)PacketSendMode.Reliable;

		public static StarmapSyncer Instance { get; private set; }
		public static bool Applying { get; private set; }

		[SyncVar(Hook = nameof(OnHostTarget), SendMode = Reliable)]
		private int _target = -1;

		[SyncVar(Hook = nameof(OnHostIds), SendMode = Reliable)]
		private int[] _destinationIds = System.Array.Empty<int>();

		[SyncVar(Hook = nameof(OnHostScores), SendMode = Reliable)]
		private float[] _scores = System.Array.Empty<float>();

		private bool askedHost;
		private bool hostAnalysisChanged;

		private static SpacecraftManager Manager => SpacecraftManager.instance;

		public static void ResetOnLevelLoad() => Instance = null;

		public override void OnSpawn()
		{
			NetId = DeterministicHash.Hash32(nameof(SpacecraftManager));
			InterestGroup = -1;
			base.OnSpawn();
			Instance = this;
			SyncInterval = 1f;
		}

		public override void OnCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnCleanUp();
		}

		public void Render200ms(float dt)
		{
			var manager = Manager;
			if (!inSession || manager == null || manager.destinations == null)
				return;

			if (isServer)
			{
				_target = manager.GetStarmapAnalysisDestinationID();
				var destinations = manager.destinations;
				int count = destinations.Count;
				bool idsChanged = _destinationIds == null || _destinationIds.Length != count;
				bool scoresChanged = _scores == null || _scores.Length != count;
				if (!idsChanged || !scoresChanged)
				{
					for (int i = 0; i < count; i++)
					{
						int id = destinations[i].id;
						float score = manager.GetDestinationAnalysisScore(id);
						if (!idsChanged && _destinationIds[i] != id)
							idsChanged = true;
						if (!scoresChanged && Mathf.Abs(_scores[i] - score) >= 0.001f)
							scoresChanged = true;
					}
				}
				if (idsChanged)
				{
					var ids = new int[count];
					for (int i = 0; i < count; i++)
						ids[i] = destinations[i].id;
					_destinationIds = ids;
				}
				if (scoresChanged)
				{
					var scores = new float[count];
					for (int i = 0; i < count; i++)
						scores[i] = manager.GetDestinationAnalysisScore(destinations[i].id);
					_scores = scores;
				}
				return;
			}

			if (!askedHost && GameClient.State == ClientState.InGame)
			{
				askedHost = true;
				CallCommand(nameof(CmdResend));
			}
			if (hostAnalysisChanged)
			{
				hostAnalysisChanged = false;
				ApplyHostAnalysis();
			}
		}

		[Command]
		private void CmdResend() => MarkAllDirty();

		public static SpaceDestination FindDestination(int id)
		{
			if (SpacecraftManager.instance == null || SpacecraftManager.instance.destinations == null)
				return null;
			var list = SpacecraftManager.instance.destinations;
			for (int i = 0; i < list.Count; i++)
			{
				if (list[i] != null && list[i].id == id)
					return list[i];
			}
			return null;
		}

		private void OnHostTarget(int oldId, int newId) => hostAnalysisChanged = true;
		private void OnHostIds(int[] oldIds, int[] newIds) => hostAnalysisChanged = true;
		private void OnHostScores(float[] oldScores, float[] newScores) => hostAnalysisChanged = true;

		private void ApplyHostAnalysis()
		{
			var manager = Manager;
			if (manager == null || _scores == null || _destinationIds == null || _scores.Length != _destinationIds.Length)
				return;
			Applying = true;
			try
			{
				for (int i = 0; i < _destinationIds.Length; i++)
				{
					int id = _destinationIds[i];
					if (FindDestination(id) == null)
						continue;
					float local = manager.GetDestinationAnalysisScore(id);
					if (Mathf.Abs(local - _scores[i]) < 0.001f)
						continue;
					manager.EarnDestinationAnalysisPoints(id, _scores[i] - local);
					manager.destinationAnalysisScores[id] = _scores[i];
				}
				if (manager.GetStarmapAnalysisDestinationID() != _target)
					manager.SetStarmapAnalysisDestinationID(_target);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[StarmapSyncer] ApplyHostAnalysis failed: {ex.Message}");
			}
			finally
			{
				Applying = false;
			}
		}

		public void RequestAnalysis(int destinationId) => CallCommand(nameof(CmdAnalysis), destinationId);

		[Command]
		private void CmdAnalysis(int destinationId)
		{
			var manager = Manager;
			if (manager == null)
				return;
			if (destinationId != -1)
			{
				var destination = FindDestination(destinationId);
				if (destination == null || manager.GetDestinationAnalysisState(destination) == SpacecraftManager.DestinationAnalysisState.Complete)
					return;
			}
			manager.SetStarmapAnalysisDestinationID(destinationId);
		}

		public void HostResearchDone(SpaceDestination destination, SpaceDestination.ResearchOpportunity opportunity)
		{
			if (destination == null || opportunity == null)
				return;
			int index = destination.researchOpportunities.IndexOf(opportunity);
			if (index < 0)
				return;
			float rareRoll = 0f;
			if (opportunity.discoveredRareResource != SimHashes.Void)
				destination.recoverableElements.TryGetValue(opportunity.discoveredRareResource, out rareRoll);
			CallClientRpc(nameof(RpcResearchDone), destination.id, index, rareRoll);
		}

		[ClientRpc]
		private void RpcResearchDone(int destinationId, int index, float rareRoll)
		{
			var destination = FindDestination(destinationId);
			if (destination == null || destination.researchOpportunities == null || index < 0 || index >= destination.researchOpportunities.Count)
				return;
			var opportunity = destination.researchOpportunities[index];
			opportunity.completed = true;
			var rare = opportunity.discoveredRareResource;
			if (rare != SimHashes.Void && !destination.recoverableElements.ContainsKey(rare))
				destination.recoverableElements.Add(rare, rareRoll);
		}
	}

	internal static class SpacecraftAndStarmapPatches
	{
		[HarmonyPatch(typeof(CommandModuleConfig), nameof(CommandModuleConfig.DoPostConfigureComplete))]
		public static class CommandModuleConfig_DoPostConfigureComplete_Patch
		{
			public static void Postfix(GameObject go)
			{
				if (go == null) return;
				go.AddOrGet<NetworkIdentity>();
				go.AddOrGet<SpacecraftSyncer>();
				go.AddOrGet<RocketSeatSyncer>();
			}
		}

		[HarmonyPatch(typeof(RoboPilotCommandModuleConfig), nameof(RoboPilotCommandModuleConfig.DoPostConfigureComplete))]
		public static class RoboPilotCommandModuleConfig_DoPostConfigureComplete_Patch
		{
			public static void Postfix(GameObject go)
			{
				if (go == null) return;
				go.AddOrGet<NetworkIdentity>();
				go.AddOrGet<SpacecraftSyncer>();
			}
		}

		[HarmonyPatch(typeof(TouristModuleConfig), nameof(TouristModuleConfig.DoPostConfigureComplete))]
		public static class TouristModuleConfig_DoPostConfigureComplete_Patch
		{
			public static void Postfix(GameObject go)
			{
				if (go == null) return;
				go.AddOrGet<NetworkIdentity>();
				go.AddOrGet<RocketSeatSyncer>();
			}
		}

		[HarmonyPatch(typeof(SpacecraftManager), "OnSpawn")]
		public static class SpacecraftManager_OnSpawn_Patch
		{
			public static void Postfix(SpacecraftManager __instance)
			{
				if (__instance == null || DlcManager.FeatureClusterSpaceEnabled())
					return;
				if (StarmapSyncer.Instance != null && !StarmapSyncer.Instance.IsNullOrDestroyed())
					return;
				// Host StarmapSyncer on its own dedicated child GameObject so overriding its deterministic
				// NetId never collides with or clobbers any NetworkIdentity on SaveGame/Game (e.g. GameTimeSyncer).
				var syncerRoot = new GameObject("StarmapSyncer");
				syncerRoot.transform.SetParent(__instance.transform);
				syncerRoot.AddComponent<StarmapSyncer>();
			}
		}

		[HarmonyPatch(typeof(LaunchConditionManager), nameof(LaunchConditionManager.Launch), new[] { typeof(SpaceDestination) })]
		public static class LaunchConditionManager_Launch_Patch
		{
			public static bool Prefix(LaunchConditionManager __instance)
			{
				if (!MultiplayerSession.IsClient || __instance == null || !__instance.TryGetComponent<SpacecraftSyncer>(out var syncer))
					return true;
				syncer.RequestLaunch();
				return false;
			}
		}

		[HarmonyPatch(typeof(LaunchConditionManager), nameof(LaunchConditionManager.Sim1000ms), new[] { typeof(float) })]
		public static class LaunchConditionManager_Sim1000ms_Patch
		{
			public static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(SpacecraftManager), nameof(SpacecraftManager.SetSpacecraftDestination), new[] { typeof(LaunchConditionManager), typeof(SpaceDestination) })]
		public static class SpacecraftManager_SetSpacecraftDestination_Patch
		{
			public static bool Prefix(SpacecraftManager __instance, LaunchConditionManager lcm, SpaceDestination destination)
			{
				if (!MultiplayerSession.IsClient || SpacecraftSyncer.Applying || lcm == null || destination == null || !lcm.TryGetComponent<SpacecraftSyncer>(out var syncer))
					return true;
				var craft = __instance.GetSpacecraftFromLaunchConditionManager(lcm);
				if (craft != null && __instance.savedSpacecraftDestinations.TryGetValue(craft.id, out int current) && current == destination.id)
					return true;
				syncer.RequestDestination(destination.id);
				return false;
			}
		}

		[HarmonyPatch(typeof(Spacecraft), nameof(Spacecraft.SetRocketName), new[] { typeof(string) })]
		public static class Spacecraft_SetRocketName_Patch
		{
			public static bool Prefix(Spacecraft __instance, string newName)
			{
				if (!MultiplayerSession.IsClient || SpacecraftSyncer.Applying || SpacecraftManager.instance == null
					|| !SpacecraftManager.instance.GetSpacecraft().Contains(__instance))
				{
					return true;
				}
				var conditions = __instance.launchConditions;
				if (conditions == null || !conditions.TryGetComponent<SpacecraftSyncer>(out var syncer))
					return true;
				syncer.RequestName(newName);
				return false;
			}
		}

		[HarmonyPatch(typeof(Spacecraft), nameof(Spacecraft.ProgressMission), new[] { typeof(float) })]
		public static class Spacecraft_ProgressMission_Patch
		{
			public static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(SpacecraftManager), nameof(SpacecraftManager.SetStarmapAnalysisDestinationID), new[] { typeof(int) })]
		public static class SpacecraftManager_SetStarmapAnalysisDestinationID_Patch
		{
			public static bool Prefix(SpacecraftManager __instance, int id)
			{
				var syncer = StarmapSyncer.Instance;
				if (!MultiplayerSession.IsClient || StarmapSyncer.Applying || __instance == null || syncer == null || syncer.IsNullOrDestroyed())
					return true;
				if (id != __instance.GetStarmapAnalysisDestinationID())
					syncer.RequestAnalysis(id);
				return false;
			}
		}

		[HarmonyPatch(typeof(SpaceDestination), nameof(SpaceDestination.TryCompleteResearchOpportunity))]
		public static class SpaceDestination_TryCompleteResearchOpportunity_Patch
		{
			public static void Postfix(SpaceDestination __instance, SpaceDestination.ResearchOpportunity __result)
			{
				var syncer = StarmapSyncer.Instance;
				if (__result != null && MultiplayerSession.IsHostInSession && syncer != null && !syncer.IsNullOrDestroyed())
				{
					syncer.HostResearchDone(__instance, __result);
				}
			}
		}

		[HarmonyPatch(typeof(LaunchableRocket.States), "DoWorldDamage", new[] { typeof(GameObject), typeof(Vector3) })]
		public static class LaunchableRocket_DoWorldDamage_Patch
		{
			public static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(CommandModuleWorkable), "OnWorkTick", new[] { typeof(WorkerBase), typeof(float) })]
		public static class CommandModuleWorkable_OnWorkTick_Patch
		{
			public static void Prefix(CommandModuleWorkable __instance, WorkerBase worker, out int __state)
			{
				__state = 0;
				if (worker != null && MultiplayerSession.IsHostInSession && __instance != null && __instance.TryGetComponent<RocketSeatSyncer>(out _))
					__state = worker.GetNetId();
			}

			public static void Postfix(CommandModuleWorkable __instance, int __state)
			{
				if (__state != 0 && __instance != null && __instance.TryGetComponent<RocketSeatSyncer>(out var seat))
					seat.HostBoarded(__state);
			}
		}

		[HarmonyPatch(typeof(CommandModule), nameof(CommandModule.ReleaseAstronaut), new[] { typeof(bool) })]
		public static class CommandModule_ReleaseAstronaut_Patch
		{
			public static bool Prefix(CommandModule __instance, bool fill_bladder)
				=> __instance == null || !__instance.TryGetComponent<RocketSeatSyncer>(out var seat) || seat.BeginRelease(fill_bladder);

			public static void Finalizer() => RocketSeatSyncer.EndRelease();
		}

		[HarmonyPatch(typeof(TouristModule), nameof(TouristModule.ReleaseAstronaut), new[] { typeof(object), typeof(bool) })]
		public static class TouristModule_ReleaseAstronaut_Patch
		{
			public static bool Prefix(TouristModule __instance, bool applyBuff)
				=> __instance == null || !__instance.TryGetComponent<RocketSeatSyncer>(out var seat) || seat.BeginRelease(applyBuff);

			public static void Finalizer() => RocketSeatSyncer.EndRelease();
		}
	}
}
