using System;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Overlay;
using ONI_Together.Misc;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.Packets.Architecture
{

	public static class PacketHandler
	{
		private static bool _readyToProcess = true;

		/// <summary>
		/// A client in the frontend receives the host's live broadcasts before it has a world, and
		/// they throw there (Grid is 0x0). It only runs IAllowedWithoutWorldPacket packets and mod
		/// API packets until the world loads; the rest is dropped, the save carries that state.
		/// </summary>
		public static bool ShouldDispatchWithoutWorld(IPacket packet)
		{
			if (MultiplayerSession.IsHost) return true;
			if (!Utils.IsInMenu()) return true;
			return packet is IAllowedWithoutWorldPacket || packet is IModApiPacket;
		}

		private static float _notReadySince = float.MaxValue;
		private const float NOT_READY_TIMEOUT = 60f;

		public static bool readyToProcess
		{
			get => _readyToProcess;
			set
			{
				if (!value)
					_notReadySince = Time.unscaledTime;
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

			NetStats.RecordReceived(data);

			if (!_readyToProcess)
			{
				if (Time.unscaledTime - _notReadySince > NOT_READY_TIMEOUT)
				{
					DebugConsole.LogWarning($"[PacketHandler] readyToProcess was false for >{NOT_READY_TIMEOUT}s — force-recovering");
					_readyToProcess = true;
				}
				else
				{
					return;
				}
			}

			using var scope = Profiler.Scope();

			if (!TryDeserializePacket(data, out int type, out var packet))
				return;

			if (!ShouldDispatchWithoutWorld(packet))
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
				if (netId > 0)
					tracker.RecordActivity(netId, data.Length);
			}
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