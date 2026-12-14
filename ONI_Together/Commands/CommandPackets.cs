using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.ServerMode;
using Shared.Commands;
using Shared.ServerMode;
using Shared.Time;

namespace ONI_Together.Commands
{
	/// <summary>Client -> host: one player command (<see cref="CommandEnvelope"/>).</summary>
	public class PlayerCommandPacket : IPacket
	{
		private static readonly DiagnosticLogRateLimiter<ulong> MalformedLogLimiter = new DiagnosticLogRateLimiter<ulong>(64);

		public CommandEnvelope Envelope = new CommandEnvelope();

		public void Serialize(BinaryWriter writer)
		{
			(Envelope ?? new CommandEnvelope()).Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Envelope = CommandEnvelope.Read(reader);
			}
			catch (System.Exception ex)
			{
				Envelope = null;
				ulong peerId = NetStats.CurrentRxPeer;
				if (MalformedLogLimiter.ShouldEmit(peerId, MonotonicClock.Seconds, 5.0, out int suppressed))
				{
					string actor = DedicatedDiagnostics.FormatActor(peerId);
					DebugConsole.LogWarning($"[Commands] Rejected actor={actor} cmd=<malformed> reason=malformed detail='{DedicatedHealthFormatter.SanitizeInline(ex.Message, 120)}'{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}");
				}
			}
		}

		public void OnDispatched()
		{
			if (Envelope == null || !MultiplayerSession.IsHost)
				return;
			CommandHost.OnCommand(Envelope);
		}
	}

	/// <summary>Host -> the issuing client: the result of one of its commands (<see cref="CommandResult"/>).</summary>
	public class PlayerCommandResultPacket : IPacket
	{
		public CommandResult Result = new CommandResult();

		public void Serialize(BinaryWriter writer)
		{
			(Result ?? new CommandResult()).Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Result = CommandResult.Read(reader);
			}
			catch (System.Exception ex)
			{
				Result = null;
				DebugConsole.LogWarning($"[Commands] Dropped malformed command result: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Result == null || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			CommandClient.OnResult(Result);
		}
	}

	/// <summary>One entry of a command as the host applied it, with the host's resulting state of the cell.</summary>
	public sealed class AppliedEntry
	{
		public int Cell;
		public byte[] Data = System.Array.Empty<byte>();
		public byte[] State = System.Array.Empty<byte>();
		public byte[] Extra = System.Array.Empty<byte>();
		public int NetId;
	}

	/// <summary>
	/// Host -> every other client: another player's command as the host applied it. Receivers do not replay the tool;
	/// they bring each cell to the host's state (the same correction the issuing client applies to rejected cells).
	/// </summary>
	public class PlayerCommandAppliedPacket : IPacket
	{
		public const byte FormatVersion = 1;

		public ulong OriginId;
		public uint Sequence;
		public PlayerCommandKind Kind;
		public long ServerTick;
		public byte[] Header = System.Array.Empty<byte>();
		public List<AppliedEntry> Entries = new List<AppliedEntry>();
		private bool _wellFormed = true;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(FormatVersion);
			writer.Write(OriginId);
			writer.Write(Sequence);
			writer.Write((ushort)Kind);
			writer.Write(ServerTick);
			Blob.Write(writer, Header, CellCommandPayload.MaxBlobBytes);
			int count = System.Math.Min(Entries.Count, CellCommandPayload.MaxEntries);
			writer.Write(count);
			for (int i = 0; i < count; i++)
			{
				var e = Entries[i];
				writer.Write(e.Cell);
				Blob.Write(writer, e.Data, CellCommandPayload.MaxBlobBytes);
				Blob.Write(writer, e.State, CommandResult.MaxStateBytes);
				Blob.Write(writer, e.Extra, CommandResult.MaxStateBytes);
				writer.Write(e.NetId);
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				byte version = reader.ReadByte();
				if (version != FormatVersion)
					throw new InvalidDataException($"applied command format {version}, expected {FormatVersion}");
				OriginId = reader.ReadUInt64();
				Sequence = reader.ReadUInt32();
				Kind = (PlayerCommandKind)reader.ReadUInt16();
				ServerTick = reader.ReadInt64();
				Header = Blob.Read(reader, CellCommandPayload.MaxBlobBytes);
				int count = reader.ReadInt32();
				if (count < 0 || count > CellCommandPayload.MaxEntries)
					throw new InvalidDataException($"applied command lists {count} cells");
				Entries = new List<AppliedEntry>(count);
				for (int i = 0; i < count; i++)
				{
					Entries.Add(new AppliedEntry
					{
						Cell = reader.ReadInt32(),
						Data = Blob.Read(reader, CellCommandPayload.MaxBlobBytes),
						State = Blob.Read(reader, CommandResult.MaxStateBytes),
						Extra = Blob.Read(reader, CommandResult.MaxStateBytes),
						NetId = reader.ReadInt32(),
					});
				}
			}
			catch (System.Exception ex)
			{
				_wellFormed = false;
				DebugConsole.LogWarning($"[Commands] Dropped malformed applied command: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (!_wellFormed || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			CommandClient.OnApplied(this);
		}
	}

	/// <summary>Host -> client (when it reported Ready, and whenever the host setting changes): use the command pipeline or the legacy packets.</summary>
	public class PlayerCommandModePacket : IPacket, IAllowedWithoutWorldPacket
	{
		/// <summary>Bumped when the command payloads change in a way older builds of this pipeline cannot read.</summary>
		public const ushort PipelineRevision = 1;

		public bool Enabled;

		/// <summary>True when sent because the client (re)entered the game: its sequences restart in a new session.</summary>
		public bool NewSession;

		public ushort Revision = PipelineRevision;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(Enabled);
			writer.Write(NewSession);
			writer.Write(Revision);
		}

		public void Deserialize(BinaryReader reader)
		{
			Enabled = reader.ReadBoolean();
			NewSession = reader.ReadBoolean();
			Revision = reader.ReadUInt16();
		}

		public void OnDispatched()
		{
			if (MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			CommandClient.OnMode(Enabled && Revision == PipelineRevision, NewSession);
		}
	}
}
