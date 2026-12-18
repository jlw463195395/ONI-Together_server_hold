using HarmonyLib;
using UnityEngine;
using ONI_Together.DebugTools;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	/// <summary>
	/// Handles Door state changes.
	/// </summary>
	public class DoorHandler : IBuildingConfigHandler
	{
		private static readonly int DoorStateHash = Shared.Helpers.DeterministicHash.Hash32("DoorState");
		private static readonly int DoorStateCompleteHash = Shared.Helpers.DeterministicHash.Hash32("DoorStateComplete");
		private static readonly int DoorOpenStateHash = Shared.Helpers.DeterministicHash.Hash32("DoorOpenState");

		private static readonly AccessTools.FieldRef<Door, Door.Controller.Instance> ControllerRef =
			AccessTools.FieldRefAccess<Door, Door.Controller.Instance>("controller");

		private static readonly int[] _hashes = new int[]
		{
			DoorStateHash,
			DoorStateCompleteHash,
			DoorOpenStateHash,
			ONI_Together.Networking.Synchronization.LogicTickBundleSync.DoorLogicStateHash,
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			bool isStateChange = packet.ConfigHash == DoorStateHash;
			bool isStateComplete = packet.ConfigHash == DoorStateCompleteHash;
			bool isOpenState = packet.ConfigHash == DoorOpenStateHash;
			bool isLogicState = packet.ConfigHash == ONI_Together.Networking.Synchronization.LogicTickBundleSync.DoorLogicStateHash;
			if (!isStateChange && !isStateComplete && !isOpenState && !isLogicState) return false;

			var door = go.GetComponent<Door>();
			if (door == null) return false;

			// ---- Slice 3c: logic tick bundle ----
			// The host's door applied its logic latch (Door.Sim200ms): the client's door makes the same change (its own latch
			// is off while bundle mode is on), ordered against chore completions by host frame.
			if (isLogicState)
			{
				if (MultiplayerSession.IsHost || ONI_Together.Networking.Synchronization.LogicTickBundleSync.IsStaleDoorControl(packet.NetId, Grid.PosToCell(go), packet.HostFrame))
					return true;
				if (door.changeStateChore != null)
				{
					door.changeStateChore.Cancel("Host logic latch");
					door.changeStateChore = null;
				}
				door.requestedState = (Door.ControlState)(int)packet.Value;
				door.ApplyRequestedControlState();
				ONI_Together.Networking.Synchronization.LogicTickBundleSync.DoorEventsApplied++;
				return true;
			}

			if (isOpenState)
			{
				// Protocol 39: host cell data from before the door moved can no longer re-open or re-close its cells.
				if (packet.HostFrame != 0 && go.TryGetComponent<Building>(out var doorBuilding) && doorBuilding.PlacementCells != null)
					foreach (int doorCell in doorBuilding.PlacementCells)
						ONI_Together.Networking.Packets.World.WorldUpdatePacket.MarkCellEvent(doorCell, packet.HostFrame);
				bool shouldBeOpen = packet.Value > 0.5f;
				var smi = ControllerRef(door);
				if (smi != null && shouldBeOpen != door.IsOpen())
					ONI_Together.Networking.Synchronization.LogicTickBundleSync.DoorOpenCorrections++;
				if (smi != null)
				{
					if (shouldBeOpen)
					{
						// Short automation pulses (e.g. 0.4s magma dropper): if a slightly delayed
						// DoorOpenState=true arrives after the client's Door already entered closedelay
						// under ControlState.Locked, do not yank closedelay back into root.open.
						if (smi.IsInsideState(smi.sm.closedelay) && door.CurrentState == Door.ControlState.Locked)
							return true;
						smi.sm.isOpen.Set(true, smi);
						if (!door.IsOpen())
							smi.GoTo(smi.sm.open);
					}
					else
					{
						smi.sm.isOpen.Set(false, smi);
						if (door.IsOpen())
						{
							if (door.CurrentState == Door.ControlState.Locked)
								smi.GoTo(smi.sm.locked);
							else
								smi.GoTo(smi.sm.closed);
						}
					}
				}
				return true;
			}

			Door.ControlState state = (Door.ControlState)(int)packet.Value;

			if (isStateComplete)
			{
				// Slice 3c: with bundle mode on, a completion older than the last logic latch applied to this door is stale
				// (completions ride ch0, latches ch3).
				if (ONI_Together.Networking.Synchronization.LogicTickBundleSync.ClientFrozen
					&& ONI_Together.Networking.Synchronization.LogicTickBundleSync.IsStaleDoorControl(packet.NetId, Grid.PosToCell(go), packet.HostFrame))
					return true;
				// Host finished the door work chore: cancel any lingering client chore,
				// clear the pending status icon, and apply the final control state directly.
				if (door.changeStateChore != null)
				{
					door.changeStateChore.Cancel("Host completed door state change");
					door.changeStateChore = null;
				}
				door.requestedState = state;
				door.controlState = state;
				door.RefreshControlState();
				door.OnOperationalChanged(null);
				var selectable = door.GetComponent<KSelectable>();
				if (selectable != null)
				{
					selectable.RemoveStatusItem(Db.Get().BuildingStatusItems.ChangeDoorControlState);
				}
				return true;
			}

			// Skip if already transitioning to this state. Without this check,
			// the host relay (which re-serializes the packet with the host's Sender ID)
			// causes the client to receive its own state change back.
			// QueueStateChange sees requestedState == nextState and takes the cancel
			// path: requestedState = controlState, which resets the door to its old state.
			if (door.RequestedState == state)
				return true;

			door.QueueStateChange(state);
			//DebugConsole.Log($"[DoorHandler] Set DoorState={state} on {go.name}");
			return true;
		}
	}
}
