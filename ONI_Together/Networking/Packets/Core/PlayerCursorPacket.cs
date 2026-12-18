using ONI_Together.Misc;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.States;
using Steamworks;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using ONI_Together.Networking.OxySync;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Synchronization;
using Shared.Profiling;
using UnityEngine;
using YamlDotNet.Core;

namespace ONI_Together.Networking.Packets.Core
{
	public class PlayerCursorPacket : IPacket
	{
		private const int MaxUtilityPathPoints = 4096;

		public ulong PlayerID;
		public string PlayerName;
		public Vector3 Position;
		public Color Color;
		public CursorState CursorState;

		// Building visualizer
		public string BuildingPrefabId;
		public Orientation BuildingOrientation = Orientation.Neutral;
		public bool BuildingAllowed;

		// Build area display (The <number> x <numer> display area)
		public bool Dragging = false;
		public Vector3 AreaDownPos;
		public DragTool.Mode DragMode = DragTool.Mode.Box;
		public Vector2 LengthLimit = Vector2.zero;
		public bool HasBrushPreview;
		public byte BrushRadius;

        // Utility path visualizer
        public bool HasUtilityPath = false;
        public uint[] UtilityPathData;

        // Viewport for targeted sync
        public int ViewMinX, ViewMinY, ViewMaxX, ViewMaxY;

        // Protocol 39 (flag bit 15): the client's cell stream acknowledgement, newest Seq + 64-bit history
        // (CellAckState), for the host's reliable latest. Only client -> host; cleared before the host relays the cursor.
        public bool HasCellAck;
        public ushort CellAckLatest;
        public ulong CellAckBits;

        public void Serialize(BinaryWriter writer)
		{
		    using var _ = Profiler.Scope();

		    writer.Write(PlayerID);
		    writer.Write(PlayerName ?? string.Empty);
		    writer.Write(Position);
		    writer.Write(Color);

		    ushort flags = 0;
		    flags |= (ushort)((int)CursorState & 0x1F);
		    flags |= (ushort)(((int)BuildingOrientation & 0x7) << 5);
		    flags |= (ushort)(((int)DragMode & 0x7) << 8);

		    if (BuildingAllowed)
		        flags |= 1 << 11;

		    if (Dragging)
		        flags |= 1 << 12;

		    if (HasUtilityPath)
		        flags |= 1 << 13;

		    if (HasBrushPreview)
		        flags |= 1 << 14;

		    if (HasCellAck)
		        flags |= 1 << 15;

		    writer.Write(flags);

		    uint viewMin = ((uint)(ushort)ViewMinX << 16) | (ushort)ViewMinY;
		    uint viewMax = ((uint)(ushort)ViewMaxX << 16) | (ushort)ViewMaxY;

		    writer.Write(viewMin);
		    writer.Write(viewMax);

		    writer.Write(BuildingPrefabId ?? string.Empty);

		    if (Dragging)
		    {
		        writer.Write(AreaDownPos);
		        writer.Write(LengthLimit);
		    }

		    if (HasBrushPreview)
		        writer.Write(BrushRadius);

		    if (HasUtilityPath)
		    {
		        int pathLen = UtilityPathData != null ? UtilityPathData.Length : 0;
		        writer.Write(pathLen);
		        for (int i = 0; i < pathLen; i++)
		            writer.Write(UtilityPathData[i]);
		    }

		    if (HasCellAck)
		    {
		        writer.Write(CellAckLatest);
		        writer.Write(CellAckBits);
		    }
		}

		public void Deserialize(BinaryReader reader)
		{
		    using var _ = Profiler.Scope();

		    PlayerID = reader.ReadUInt64();
		    PlayerName = reader.ReadString();
		    Position = reader.ReadVector3();
		    Color = reader.ReadColor();

		    ushort flags = reader.ReadUInt16();
		    CursorState = (CursorState)(flags & 0x1F);
		    BuildingOrientation = (Orientation)((flags >> 5) & 0x7);
		    DragMode = (DragTool.Mode)((flags >> 8) & 0x7);
		    BuildingAllowed = (flags & (1 << 11)) != 0;
		    Dragging = (flags & (1 << 12)) != 0;
		    HasUtilityPath = (flags & (1 << 13)) != 0;
		    HasBrushPreview = (flags & (1 << 14)) != 0;
		    HasCellAck = (flags & (1 << 15)) != 0;

		    uint viewMin = reader.ReadUInt32();
		    uint viewMax = reader.ReadUInt32();

		    ViewMinX = (short)(viewMin >> 16);
		    ViewMinY = (short)(viewMin & 0xFFFF);

		    ViewMaxX = (short)(viewMax >> 16);
		    ViewMaxY = (short)(viewMax & 0xFFFF);

		    BuildingPrefabId = reader.ReadString();

		    if (Dragging)
		    {
		        AreaDownPos = reader.ReadVector3();
		        LengthLimit = reader.ReadVector2();
		    }

		    if (HasBrushPreview)
		        BrushRadius = reader.ReadByte();
		    else
		        BrushRadius = 0;

		    if (HasUtilityPath)
		    {
		        int count = reader.ReadInt32();
		        if (count < 0 || count > MaxUtilityPathPoints)
		            throw new InvalidDataException($"[PlayerCursorPacket] Invalid UtilityPathData count: {count}");
		        UtilityPathData = new uint[count];
		        for (int i = 0; i < count; i++)
		            UtilityPathData[i] = reader.ReadUInt32();
		    }
		    else
		        UtilityPathData = null;

		    if (HasCellAck)
		    {
		        CellAckLatest = reader.ReadUInt16();
		        CellAckBits = reader.ReadUInt64();
		    }
		}
		private static readonly HashSet<ulong> RelayExcludedScratch = new HashSet<ulong>(2);

        public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (PlayerID == MultiplayerSession.LocalUserID)
				return;

			// Ignore trailing cursor packets queued before OnPeerDisconnected removed this client;
			// otherwise we would recreate a zombie cursor and re-subscribe the dead peer to chunks.
			if (MultiplayerSession.IsHost && (!MultiplayerSession.ConnectedPlayers.TryGetValue(PlayerID, out var senderPlayer) || senderPlayer?.Connection == null))
				return;

			if (MultiplayerSession.TryGetCursorObject(PlayerID, out PlayerCursor cursor))
			{
				cursor.SetPlayerName(PlayerName);
				cursor.SetState(CursorState);
				cursor.SetColor(Color);
				cursor.SetVisibility(true);
				if (cursor.InterpCoroutine != null)
				{
					cursor.StopCoroutine(cursor.InterpCoroutine);
					cursor.InterpCoroutine = null;
				}
				var driver = cursor.GetComponent<CursorSmoothDriver>() ?? cursor.gameObject.AddComponent<CursorSmoothDriver>();
				driver.SetTarget(cursor, this);
			}
			else
			{
				if (Utils.IsInGame())
				{
					MultiplayerSession.CreateNewPlayerCursor(PlayerID, CursorState, Color); // Create a cursor if one doesn't exist.
				}
			}


			// Forward to others if host
			if (MultiplayerSession.IsHost)
			{
				// Protocol 39: the sender's cell stream acknowledgement (reliable latest); other clients never see it.
				if (HasCellAck)
				{
					CellDeltaSyncer.OnClientAck(PlayerID, CellAckLatest, CellAckBits);
					HasCellAck = false;
				}

				// Update Viewport in Syncer
				if (WorldStateSyncer.Instance != null)
				{
					WorldStateSyncer.Instance.UpdateClientView(PlayerID, ViewMinX, ViewMinY, ViewMaxX, ViewMaxY);
				}

				// Subscribe player to viewport chunk groups
				if (MultiplayerSession.TryGetCursorObject(PlayerID, out var chunkCursor))
				{
					chunkCursor.ViewMinX = ViewMinX;
					chunkCursor.ViewMinY = ViewMinY;
					chunkCursor.ViewMaxX = ViewMaxX;
					chunkCursor.ViewMaxY = ViewMaxY;

					int worldId = ResolveViewportWorldId(PlayerID, chunkCursor);
					if (worldId >= 0)
					{
						chunkCursor.InterestGroup = worldId;
						UpdateChunkSubscriptions(PlayerID, chunkCursor, worldId);
					}
				}

				// Forward cursor updates unreliably only to OTHER clients (never echo back to sender or send Reliable)
				if (MultiplayerSession.RemotePlayerCount > 1)
				{
					RelayExcludedScratch.Clear();
					RelayExcludedScratch.Add(MultiplayerSession.HostUserID);
					RelayExcludedScratch.Add(PlayerID);
					PacketSender.SendToAllExcluding(this, RelayExcludedScratch, PacketSendMode.Unreliable);
				}
			}
		}

		/// <summary>
		/// Drives per-frame smooth cursor interpolation without allocating/restarting a Coroutine
		/// on every incoming cursor packet (10-30 Hz per peer).
		/// </summary>
		private sealed class CursorSmoothDriver : MonoBehaviour
		{
			private PlayerCursor _cursor;
			private ulong _playerId;
			private Vector3 _startPos;
			private Vector3 _targetPos;
			private float _duration;
			private float _elapsed;
			private bool _active;

			private string _buildingPrefabId;
			private Orientation _buildingOrientation;
			private Color _color;
			private bool _buildingAllowed;
			private Vector3 _areaDownPos;
			private bool _dragging;
			private DragTool.Mode _dragMode;
			private Vector2 _lengthLimit;
			private bool _hasBrushPreview;
			private byte _brushRadius;
			private uint[] _utilityPathData;

			public void SetTarget(PlayerCursor cursor, PlayerCursorPacket packet)
			{
				_cursor = cursor;
				_playerId = packet.PlayerID;
				_startPos = cursor.transform.position;
				_targetPos = packet.Position;
				_duration = CursorManager.SendInterval;
				_elapsed = 0f;

				_buildingPrefabId = packet.BuildingPrefabId;
				_buildingOrientation = packet.BuildingOrientation;
				_color = packet.Color;
				_buildingAllowed = packet.BuildingAllowed;
				_areaDownPos = packet.AreaDownPos;
				_dragging = packet.Dragging;
				_dragMode = packet.DragMode;
				_lengthLimit = packet.LengthLimit;
				_hasBrushPreview = packet.HasBrushPreview;
				_brushRadius = packet.BrushRadius;
				_utilityPathData = packet.UtilityPathData;
				_active = true;
			}

			private void Update()
			{
				if (!_active || _cursor == null)
					return;

				using var _ = Profiler.Scope();

				_elapsed += Time.unscaledDeltaTime;
				if (_duration > 0f && _elapsed < _duration)
				{
					float t = _elapsed / _duration;
					_cursor.transform.position = Vector3.Lerp(_startPos, _targetPos, t);
				}
				else
				{
					_cursor.transform.position = _targetPos;
					_active = false;
				}

				ApplyVisualizers(_cursor, _cursor.transform.position);
			}

			private void ApplyVisualizers(PlayerCursor cursor, Vector3 position)
			{
				cursor.buildingVisualiser.UpdateVisualizer(_buildingPrefabId, position, _buildingOrientation, _color, _buildingAllowed);
				cursor.areaVisualizer.UpdateArea(_color, _areaDownPos, position, _dragging, _dragMode, _lengthLimit, _hasBrushPreview, _brushRadius);
				cursor.utilityVisualizer.UpdatePath(_buildingPrefabId, _utilityPathData, _color);

				// Dynamically adjust the player's chunk subscriptions based off their active viewport world
				if (MultiplayerSession.IsHost)
				{
					int currentWorld = ResolveViewportWorldId(_playerId, cursor);
					if (currentWorld >= 0 && currentWorld != cursor.InterestGroup)
					{
						cursor.InterestGroup = currentWorld;
						UpdateChunkSubscriptions(_playerId, cursor, currentWorld);
					}
				}
			}
		}

		private static int ResolveViewportWorldId(ulong playerId, PlayerCursor cursor)
		{
			// Always prefer the client's authoritative reported ClusterManager.activeWorldId first:
			// Mods such as BiggerCameraZoomOut relax CameraController.ConstrainToWorld so the viewport
			// center can spill into an adjacent asteroid in the global grid near edges or rocket interiors.
			if (WorldViewRegistry.IsReported(playerId))
			{
				int reportedWorld = WorldViewRegistry.GetActiveWorld(playerId);
				if (reportedWorld >= 0)
					return reportedWorld;
			}

			// Fallback before the client's first ClientViewPacket arrives: derive from viewport center.
			if (Grid.WorldIdx != null && cursor.ViewMaxX > cursor.ViewMinX && cursor.ViewMaxY > cursor.ViewMinY)
			{
				int cx = (cursor.ViewMinX + cursor.ViewMaxX) / 2;
				int cy = (cursor.ViewMinY + cursor.ViewMaxY) / 2;
				if (cx >= 0 && cx < Grid.WidthInCells && cy >= 0 && cy < Grid.HeightInCells)
				{
					int centerCell = Grid.XYToCell(cx, cy);
					if (Grid.IsValidCell(centerCell))
					{
						byte worldIdx = Grid.WorldIdx[centerCell];
						if (worldIdx != byte.MaxValue)
							return worldIdx;
					}
				}
			}

			int activeWorld = WorldViewRegistry.GetActiveWorld(playerId);
			if (activeWorld >= 0)
				return activeWorld;

			return cursor.GetMyWorldId();
		}

		internal static void ApplyInitialViewport(ulong playerId, int activeWorldId, bool hasViewport, int minX, int minY, int maxX, int maxY)
		{
			if (!MultiplayerSession.IsHost || playerId == 0 || playerId == MultiplayerSession.HostUserID)
				return;

			if (activeWorldId >= 0)
				WorldViewRegistry.SetActiveWorld(playerId, activeWorldId);

			if (!hasViewport || maxX <= minX || maxY <= minY)
				return;

			WorldStateSyncer.Instance?.UpdateClientView(playerId, minX, minY, maxX, maxY);

			int worldId = activeWorldId >= 0 ? activeWorldId : WorldViewRegistry.GetActiveWorld(playerId);
			if (worldId < 0)
				return;

			int wMinX = 0, wMinY = 0, wMaxX = Grid.WidthInCells - 1, wMaxY = Grid.HeightInCells - 1;
			var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
			if (world != null)
			{
				wMinX = world.WorldOffset.x;
				wMinY = world.WorldOffset.y;
				wMaxX = wMinX + world.WorldSize.x - 1;
				wMaxY = wMinY + world.WorldSize.y - 1;
			}
			if (wMaxX < wMinX || wMaxY < wMinY)
				return;

			OxySyncManager.UpdatePlayerChunkSubscriptions(
				playerId,
				worldId,
				Mathf.Clamp(minX, wMinX, wMaxX),
				Mathf.Clamp(minY, wMinY, wMaxY),
				Mathf.Clamp(maxX, wMinX, wMaxX),
				Mathf.Clamp(maxY, wMinY, wMaxY),
				wMinX,
				wMinY,
				wMaxX,
				wMaxY);
		}

		private static void UpdateChunkSubscriptions(ulong playerId, PlayerCursor cursor, int worldId)
		{
			int minX = cursor.ViewMinX;
			int minY = cursor.ViewMinY;
			int maxX = cursor.ViewMaxX;
			int maxY = cursor.ViewMaxY;

			// Defensively clamp viewport rectangle to the active world's bounds so zoom-out mods
			// never subscribe thousands of out-of-world chunks or produce inverted rects.
			int wMinX = 0, wMinY = 0, wMaxX = Grid.WidthInCells - 1, wMaxY = Grid.HeightInCells - 1;
			var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
			if (world != null)
			{
				wMinX = world.WorldOffset.x;
				wMinY = world.WorldOffset.y;
				wMaxX = wMinX + world.WorldSize.x - 1;
				wMaxY = wMinY + world.WorldSize.y - 1;
			}
			if (wMaxX < wMinX || wMaxY < wMinY)
				return;
			minX = Mathf.Clamp(minX, wMinX, wMaxX);
			minY = Mathf.Clamp(minY, wMinY, wMaxY);
			maxX = Mathf.Clamp(maxX, wMinX, wMaxX);
			maxY = Mathf.Clamp(maxY, wMinY, wMaxY);

			// perf/net M2: viewport + one chunk margin, 15 s retention, paced full state for new chunks only.
			// ViewMax is the camera's top-right cell itself (inclusive; the client's resync rule,
			// OxySyncEntityPositionHandler.ShouldRequestPosition, uses the same rect).
			OxySyncManager.UpdatePlayerChunkSubscriptions(playerId, worldId, minX, minY, maxX, maxY, wMinX, wMinY, wMaxX, wMaxY);
		}

	}
}
