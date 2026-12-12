using System;
using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.ServerMode;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>Host -> all clients: authoritative per-planet pause state, independent active seconds, and secondary world owners.</summary>
	public class WorldTimelineStatePacket : IPacket
	{
		public WorldTimelineSnapshot Snapshot = new WorldTimelineSnapshot();

		public void Serialize(BinaryWriter writer)
		{
			(Snapshot ?? new WorldTimelineSnapshot()).Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Snapshot = WorldTimelineSnapshot.Read(reader);
			}
			catch (Exception ex)
			{
				Snapshot = null;
				DebugConsole.LogWarning($"[WorldTimeline] Dropped malformed WorldTimelineStatePacket: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Snapshot == null || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			WorldTimelineState.Instance?.ApplyClientSnapshot(Snapshot);
		}
	}

	/// <summary>Client -> host: request per-planet pause/resume, pause/resume all mine, or claim/release secondary asteroid.</summary>
	public class WorldPauseRequestPacket : IPacket
	{
		public ulong SenderId;
		public WorldPauseOpKind Op;
		public int WorldId = -1;
		private bool _valid = true;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(SenderId);
			writer.Write((byte)Op);
			writer.Write(WorldId);
		}

		public void Deserialize(BinaryReader reader)
		{
			_valid = false;
			try
			{
				SenderId = reader.ReadUInt64();
				byte rawOp = reader.ReadByte();
				if (rawOp > (byte)WorldPauseOpKind.ToggleGlobalPause)
					return;
				Op = (WorldPauseOpKind)rawOp;
				WorldId = reader.ReadInt32();
				if (WorldId < -1 || WorldId >= 256)
					return;
				_valid = true;
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldTimeline] Dropped malformed WorldPauseRequestPacket: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (!_valid || !MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			WorldTimelineService.OnHostReceivedPauseRequest(this);
		}
	}

	/// <summary>Host -> one client: short localized status/feedback toast for per-planet pause/claim/rollback events.</summary>
	public class WorldTimelineNoticePacket : IPacket
	{
		public string Message = string.Empty;
		private bool _valid = true;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(Message ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			_valid = false;
			try
			{
				string msg = reader.ReadString() ?? string.Empty;
				if (msg.Length > 2048)
					msg = msg.Substring(0, 2048);
				Message = msg;
				_valid = true;
			}
			catch (Exception ex)
			{
				Message = string.Empty;
				DebugConsole.LogWarning($"[WorldTimeline] Dropped malformed WorldTimelineNoticePacket: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (!_valid || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			WorldTimelineService.ShowLocalToast(Message);
		}
	}

	/// <summary>Client -> host: fetch checkpoint list with per-world timeline metadata for the self-service rollback UI.</summary>
	public class CheckpointListRequestPacket : IPacket
	{
		public ulong SenderId;
		private bool _valid = true;

		public void Serialize(BinaryWriter writer) => writer.Write(SenderId);

		public void Deserialize(BinaryReader reader)
		{
			_valid = false;
			try
			{
				SenderId = reader.ReadUInt64();
				_valid = true;
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldRollback] Dropped malformed CheckpointListRequestPacket: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (!_valid || !MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			ulong peerId = NetStats.CurrentRxPeer != 0 ? NetStats.CurrentRxPeer : SenderId;
			if (peerId == 0 || peerId == MultiplayerSession.HostUserID)
				return;
			SingleWorldRollbackService.HandleCheckpointListRequest(peerId);
		}
	}

	/// <summary>Host -> one client: list of available checkpoints with per-world independent active cycle info.</summary>
	public class CheckpointListResponsePacket : IPacket
	{
		public List<CheckpointTimelineMeta> Checkpoints = new List<CheckpointTimelineMeta>();

		public void Serialize(BinaryWriter writer)
		{
			int count = Math.Min(Checkpoints?.Count ?? 0, CheckpointTimelineMeta.MaxWireCheckpoints);
			writer.Write(count);
			for (int i = 0; i < count; i++)
				Checkpoints[i].Write(writer);
		}

		public void Deserialize(BinaryReader reader)
		{
			Checkpoints = new List<CheckpointTimelineMeta>();
			try
			{
				int count = reader.ReadInt32();
				if (count < 0 || count > CheckpointTimelineMeta.MaxWireCheckpoints)
					return;
				for (int i = 0; i < count; i++)
					Checkpoints.Add(CheckpointTimelineMeta.Read(reader));
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldRollback] Dropped malformed CheckpointListResponsePacket: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			QuickCheckpointScreen.OnClientCheckpointListReceived(Checkpoints);
		}
	}

	/// <summary>Client -> host: request single-world rollback of one owned planet to a specific checkpoint file.</summary>
	public class SingleWorldRollbackRequestPacket : IPacket
	{
		public ulong SenderId;
		public int WorldId = -1;
		public string CheckpointFileName = string.Empty;
		private bool _valid = true;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(SenderId);
			writer.Write(WorldId);
			writer.Write(CheckpointFileName ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			_valid = false;
			try
			{
				SenderId = reader.ReadUInt64();
				WorldId = reader.ReadInt32();
				string fn = reader.ReadString() ?? string.Empty;
				if (WorldId < 0 || WorldId >= 256 || fn.Length == 0 || fn.Length > 260)
					return;
				CheckpointFileName = fn;
				_valid = true;
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldRollback] Dropped malformed SingleWorldRollbackRequestPacket: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (!_valid || !MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			SingleWorldRollbackService.HandleClientRollbackRequest(this);
		}
	}

	/// <summary>Host -> one client: outcome of a single-world rollback request (error/conflict details if rejected).</summary>
	public class SingleWorldRollbackResultPacket : IPacket
	{
		public bool Accepted;
		public int WorldId = -1;
		public string Message = string.Empty;
		private bool _valid = true;

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(Accepted);
			writer.Write(WorldId);
			writer.Write(Message ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			_valid = false;
			try
			{
				Accepted = reader.ReadBoolean();
				WorldId = reader.ReadInt32();
				string msg = reader.ReadString() ?? string.Empty;
				if (msg.Length > 2048)
					msg = msg.Substring(0, 2048);
				Message = msg;
				_valid = true;
			}
			catch (Exception ex)
			{
				Message = string.Empty;
				DebugConsole.LogWarning($"[WorldRollback] Dropped malformed SingleWorldRollbackResultPacket: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (!_valid || MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
				return;
			QuickCheckpointScreen.OnClientRollbackResult(Accepted, WorldId, Message);
		}
	}
}
