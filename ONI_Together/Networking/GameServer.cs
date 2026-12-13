using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Handshake;
using Shared.Profiling;
using ONI_Together.Networking.States;
using Shared;
using Steamworks;
using System;
using System.Runtime.InteropServices;
using ONI_Together.Networking.Components;
using ONI_Together.Misc;
using UnityEngine;

namespace ONI_Together.Networking
{
	public static class GameServer
	{
		private static ServerState _state = ServerState.Stopped;
		public static ServerState State => _state;

		public const float MaxMissedTicks = 3f;

		private static double _tickAccumulator;
		private static float _tickInterval = 1f / 60f;
		private static ServerTickRate _effectiveTickRate = ServerTickRate.TPS_60;
		public static float TickInterval => _tickInterval;
		public static ServerTickRate EffectiveTickRate => _effectiveTickRate;
		public static int EffectiveTps => TickRateToTps(_effectiveTickRate);

		private static void SetState(ServerState newState)
		{
			using var _ = Profiler.Scope();

			if (_state != newState)
			{
				_state = newState;
				DebugConsole.Log($"[GameServer] State changed to: {_state}");
				Game.Instance?.Trigger(MP_HASHES.GameServer_OnStateChanged);
			}
		}

		public static void RefreshTickRate()
		{
			var server = Configuration.Instance?.Host?.Server;
			ServerTickRate configured = server?.TickRate ?? ServerTickRate.TPS_60;
			bool userConfigured = server?.TickRateUserConfigured ?? false;

			// Default Dedicated Server profile to 64 Hz (1/64 s = 0.015625 s) unless explicitly overridden.
			if (MultiplayerSession.IsDedicatedServer && !userConfigured && configured == ServerTickRate.TPS_60)
				configured = ServerTickRate.TPS_64;

			_effectiveTickRate = configured;
			_tickInterval = 1f / TickRateToTps(configured);
		}

		public static int TickRateToTps(ServerTickRate rate) => rate switch
		{
			ServerTickRate.TPS_20 => 20,
			ServerTickRate.TPS_30 => 30,
			ServerTickRate.TPS_60 => 60,
			ServerTickRate.TPS_64 => 64,
			ServerTickRate.TPS_90 => 90,
			ServerTickRate.TPS_120 => 120,
			ServerTickRate.TPS_128 => 128,
			_ => 60,
		};

		public static void Start()
		{
			using var _ = Profiler.Scope();

			// A server started - or restarted - inside a loaded world: NetworkConfig.Stop
			// wiped the identity registry, and the objects of that world never register
			// twice, so every NetId a client sent came back "not found" until the host
			// reloaded the save. Rebuild the registry from the scene first.
			if (Utils.IsInGame())
			{
				int count = NetworkIdentityRegistry.RebuildFromScene();
				DebugConsole.Log($"[GameServer] Identity registry rebuilt from the loaded world: {count} objects");
			}

			SetState(ServerState.Preparing);

			NetworkConfig.TransportServer.OnError = () => SetState(ServerState.Error);
			NetworkConfig.TransportServer.Prepare();
			CursorManager.Instance.AssignColor();

			SetState(ServerState.Starting);

			MultiplayerSession.IsHost = true;
			RefreshTickRate();
			_tickAccumulator = 0.0;
			NetworkConfig.TransportServer.Start();
			if (State == ServerState.Error)
			{
				DebugConsole.LogError("[GameServer] TransportServer.Start failed; aborting server start.");
				MultiplayerSession.IsHost = false;
				return;
			}

			DebugConsole.Log("[GameServer] Game Server started!");
			//MultiplayerSession.InSession = true;
			Game.Instance?.Trigger(MP_HASHES.OnConnected);
			Game.Instance?.Trigger(MP_HASHES.GameServer_OnServerStarted);
			//MultiplayerOverlay.Close();

			SetState(ServerState.Started);
		}

		public static void Shutdown()
		{
			using var _ = Profiler.Scope();

			SetState(ServerState.Stopped);

			NetworkConfig.TransportServer.CloseConnections();
			NetworkConfig.TransportServer.Stop();
			MultiplayerSession.IsHost = false;

			//MultiplayerSession.InSession = false;
			
			DebugConsole.Log("[GameServer] Shutdown complete.");
		}

		public static void Update()
		{
			using var _ = Profiler.Scope();

			_tickAccumulator += Time.unscaledDeltaTime;
			double maxAccum = _tickInterval * (double)MaxMissedTicks;
			if (_tickAccumulator > maxAccum)
				_tickAccumulator = maxAccum;
			if (_tickAccumulator < _tickInterval)
				return;
			_tickAccumulator -= _tickInterval;

			switch (State)
			{
				case ServerState.Started:
					try
					{
						NetworkConfig.TransportServer.Update();
						NetworkConfig.TransportServer.OnMessageRecieved();

						// Check for lost chunks and retransmit specific missing chunks
						SaveFileTransferManager.CheckForLostChunks();
					}
					catch (Exception ex)
					{
						DebugConsole.LogError($"[GameServer] Error in server update: {ex}");
					}
					break;

				case ServerState.Preparing:
				case ServerState.Starting:
				case ServerState.Stopped:
				case ServerState.Error:
				default:
					// No server activity in these states.
					break;
			}
		}
	}
}
