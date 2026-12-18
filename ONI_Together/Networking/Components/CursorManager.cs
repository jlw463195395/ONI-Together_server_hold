using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.Core;
using ONI_Together.Networking.States;
using Shared.Profiling;
using Shared.Time;
using System.Collections.Generic;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
	public class CursorManager : MonoBehaviour
	{
		public static CursorManager Instance { get; private set; }

		public static float SendInterval = 1f / 30f;

		private float timeSinceLastSend = 0f;
		private readonly PlayerAreaVisualizer localAreaVisualizer = new PlayerAreaVisualizer();
		private bool localAreaVisible;

		public Color color;

		public CursorState cursorState = CursorState.NONE;

		private bool _hasLastSentCursor;
		private double _lastCursorPacketSentAt;
		/// <summary>CellOrder.Ack.Received at the last cursor packet: newer cell packets mean an acknowledgement to send.</summary>
		private long _lastAckMark = -1;
		private Vector3 _lastSentCursorPos;
		private int _lastViewMinX, _lastViewMinY, _lastViewMaxX, _lastViewMaxY;

		/// <summary>TestHarness (Slice 4b): the viewport this client last reported to the host (inclusive cells).</summary>
		internal string DescribeLastView() => $"{_lastViewMinX},{_lastViewMinY}..{_lastViewMaxX},{_lastViewMaxY} sent={_hasLastSentCursor}";
		private CursorState _lastCursorState;
		private string _lastBuildPrefabId;
		private Orientation _lastBuildOrientation;
		private bool _lastBuildAllowed;
		private bool _lastDragging;
		private Vector3 _lastAreaDownPos;
		private bool _lastBrushPreview;
		private byte _lastBrushRadius;
		private bool _lastHasUtilityPath;
		private ulong _lastUtilityPathHash;

		private void Awake()
		{
			using var _ = Profiler.Scope();

			if (Instance != null)
			{
				Destroy(this);
				return;
			}

			Instance = this;
			DontDestroyOnLoad(gameObject);
		}

		private void Start()
		{
			using var _ = Profiler.Scope();

			AssignColor();
		}

		public void ResetColor()
		{
			using var _ = Profiler.Scope();

			color = Color.white;
		}

		public void AssignColor()
		{
			using var _ = Profiler.Scope();

			bool useRandom = Configuration.GetClientProperty<bool>("UseRandomPlayerColor");
			if (useRandom)
			{
				color = UnityEngine.Random.ColorHSV(0f, 1f, 0.6f, 1f, 0.8f, 1f);
				DebugConsole.Log("[CursorManager] Setting cursor color to random color " + color.ToString());
			}
			else
			{
				Color32 set_color = Configuration.Instance.CursorColor;
				color = set_color;
				DebugConsole.Log("[CursorManager] Setting cursor color from config to " + set_color.ToString() + " | " + color.ToString());
			}
		}

		private bool warnedNoPlayerController;

		private void Update()
		{
			using var _ = Profiler.Scope();

			if (!Utils.IsInGame())
				return;

			// Both paths below dereference PlayerController.Instance, which stays null on a
			// client whose world load failed. Report it once instead of throwing every frame.
			if (PlayerController.Instance == null)
			{
				if (!warnedNoPlayerController)
				{
					warnedNoPlayerController = true;
					DebugConsole.LogWarning("[CursorManager] No PlayerController - the world did not finish loading. Cursor sync is off.");
				}
				return;
			}

			warnedNoPlayerController = false;

			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.LocalUserID.IsValid() || MultiplayerSession.IsDedicatedServer)
			{
				if (localAreaVisible)
				{
					localAreaVisualizer.DestroyArea();
					localAreaVisible = false;
				}
				return;
			}

			UpdateLocalAreaVisualizer();

			// Phase 1.7: keep the remainder. Clearing the timer sent every other frame whenever a frame was just under
			// the 33 ms interval (31 fps: 15.5 Hz viewport reports, which the host's cell interest follows).
			var sendTimer = new Shared.Sync.RemainderTimer { Elapsed = timeSinceLastSend };
			bool due = sendTimer.Tick(Time.unscaledDeltaTime, SendInterval);
			timeSinceLastSend = sendTimer.Elapsed;
			if (due)
				SendCursorPosition();
		}
		private void SendCursorPosition()
		{
			using var _ = Profiler.Scope();

			Vector3 cursorWorldPos = GetCursorWorldPosition();

			// We do not want to lock cursor sending to a threshold as this updates the cursor position relative to the clients viewport

			// Calculate Viewport (clamped to active world and 16-bit wire bounds so BiggerCameraZoomOut
			// can never wrap short coordinates or spill into neighboring asteroids).
			int minX = 0, minY = 0, maxX = 0, maxY = 0;
			// Slice 4 (188, 2026-12-19): the game's own visible area (GridVisibleArea: Game.MainCamera, the camera's own z),
			// the cells it renders. Camera.main with z 0 gave a headless OniMoono client a one-column rect away from its
			// camera, so the host streamed that client's viewport tier (cells, pipes, thermal) for the wrong cells.
			bool haveView = false;
			int x1 = 0, y1 = 0, x2 = 0, y2 = 0;
			if (Game.MainCamera != null && Grid.WidthInCells > 0 && Grid.HeightInCells > 0)
			{
				var area = GridVisibleArea.GetVisibleArea();
				if (area.Max.x > area.Min.x && area.Max.y > area.Min.y)
				{
					x1 = area.Min.x; y1 = area.Min.y;
					x2 = area.Max.x - 1; y2 = area.Max.y - 1; // GridArea's max is exclusive, the wire's inclusive
					haveView = true;
				}
			}
			if (!haveView && Camera.main != null && Grid.WidthInCells > 0 && Grid.HeightInCells > 0)
			{
				Camera cam = Camera.main;
				Vector3 bl = cam.ViewportToWorldPoint(new Vector3(0, 0, 0));
				Vector3 tr = cam.ViewportToWorldPoint(new Vector3(1, 1, 0));
				Grid.PosToXY(bl, out x1, out y1);
				Grid.PosToXY(tr, out x2, out y2);
				haveView = true;
			}
			if (haveView)
			{
				int boundMinX = 0, boundMinY = 0;
				int boundMaxX = Mathf.Min(Grid.WidthInCells - 1, short.MaxValue);
				int boundMaxY = Mathf.Min(Grid.HeightInCells - 1, short.MaxValue);

				var activeWorld = ClusterManager.Instance?.activeWorld;
				if (activeWorld != null)
				{
					boundMinX = Mathf.Clamp(activeWorld.WorldOffset.x, 0, boundMaxX);
					boundMinY = Mathf.Clamp(activeWorld.WorldOffset.y, 0, boundMaxY);
					boundMaxX = Mathf.Clamp(activeWorld.WorldOffset.x + activeWorld.WorldSize.x - 1, boundMinX, boundMaxX);
					boundMaxY = Mathf.Clamp(activeWorld.WorldOffset.y + activeWorld.WorldSize.y - 1, boundMinY, boundMaxY);
				}

				minX = Mathf.Clamp(x1, boundMinX, boundMaxX);
				minY = Mathf.Clamp(y1, boundMinY, boundMaxY);
				maxX = Mathf.Clamp(x2, minX, boundMaxX);
				maxY = Mathf.Clamp(y2, minY, boundMaxY);
			}

			var interfaceTool = PlayerController.Instance.ActiveTool;
            
			// Building visualizer
            string buildToolPrefabId = string.Empty;
            Orientation buildingOrientation = Orientation.Neutral;
            bool allowedToPlaceBuilding = true;

            // Utility path visualizer
            bool hasUtilityPath = false;
            uint[] utilityPathData = null;
            
			if (interfaceTool is BuildTool buildTool)
			{
				if (buildTool.def != null)
				{
					buildToolPrefabId = buildTool.def.PrefabID;
					buildingOrientation = buildTool.buildingOrientation;
					allowedToPlaceBuilding = buildTool.def.IsValidPlaceLocation(buildTool.visualizer, cursorWorldPos, buildingOrientation, out var _) || buildTool.def.IsValidReplaceLocation(cursorWorldPos, buildingOrientation, buildTool.def.ReplacementLayer, buildTool.def.ObjectLayer);
				}
			}
			else if (interfaceTool is BaseUtilityBuildTool utilityBuildTool)
			{
				if (utilityBuildTool.def != null)
				{
					buildToolPrefabId = utilityBuildTool.def.PrefabID;
					allowedToPlaceBuilding = utilityBuildTool.CheckValidPathPiece(Grid.PosToCell(cursorWorldPos));

					utilityPathData = BuildingUtils.EncodeUtilityPath(utilityBuildTool.path);
					if (utilityPathData != null && utilityPathData.Length > 0)
						hasUtilityPath = true;
				}
			}

			GetAreaVisualizerState(interfaceTool, out Vector3 areaDownPos, out bool dragging,
				out DragTool.Mode dragMode, out Vector2 lengthLimit,
				out bool hasBrushPreview, out byte brushRadius);

			ulong utilityPathHash = 0UL;
			if (hasUtilityPath && utilityPathData != null)
			{
				unchecked
				{
					utilityPathHash = 14695981039346656037UL ^ (ulong)utilityPathData.Length;
					for (int i = 0; i < utilityPathData.Length; i++)
						utilityPathHash = (utilityPathHash ^ utilityPathData[i]) * 1099511628211UL;
				}
			}

			// Skip redundant cursor packets when cursor, viewport, tool, and drag state are unchanged;
			// emit a 1 Hz keepalive so remote viewports stay fresh.
			double now = MonotonicClock.Seconds;
			bool changed = !_hasLastSentCursor
				|| (cursorWorldPos - _lastSentCursorPos).sqrMagnitude > 0.0004f
				|| minX != _lastViewMinX || minY != _lastViewMinY || maxX != _lastViewMaxX || maxY != _lastViewMaxY
				|| cursorState != _lastCursorState
				|| buildToolPrefabId != _lastBuildPrefabId
				|| buildingOrientation != _lastBuildOrientation
				|| allowedToPlaceBuilding != _lastBuildAllowed
				|| dragging != _lastDragging
				|| hasBrushPreview != _lastBrushPreview
				|| brushRadius != _lastBrushRadius
				|| hasUtilityPath != _lastHasUtilityPath
				|| (hasUtilityPath && utilityPathHash != _lastUtilityPathHash)
				|| (dragging && (areaDownPos - _lastAreaDownPos).sqrMagnitude > 0.0004f);
			// Protocol 39: the cursor carries the cell stream acknowledgement. With cell packets arriving it keeps the full
			// 30 Hz even while the mouse rests; the 1 Hz keepalive alone made the host wait ~0.9 s for acks and declare up to
			// 78 % of the packets lost at 3x (2026-12-18, owner's PC). A client without cell traffic still idles at 1 Hz.
			long ackMark = MultiplayerSession.IsClient ? ONI_Together.Networking.Synchronization.CellOrder.Ack.Received : 0;
			if (ackMark != _lastAckMark)
				changed = true;

			if (!changed && now - _lastCursorPacketSentAt < 1.0)
				return;
			_lastAckMark = ackMark;

			_hasLastSentCursor = true;
			_lastCursorPacketSentAt = now;
			_lastSentCursorPos = cursorWorldPos;
			_lastViewMinX = minX; _lastViewMinY = minY; _lastViewMaxX = maxX; _lastViewMaxY = maxY;
			_lastCursorState = cursorState;
			_lastBuildPrefabId = buildToolPrefabId;
			_lastBuildOrientation = buildingOrientation;
			_lastBuildAllowed = allowedToPlaceBuilding;
			_lastDragging = dragging;
			_lastAreaDownPos = areaDownPos;
			_lastBrushPreview = hasBrushPreview;
			_lastBrushRadius = brushRadius;
			_lastHasUtilityPath = hasUtilityPath;
			_lastUtilityPathHash = utilityPathHash;

			var packet = new PlayerCursorPacket
			{
				PlayerID = MultiplayerSession.LocalUserID,
				PlayerName = Utils.GetLocalPlayerName(),
				Position = cursorWorldPos,
				Color = color,
				CursorState = cursorState,
				ViewMinX = minX,
				ViewMinY = minY,
				ViewMaxX = maxX,
				ViewMaxY = maxY,
				
				BuildingPrefabId = buildToolPrefabId,
				BuildingOrientation = buildingOrientation,
				BuildingAllowed = allowedToPlaceBuilding,

				Dragging = dragging,
                AreaDownPos = areaDownPos,
				DragMode = dragMode,
				LengthLimit = lengthLimit,
				HasBrushPreview = hasBrushPreview,
				BrushRadius = brushRadius,

				HasUtilityPath = hasUtilityPath,
				UtilityPathData = utilityPathData
            };

			if (MultiplayerSession.IsHost)
			{
				PacketSender.SendToAllClients(packet, PacketSendMode.Unreliable);
			}
			else
			{
				// Protocol 39: the 30 Hz cursor carries the cell stream acknowledgement (host reliable latest).
				if (ONI_Together.Networking.Synchronization.CellOrder.Ack.TryGet(out ushort ackLatest, out ulong ackBits))
				{
					packet.HasCellAck = true;
					packet.CellAckLatest = ackLatest;
					packet.CellAckBits = ackBits;
					ONI_Together.Networking.Synchronization.CellOrder.AcksSent++;
				}
				PacketSender.SendToHost(packet, PacketSendMode.Unreliable);
			}
		}

		private void UpdateLocalAreaVisualizer()
		{
			InterfaceTool interfaceTool = PlayerController.Instance.ActiveTool;
			Vector3 cursorWorldPos = GetCursorWorldPosition();

			GetAreaVisualizerState(interfaceTool, out Vector3 areaDownPos, out bool dragging,
				out DragTool.Mode dragMode, out Vector2 lengthLimit,
				out bool hasBrushPreview, out byte brushRadius);

			localAreaVisualizer.UpdateArea(color, areaDownPos, cursorWorldPos, dragging,
				dragMode, lengthLimit, hasBrushPreview, brushRadius);
			localAreaVisible = dragging || hasBrushPreview;
		}

		private static void GetAreaVisualizerState(InterfaceTool interfaceTool,
			out Vector3 areaDownPos, out bool dragging, out DragTool.Mode dragMode,
			out Vector2 lengthLimit, out bool hasBrushPreview, out byte brushRadius)
		{
			areaDownPos = Vector3.zero;
			dragging = false;
			dragMode = DragTool.Mode.Box;
			lengthLimit = Vector2.zero;
			hasBrushPreview = false;
			brushRadius = 0;

			if (interfaceTool is BrushTool brushTool)
			{
				hasBrushPreview = true;
				dragMode = DragTool.Mode.Brush;
				brushRadius = (byte)Mathf.Clamp(brushTool.brushRadius, 1, byte.MaxValue);
				return;
			}

			if (interfaceTool is not DragTool dragTool || interfaceTool is BuildTool || interfaceTool is BaseUtilityBuildTool)
				return;

			dragging = dragTool.Dragging;
			dragMode = dragTool.GetMode();
			if (!dragging)
				return;

			areaDownPos = dragTool.downPos;

			// Regular DragTools in brush mode still need their complete drag
			// extent and size text. Radius-only previews are for BrushTool.
			if (dragMode == DragTool.Mode.Brush)
				dragMode = DragTool.Mode.Box;

			if (Input.GetKey((KeyCode)Global.GetInputManager().GetDefaultController().GetInputForAction(Action.DragStraight)))
				dragMode = DragTool.Mode.Line;

			if (dragTool is DisconnectTool)
			{
				dragMode = DragTool.Mode.Line;
				lengthLimit = new Vector2(2, 2);
			}
		}

		public void SendCursorPositionNow()
		{
			if (!Utils.IsInGame() || !MultiplayerSession.InActiveSession || !MultiplayerSession.LocalUserID.IsValid() || MultiplayerSession.IsDedicatedServer)
				return;

			SendCursorPosition();
			timeSinceLastSend = 0f;
		}

		

		private Vector3 GetCursorWorldPosition()
		{
			using var _ = Profiler.Scope();

			var camera = GameScreenManager.Instance.GetCamera(GameScreenManager.UIRenderTarget.ScreenSpaceCamera);
			if (camera == null) return Vector3.zero;

			var canvas = GameScreenManager.Instance.ssCameraCanvas?.GetComponent<Canvas>();
			var planeZ = canvas != null && canvas.renderMode == RenderMode.ScreenSpaceCamera ? canvas.planeDistance : 10f; // default fallback

			Vector3 screenPos = Input.mousePosition;
			screenPos.z = planeZ; // match the UI plane

			return camera.ScreenToWorldPoint(screenPos);
		}

	}
}
