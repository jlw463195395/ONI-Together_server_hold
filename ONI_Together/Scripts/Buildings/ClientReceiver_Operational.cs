using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World.Buildings;
using ONI_Together.Networking.States;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shared.Profiling;

namespace ONI_Together.Scripts.Buildings
{
	internal class ClientReceiver_Operational : KMonoBehaviour
	{
		private static readonly Dictionary<Operational, ClientReceiver_Operational> ByOperational = new Dictionary<Operational, ClientReceiver_Operational>();
		private static readonly Dictionary<EnergyConsumerSelfSustaining, ClientReceiver_Operational> ByEnergyConsumer = new Dictionary<EnergyConsumerSelfSustaining, ClientReceiver_Operational>();

		[MyCmpGet] NetworkIdentity o;
		private Operational _cachedOperational;
		private EnergyConsumerSelfSustaining _cachedEnergyConsumer;

		public static bool TryGet(Operational op, out ClientReceiver_Operational receiver)
		{
			if (op != null && ByOperational.TryGetValue(op, out receiver) && receiver != null)
				return true;
			receiver = null;
			return false;
		}

		public static bool TryGet(EnergyConsumerSelfSustaining ec, out ClientReceiver_Operational receiver)
		{
			if (ec != null && ByEnergyConsumer.TryGetValue(ec, out receiver) && receiver != null)
				return true;
			receiver = null;
			return false;
		}

		public static void ResetOnLevelLoad()
		{
			ByOperational.Clear();
			ByEnergyConsumer.Clear();
		}

		public override void OnSpawn()
		{
			using var _ = Profiler.Scope();

			base.OnSpawn();
			_cachedOperational = GetComponent<Operational>();
			if (_cachedOperational != null)
				ByOperational[_cachedOperational] = this;
			_cachedEnergyConsumer = GetComponent<EnergyConsumerSelfSustaining>();
			if (_cachedEnergyConsumer != null)
				ByEnergyConsumer[_cachedEnergyConsumer] = this;

			if (MultiplayerSession.IsHost)
				return;

			// Built while playing: ask for this one. A building from the save spawns while the
			// client is still loading, so those are all asked for at once when it is in game.
			if (MultiplayerSession.IsClient && GameClient.State == ClientState.InGame)
				PacketSender.SendToHost(new RequestOperationalStatePacket(this));
			else
				RequestOperationalStatePacket.RequestAllWhenInGame();
		}

		private void UnregisterCache()
		{
			if (!ReferenceEquals(_cachedOperational, null))
			{
				ByOperational.Remove(_cachedOperational);
				_cachedOperational = null;
			}
			if (!ReferenceEquals(_cachedEnergyConsumer, null))
			{
				ByEnergyConsumer.Remove(_cachedEnergyConsumer);
				_cachedEnergyConsumer = null;
			}
		}

		public override void OnCleanUp()
		{
			UnregisterCache();
			base.OnCleanUp();
		}

		public override void OnForcedCleanUp()
		{
			UnregisterCache();
			base.OnForcedCleanUp();
		}

		public bool HasReceivedState { get; set; }

		public bool IsFunctional { get; set; }

		public bool IsOperational { get; set; } = true;

		public bool IsActive { get; set; }

		public bool IsPowered { get; set; } = true;
	}
}
