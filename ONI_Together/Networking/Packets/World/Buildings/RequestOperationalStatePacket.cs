using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Scripts.Buildings;
using System;
using System.Collections.Generic;
using System.IO;
using Shared;
using Shared.Profiling;
using UnityEngine;
namespace ONI_Together.Networking.Packets.World.Buildings
{
	internal class RequestOperationalStatePacket : IPacket
	{
		public RequestOperationalStatePacket() { }
		public RequestOperationalStatePacket(MonoBehaviour o)
		{
			using var _ = Profiler.Scope();

			NetId = o.GetNetId();
			Requester = MultiplayerSession.LocalUserID;
		}

		/// <summary>0 asks for every building, answered to <see cref="Requester"/> only.</summary>
		public int NetId;
		public ulong Requester;
		public bool IsActive, IsOperational, IsFunctional;

		private static Game _subscribedGame;
		private static readonly Dictionary<ulong, double> _lastFullSendAt = new Dictionary<ulong, double>();
		private const double FullSendDedupWindowSeconds = 3.0;

		public static void ResetOnLevelLoad()
		{
			_subscribedGame = null;
			_lastFullSendAt.Clear();
		}

		/// <summary>
		/// Client: one request for every building once the client is in game, instead of one per
		/// building while the world loads (thousands of packets, or none when it is not connected yet).
		/// </summary>
		public static void RequestAllWhenInGame()
		{
			var game = Game.Instance;
			if (game == null || game == _subscribedGame)
				return;

			_subscribedGame = game;
			game.Subscribe(MP_HASHES.GameClient_OnConnectedInGame, _ =>
				PacketSender.SendToHost(new RequestOperationalStatePacket { Requester = MultiplayerSession.LocalUserID }));
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			NetId = reader.ReadInt32();
			Requester = reader.ReadUInt64();
		}

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(NetId);
			writer.Write(Requester);
		}

		internal static void SendAllToPlayer(ulong playerId)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHostInSession)
				return;
			if (!MultiplayerSession.ConnectedPlayers.TryGetValue(playerId, out var player) || player?.Connection == null)
				return;

			_lastFullSendAt[playerId] = Shared.Time.MonotonicClock.Seconds;
			foreach (var operational in UnityEngine.Object.FindObjectsByType<Operational>(FindObjectsSortMode.None))
			{
				if (operational == null || operational.IsNullOrDestroyed())
					continue;
				var state = new OperationalStatePacket(operational);
				if (state.NetId != 0)
					PacketSender.SendToConnection(player.Connection, state);
			}
		}

		private void SendAllToRequester()
		{
			ulong peerId = ONI_Together.DebugTools.NetStats.CurrentRxPeer != 0 ? ONI_Together.DebugTools.NetStats.CurrentRxPeer : Requester;
			if (_lastFullSendAt.TryGetValue(peerId, out double lastAt)
				&& Shared.Time.MonotonicClock.Seconds - lastAt < FullSendDedupWindowSeconds)
			{
				return;
			}
			SendAllToPlayer(peerId);
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHost)
				return;

			if (NetId == 0)
			{
				SendAllToRequester();
				return;
			}

			if (!NetworkIdentityRegistry.TryGet(NetId, out var entity))
				return;
			if (!entity.TryGetComponent<Operational>(out var server))
				return;

			var state = new OperationalStatePacket(server);
			if (state.NetId == 0)
				return;

			if (Requester != 0
				&& MultiplayerSession.ConnectedPlayers.TryGetValue(Requester, out var player)
				&& player?.Connection != null)
			{
				PacketSender.SendToConnection(player.Connection, state);
			}
			else
			{
				PacketSender.SendToAllClients(state);
			}
		}
	}
}
