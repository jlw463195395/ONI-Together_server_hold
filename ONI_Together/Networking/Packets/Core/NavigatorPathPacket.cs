using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Patches.Navigation;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using Shared.Profiling;
using UnityEngine;
using CompressionLevel = System.IO.Compression.CompressionLevel;

namespace ONI_Together.Networking.Packets.Core
{
	public class NavigatorPathPacket : IPacket
	{
		private const int MaxCompressedBytes = 64 * 1024;
		private const int MaxDecompressedBytes = 256 * 1024;
		private const int MaxPathNodes = 16384;

		private sealed class ActiveNavCleanup
		{
			public int ReachedHandle = -1;
			public int FailedHandle = -1;
			public GameObject DummyTarget;
		}

		private static readonly Dictionary<Navigator, ActiveNavCleanup> _activeCleanups = new Dictionary<Navigator, ActiveNavCleanup>();

		public static void ResetOnLevelLoad()
		{
			_activeCleanups.Clear();
		}

		private static void CleanupActiveNavigation(Navigator navigator)
		{
			if (navigator == null)
				return;

			if (_activeCleanups.TryGetValue(navigator, out var active))
			{
				_activeCleanups.Remove(navigator);
				if (active.ReachedHandle >= 0)
					navigator.Unsubscribe(active.ReachedHandle);
				if (active.FailedHandle >= 0)
					navigator.Unsubscribe(active.FailedHandle);
				if (active.DummyTarget != null)
					Object.Destroy(active.DummyTarget);
				navigator.SetCanAdvance(false);
			}
		}

		public int NetId;

		public struct PathStep
		{
			public int Cell;
			public NavType NavType;
			public byte TransitionId;

			public void Serialize(BinaryWriter writer)
			{
				using var _ = Profiler.Scope();

				writer.Write(Cell);
				writer.Write((byte)NavType);
				writer.Write(TransitionId);
			}

			public static PathStep Deserialize(BinaryReader reader)
			{
				using var _ = Profiler.Scope();

				return new PathStep
				{
					Cell = reader.ReadInt32(),
					NavType = (NavType)reader.ReadByte(),
					TransitionId = reader.ReadByte()
				};
			}
		}

		public List<PathStep> Steps = new List<PathStep>();

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			using (var memStream = new MemoryStream())
			{
				using (var tempWriter = new BinaryWriter(memStream, System.Text.Encoding.Default, leaveOpen: true))
				{
					tempWriter.Write(NetId);
					tempWriter.Write(Steps.Count);
					foreach (var step in Steps)
						step.Serialize(tempWriter);
				}

				byte[] rawData = memStream.ToArray();

				using (var compressed = new MemoryStream())
				{
					using (var gzip = new GZipStream(compressed, CompressionLevel.Fastest, leaveOpen: true))
					{
						gzip.Write(rawData, 0, rawData.Length);
					}

					byte[] compressedBytes = compressed.ToArray();
					writer.Write(compressedBytes.Length);
					writer.Write(compressedBytes);
				}
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			int compressedLength = reader.ReadInt32();
			if (compressedLength < 0 || compressedLength > MaxCompressedBytes)
				throw new InvalidDataException($"[NavigatorPathPacket] Invalid compressed length: {compressedLength}");

			byte[] compressedBytes = reader.ReadBytes(compressedLength);
			if (compressedBytes.Length != compressedLength)
				throw new EndOfStreamException($"[NavigatorPathPacket] Truncated compressed payload: expected {compressedLength}, got {compressedBytes.Length}");

			using (var compressed = new MemoryStream(compressedBytes))
			using (var gzip = new GZipStream(compressed, CompressionMode.Decompress))
			using (var decompressed = new MemoryStream())
			{
				byte[] buffer = new byte[4096];
				int totalBytes = 0;
				int read;
				while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
				{
					totalBytes += read;
					if (totalBytes > MaxDecompressedBytes)
						throw new InvalidDataException($"[NavigatorPathPacket] Decompressed payload exceeds {MaxDecompressedBytes} bytes.");
					decompressed.Write(buffer, 0, read);
				}

				decompressed.Position = 0;

				using (var tempReader = new BinaryReader(decompressed))
				{
					NetId = tempReader.ReadInt32();
					int count = tempReader.ReadInt32();
					if (count < 0 || count > MaxPathNodes)
						throw new InvalidDataException($"[NavigatorPathPacket] Invalid path node count: {count}");

					Steps.Clear();
					for (int i = 0; i < count; i++)
						Steps.Add(PathStep.Deserialize(tempReader));
				}
			}
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
				return;

			if (!PassesPreliminaryChecks(out var entity, out var navigator))
				return;

			if (Steps.Count == 0)
				return;

			// Unsubscribe any previous navigation handlers & destroy stale dummy target before re-subscribing
			CleanupActiveNavigation(navigator);

			var newPath = new PathFinder.Path
			{
				nodes = new List<PathFinder.Path.Node>(Steps.Count)
			};

			foreach (var step in Steps)
			{
				newPath.nodes.Add(new PathFinder.Path.Node
				{
					cell = step.Cell,
					navType = step.NavType,
					transitionId = step.TransitionId
				});
			}

			navigator.path = newPath;

			// Final destination position
			int finalCell = Steps[Steps.Count - 1].Cell;
			Vector3 finalPos = Grid.CellToPosCBC(finalCell, Grid.SceneLayer.Move);

			// Create a dummy GameObject
			GameObject dummyTarget = new GameObject($"NetNav_Target_{NetId}");
			dummyTarget.transform.position = finalPos;
			dummyTarget.transform.SetParent(Game.Instance.transform, worldPositionStays: true);

			var targetBehaviour = dummyTarget.AddComponent<KMonoBehaviour>();

			var active = new ActiveNavCleanup { DummyTarget = dummyTarget };
			int capturedNetId = NetId;
			System.Action<object> onComplete = _ =>
			{
				CleanupActiveNavigation(navigator);
				DebugConsole.Log($"[NavigatorPathPacket] Cleaned up dummy target for NetId {capturedNetId}");
			};

			// Store handles so we always unsubscribe on completion or replacement (no lambda leak per packet)
			active.ReachedHandle = navigator.Subscribe((int)GameHashes.DestinationReached, onComplete);
			active.FailedHandle = navigator.Subscribe((int)GameHashes.NavigationFailed, onComplete);
			_activeCleanups[navigator] = active;

			// Trigger movement
			bool result = navigator.ClientGoTo(targetBehaviour, new CellOffset[] { CellOffset.none });

			if (!result)
			{
				DebugConsole.LogWarning($"[NavigatorPathPacket] ClientGoTo failed for {NetId}");
				CleanupActiveNavigation(navigator);
			}

			DebugConsole.Log($"[NavigatorPathPacket] Path with {Steps.Count} nodes applied to NetId {NetId}");
		}

		private bool PassesPreliminaryChecks(out Component entity, out Navigator navigator)
		{
			using var _ = Profiler.Scope();

			entity = null;
			navigator = null;

			if (!NetworkIdentityRegistry.TryGet(NetId, out var foundEntity))
			{
				DebugConsole.LogWarning($"[NavigatorPathPacket] Could not find entity with NetId {NetId}");
				return false;
			}

			if (!foundEntity)
				return false;

			entity = foundEntity;

			if (!entity.TryGetComponent(out navigator))
			{
				DebugConsole.LogWarning($"[NavigatorPathPacket] Entity {NetId} has no Navigator");
				return false;
			}

			if (!navigator)
				return false;

			if (Steps == null/* || Steps.Count < 2*/)
			{
				DebugConsole.LogWarning($"[NavigatorPathPacket] Received invalid path for {NetId}");
				return false;
			}

			return true;
		}

	}
}
