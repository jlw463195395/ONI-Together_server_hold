using System;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Overlay;
using ONI_Together.Misc;
using Shared.Profiling;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Packets.Architecture
{

	public static class PacketHandler
	{
		private static bool _readyToProcess = true;

		/// <summary>
		/// True when the local client has finished loading into a live world with a valid Grid.
		/// Prevents live gameplay packets from running during the LoadingWorld transition when
		/// Utils.IsInMenu() has already turned false but SaveLoader has not spawned Game/Grid yet.
		/// </summary>
		public static bool HasReadyWorld()
		{
			return !Utils.IsInMenu()
				&& Game.Instance != null
				&& Game.Instance.isSpawned
				&& Grid.WidthInCells > 0;
		}

		/// <summary>
		/// A client in the frontend or mid-world-load receives the host's live broadcasts before it has
		/// a spawned world, and they throw or drop state there (Grid is 0x0). It only runs
		/// IAllowedWithoutWorldPacket packets and mod API packets until the world loads; the rest is
		/// dropped because the save carries that state.
		/// </summary>
		public static bool ShouldDispatchWithoutWorld(IPacket packet)
		{
			if (HasReadyWorld()) return true;
			return packet is IAllowedWithoutWorldPacket || packet is IModApiPacket;
		}

		private static double _notReadySince = double.MaxValue;
		private const double NOT_READY_TIMEOUT = 60.0;

		public static bool readyToProcess
		{
			get => _readyToProcess;
			set
			{
				if (!value)
					_notReadySince = MonotonicClock.Seconds;
				_readyToProcess = value;
			}
		}

		private const int MaxPooledDepth = 4;
		private const int MaxPooledBytes = 8192;
		private static readonly System.Text.UTF8Encoding Utf8NoBom = new System.Text.UTF8Encoding(false, false);

		[ThreadStatic]
		private static MemoryStream[] _tlsReadStreams;
		[ThreadStatic]
		private static BinaryReader[] _tlsReaders;
		[ThreadStatic]
		private static int _tlsReadDepth;

		private static bool TryDeserializePacket(byte[] data, out int type, out IPacket packet)
		{
			if (data == null || data.Length < 4)
			{
				type = 0;
				packet = null;
				return false;
			}

			if (data.Length <= MaxPooledBytes && _tlsReadDepth < MaxPooledDepth)
			{
				int slot = _tlsReadDepth++;
				try
				{
					_tlsReadStreams ??= new MemoryStream[MaxPooledDepth];
					_tlsReaders ??= new BinaryReader[MaxPooledDepth];
					var ms = _tlsReadStreams[slot];
					var reader = _tlsReaders[slot];
					if (ms == null)
					{
						ms = new MemoryStream(512);
						reader = new BinaryReader(ms, Utf8NoBom, leaveOpen: true);
						_tlsReadStreams[slot] = ms;
						_tlsReaders[slot] = reader;
					}
					else
					{
						ms.Position = 0;
						ms.SetLength(0);
					}
					ms.Write(data, 0, data.Length);
					ms.Position = 0;
					return ReadPacketFromReader(reader, out type, out packet);
				}
				finally
				{
					_tlsReadDepth--;
				}
			}

			using var fallbackMs = new MemoryStream(data, false);
			using var fallbackReader = new BinaryReader(fallbackMs, Utf8NoBom);
			return ReadPacketFromReader(fallbackReader, out type, out packet);
		}

		private static bool ReadPacketFromReader(BinaryReader reader, out int type, out IPacket packet)
		{
			type = reader.ReadInt32();
			if (!PacketRegistry.HasRegisteredPacket(type))
			{
				DebugConsole.LogError($"Invalid PacketType received: {type}", false);
				packet = null;
				return false;
			}
			packet = PacketRegistry.Create(type);
			packet.Deserialize(reader);
			return true;
		}

		public static void HandleIncoming(byte[] data)
		{
			using var _ = Profiler.Scope();

			if (data == null || data.Length < 4)
				return;

			// P2-3: Drop any incoming packets from a peer awaiting delayed kick toast flush.
			if (MultiplayerSession.IsHost
				&& ONI_Together.ServerMode.DedicatedCommandHandler.HasPendingKicks
				&& ONI_Together.ServerMode.DedicatedCommandHandler.IsPeerPendingKick(NetStats.CurrentRxPeer))
			{
				return;
			}

			NetStats.RecordReceived(data);

			bool ready = _readyToProcess;
			if (!ready)
			{
				if (MonotonicClock.Seconds - _notReadySince > NOT_READY_TIMEOUT)
				{
					DebugConsole.LogWarning($"[PacketHandler] readyToProcess was false for >{NOT_READY_TIMEOUT}s — force-recovering");
					_readyToProcess = true;
					ready = true;
				}
			}

			using var scope = Profiler.Scope();

			if (!TryDeserializePacket(data, out int type, out var packet))
				return;

			if (!CanDispatch(packet, ready))
				return;

			string packetName = PacketRegistry.GetPacketName(type, packet);
			Dispatch(packet, packetName);

			scope.End(packetName, data.Length);

			PacketTracker.TrackIncoming(new PacketTracker.PacketTrackData
			{
				packet = packet,
				size = data.Length
			});

			var tracker = NetIdActivityTracker.Instance;
			if (tracker != null)
			{
				int netId = NetIdActivityTracker.GetNetIdFromPacket(packet);
				if (netId != 0)
					tracker.RecordActivity(netId, data.Length);
			}
		}

		internal static bool CanDispatch(IPacket packet) => CanDispatch(packet, _readyToProcess);

		internal static bool CanDispatch(IPacket packet, bool ready)
		{
			if (!ready)
				return packet is IAllowedWithoutWorldPacket || packet is IModApiPacket;
			return ShouldDispatchWithoutWorld(packet);
		}

		private static void Dispatch(IPacket packet, string packetName)
		{
			using var _ = Profiler.Scope();

			string outer = NetworkIdentityRegistry.DispatchContext;
			NetworkIdentityRegistry.DispatchContext = packetName;
			try
			{
				packet.OnDispatched();
			}
			finally
			{
				NetworkIdentityRegistry.DispatchContext = outer;
			}
		}
	}

}