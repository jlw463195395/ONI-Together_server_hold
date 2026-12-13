using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.States;
using ONI_Together.Scripts.Buildings;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shared.Interfaces.Networking;
using Shared.Profiling;
using Shared.Sync;

namespace ONI_Together.Networking.Packets.World.Buildings
{
	internal class OperationalStatePacket : IPacket, IBulkablePacket
	{
		internal static bool IsApplyingPacket;

		// A client that joins is sent the state of every building, see RequestOperationalStatePacket
		public int MaxPackSize => 500;
		public uint IntervalMs => 50;

		public OperationalStatePacket() { }
		public OperationalStatePacket(Operational o)
		{
			using var _ = Profiler.Scope();

			NetId = o.GetNetId();
			if (NetId == 0)
				return;
			IsOperational = o.IsOperational;
			IsFunctional = o.IsFunctional;
			IsActive = o.IsActive;
			IsPowered = o.GetFlag(EnergyConsumer.PoweredFlag);
		}

		public int NetId;
		public bool IsActive, IsOperational, IsFunctional, IsPowered;
		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			NetId = reader.ReadInt32();
			IsOperational = reader.ReadBoolean();
			IsFunctional = reader.ReadBoolean();
			IsActive = reader.ReadBoolean();
			IsPowered = reader.ReadBoolean();
		}

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(NetId);
			writer.Write(IsOperational);
			writer.Write(IsFunctional);
			writer.Write(IsActive);
			writer.Write(IsPowered);
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
				return;

			if (!NetworkIdentityRegistry.TryGet(NetId, out var entity))
				return;
			if (!entity.TryGetComponent<ClientReceiver_Operational>(out var client))
				return;

			entity.TryGetComponent<Operational>(out var op);

			bool hadState = client.HasReceivedState;
			var previous = hadState
				? new OperationalSnapshot(client.IsOperational, client.IsFunctional, client.IsActive, client.IsPowered)
				: new OperationalSnapshot(
					op != null && op.IsOperational,
					op != null && op.IsFunctional,
					op != null && op.IsActive,
					op != null && op.GetFlag(EnergyConsumer.PoweredFlag));
			var incoming = new OperationalSnapshot(IsOperational, IsFunctional, IsActive, IsPowered);
			var diff = OperationalStateModel.ComputeDiff(hadState, previous, incoming);

			bool prevApplying = IsApplyingPacket;
			IsApplyingPacket = true;
			try
			{
				client.HasReceivedState = true;
				client.IsFunctional = IsFunctional;
				client.IsOperational = IsOperational;
				client.IsActive = IsActive;
				client.IsPowered = IsPowered;

				if (op != null && !op.IsNullOrDestroyed())
				{
					bool hasPowerConsumer = op.Flags != null && (op.Flags.ContainsKey(EnergyConsumer.PoweredFlag) || entity.GetComponent<EnergyConsumer>() != null);
					if (OperationalStateModel.ShouldWritePoweredFlag(hasPowerConsumer))
						op.Flags[EnergyConsumer.PoweredFlag] = IsPowered;
					op.IsFunctional = IsFunctional;
					op.IsOperational = IsOperational;
					op.IsActive = IsActive;

					if (entity.TryGetComponent<KPrefabID>(out var kpid) && kpid != null)
					{
						if (IsOperational)
							kpid.AddTag(GameTags.Operational);
						else
							kpid.RemoveTag(GameTags.Operational);
					}

					if (diff.FunctionalChanged)
						op.Trigger((int)GameHashes.FunctionalChanged, BoxedBools.Box(IsFunctional));

					if (diff.OperationalChanged)
						op.Trigger((int)GameHashes.OperationalChanged, BoxedBools.Box(IsOperational));

					if (diff.ActiveChanged)
						op.Trigger((int)GameHashes.ActiveChanged, op);

					if (diff.GlobalChanged)
						Game.Instance?.Trigger(-809948329, op.gameObject);
				}

				if ((!hadState || diff.OperationalChanged)
					&& entity.TryGetComponent<SingleEntityReceptacle>(out var receptacle)
					&& receptacle != null)
				{
					ReceptacleOccupantPacket.TriggerOperationalOnClientReceptacle(receptacle, IsOperational);
				}
			}
			finally
			{
				IsApplyingPacket = prevApplying;
			}
		}
	}
}
