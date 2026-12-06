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

        public void Serialize(BinaryWriter writer)
		{
		    using var _ = Profiler.Scope();

		    writer.Write(PlayerID);
		    writer.Write(PlayerName);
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

		    writer.Write(flags);

		    uint viewMin = ((uint)(ushort)ViewMinX << 16) | (ushort)ViewMinY;
		    uint viewMax = ((uint)(ushort)ViewMaxX << 16) | (ushort)ViewMaxY;

		    writer.Write(viewMin);
		    writer.Write(viewMax);

		    writer.Write(BuildingPrefabId);

		    if (Dragging)
		    {
		        writer.Write(AreaDownPos);
		        writer.Write(LengthLimit);
		    }

		    if (HasBrushPreview)
		        writer.Write(BrushRadius);

		    if (HasUtilityPath)
		    {
		        writer.Write(UtilityPathData.Length);
		        for (int i = 0; i < UtilityPathData.Length; i++)
		            writer.Write(UtilityPathData[i]);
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
		        UtilityPathData = new uint[count];
		        for (int i = 0; i < count; i++)
		            UtilityPathData[i] = reader.ReadUInt32();
		    }
		    else
		        UtilityPathData = null;
		}
		private static readonly HashSet<ulong> RelayExcludedScratch = new HashSet<ulong>(2);

        public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (PlayerID == MultiplayerSession.LocalUserID)
				return;

			if (MultiplayerSession.TryGetCursorObject(PlayerID, out PlayerCursor cursor))
			{
				cursor.SetPlayerName(PlayerName);
				cursor.SetState(CursorState);
				cursor.SetColor(Color);
				cursor.SetVisibility(true);
				if (cursor.InterpCoroutine != null)
					cursor.StopCoroutine(cursor.InterpCoroutine);
				cursor.InterpCoroutine = cursor.StartCoroutine(InterpolateCursorPosition(cursor, cursor.transform, Position));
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
				if (MultiplayerSession.ConnectedPlayers.Count > 1)
				{
					RelayExcludedScratch.Clear();
					RelayExcludedScratch.Add(MultiplayerSession.HostUserID);
					RelayExcludedScratch.Add(PlayerID);
					PacketSender.SendToAllExcluding(this, RelayExcludedScratch, PacketSendMode.Unreliable);
				}
			}
		}

		private IEnumerator InterpolateCursorPosition(PlayerCursor cursor, Transform target, Vector3 targetPos)
		{
			using var _ = Profiler.Scope();

			Vector3 start = target.position;
			float duration = CursorManager.SendInterval;
			float elapsed = 0f;

			while (elapsed < duration)
			{
				elapsed += Time.unscaledDeltaTime;
				float t = elapsed / duration;
				target.position = Vector3.Lerp(start, targetPos, t);
				UpdateVisualizers(cursor, target.position);
				yield return null;
			}

			target.position = targetPos;
			UpdateVisualizers(cursor, target.position);
		}

		private void UpdateVisualizers(PlayerCursor cursor, Vector3 position)
		{
			cursor.buildingVisualiser.UpdateVisualizer(BuildingPrefabId, position, BuildingOrientation, Color, BuildingAllowed);
			cursor.areaVisualizer.UpdateArea(Color, AreaDownPos, position, Dragging, DragMode, LengthLimit, HasBrushPreview, BrushRadius);
			cursor.utilityVisualizer.UpdatePath(BuildingPrefabId, UtilityPathData, Color);

			// Dynamically adjust the player's chunk subscriptions based off their active viewport world
			if (MultiplayerSession.IsHost)
			{
				int currentWorld = ResolveViewportWorldId(PlayerID, cursor);
				if (currentWorld >= 0 && currentWorld != cursor.InterestGroup)
				{
					cursor.InterestGroup = currentWorld;
					UpdateChunkSubscriptions(PlayerID, cursor, currentWorld);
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

		private void UpdateChunkSubscriptions(ulong playerId, PlayerCursor cursor, int worldId)
		{
			int minX = cursor.ViewMinX;
			int minY = cursor.ViewMinY;
			int maxX = cursor.ViewMaxX;
			int maxY = cursor.ViewMaxY;

			// Defensively clamp viewport rectangle to the active world's bounds so zoom-out mods
			// never subscribe thousands of out-of-world chunks or produce inverted rects.
			var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
			if (world != null)
			{
				int wMinX = world.WorldOffset.x;
				int wMinY = world.WorldOffset.y;
				int wMaxX = wMinX + world.WorldSize.x - 1;
				int wMaxY = wMinY + world.WorldSize.y - 1;
				minX = Mathf.Clamp(minX, wMinX, wMaxX);
				minY = Mathf.Clamp(minY, wMinY, wMaxY);
				maxX = Mathf.Clamp(maxX, wMinX, wMaxX);
				maxY = Mathf.Clamp(maxY, wMinY, wMaxY);
			}
			else if (Grid.WidthInCells > 0 && Grid.HeightInCells > 0)
			{
				minX = Mathf.Clamp(minX, 0, Grid.WidthInCells - 1);
				minY = Mathf.Clamp(minY, 0, Grid.HeightInCells - 1);
				maxX = Mathf.Clamp(maxX, 0, Grid.WidthInCells - 1);
				maxY = Mathf.Clamp(maxY, 0, Grid.HeightInCells - 1);
			}

			var newChunks = cursor.NextSubscribedChunks;
			newChunks.Clear();
			// ViewMax is the camera's top-right cell itself (inclusive); the rect is exclusive, so +1 keeps its chunk
			// (the client's resync rule, OxySyncEntityPositionHandler.ShouldRequestPosition, uses the same rect).
			foreach (var g in WorldChunkHelper.GetChunkGroupIdsInRect(worldId, minX, minY, maxX + 1, maxY + 1))
				newChunks.Add(g);

			foreach (var g in newChunks)
				if (!cursor.SubscribedChunks.Contains(g))
				{
					InterestGroupManager.AddPlayerToGroup(playerId, g);
					OxySyncManager.SendFullStateToPlayerForGroup(playerId, g);
				}

			foreach (var g in cursor.SubscribedChunks)
				if (!newChunks.Contains(g))
					InterestGroupManager.RemovePlayerFromGroup(playerId, g);

			var prev = cursor.SubscribedChunks;
			cursor.SubscribedChunks = newChunks;
			cursor.NextSubscribedChunks = prev;
			prev.Clear();
		}

	}
}
