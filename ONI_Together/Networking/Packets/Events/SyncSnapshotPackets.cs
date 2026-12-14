using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.DebugTools.SyncSnapshot;
using ONI_Together.Networking.Packets.Architecture;

namespace ONI_Together.Networking.Packets.Events
{
	/// <summary>
	/// Host -> client step of a synchronized sync snapshot (<see cref="SyncSnapshotService"/>). Deliberately not a
	/// priority packet: it travels on the ordered world lane, so a client handles "prepare" only after every reliable
	/// packet the host sent before it. Wire format: session (int32), tag (string), op (byte), upload budget in bytes/s
	/// (int32), detail chunk count (int32) followed by that many packed chunk keys (int32), note (string).
	/// </summary>
	internal class SyncSnapshotControlPacket : IPacket
	{
		public const byte Prepare = 1, Capture = 2, Cancel = 3, Done = 4;
		private const int MaxChunks = 4096;

		public int Session;
		public string Tag = "";
		public byte Op;
		public int RateBytesPerSecond;
		public int[] DetailChunks = System.Array.Empty<int>();
		public string Note = "";
		public bool Invalid;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(Session);
			writer.Write(Tag ?? "");
			writer.Write(Op);
			writer.Write(RateBytesPerSecond);
			var chunks = DetailChunks ?? System.Array.Empty<int>();
			writer.Write(chunks.Length);
			foreach (int c in chunks) writer.Write(c);
			writer.Write(Note ?? "");
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Session = reader.ReadInt32();
				Tag = reader.ReadString();
				Op = reader.ReadByte();
				RateBytesPerSecond = reader.ReadInt32();
				int n = reader.ReadInt32();
				if (n < 0 || n > MaxChunks) { Invalid = true; return; } // never throw out of the receive path
				DetailChunks = new int[n];
				for (int i = 0; i < n; i++) DetailChunks[i] = reader.ReadInt32();
				Note = reader.ReadString();
			}
			catch (System.Exception ex) when (ex is EndOfStreamException || ex is IOException || ex is System.FormatException)
			{
				Invalid = true;
			}
		}

		public void OnDispatched()
		{
			if (MultiplayerSession.IsHost || Invalid) return;
			SyncSnapshotService.SafeCall("control", () => SyncSnapshotService.OnControl(this));
		}
	}

	/// <summary>
	/// Client -> host answer: ready (with a compact copy of the client's cell digests), captured, or failed.
	/// Wire format: session (int32), tag (string), op (byte), info (string), digest length (int32) + bytes.
	/// </summary>
	internal class SyncSnapshotReplyPacket : IPacket
	{
		public const byte Ready = 1, Captured = 2, Failed = 3;
		private const int MaxDigestBytes = 8 * 1024 * 1024;

		public int Session;
		public string Tag = "";
		public byte Op;
		public string Info = "";
		public byte[] Digest = System.Array.Empty<byte>();
		public bool Invalid;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(Session);
			writer.Write(Tag ?? "");
			writer.Write(Op);
			writer.Write(Info ?? "");
			var digest = Digest ?? System.Array.Empty<byte>();
			writer.Write(digest.Length);
			writer.Write(digest);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Session = reader.ReadInt32();
				Tag = reader.ReadString();
				Op = reader.ReadByte();
				Info = reader.ReadString();
				int n = reader.ReadInt32();
				if (n < 0 || n > MaxDigestBytes) { Invalid = true; return; }
				Digest = reader.ReadBytes(n);
				if (Digest.Length != n) Invalid = true;
			}
			catch (System.Exception ex) when (ex is EndOfStreamException || ex is IOException || ex is System.FormatException)
			{
				Invalid = true;
			}
		}

		public void OnDispatched()
		{
			if (!MultiplayerSession.IsHost || Invalid) return;
			ulong peer = NetStats.CurrentRxPeer;
			SyncSnapshotService.SafeCall("reply", () => SyncSnapshotService.OnReply(peer, this));
		}
	}

	/// <summary>
	/// Client -> host: one slice of the client's gzip-compressed dump, paced by the budget the host set.
	/// Wire format: session (int32), tag (string), index (int32), chunk count (int32), total bytes (int32), data length (int32) + bytes.
	/// </summary>
	internal class SyncSnapshotChunkPacket : IPacket
	{
		private const int MaxChunkBytes = 64 * 1024;

		public int Session;
		public string Tag = "";
		public int Index;
		public int Total;
		public int TotalBytes;
		public byte[] Data = System.Array.Empty<byte>();
		public bool Invalid;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(Session);
			writer.Write(Tag ?? "");
			writer.Write(Index);
			writer.Write(Total);
			writer.Write(TotalBytes);
			var data = Data ?? System.Array.Empty<byte>();
			writer.Write(data.Length);
			writer.Write(data);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Session = reader.ReadInt32();
				Tag = reader.ReadString();
				Index = reader.ReadInt32();
				Total = reader.ReadInt32();
				TotalBytes = reader.ReadInt32();
				int n = reader.ReadInt32();
				if (n < 0 || n > MaxChunkBytes) { Invalid = true; return; }
				Data = reader.ReadBytes(n);
				if (Data.Length != n) Invalid = true;
			}
			catch (System.Exception ex) when (ex is EndOfStreamException || ex is IOException || ex is System.FormatException)
			{
				Invalid = true;
			}
		}

		public void OnDispatched()
		{
			if (!MultiplayerSession.IsHost || Invalid) return;
			ulong peer = NetStats.CurrentRxPeer;
			SyncSnapshotService.SafeCall("chunk", () => SyncSnapshotService.OnChunk(peer, this));
		}
	}
}
