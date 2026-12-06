using ONI_Together.DebugTools;
using Shared.Helpers;
using Shared.Profiling;
using System.Collections.Generic;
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
		private static readonly int DoorOrderUnsealHash = DeterministicHash.Hash32("DoorOrderUnseal");
		private static readonly int FireTemporalTearHash = DeterministicHash.Hash32("FireTemporalTear");

		/// <summary>
		/// Config actions whose client-side Harmony Prefix returned false (did not apply locally),
		/// so the host must echo the authoritative packet back to ALL clients including the sender.
		/// </summary>
		internal static bool NeedsEchoToSender(int configHash)
		{
			return configHash == SidescreenButtonHash || configHash == FireTemporalTearHash;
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
			DoorOrderUnsealHash,
			FireTemporalTearHash,
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			if (go == null)
				return false;

			int hash = packet.ConfigHash;

			if (hash == SidescreenButtonHash)
				return ApplySidescreenButton(go, packet.StringValue);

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

			return false;
		}

		private static void InvokeSidescreenButton(ISidescreenButtonControl ctrl)
		{
			// MorbRoverMaker drops physical objects via Storage.DropAll; run on host only so clients
			// receive the real NetId entities from ItemAnnouncements instead of spawning local ghosts.
			if (ctrl is MorbRoverMaker.Instance && !MultiplayerSession.IsHost)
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
				if (ctrl == null || ctrl is SidescreenViewObjectButton || ctrl is TemporalTearOpener.Instance || ctrl is ClusterMapMeteorShower.Instance)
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
						&& !(ctrl is TemporalTearOpener.Instance)
						&& !(ctrl is ClusterMapMeteorShower.Instance))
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
