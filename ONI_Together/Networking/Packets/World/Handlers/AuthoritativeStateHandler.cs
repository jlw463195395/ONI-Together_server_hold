using ONI_Together.Networking.Components;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	/// <summary>Applies small host-authoritative building and state-machine values.</summary>
	public sealed class AuthoritativeStateHandler : IBuildingConfigHandler
	{
		public const string HitPointsKey = "BuildingHitPoints";
		public const string EmptyConduitKey = "EmptyConduitMarked";
		public const string EmptySolidConduitKey = "EmptySolidConduitMarked";
		public const string LightColorKey = "LightColorMenuIndex";
		public const string ReconstructRequestKey = "ReconstructRequest";
		public const string ReconstructCancelKey = "ReconstructCancel";

		private static readonly int[] _hashes =
		{
			Shared.Helpers.DeterministicHash.Hash32(HitPointsKey),
			Shared.Helpers.DeterministicHash.Hash32(EmptyConduitKey),
			Shared.Helpers.DeterministicHash.Hash32(EmptySolidConduitKey),
			Shared.Helpers.DeterministicHash.Hash32(LightColorKey),
			Shared.Helpers.DeterministicHash.Hash32(ReconstructRequestKey),
			Shared.Helpers.DeterministicHash.Hash32(ReconstructCancelKey),
			Shared.Helpers.DeterministicHash.Hash32(StateMachineStateSyncer.ConfigKey)
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			if (packet.ConfigHash == Shared.Helpers.DeterministicHash.Hash32(HitPointsKey))
			{
				var hp = go.GetComponent<BuildingHP>();
				if (hp == null)
					return false;
				hp.SetHitPoints(Mathf.Clamp(Mathf.RoundToInt(packet.Value), 0, hp.MaxHitPoints));
				return true;
			}

			if (packet.ConfigHash == Shared.Helpers.DeterministicHash.Hash32(EmptyConduitKey))
			{
				var workable = go.GetComponent<EmptyConduitWorkable>();
				if (workable == null)
					return false;
				if (packet.Value > 0.5f)
					workable.MarkForEmptying();
				else
					workable.CancelEmptying();
				return true;
			}

			if (packet.ConfigHash == Shared.Helpers.DeterministicHash.Hash32(EmptySolidConduitKey))
			{
				var workable = go.GetComponent<EmptySolidConduitWorkable>();
				if (workable == null)
					return false;
				if (packet.Value > 0.5f)
					workable.MarkForEmptying();
				else
					workable.CancelEmptying();
				return true;
			}

			if (packet.ConfigHash == Shared.Helpers.DeterministicHash.Hash32(LightColorKey))
			{
				var menu = go.GetComponent<LightColorMenu>();
				if (menu == null || menu.lightColors == null || menu.lightColors.Length == 0)
					return false;
				int idx = Mathf.Clamp(Mathf.RoundToInt(packet.Value), 0, menu.lightColors.Length - 1);
				menu.SetColor(idx);
				return true;
			}

			if (packet.ConfigHash == Shared.Helpers.DeterministicHash.Hash32(ReconstructRequestKey))
			{
				var reconstructable = go.GetComponent<Reconstructable>();
				if (reconstructable == null)
					return false;
				bool wantReconstruct = packet.Value > 0.5f;
				if (wantReconstruct)
				{
					Tag elemTag = string.IsNullOrEmpty(packet.StringValue) ? Tag.Invalid : new Tag(packet.StringValue);
					if (reconstructable.ReconstructRequested)
						reconstructable.CancelReconstructOrder();
					reconstructable.RequestReconstruct(elemTag);
				}
				else if (reconstructable.ReconstructRequested)
				{
					reconstructable.CancelReconstructOrder();
				}
				return true;
			}

			if (packet.ConfigHash == Shared.Helpers.DeterministicHash.Hash32(ReconstructCancelKey))
			{
				var reconstructable = go.GetComponent<Reconstructable>();
				if (reconstructable == null)
					return false;
				reconstructable.CancelReconstructOrder();
				return true;
			}

			if (packet.ConfigHash != Shared.Helpers.DeterministicHash.Hash32(StateMachineStateSyncer.ConfigKey) ||
				string.IsNullOrEmpty(packet.StringValue))
				return false;

			int separator = packet.StringValue.IndexOf('\n');
			if (separator <= 0 || separator >= packet.StringValue.Length - 1)
				return false;

			string typeName = packet.StringValue.Substring(0, separator);
			string stateName = packet.StringValue.Substring(separator + 1);
			foreach (var controller in go.GetComponents<StateMachineController>())
			{
				if (controller == null)
					continue;

				foreach (var smi in controller.GetAllSMI<StateMachine.Instance>())
				{
					if (smi?.GetType().FullName != typeName)
						continue;
					if (smi.GetCurrentState()?.name != stateName)
						smi.GoTo(stateName);
					return true;
				}
			}

			return false;
		}
	}
}
