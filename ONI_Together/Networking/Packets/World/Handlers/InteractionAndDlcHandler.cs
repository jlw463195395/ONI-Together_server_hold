using HarmonyLib;
using ONI_Together.DebugTools;
using Shared.Helpers;
using Shared.Profiling;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	/// <summary>
	/// Handles generic ISidescreenButtonControl clicks, high-frequency UserMenu actions,
	/// and DLC1-DLC5 side-screen configurations.
	/// </summary>
	public class InteractionAndDlcHandler : IBuildingConfigHandler
	{
		private static readonly int SidescreenButtonHash = DeterministicHash.Hash32("SidescreenButton");
		private static readonly int FewOptionSelectHash = DeterministicHash.Hash32("FewOptionSelect");
		private static readonly int HepDirectionHash = DeterministicHash.Hash32("HEPDirection");
		private static readonly int SubstanceReleaseHash = DeterministicHash.Hash32("SubstanceRelease");
		private static readonly int DropAllWorkableHash = DeterministicHash.Hash32("DropAllWorkable");
		private static readonly int CompostableHash = DeterministicHash.Hash32("Compostable");
		private static readonly int DemolishableHash = DeterministicHash.Hash32("Demolishable");
		private static readonly int DumpableHash = DeterministicHash.Hash32("Dumpable");
		private static readonly int HarvestWhenReadyHash = DeterministicHash.Hash32("HarvestWhenReady");
		private static readonly int RepairableHash = DeterministicHash.Hash32("Repairable");
		private static readonly int DesalinatorEmptyHash = DeterministicHash.Hash32("DesalinatorEmpty");
		private static readonly int CarvableHash = DeterministicHash.Hash32("Carvable");
		private static readonly int SuitEquipperUnequipHash = DeterministicHash.Hash32("SuitEquipperUnequip");
		private static readonly int LogicBitSelectHash = DeterministicHash.Hash32("LogicBitSelect");
		private static readonly int LogicBroadcastChannelHash = DeterministicHash.Hash32("LogicBroadcastChannel");
		private static readonly int CreatureLureBaitHash = DeterministicHash.Hash32("CreatureLureBait");
		private static readonly int RailGunLaunchMassHash = DeterministicHash.Hash32("RailGunLaunchMass");
		private static readonly int WarpPortalActionHash = DeterministicHash.Hash32("WarpPortalAction");
		private static readonly int GeneShufflerRechargeHash = DeterministicHash.Hash32("GeneShufflerRecharge");
		private static readonly int GeneShufflerCompleteHash = DeterministicHash.Hash32("GeneShufflerComplete");
		private static readonly int DoorOrderUnsealHash = DeterministicHash.Hash32("DoorOrderUnseal");
		private static readonly int FireTemporalTearHash = DeterministicHash.Hash32("FireTemporalTear");
		private static readonly int LimitValveResetHash = DeterministicHash.Hash32("LimitValveReset");
		private static readonly int StorageTileTargetHash = DeterministicHash.Hash32("StorageTileTarget");
		private static readonly int SpiceGrinderOptionHash = DeterministicHash.Hash32("SpiceGrinderOption");
		private static readonly int TurboModeActiveHash = DeterministicHash.Hash32("TurboModeActive");
		private static readonly int GeneticSeedForbiddenHash = DeterministicHash.Hash32("GeneticSeedForbidden");
		private static readonly int TinkerAllowedHash = DeterministicHash.Hash32("TinkerAllowed");
		private static readonly int TravelTubeWaxHash = DeterministicHash.Hash32("TravelTubeWax");
		private static readonly int CancellableMoveCancelHash = DeterministicHash.Hash32("CancellableMoveCancel");
		private static readonly int TemporalTearConsumeHash = DeterministicHash.Hash32("TemporalTearConsume");
		private static readonly int FishFeederMutantSeedsHash = DeterministicHash.Hash32("FishFeederMutantSeeds");
		private static readonly int RocketRestrictGroundedHash = DeterministicHash.Hash32("RocketRestrictGrounded");
		private static readonly int ClusterLocSpaceHash = DeterministicHash.Hash32("ClusterLocSpace");
		private static readonly int ClusterLocHexHash = DeterministicHash.Hash32("ClusterLocHex");
		private static readonly int RocketSelfDestructHash = DeterministicHash.Hash32("RocketSelfDestruct");
		private static readonly int AutoRocketStartHash = DeterministicHash.Hash32("AutoRocketStart");
		private static readonly int CargoAutoDeployHash = DeterministicHash.Hash32("CargoAutoDeploy");
		private static readonly int CargoChosenDupeHash = DeterministicHash.Hash32("CargoChosenDupe");
		private static readonly int CargoEmptyHash = DeterministicHash.Hash32("CargoEmpty");
		private static readonly int CargoLanderCellHash = DeterministicHash.Hash32("CargoLanderCell");
		private static readonly int ClusterDestinationHash = DeterministicHash.Hash32("ClusterDestination");
		internal static readonly int StudyableCompletedHash = DeterministicHash.Hash32("StudyableCompleted");

		private static readonly FieldInfo TinkerableUserMenuAllowedField = AccessTools.Field(typeof(Tinkerable), "userMenuAllowed");
		private static readonly MethodInfo TinkerableUpdateChoreMethod = AccessTools.Method(typeof(Tinkerable), "UpdateChore");
		private static readonly FieldInfo TravelTubeDeliverWaxField = AccessTools.Field(typeof(TravelTubeEntrance), "deliverAndUseWax");
		private static readonly MethodInfo GeneShufflerSetConsumedMethod = AccessTools.Method(typeof(GeneShuffler), "SetConsumed");
		private static readonly FieldInfo JettisonLanderContainerField = AccessTools.Field(typeof(JettisonableCargoModule.StatesInstance), "landerContainer");
		private static readonly FieldInfo JettisonLanderPlacedField = AccessTools.Field(typeof(JettisonableCargoModule.StatesInstance), "landerPlaced");
		private static readonly FieldInfo JettisonLanderCellField = AccessTools.Field(typeof(JettisonableCargoModule.StatesInstance), "landerPlacementCell");
		private static readonly MethodInfo JettisonOpenMoveChoreMethod = AccessTools.Method(typeof(JettisonableCargoModule.StatesInstance), "OpenMoveChoreForChosenDuplicant");

		/// <summary>
		/// Config actions whose client-side Harmony Prefix returned false (did not apply locally),
		/// so the host must echo the authoritative packet back to ALL clients including the sender.
		/// </summary>
		internal static bool NeedsEchoToSender(int configHash)
		{
			return configHash == SidescreenButtonHash
				|| configHash == FireTemporalTearHash
				|| configHash == GeneShufflerCompleteHash
				|| configHash == TravelTubeWaxHash
				|| configHash == CancellableMoveCancelHash;
		}

		private static readonly int[] _hashes = new[]
		{
			SidescreenButtonHash,
			FewOptionSelectHash,
			HepDirectionHash,
			SubstanceReleaseHash,
			DropAllWorkableHash,
			CompostableHash,
			DemolishableHash,
			DumpableHash,
			HarvestWhenReadyHash,
			RepairableHash,
			DesalinatorEmptyHash,
			CarvableHash,
			SuitEquipperUnequipHash,
			LogicBitSelectHash,
			LogicBroadcastChannelHash,
			CreatureLureBaitHash,
			RailGunLaunchMassHash,
			WarpPortalActionHash,
			GeneShufflerRechargeHash,
			GeneShufflerCompleteHash,
			DoorOrderUnsealHash,
			FireTemporalTearHash,
			LimitValveResetHash,
			StorageTileTargetHash,
			SpiceGrinderOptionHash,
			TurboModeActiveHash,
			GeneticSeedForbiddenHash,
			TinkerAllowedHash,
			TravelTubeWaxHash,
			CancellableMoveCancelHash,
			TemporalTearConsumeHash,
			FishFeederMutantSeedsHash,
			RocketRestrictGroundedHash,
			ClusterLocSpaceHash,
			ClusterLocHexHash,
			RocketSelfDestructHash,
			AutoRocketStartHash,
			CargoAutoDeployHash,
			CargoChosenDupeHash,
			CargoEmptyHash,
			CargoLanderCellHash,
			ClusterDestinationHash,
			StudyableCompletedHash,
		};

		internal static void ApplyStudiedOnClient(Studyable studyable)
		{
			if (studyable == null || studyable.IsNullOrDestroyed())
				return;
			if (!studyable.Studied)
			{
				studyable.studied = true;
				studyable.markedForStudy = false;
				studyable.CancelChore();
				studyable.Refresh();
				studyable.Trigger(-1436775550); // GameHashes.OnStudyCompleted
				if (studyable.TryGetComponent<Geyser>(out var geyser) && geyser != null)
					geyser.RefreshGeotunerFeedback();
				if (!ONI_Together.Misc.Utils.IsAnyTextInputFocused()
					&& studyable.TryGetComponent<KSelectable>(out var sel)
					&& SelectTool.Instance != null
					&& SelectTool.Instance.selected == sel)
				{
					SelectTool.Instance.Select(null, true);
					SelectTool.Instance.Select(sel, true);
				}
			}
		}

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			if (go == null)
				return false;

			int hash = packet.ConfigHash;

			if (hash == SidescreenButtonHash)
				return ApplySidescreenButton(go, packet.StringValue);

			if (hash == StudyableCompletedHash)
			{
				var studyable = go.GetComponent<Studyable>();
				if (studyable == null) return false;
				ApplyStudiedOnClient(studyable);
				return true;
			}

			if (hash == FewOptionSelectHash)
				return ApplyFewOption(go, packet.StringValue);

			if (hash == HepDirectionHash)
			{
				var dir = go.GetComponent<IHighEnergyParticleDirection>() ?? go.GetSMI<IHighEnergyParticleDirection>();
				if (dir == null) return false;
				dir.Direction = (EightDirection)(int)packet.Value;
				return true;
			}

			if (hash == SubstanceReleaseHash)
			{
				// Only host runs OnRelease (which calls SimMessages.AddRemoveSubstance + DeleteObject).
				if (!MultiplayerSession.IsHost)
					return true;
				var chunk = go.GetComponent<SubstanceChunk>();
				if (chunk == null) return false;
				chunk.OnRelease();
				return true;
			}

			if (hash == DropAllWorkableHash)
			{
				var dropAll = go.GetComponent<DropAllWorkable>();
				if (dropAll == null) return false;
				bool wantMarked = packet.Value > 0.5f;
				if (dropAll.markedForDrop != wantMarked)
					dropAll.DropAll();
				return true;
			}

			if (hash == CompostableHash)
			{
				// Only host splits/deletes the object; clients receive the resulting entity/storage packets.
				if (!MultiplayerSession.IsHost)
					return true;
				var compostable = go.GetComponent<Compostable>();
				if (compostable == null) return false;
				bool wantMarked = packet.Value > 0.5f;
				if (compostable.isMarkedForCompost != wantMarked)
					compostable.OnToggleCompost();
				return true;
			}

			if (hash == DemolishableHash)
			{
				var demolishable = go.GetComponent<Demolishable>();
				if (demolishable == null) return false;
				if (packet.Value > 0.5f)
					demolishable.QueueDemolition();
				else
					demolishable.CancelDemolition();
				return true;
			}

			if (hash == DumpableHash)
			{
				var dumpable = go.GetComponent<Dumpable>();
				if (dumpable == null) return false;
				bool wantDumping = packet.Value > 0.5f;
				if (dumpable.isMarkedForDumping != wantDumping)
					dumpable.ToggleDumping();
				return true;
			}

			if (hash == HarvestWhenReadyHash)
			{
				var harvestable = go.GetComponent<HarvestDesignatable>();
				if (harvestable == null) return false;
				harvestable.SetHarvestWhenReady(packet.Value > 0.5f);
				return true;
			}

			if (hash == RepairableHash)
			{
				var repairable = go.GetComponent<Repairable>();
				if (repairable == null) return false;
				if (packet.Value > 0.5f)
					repairable.AllowRepair();
				else
					repairable.CancelRepair();
				return true;
			}

			if (hash == DesalinatorEmptyHash)
			{
				var smi = go.GetSMI<Desalinator.StatesInstance>();
				if (smi == null) return false;
				if (packet.Value > 0.5f)
					smi.CreateEmptyChore();
				else
					smi.CancelEmptyChore();
				return true;
			}

			if (hash == CarvableHash)
			{
				var carvable = go.GetComponent<Carvable>();
				if (carvable == null) return false;
				if (packet.Value > 0.5f)
					carvable.MarkForCarve();
				else
					carvable.OnClickCancelCarve();
				return true;
			}

			if (hash == SuitEquipperUnequipHash)
			{
				var minion = go.GetComponent<MinionIdentity>();
				var equipment = minion != null ? minion.GetEquipment() : null;
				if (equipment == null) return false;
				AssignableSlot targetSlot = !string.IsNullOrEmpty(packet.StringValue)
					? Db.Get().AssignableSlots.TryGet(packet.StringValue)
					: null;
				targetSlot ??= Db.Get().AssignableSlots.Suit;
				var slot = equipment.GetSlot(targetSlot);
				if (slot == null || slot.assignable == null) return false;
				slot.assignable.Unassign();
				return true;
			}

			if (hash == LogicBitSelectHash)
			{
				var selector = go.GetComponent<ILogicRibbonBitSelector>() ?? go.GetSMI<ILogicRibbonBitSelector>();
				if (selector == null) return false;
				selector.SetBitSelection((int)packet.Value);
				return true;
			}

			if (hash == LogicBroadcastChannelHash)
			{
				var receiver = go.GetComponent<LogicBroadcastReceiver>();
				if (receiver == null) return false;
				if (packet.Value <= 0.5f || packet.SliderIndex <= 0)
				{
					receiver.ClearChannel();
					return true;
				}
				if (NetworkIdentityRegistry.TryGetComponent<LogicBroadcaster>(packet.SliderIndex, out var broadcaster) && broadcaster != null)
				{
					receiver.SetChannel(broadcaster);
					return true;
				}
				return false;
			}

			if (hash == CreatureLureBaitHash)
			{
				var lure = go.GetComponent<CreatureLure>();
				if (lure == null) return false;
				Tag baitTag = string.IsNullOrEmpty(packet.StringValue) ? Tag.Invalid : new Tag(packet.StringValue);
				lure.ChangeBaitSetting(baitTag);
				return true;
			}

			if (hash == RailGunLaunchMassHash)
			{
				var railGun = go.GetComponent<RailGun>();
				if (railGun == null) return false;
				railGun.launchMass = packet.Value;
				return true;
			}

			if (hash == WarpPortalActionHash)
			{
				var portal = go.GetComponent<WarpPortal>();
				if (portal == null) return false;
				if (packet.Value > 0.5f)
					portal.StartWarpSequence();
				else
					portal.CancelAssignment();
				return true;
			}

			if (hash == GeneShufflerRechargeHash)
			{
				var shuffler = go.GetComponent<GeneShuffler>();
				if (shuffler == null) return false;
				shuffler.RequestRecharge(packet.Value > 0.5f);
				return true;
			}

			if (hash == DoorOrderUnsealHash)
			{
				var door = go.GetComponent<Door>();
				if (door == null) return false;
				door.OrderUnseal();
				return true;
			}

			if (hash == FireTemporalTearHash)
			{
				var smi = go.GetSMI<TemporalTearOpener.Instance>();
				if (smi == null) return false;
				smi.FireTemporalTearOpener(smi);
				return true;
			}

			if (hash == LimitValveResetHash)
			{
				var valve = go.GetComponent<LimitValve>();
				if (valve == null) return false;
				valve.ResetAmount();
				return true;
			}

			if (hash == StorageTileTargetHash)
			{
				var smi = go.GetSMI<StorageTile.Instance>();
				if (smi == null) return false;
				Tag tag = string.IsNullOrEmpty(packet.StringValue) ? Tag.Invalid : new Tag(packet.StringValue);
				smi.SetTargetItem(tag);
				return true;
			}

			if (hash == SpiceGrinderOptionHash)
			{
				var workable = go.GetComponent<SpiceGrinderWorkable>();
				if (workable == null) return false;
				if (string.IsNullOrEmpty(packet.StringValue))
				{
					workable.SetSelectedOption(null);
					return true;
				}
				var options = workable.GetSettingOptions();
				if (options != null)
				{
					Tag wanted = new Tag(packet.StringValue);
					for (int i = 0; i < options.Length; i++)
					{
						if (options[i] != null && options[i].GetID() == wanted)
						{
							workable.SetSelectedOption(options[i]);
							return true;
						}
					}
				}
				return false;
			}

			if (hash == GeneShufflerCompleteHash)
			{
				var shuffler = go.GetComponent<GeneShuffler>();
				if (shuffler == null) return false;
				if (MultiplayerSession.IsHost)
				{
					if (shuffler.WorkComplete)
						shuffler.SetWorkTime(0f);
				}
				else if (!shuffler.IsConsumed)
				{
					GeneShufflerSetConsumedMethod?.Invoke(shuffler, new object[] { true });
				}
				return true;
			}

			if (hash == TurboModeActiveHash)
			{
				var ctrl = go.GetComponent<ITurboModeControl>() ?? go.GetSMI<ITurboModeControl>();
				if (ctrl == null) return false;
				ctrl.SetTurboModeActive(packet.Value > 0.5f);
				return true;
			}

			if (hash == GeneticSeedForbiddenHash)
			{
				var smi = go.GetSMI<GeneticAnalysisStation.StatesInstance>();
				if (smi == null || string.IsNullOrEmpty(packet.StringValue)) return false;
				smi.SetSeedForbidden(new Tag(packet.StringValue), packet.Value > 0.5f);
				return true;
			}

			if (hash == TinkerAllowedHash)
			{
				var tinkerable = go.GetComponent<Tinkerable>();
				if (tinkerable == null) return false;
				TinkerableUserMenuAllowedField?.SetValue(tinkerable, packet.Value > 0.5f);
				TinkerableUpdateChoreMethod?.Invoke(tinkerable, null);
				return true;
			}

			if (hash == TravelTubeWaxHash)
			{
				var entrance = go.GetComponent<TravelTubeEntrance>();
				if (entrance == null) return false;
				bool wantWax = packet.Value > 0.5f;
				if (MultiplayerSession.IsHost)
				{
					entrance.SetWaxUse(wantWax);
				}
				else
				{
					// Avoid local Storage.DropAll on client; host drops authoritative wax items.
					TravelTubeDeliverWaxField?.SetValue(entrance, wantWax);
					entrance.RefreshStatusItem();
					entrance.GetSMI<TravelTubeEntrance.SMInstance>()?.RefreshUIButton();
				}
				return true;
			}

			if (hash == CancellableMoveCancelHash)
			{
				var move = go.GetComponent<CancellableMove>();
				if (move == null) return false;
				move.CancelAll();
				return true;
			}

			if (hash == TemporalTearConsumeHash)
			{
				if (!MultiplayerSession.IsHost)
					return true;
				var tear = go.GetComponent<TemporalTear>();
				if (tear == null) return false;
				if (packet.SliderIndex != 0 && NetworkIdentityRegistry.TryGetComponent<Clustercraft>(packet.SliderIndex, out var craft) && craft != null)
				{
					tear.ConsumeCraft(craft);
					return true;
				}
				return false;
			}

			if (hash == FishFeederMutantSeedsHash)
			{
				var smi = go.GetSMI<FishFeeder.Instance>();
				if (smi == null) return false;
				smi.ForbidMutantSeeds = packet.Value > 0.5f;
				return true;
			}

			if (hash == RocketRestrictGroundedHash)
			{
				var station = go.GetComponent<RocketControlStation>();
				if (station == null) return false;
				station.RestrictWhenGrounded = packet.Value > 0.5f;
				return true;
			}

			if (hash == ClusterLocSpaceHash)
			{
				var sensor = go.GetComponent<LogicClusterLocationSensor>();
				if (sensor == null) return false;
				sensor.SetSpaceEnabled(packet.Value > 0.5f);
				return true;
			}

			if (hash == ClusterLocHexHash)
			{
				var sensor = go.GetComponent<LogicClusterLocationSensor>();
				if (sensor == null || !TryParseAxialI(packet.StringValue, out var loc)) return false;
				sensor.SetLocationEnabled(loc, packet.Value > 0.5f);
				return true;
			}

			if (hash == RocketSelfDestructHash)
			{
				if (!MultiplayerSession.IsHost)
					return true;
				go.Trigger((int)GameHashes.RocketSelfDestructRequested, null);
				return true;
			}

			if (hash == AutoRocketStartHash)
			{
				if (!MultiplayerSession.IsHost)
					return true;
				var pad = go.GetComponent<LaunchPad>();
				if (pad == null) return false;
				AutoRocketUtility.StartAutoRocket(pad);
				return true;
			}

			if (hash == CargoAutoDeployHash)
			{
				bool wantAuto = packet.Value > 0.5f;
				var jettison = go.GetSMI<JettisonableCargoModule.StatesInstance>();
				if (jettison != null)
				{
					jettison.AutoDeploy = wantAuto;
					return true;
				}
				var orbital = go.GetSMI<OrbitalDeployCargoModule.StatesInstance>();
				if (orbital != null)
				{
					orbital.AutoDeploy = wantAuto;
					return true;
				}
				return false;
			}

			if (hash == CargoChosenDupeHash)
			{
				var jettison = go.GetSMI<JettisonableCargoModule.StatesInstance>();
				if (jettison == null) return false;
				MinionIdentity dupe = null;
				if (packet.SliderIndex > 0 || packet.SliderIndex < -1)
					NetworkIdentityRegistry.TryGetComponent<MinionIdentity>(packet.SliderIndex, out dupe);
				jettison.ChosenDuplicant = dupe;
				return true;
			}

			if (hash == CargoEmptyHash)
			{
				if (!MultiplayerSession.IsHost)
					return true;
				var orbital = go.GetSMI<OrbitalDeployCargoModule.StatesInstance>();
				if (orbital != null)
				{
					orbital.EmptyCargo();
					return true;
				}
				return false;
			}

			if (hash == CargoLanderCellHash)
			{
				if (!MultiplayerSession.IsHost)
					return true;
				var jettison = go.GetSMI<JettisonableCargoModule.StatesInstance>();
				if (jettison == null || !Grid.IsValidCell(packet.SliderIndex)) return false;
				var container = JettisonLanderContainerField?.GetValue(jettison) as Storage;
				var lander = container != null ? container.FindFirst(jettison.def.landerPrefabID) : null;
				if (lander == null) return false;
				JettisonLanderPlacedField?.SetValue(jettison, true);
				JettisonLanderCellField?.SetValue(jettison, packet.SliderIndex);
				if (lander.GetComponent<MinionStorage>() != null && jettison.ChosenDuplicant != null)
					JettisonOpenMoveChoreMethod?.Invoke(jettison, null);
				jettison.sm.emptyCargo.Trigger(jettison);
				return true;
			}

			if (hash == ClusterDestinationHash)
			{
				var selector = go.GetComponent<ClusterDestinationSelector>();
				if (selector == null || selector is RocketClusterDestinationSelector) return false;
				if (packet.StringValue == "INVALID")
				{
					selector.SetDestination(AxialI.INVALID);
					return true;
				}
				if (!TryParseAxialI(packet.StringValue, out var loc)) return false;
				selector.SetDestination(loc);
				return true;
			}

			return false;
		}

		private static bool TryParseAxialI(string value, out AxialI result)
		{
			result = AxialI.INVALID;
			if (string.IsNullOrEmpty(value))
				return false;
			int comma = value.IndexOf(',');
			if (comma <= 0 || comma >= value.Length - 1)
				return false;
			if (int.TryParse(value.Substring(0, comma), out int q) && int.TryParse(value.Substring(comma + 1), out int r))
			{
				result = new AxialI(q, r);
				return true;
			}
			return false;
		}

		private static void InvokeSidescreenButton(ISidescreenButtonControl ctrl)
		{
			// MorbRoverMaker, CryoTank, and SetLocker drop physical objects or trigger host-authoritative
			// chores/unlocks via DropContents; run on host only so clients receive replicated entities/state.
			if (!MultiplayerSession.IsHost && (ctrl is MorbRoverMaker.Instance || ctrl is CryoTank || ctrl is SetLocker))
				return;
			ctrl.OnSidescreenButtonPressed();
		}

		private static bool ApplySidescreenButton(GameObject go, string expectedTypeFullName)
		{
			ISidescreenButtonControl fallback = null;

			var components = go.GetComponents<ISidescreenButtonControl>();
			for (int i = 0; i < components.Length; i++)
			{
				var ctrl = components[i];
				if (ctrl == null || ctrl is SidescreenViewObjectButton || ctrl is TemporalTearOpener.Instance)
					continue;
				if (!string.IsNullOrEmpty(expectedTypeFullName) && ctrl.GetType().FullName == expectedTypeFullName)
				{
					InvokeSidescreenButton(ctrl);
					return true;
				}
				fallback ??= ctrl;
			}

			var controllers = go.GetComponents<StateMachineController>();
			for (int c = 0; c < controllers.Length; c++)
			{
				var smis = controllers[c].GetAllSMI<StateMachine.Instance>();
				for (int i = 0; i < smis.Count; i++)
				{
					if (smis[i] is ISidescreenButtonControl ctrl
						&& !(ctrl is SidescreenViewObjectButton)
						&& !(ctrl is TemporalTearOpener.Instance))
					{
						if (!string.IsNullOrEmpty(expectedTypeFullName) && ctrl.GetType().FullName == expectedTypeFullName)
						{
							InvokeSidescreenButton(ctrl);
							return true;
						}
						fallback ??= ctrl;
					}
				}
			}

			if (fallback != null)
			{
				InvokeSidescreenButton(fallback);
				return true;
			}
			return false;
		}

		private static bool ApplyFewOption(GameObject go, string optionTagName)
		{
			if (string.IsNullOrEmpty(optionTagName))
				return false;

			var target = go.GetComponent<FewOptionSideScreen.IFewOptionSideScreen>()
				?? go.GetSMI<FewOptionSideScreen.IFewOptionSideScreen>();
			if (target == null)
				return false;

			Tag wanted = new Tag(optionTagName);
			var options = target.GetOptions();
			if (options != null)
			{
				for (int i = 0; i < options.Length; i++)
				{
					if (options[i].tag == wanted)
					{
						target.OnOptionSelected(options[i]);
						return true;
					}
				}
			}

			target.OnOptionSelected(new FewOptionSideScreen.IFewOptionSideScreen.Option(wanted, null, null));
			return true;
		}
	}
}
