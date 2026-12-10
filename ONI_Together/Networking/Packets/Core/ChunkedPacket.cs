using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace ONI_Together.Networking.Packets.Core
{
	internal class ChunkedPacket : IPacket, IAllowedWithoutWorldPacket
	{
		private const int MaxTotalChunks = 4096;
		private const int MaxChunkBytes = 512 * 1024;
		private const long MaxReassembledBytes = 64L * 1024 * 1024;
		private const float StaleTimeoutSeconds = 15f;
		private const float EvictIntervalSeconds = 5f;

		public int SequenceId;
		public int ChunkIndex;
		public int TotalChunks;
		public byte[] ChunkData;

		private sealed class PendingAssembly
		{
			public byte[][] Chunks;
			public int ReceivedCount;
			public long AccumulatedBytes;
			public float LastTouched;
		}

		private static readonly Dictionary<(ulong Peer, int Seq), PendingAssembly> _pendingChunks = new Dictionary<(ulong, int), PendingAssembly>();
		private static readonly List<(ulong Peer, int Seq)> _evictScratch = new List<(ulong, int)>();
		private static float _nextEvictCheck;
		private static int _nextSequenceId = 0;

		public ChunkedPacket() { }

		public static void ForgetPlayer(ulong peer)
		{
			if (_pendingChunks.Count == 0) return;
			_evictScratch.Clear();
			foreach (var kv in _pendingChunks)
				if (kv.Key.Peer == peer)
					_evictScratch.Add(kv.Key);
			for (int i = 0; i < _evictScratch.Count; i++)
				_pendingChunks.Remove(_evictScratch[i]);
			_evictScratch.Clear();
		}

		public static void Clear()
		{
			_pendingChunks.Clear();
			_evictScratch.Clear();
			_nextEvictCheck = 0f;
		}

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(SequenceId);
			writer.Write(ChunkIndex);
			writer.Write(TotalChunks);
			var data = ChunkData ?? System.Array.Empty<byte>();
			writer.Write(data.Length);
			writer.Write(data);
		}

		public void Deserialize(BinaryReader reader)
		{
			SequenceId = reader.ReadInt32();
			ChunkIndex = reader.ReadInt32();
			TotalChunks = reader.ReadInt32();
			int len = reader.ReadInt32();
			if (len < 0 || len > MaxChunkBytes)
			{
				ChunkData = null;
				return;
			}
			var bytes = reader.ReadBytes(len);
			ChunkData = bytes.Length == len ? bytes : null;
		}

		public void OnDispatched()
		{
			if (TotalChunks <= 0 || TotalChunks > MaxTotalChunks || ChunkIndex < 0 || ChunkIndex >= TotalChunks || ChunkData == null)
				return;

			float now = Time.unscaledTime;
			if (now >= _nextEvictCheck && _pendingChunks.Count > 0)
			{
				_nextEvictCheck = now + EvictIntervalSeconds;
				_evictScratch.Clear();
				foreach (var kv in _pendingChunks)
					if (now - kv.Value.LastTouched > StaleTimeoutSeconds)
						_evictScratch.Add(kv.Key);
				for (int i = 0; i < _evictScratch.Count; i++)
					_pendingChunks.Remove(_evictScratch[i]);
				_evictScratch.Clear();
			}

			var key = (NetStats.CurrentRxPeer, SequenceId);
			if (!_pendingChunks.TryGetValue(key, out var entry) || entry.Chunks.Length != TotalChunks)
			{
				entry = new PendingAssembly
				{
					Chunks = new byte[TotalChunks][],
					ReceivedCount = 0,
					LastTouched = now,
				};
				_pendingChunks[key] = entry;
			}

			if (entry.Chunks[ChunkIndex] == null)
			{
				entry.ReceivedCount++;
				entry.AccumulatedBytes += ChunkData.Length;
			}
			else
			{
				entry.AccumulatedBytes += ChunkData.Length - entry.Chunks[ChunkIndex].Length;
			}
			if (entry.AccumulatedBytes > MaxReassembledBytes)
			{
				_pendingChunks.Remove(key);
				DebugConsole.LogWarning($"[ChunkedPacket] Dropping oversized chunked assembly ({entry.AccumulatedBytes} bytes > {MaxReassembledBytes}) from peer {key.CurrentRxPeer}");
				return;
			}
			entry.Chunks[ChunkIndex] = ChunkData;
			entry.LastTouched = now;

			if (entry.ReceivedCount < TotalChunks)
				return;

			_pendingChunks.Remove(key);

			long totalSize = 0;
			var chunks = entry.Chunks;
			for (int i = 0; i < chunks.Length; i++)
			{
				if (chunks[i] == null)
					return;
				totalSize += chunks[i].Length;
				if (totalSize > MaxReassembledBytes)
				{
					DebugConsole.LogWarning($"[ChunkedPacket] Dropping oversized reassembled packet ({totalSize} bytes > {MaxReassembledBytes}) from peer {key.CurrentRxPeer}");
					return;
				}
			}

			byte[] fullData = new byte[(int)totalSize];
			int offset = 0;
			for (int i = 0; i < chunks.Length; i++)
			{
				System.Array.Copy(chunks[i], 0, fullData, offset, chunks[i].Length);
				offset += chunks[i].Length;
			}

			PacketHandler.HandleIncoming(fullData);
		}

		public static int GetNextSequenceId()
		{
			return _nextSequenceId++;
		}
	}
}
