#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using Shared.SharedUniverse;
using Shared.Time;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Host -> All Clients: paced compressed chunk of a live in-place Home Planet rollback payload,
	/// delivered over Channel 2 (<see cref="PacketSendMode.ReliableImmediateBulkTransfer"/>) so players
	/// on other planets experience zero head-of-line blocking, zero disconnect, and zero scene reload.
	/// </summary>
	public class SingleWorldSwapChunkPacket : IPacket
	{
		private const int MaxChunkBytes = 64 * 1024;
		private const int MaxTotalChunks = 2048;
		private const double StaleAssemblySeconds = 60.0;

		public int SwapId;
		public int WorldId;
		public int ChunkIndex;
		public int TotalChunks;
		public int TotalCompressedBytes;
		public uint Adler32;
		public byte[] Data = Array.Empty<byte>();
		private bool _valid = true;

		private sealed class PendingSwapAssembly
		{
			public int WorldId;
			public int TotalCompressedBytes;
			public uint Adler32;
			public byte[]?[] Chunks = Array.Empty<byte[]>();
			public int ReceivedCount;
			public double LastTouched;
		}

		private static readonly Dictionary<int, PendingSwapAssembly> PendingBySwapId = new Dictionary<int, PendingSwapAssembly>();

		public static void ResetOnLevelLoad()
		{
			PendingBySwapId.Clear();
		}

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(SwapId);
			writer.Write(WorldId);
			writer.Write(ChunkIndex);
			writer.Write(TotalChunks);
			writer.Write(TotalCompressedBytes);
			writer.Write(Adler32);
			var bytes = Data ?? Array.Empty<byte>();
			writer.Write(bytes.Length);
			if (bytes.Length > 0)
				writer.Write(bytes);
		}

		public void Deserialize(BinaryReader reader)
		{
			_valid = false;
			try
			{
				SwapId = reader.ReadInt32();
				WorldId = reader.ReadInt32();
				ChunkIndex = reader.ReadInt32();
				TotalChunks = reader.ReadInt32();
				TotalCompressedBytes = reader.ReadInt32();
				Adler32 = reader.ReadUInt32();
				int len = reader.ReadInt32();
				if (WorldId < 0 || WorldId >= 256
					|| TotalChunks <= 0 || TotalChunks > MaxTotalChunks
					|| ChunkIndex < 0 || ChunkIndex >= TotalChunks
					|| TotalCompressedBytes <= 0 || TotalCompressedBytes > LiveWorldSwapRules.MaxWireCompressedBytes
					|| len < 0 || len > MaxChunkBytes)
				{
					Data = Array.Empty<byte>();
					return;
				}
				byte[] buf = reader.ReadBytes(len);
				if (buf.Length != len)
				{
					Data = Array.Empty<byte>();
					return;
				}
				Data = buf;
				_valid = true;
			}
			catch (Exception ex)
			{
				Data = Array.Empty<byte>();
				DebugConsole.LogWarning($"[LiveWorldSwap] Dropped malformed SingleWorldSwapChunkPacket: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (!_valid || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;

			double now = MonotonicClock.Seconds;
			PruneStale(now);

			if (!PendingBySwapId.TryGetValue(SwapId, out var asm)
				|| asm.Chunks.Length != TotalChunks
				|| asm.WorldId != WorldId
				|| asm.TotalCompressedBytes != TotalCompressedBytes)
			{
				asm = new PendingSwapAssembly
				{
					WorldId = WorldId,
					TotalCompressedBytes = TotalCompressedBytes,
					Adler32 = Adler32,
					Chunks = new byte[TotalChunks][],
					ReceivedCount = 0,
					LastTouched = now,
				};
				PendingBySwapId[SwapId] = asm;
			}

			if (asm.Chunks[ChunkIndex] == null)
				asm.ReceivedCount++;
			asm.Chunks[ChunkIndex] = Data;
			asm.LastTouched = now;

			if (asm.ReceivedCount < TotalChunks)
				return;

			PendingBySwapId.Remove(SwapId);

			int totalLen = 0;
			for (int i = 0; i < asm.Chunks.Length; i++)
			{
				if (asm.Chunks[i] == null)
					return;
				totalLen += asm.Chunks[i]!.Length;
			}
			if (totalLen != asm.TotalCompressedBytes)
			{
				DebugConsole.LogError($"[LiveWorldSwap] Reassembled length mismatch for swap #{SwapId} w{WorldId}: got {totalLen}, expected {asm.TotalCompressedBytes}.");
				LiveWorldSwapService.ReportClientSwapOutcome(SwapId, WorldId, success: false, "compressed-length-mismatch");
				return;
			}

			byte[] full = new byte[totalLen];
			int offset = 0;
			for (int i = 0; i < asm.Chunks.Length; i++)
			{
				byte[] c = asm.Chunks[i]!;
				Buffer.BlockCopy(c, 0, full, offset, c.Length);
				offset += c.Length;
			}

			uint actualAdler = SingleWorldSaveSplicer.ComputeAdler32(full);
			if (actualAdler != asm.Adler32)
			{
				DebugConsole.LogError($"[LiveWorldSwap] Checksum mismatch for swap #{SwapId} w{WorldId}: got 0x{actualAdler:X8}, expected 0x{asm.Adler32:X8}.");
				LiveWorldSwapService.ReportClientSwapOutcome(SwapId, WorldId, success: false, "checksum-mismatch");
				return;
			}

			try
			{
				var payload = LiveWorldSwapPayload.FromCompressedBytes(full);
				LiveWorldSwapService.EnqueueClientLiveSwap(payload);
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[LiveWorldSwap] Failed to decode swap #{SwapId} w{WorldId}: {ex}");
				LiveWorldSwapService.ReportClientSwapOutcome(SwapId, WorldId, success: false, $"decode-failed:{ex.Message}");
			}
		}

		private static void PruneStale(double now)
		{
			if (PendingBySwapId.Count == 0)
				return;
			List<int>? dead = null;
			foreach (var kv in PendingBySwapId)
			{
				if (now - kv.Value.LastTouched > StaleAssemblySeconds)
				{
					dead ??= new List<int>();
					dead.Add(kv.Key);
				}
			}
			if (dead != null)
			{
				for (int i = 0; i < dead.Count; i++)
					PendingBySwapId.Remove(dead[i]);
			}
		}
	}

	/// <summary>
	/// Client -> Host: acknowledges completion (or failure requiring solo zero-pause hot-join recovery)
	/// of a live in-place Home Planet rollback.
	/// </summary>
	public class SingleWorldSwapAckPacket : IPacket, IPriorityPacket
	{
		public int SwapId;
		public int WorldId;
		public bool Success;
		public string Error = string.Empty;
		private bool _valid = true;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(SwapId);
			writer.Write(WorldId);
			writer.Write(Success);
			writer.Write(Error ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			_valid = false;
			try
			{
				SwapId = reader.ReadInt32();
				WorldId = reader.ReadInt32();
				Success = reader.ReadBoolean();
				string err = reader.ReadString() ?? string.Empty;
				if (err.Length > 512)
					err = err.Substring(0, 512);
				Error = err;
				_valid = WorldId >= 0 && WorldId < 256;
			}
			catch (Exception ex)
			{
				Error = string.Empty;
				DebugConsole.LogWarning($"[LiveWorldSwap] Dropped malformed SingleWorldSwapAckPacket: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (!_valid || !MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			ulong peerId = NetStats.CurrentRxPeer;
			if (peerId == 0 || peerId == MultiplayerSession.HostUserID)
				return;
			LiveWorldSwapService.OnHostReceivedClientAck(peerId, SwapId, WorldId, Success, Error);
		}
	}
}
