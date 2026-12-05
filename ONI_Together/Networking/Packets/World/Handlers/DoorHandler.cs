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
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			bool isStateChange = packet.ConfigHash == DoorStateHash;
			bool isStateComplete = packet.ConfigHash == DoorStateCompleteHash;
			bool isOpenState = packet.ConfigHash == DoorOpenStateHash;
			if (!isStateChange && !isStateComplete && !isOpenState) return false;

			var door = go.GetComponent<Door>();
			if (door == null) return false;

			if (isOpenState)
			{
				bool shouldBeOpen = packet.Value > 0.5f;
				var smi = ControllerRef(door);
				if (smi != null)
				{
					smi.sm.isOpen.Set(shouldBeOpen, smi);
					if (door.IsOpen() != shouldBeOpen)
					{
						if (shouldBeOpen)
							smi.GoTo(smi.sm.open);
						else if (door.CurrentState == Door.ControlState.Locked)
							smi.GoTo(smi.sm.locked);
						else
							smi.GoTo(smi.sm.closed);
					}
				}
				return true;
			}

			Door.ControlState state = (Door.ControlState)(int)packet.Value;

			if (isStateComplete)
			{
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
