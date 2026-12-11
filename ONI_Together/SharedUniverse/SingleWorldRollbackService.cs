using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using HarmonyLib;
using Klei;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.ServerMode;
using Shared.ServerMode;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Host-side single-planet independent rollback orchestrator:
	/// snapshots live state L (T1), validates ownership &amp; cross-world duplicant/rocket invariants against
	/// historical checkpoint H (T0), splices ONLY World X via <see cref="SingleWorldSaveSplicer"/> + Klei's
	/// own <see cref="Deserializer"/>/<see cref="Serializer"/> (with <see cref="IsSplicingSave"/> isolating
	/// scene-dependent [OnSerializing]/[OnDeserialized] callbacks), injects <c>PendingTimeShiftSeconds = T1 - T0</c>
	/// for World X, and triggers the battle-tested <see cref="QuickCheckpointService"/> cluster reload.
	/// </summary>
	internal static class SingleWorldRollbackService
	{
		private const string SplicedFilePrefix = "cp_splice_";

		/// <summary>
		/// True ONLY during the ~5ms off-scene KSerialization splice on Host: skips Klei scene-dependent
		/// [OnSerializing]/[OnSerialized]/[OnDeserialized] hooks on detached deserialized save objects.
		/// </summary>
		internal static volatile bool IsSplicingSave;

		public static CheckpointTimelineMeta BuildTimelineMetaForCurrentState(QuickCheckpointMeta cp)
		{
			double globalTime = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var meta = new CheckpointTimelineMeta
			{
				FileName = cp.FileName,
				Kind = cp.Kind,
				FileSizeBytes = cp.FileSizeBytes,
				TimestampLocalTicks = cp.TimestampLocal.Ticks,
				GlobalTimeSeconds = globalTime,
				GlobalCycle = cp.Cycle,
				GlobalCyclePercent = cp.CyclePercent,
			};

			var cm = ClusterManager.Instance;
			var timeline = WorldTimelineState.Instance;
			if (cm?.WorldContainers != null)
			{
				for (int i = 0; i < cm.WorldContainers.Count; i++)
				{
					var w = cm.WorldContainers[i];
					if (w == null || w.IsModuleInterior)
						continue;
					string ownerKey = PerPlayerOwnership.OwnerOfWorld(w.id) ?? string.Empty;
					string ownerName = ownerKey.Length > 0 ? PerPlayerOwnership.NameOf(ownerKey) : string.Empty;
					double activeSec = globalTime;
					bool paused = false;
					if (timeline != null && timeline.Model.TryGetEntry(w.id, out var entry) && entry != null)
					{
						activeSec = entry.ActiveSeconds;
						paused = entry.IsPaused;
					}
					meta.Worlds.Add(new CheckpointWorldEntry
					{
						WorldId = w.id,
						WorldName = PodMailState.WorldName(w.id),
						OwnerKey = ownerKey,
						OwnerName = ownerName,
						ActiveSeconds = activeSec,
						ActiveCycle = WorldTimelineModel.CycleNumber(activeSec),
						ActiveCyclePercent = WorldTimelineModel.CyclePercent(activeSec),
						IsPaused = paused,
					});
				}
			}
			return meta;
		}

		public static List<CheckpointTimelineMeta> ListCheckpointsWithTimeline()
		{
			var raw = QuickCheckpointService.ListCheckpoints();
			var list = new List<CheckpointTimelineMeta>(raw.Count);
			for (int i = 0; i < raw.Count; i++)
			{
				var cp = raw[i];
				if (CheckpointTimelineMeta.TryLoadSidecar(cp.FullPath, out var sidecar) && sidecar != null)
				{
					sidecar.FileName = cp.FileName;
					sidecar.FileSizeBytes = cp.FileSizeBytes;
					list.Add(sidecar);
				}
				else
				{
					list.Add(new CheckpointTimelineMeta
					{
						FileName = cp.FileName,
						Kind = cp.Kind,
						FileSizeBytes = cp.FileSizeBytes,
						TimestampLocalTicks = cp.TimestampLocal.Ticks,
						GlobalTimeSeconds = Math.Max(0, cp.Cycle - 1) * 600.0 + cp.CyclePercent * 6.0,
						GlobalCycle = cp.Cycle,
						GlobalCyclePercent = cp.CyclePercent,
					});
				}
			}
			return list;
		}

		public static void HandleCheckpointListRequest(ulong requesterConnId)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;
			var list = ListCheckpointsWithTimeline();
			PacketSender.SendToPlayer(requesterConnId, new CheckpointListResponsePacket { Checkpoints = list });
		}

		public static void HandleClientRollbackRequest(SingleWorldRollbackRequestPacket packet)
		{
			if (!MultiplayerSession.IsHostInSession || packet == null)
				return;

			PlayerIdentityService.TryGetPlayerKey(packet.SenderId, out string key);
			string requesterName = Utils.GetPlayerDisplayName(packet.SenderId);
			bool isHost = packet.SenderId == MultiplayerSession.HostUserID;

			string targetFile = packet.CheckpointFileName ?? string.Empty;
			if (targetFile.Equals("latest", StringComparison.OrdinalIgnoreCase)
				|| int.TryParse(targetFile, NumberStyles.None, CultureInfo.InvariantCulture, out _))
			{
				var list = QuickCheckpointService.ListCheckpoints();
				if (list.Count > 0)
				{
					int idx = targetFile.Equals("latest", StringComparison.OrdinalIgnoreCase)
						? 0
						: int.Parse(targetFile, CultureInfo.InvariantCulture);
					if (idx >= 0 && idx < list.Count)
						targetFile = list[idx].FileName;
				}
			}

			bool ok = TryRollbackSingleWorld(packet.WorldId, targetFile, key, requesterName, isHost, out string message);
			PacketSender.SendToPlayer(packet.SenderId, new SingleWorldRollbackResultPacket
			{
				Accepted = ok,
				WorldId = packet.WorldId,
				Message = message,
			});
		}

		public static bool TryRollbackSingleWorld(
			int worldId,
			string checkpointFileName,
			string requesterKey,
			string requesterName,
			bool isHost,
			out string message)
		{
			message = string.Empty;
			if (!MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession || !Utils.IsInGame())
			{
				message = "仅在联机对局主机上可执行单星回档。";
				return false;
			}
			if (QuickCheckpointService.IsReloading || GameServerHardSync.IsHardSyncInProgress)
			{
				message = "当前正在执行读档或硬同步，请稍候。";
				return false;
			}

			int resolvedWorld = PerPlayerOwnership.HomeWorldOf(worldId);
			var cm = ClusterManager.Instance;
			var world = cm != null ? cm.GetWorld(resolvedWorld) : null;
			if (world == null || world.IsModuleInterior)
			{
				message = $"无效的目标星球 w{worldId}。";
				return false;
			}

			string owner = PerPlayerOwnership.OwnerOfWorld(resolvedWorld);
			if (!WorldTimelineModel.CanRollbackWorld(requesterKey, owner, isHost))
			{
				message = "只能独立回档自己所属的星球（房主可回档任意星球）。";
				return false;
			}

			string cpDir = QuickCheckpointService.GetCheckpointDir();
			if (string.IsNullOrEmpty(cpDir))
			{
				message = "存档检查点目录不可用。";
				return false;
			}

			string safeName = Path.GetFileName(checkpointFileName ?? string.Empty);
			string histPath = Path.Combine(cpDir, safeName);
			if (string.IsNullOrEmpty(safeName) || !File.Exists(histPath))
			{
				message = $"未找到目标检查点文件：{safeName}";
				return false;
			}

			// 1. Save live PreReload snapshot L (T1) right now so every other player's planet stays at exact live T1!
			double liveGlobalTime = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
			var liveBackup = QuickCheckpointService.SaveCheckpoint(QuickCheckpointKind.PreReload, silent: true, protectedPath: histPath);
			if (liveBackup == null || !File.Exists(liveBackup.FullPath))
			{
				message = "保存当前实时快照失败，单星回档已中止（未改动任何数据）。";
				return false;
			}

			double histGlobalTime = liveGlobalTime;
			if (CheckpointTimelineMeta.TryLoadSidecar(histPath, out var histMeta) && histMeta != null)
				histGlobalTime = histMeta.GlobalTimeSeconds;
			else if (QuickCheckpointRules.TryParseFileName(safeName, out var parsedMeta) && parsedMeta != null)
				histGlobalTime = Math.Max(0, parsedMeta.Cycle - 1) * 600.0 + parsedMeta.CyclePercent * 6.0;

			double timeDeltaT1MinusT0 = Math.Max(0.0, liveGlobalTime - histGlobalTime);

			try
			{
				byte[] liveBytes = File.ReadAllBytes(liveBackup.FullPath);
				byte[] histBytes = File.ReadAllBytes(histPath);

				var rect = new WorldRect(
					resolvedWorld,
					world.WorldOffset.x,
					world.WorldOffset.y,
					world.WorldSize.x,
					world.WorldSize.y);

				int gridWidth = Grid.WidthInCells;
				var liveInteriorParents = SnapshotCurrentInteriorParents();

				var options = new SingleWorldSpliceOptions
				{
					TargetWorld = rect,
					LiveInteriorParentByWorld = liveInteriorParents,
					SplicePrefixSection = (liveDir, histDir, livePrefix, histPrefix) =>
						SplicePrefixWithKlei(liveDir, histDir, livePrefix, histPrefix, rect, gridWidth),
					SpliceGameSaveDataSection = (liveDir, histDir, liveGsd, histGsd) =>
						SpliceGameSaveDataWithKlei(liveDir, histDir, liveGsd, histGsd, rect, gridWidth),
					SpliceSaveGameComponent = (liveDir, histDir, compName, liveComp, histComp) =>
						SpliceSaveGameComponentWithKlei(liveDir, histDir, compName, liveComp, histComp, rect, gridWidth, timeDeltaT1MinusT0),
					GetExtraDirectoryBytes = CaptureCurrentKSerializationDirectory,
				};

				float t0 = Time.realtimeSinceStartup;
				SingleWorldSpliceResult spliceResult;
				IsSplicingSave = true;
				try
				{
					spliceResult = SingleWorldSaveSplicer.Splice(liveBytes, histBytes, options);
				}
				finally
				{
					IsSplicingSave = false;
				}
				float spliceMs = (Time.realtimeSinceStartup - t0) * 1000f;

				if (!spliceResult.Success)
				{
					message = $"单星回档被安全校验拦截：\n{spliceResult.Error}";
					DebugConsole.LogWarning($"[WorldRollback] Blocked w{resolvedWorld} rollback to {safeName}: {spliceResult.Error}");
					return false;
				}

				string splicedPath = Path.Combine(cpDir, $"{SplicedFilePrefix}w{resolvedWorld}_{System.DateTime.Now:yyyyMMdd_HHmmss}.sav");
				File.WriteAllBytes(splicedPath, spliceResult.OutputSaveBytes);

				string worldName = PodMailState.WorldName(resolvedWorld);
				string cpLabel = histMeta != null
					? histMeta.FormatForWorld(resolvedWorld, QuickCheckpointService.KindLabel(histMeta.Kind))
					: QuickCheckpointService.FormatLabel(histPath);

				DebugConsole.Log($"[WorldRollback] Spliced w{resolvedWorld} ('{worldName}') from {safeName} in {spliceMs:F0} ms " +
					$"(simCells={spliceResult.SplicedSimCells}, replacedEnts={spliceResult.ReplacedEntityCount}, keptOther={spliceResult.KeptOtherWorldEntityCount}, " +
					$"dedupIds={spliceResult.DeduplicatedInstanceIds}, timeShift=+{timeDeltaT1MinusT0:F1}s)");

				try
				{
					OxySyncChat.AddSystemMessage($"{requesterName} 发起单星独立回档：仅回档星球「{worldName}」至 {cpLabel}（其他星球进度完全保留）。");
				}
				catch { }

				string overlayLabel = $"单星回档「{worldName}」→ {cpLabel}（其他星球保留）";
				if (!QuickCheckpointService.ReloadSplicedCheckpoint(splicedPath, overlayLabel, out string reloadErr))
				{
					message = $"启动拼接存档重载失败：{reloadErr}";
					return false;
				}

				message = $"已开始独立回档星球「{worldName}」...";
				return true;
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[WorldRollback] Single-world splice failed for w{resolvedWorld}: {ex}");
				message = $"单星拼接异常：{ex.Message}";
				return false;
			}
		}

		private static Dictionary<int, int> SnapshotCurrentInteriorParents()
		{
			var map = new Dictionary<int, int>();
			var cm = ClusterManager.Instance;
			if (cm?.WorldContainers == null)
				return map;
			for (int i = 0; i < cm.WorldContainers.Count; i++)
			{
				var w = cm.WorldContainers[i];
				if (w != null && w.IsModuleInterior && w.ParentWorldId >= 0 && w.ParentWorldId != w.id)
					map[w.id] = w.ParentWorldId;
			}
			return map;
		}

		private static void LoadKSerializationDirectory(byte[] dirRawBytes)
		{
			if (dirRawBytes == null || dirRawBytes.Length == 0)
				return;
			KSerialization.Manager.DeserializeDirectory(new FastReader(dirRawBytes));
		}

		private static byte[] CaptureCurrentKSerializationDirectory()
		{
			using var ms = new MemoryStream(32768);
			using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
			KSerialization.Manager.SerializeDirectory(w);
			w.Flush();
			return ms.ToArray();
		}

		// ---- Typed Klei KSerialization Splicers (exact Serialize vs SerializeTypeless wire match!) ---------

		private static byte[] SplicePrefixWithKlei(
			byte[] liveDir, byte[] histDir, byte[] livePrefix, byte[] histPrefix, WorldRect rect, int gridWidth)
		{
			try
			{
				LoadKSerializationDirectory(liveDir);
				if (!TryReadPrefixObjects(livePrefix, out var liveRoot, out var liveSettings))
					return livePrefix;

				LoadKSerializationDirectory(histDir);
				if (!TryReadPrefixObjects(histPrefix, out var histRoot, out var histSettings))
				{
					LoadKSerializationDirectory(liveDir);
					return livePrefix;
				}
				LoadKSerializationDirectory(liveDir);

				// 1. Splice GridVisible (byte[W*H]), GridSpawnable (byte[W*H]), GridDamage (float[W*H] = 4B/cell).
				SpliceStreamedGridBytes(liveRoot.streamed, histRoot.streamed, "GridVisible", 1, rect, gridWidth);
				SpliceStreamedGridBytes(liveRoot.streamed, histRoot.streamed, "GridSpawnable", 1, rect, gridWidth);
				SpliceStreamedGridBytes(liveRoot.streamed, histRoot.streamed, "GridDamage", 4, rect, gridWidth);

				// 2. Ensure Game.Settings.nextUniqueID stays strictly above BOTH saves + headroom for any deduped IDs.
				liveSettings.nextUniqueID = Math.Max(liveSettings.nextUniqueID, histSettings.nextUniqueID) + 256;

				using var ms = new MemoryStream(livePrefix.Length + 256);
				using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
				w.WriteKleiString("world");
				Serializer.Serialize(liveRoot, w);
				Serializer.Serialize(liveSettings, w);
				w.Flush();
				return ms.ToArray();
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldRollback] Prefix splice fell back to live: {ex.Message}");
				LoadKSerializationDirectory(liveDir);
				return livePrefix;
			}
		}

		private static bool TryReadPrefixObjects(byte[] raw, out SaveFileRoot root, out Game.Settings settings)
		{
			root = null;
			settings = null;
			var reader = new FastReader(raw);
			string worldTag = reader.ReadKleiString();
			if (worldTag != "world")
				return false;
			root = new SaveFileRoot();
			Deserializer.Deserialize(root, reader);
			settings = new Game.Settings();
			Deserializer.Deserialize(settings, reader);
			return true;
		}

		private static void SpliceStreamedGridBytes(
			Dictionary<string, byte[]> liveStreamed,
			Dictionary<string, byte[]> histStreamed,
			string key,
			int strideBytes,
			WorldRect rect,
			int gridWidth)
		{
			if (liveStreamed == null || histStreamed == null)
				return;
			if (!liveStreamed.TryGetValue(key, out byte[] liveArr) || !histStreamed.TryGetValue(key, out byte[] histArr))
				return;
			if (liveArr == null || histArr == null || liveArr.Length != histArr.Length)
				return;

			int totalCells = liveArr.Length / strideBytes;
			int gridHeight = gridWidth > 0 ? totalCells / gridWidth : 0;
			int minX = Math.Max(0, rect.OffsetX);
			int maxX = Math.Min(gridWidth, rect.MaxXExclusive);
			int minY = Math.Max(0, rect.OffsetY);
			int maxY = Math.Min(gridHeight, rect.MaxYExclusive);
			int rowBytes = Math.Max(0, maxX - minX) * strideBytes;
			if (rowBytes <= 0 || maxY <= minY)
				return;

			byte[] copy = (byte[])liveArr.Clone();
			for (int y = minY; y < maxY; y++)
			{
				int byteOff = (y * gridWidth + minX) * strideBytes;
				if (byteOff >= 0 && byteOff + rowBytes <= copy.Length)
					Buffer.BlockCopy(histArr, byteOff, copy, byteOff, rowBytes);
			}
			liveStreamed[key] = copy;
		}

		private static byte[] SpliceGameSaveDataWithKlei(
			byte[] liveDir, byte[] histDir, byte[] liveBytes, byte[] histBytes, WorldRect rect, int gridWidth)
		{
			try
			{
				LoadKSerializationDirectory(liveDir);
				var liveReader = new FastReader(liveBytes);
				var liveData = new Game.GameSaveData();
				Deserializer.Deserialize(liveData, liveReader);

				LoadKSerializationDirectory(histDir);
				var histReader = new FastReader(histBytes);
				var histData = new Game.GameSaveData();
				Deserializer.Deserialize(histData, histReader);

				LoadKSerializationDirectory(liveDir);

				SpliceConduitFlowData(liveData.gasConduitFlow, histData.gasConduitFlow, rect, gridWidth);
				SpliceConduitFlowData(liveData.liquidConduitFlow, histData.liquidConduitFlow, rect, gridWidth);
				SpliceFallingWaterData(liveData.fallingWater, histData.fallingWater, rect);
				SpliceUnstableGroundData(liveData.unstableGround, histData.unstableGround, rect);

				using var ms = new MemoryStream(liveBytes.Length + 1024);
				using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
				Serializer.Serialize(liveData, w);
				w.Flush();
				return ms.ToArray();
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldRollback] GameSaveData splice fell back to live: {ex.Message}");
				LoadKSerializationDirectory(liveDir);
				return liveBytes;
			}
		}

		private static void SpliceConduitFlowData(ConduitFlow live, ConduitFlow hist, WorldRect rect, int gridWidth)
		{
			if (live == null || hist == null)
				return;
			var outIdx = new List<int>();
			var outContents = new List<ConduitFlow.SerializedContents>();

			if (live.serializedIdx != null && live.versionedSerializedContents != null)
			{
				int n = Math.Min(live.serializedIdx.Length, live.versionedSerializedContents.Length);
				for (int i = 0; i < n; i++)
				{
					if (!rect.ContainsCell(live.serializedIdx[i], gridWidth))
					{
						outIdx.Add(live.serializedIdx[i]);
						outContents.Add(live.versionedSerializedContents[i]);
					}
				}
			}
			if (hist.serializedIdx != null && hist.versionedSerializedContents != null)
			{
				int n = Math.Min(hist.serializedIdx.Length, hist.versionedSerializedContents.Length);
				for (int i = 0; i < n; i++)
				{
					if (rect.ContainsCell(hist.serializedIdx[i], gridWidth))
					{
						outIdx.Add(hist.serializedIdx[i]);
						outContents.Add(hist.versionedSerializedContents[i]);
					}
				}
			}

			if (outIdx.Count == 0)
			{
				live.serializedIdx = null;
				live.versionedSerializedContents = null;
			}
			else
			{
				live.serializedIdx = outIdx.ToArray();
				live.versionedSerializedContents = outContents.ToArray();
			}
		}

		private static void SpliceFallingWaterData(FallingWater live, FallingWater hist, WorldRect rect)
		{
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null) || live.physics == null || live.serializedParticleProperties == null)
				return;
			var outPhys = new List<FallingWater.ParticlePhysics>();
			var outProps = new List<FallingWater.SerializedParticleProperties>();

			int ln = Math.Min(live.physics.Count, live.serializedParticleProperties.Count);
			for (int i = 0; i < ln; i++)
			{
				var pos = live.physics[i].position;
				if (!rect.ContainsPosition(pos.x, pos.y))
				{
					outPhys.Add(live.physics[i]);
					outProps.Add(live.serializedParticleProperties[i]);
				}
			}
			if (hist.physics != null && hist.serializedParticleProperties != null)
			{
				int hn = Math.Min(hist.physics.Count, hist.serializedParticleProperties.Count);
				for (int i = 0; i < hn; i++)
				{
					var pos = hist.physics[i].position;
					if (rect.ContainsPosition(pos.x, pos.y))
					{
						outPhys.Add(hist.physics[i]);
						outProps.Add(hist.serializedParticleProperties[i]);
					}
				}
			}
			live.physics = outPhys;
			live.serializedParticleProperties = outProps;
		}

		private static void SpliceUnstableGroundData(UnstableGroundManager live, UnstableGroundManager hist, WorldRect rect)
		{
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null) || live.serializedInfo == null)
				return;
			var merged = new List<UnstableGroundManager.SerializedInfo>();
			for (int i = 0; i < live.serializedInfo.Count; i++)
			{
				var pos = live.serializedInfo[i].position;
				if (!rect.ContainsPosition(pos.x, pos.y))
					merged.Add(live.serializedInfo[i]);
			}
			if (hist.serializedInfo != null)
			{
				for (int i = 0; i < hist.serializedInfo.Count; i++)
				{
					var pos = hist.serializedInfo[i].position;
					if (rect.ContainsPosition(pos.x, pos.y))
						merged.Add(hist.serializedInfo[i]);
				}
			}
			live.serializedInfo = merged;
		}

		private static byte[] SpliceSaveGameComponentWithKlei(
			byte[] liveDir,
			byte[] histDir,
			string compName,
			byte[] liveBytes,
			byte[] histBytes,
			WorldRect rect,
			int gridWidth,
			double timeDeltaT1MinusT0)
		{
			try
			{
				if (compName == "SolidConduitSerializer")
				{
					return SingleWorldSaveSplicer.SpliceSolidConduitSerializerBlob(liveBytes, histBytes, rect, gridWidth);
				}

				if (compName == "EntombedItemManager" && liveBytes != null && histBytes != null)
				{
					return SpliceEntombedItems(liveDir, histDir, liveBytes, histBytes, rect, gridWidth);
				}

				if (compName == "WorldGenSpawner" && liveBytes != null && histBytes != null)
				{
					return SpliceWorldGenSpawner(liveDir, histDir, liveBytes, histBytes, rect);
				}

				if (compName == typeof(WorldTimelineState).FullName && liveBytes != null)
				{
					return SpliceWorldTimelineStateBlob(liveDir, histDir, liveBytes, histBytes, rect.WorldId, timeDeltaT1MinusT0);
				}

				if (compName == typeof(WorldImmigrationState).FullName && liveBytes != null && histBytes != null)
				{
					return SpliceWorldImmigrationStateBlob(liveDir, histDir, liveBytes, histBytes, rect.WorldId);
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[WorldRollback] SaveGame component '{compName}' splice fell back to live: {ex.Message}");
				LoadKSerializationDirectory(liveDir);
			}
			return liveBytes;
		}

		private static byte[] SpliceEntombedItems(byte[] liveDir, byte[] histDir, byte[] liveBytes, byte[] histBytes, WorldRect rect, int gridWidth)
		{
			LoadKSerializationDirectory(liveDir);
			var live = DeserializeTypelessBlob<EntombedItemManager>(liveBytes);
			LoadKSerializationDirectory(histDir);
			var hist = DeserializeTypelessBlob<EntombedItemManager>(histBytes);
			LoadKSerializationDirectory(liveDir);
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null))
				return liveBytes;

			var cells = new List<int>();
			var elems = new List<int>();
			var masses = new List<float>();
			var temps = new List<float>();
			var disIdx = new List<byte>();
			var disCnt = new List<int>();
			var disHash = new List<int>();

			void CopyFrom(EntombedItemManager src, bool wantInside)
			{
				int n = src.cells?.Count ?? 0;
				for (int i = 0; i < n; i++)
				{
					bool inside = rect.ContainsCell(src.cells[i], gridWidth);
					if (inside != wantInside)
						continue;
					cells.Add(src.cells[i]);
					elems.Add(src.elementIds[i]);
					masses.Add(src.masses[i]);
					temps.Add(src.temperatures[i]);
					disIdx.Add(src.diseaseIndices[i]);
					disCnt.Add(src.diseaseCounts[i]);
					if (src.diseaseHash != null && i < src.diseaseHash.Count)
						disHash.Add(src.diseaseHash[i]);
				}
			}

			CopyFrom(live, wantInside: false);
			CopyFrom(hist, wantInside: true);

			live.cells = cells;
			live.elementIds = elems;
			live.masses = masses;
			live.temperatures = temps;
			live.diseaseIndices = disIdx;
			live.diseaseCounts = disCnt;
			live.diseaseHash = disHash;
			return SerializeTypelessBlob(live);
		}

		private static byte[] SpliceWorldGenSpawner(byte[] liveDir, byte[] histDir, byte[] liveBytes, byte[] histBytes, WorldRect rect)
		{
			LoadKSerializationDirectory(liveDir);
			var live = DeserializeTypelessBlob<WorldGenSpawner>(liveBytes);
			LoadKSerializationDirectory(histDir);
			var hist = DeserializeTypelessBlob<WorldGenSpawner>(histBytes);
			LoadKSerializationDirectory(liveDir);
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null))
				return liveBytes;

			var merged = new List<TemplateClasses.Prefab>();
			if (live.spawnInfos != null)
			{
				for (int i = 0; i < live.spawnInfos.Length; i++)
				{
					var p = live.spawnInfos[i];
					if (p == null || !rect.ContainsTile(p.location_x, p.location_y))
						merged.Add(p);
				}
			}
			if (hist.spawnInfos != null)
			{
				for (int i = 0; i < hist.spawnInfos.Length; i++)
				{
					var p = hist.spawnInfos[i];
					if (p != null && rect.ContainsTile(p.location_x, p.location_y))
						merged.Add(p);
				}
			}
			live.spawnInfos = merged.ToArray();
			return SerializeTypelessBlob(live);
		}

		private static byte[] SpliceWorldTimelineStateBlob(byte[] liveDir, byte[] histDir, byte[] liveBytes, byte[] histBytes, int worldId, double pendingShiftSeconds)
		{
			LoadKSerializationDirectory(liveDir);
			var live = DeserializeTypelessBlob<WorldTimelineState>(liveBytes);
			if (ReferenceEquals(live, null))
				return liveBytes;

			var liveModel = new WorldTimelineModel();
			liveModel.Restore(ReadTimelineData(live));
			double prevActive = liveModel.TryGetEntry(worldId, out var prevEntry) && prevEntry != null ? prevEntry.ActiveSeconds : -1.0;

			if (histBytes != null)
			{
				LoadKSerializationDirectory(histDir);
				var hist = DeserializeTypelessBlob<WorldTimelineState>(histBytes);
				LoadKSerializationDirectory(liveDir);
				if (!ReferenceEquals(hist, null))
				{
					var histModel = new WorldTimelineModel();
					histModel.Restore(ReadTimelineData(hist));
					if (histModel.TryGetEntry(worldId, out var histEntry) && histEntry != null)
					{
						var target = liveModel.GetOrCreate(worldId, histEntry.ActiveSeconds);
						target.ActiveSeconds = histEntry.ActiveSeconds;
						target.TotalPausedSeconds = histEntry.TotalPausedSeconds;
						target.PauseReason = WorldPauseReason.Player;
						target.PausedSinceGlobalTime = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
						target.PendingTimeShiftSeconds = Math.Max(0.0, pendingShiftSeconds);
						DebugConsole.Log($"[WorldRollback] Timeline spliced for w{worldId}: active {prevActive:F1}s -> {target.ActiveSeconds:F1}s, paused=Player, pendingShift=+{target.PendingTimeShiftSeconds:F1}s.");
					}
				}
			}
			else
			{
				var target = liveModel.GetOrCreate(worldId);
				target.PauseReason = WorldPauseReason.Player;
				target.PausedSinceGlobalTime = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0.0;
				target.PendingTimeShiftSeconds = Math.Max(0.0, pendingShiftSeconds);
			}

			WriteTimelineData(live, liveModel.Capture());
			return SerializeTypelessBlob(live);
		}

		private static byte[] SpliceWorldImmigrationStateBlob(byte[] liveDir, byte[] histDir, byte[] liveBytes, byte[] histBytes, int worldId)
		{
			LoadKSerializationDirectory(liveDir);
			var live = DeserializeTypelessBlob<WorldImmigrationState>(liveBytes);
			LoadKSerializationDirectory(histDir);
			var hist = DeserializeTypelessBlob<WorldImmigrationState>(histBytes);
			LoadKSerializationDirectory(liveDir);
			if (ReferenceEquals(live, null) || ReferenceEquals(hist, null))
				return liveBytes;

			var liveIds = live.worldIds;
			var histIds = hist.worldIds;
			if (liveIds != null && histIds != null)
			{
				int hIdx = histIds.IndexOf(worldId);
				int lIdx = liveIds.IndexOf(worldId);
				if (hIdx >= 0 && lIdx >= 0 && hIdx < hist.timeRemaining.Count && lIdx < live.timeRemaining.Count)
				{
					live.timeRemaining[lIdx] = hist.timeRemaining[hIdx];
					if (hIdx < hist.spawnIdx.Count && lIdx < live.spawnIdx.Count)
						live.spawnIdx[lIdx] = hist.spawnIdx[hIdx];
				}
			}
			return SerializeTypelessBlob(live);
		}

		private static WorldTimelineSaveData ReadTimelineData(WorldTimelineState comp) => new WorldTimelineSaveData
		{
			Version = comp.dataVersion,
			WorldIds = comp.worldIds,
			PauseReasons = comp.pauseReasons,
			ActiveSeconds = comp.activeSeconds,
			TotalPausedSeconds = comp.totalPausedSeconds,
			PausedSinceGlobalTimes = comp.pausedSinceGlobalTimes,
			PendingTimeShiftSeconds = comp.pendingTimeShiftSeconds,
			SecondaryWorldIds = comp.secondaryWorldIds,
			SecondaryOwnerKeys = comp.secondaryOwnerKeys,
		};

		private static void WriteTimelineData(WorldTimelineState comp, WorldTimelineSaveData data)
		{
			comp.dataVersion = data.Version;
			comp.worldIds = data.WorldIds;
			comp.pauseReasons = data.PauseReasons;
			comp.activeSeconds = data.ActiveSeconds;
			comp.totalPausedSeconds = data.TotalPausedSeconds;
			comp.pausedSinceGlobalTimes = data.PausedSinceGlobalTimes;
			comp.pendingTimeShiftSeconds = data.PendingTimeShiftSeconds;
			comp.secondaryWorldIds = data.SecondaryWorldIds;
			comp.secondaryOwnerKeys = data.SecondaryOwnerKeys;
		}

		private static T DeserializeTypelessBlob<T>(byte[] raw) where T : class
		{
			var instance = (T)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(T));
			var reader = new FastReader(raw);
			Deserializer.DeserializeTypeless(typeof(T), instance, reader);
			return instance;
		}

		private static byte[] SerializeTypelessBlob(object instance)
		{
			using var ms = new MemoryStream(512);
			using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
			Serializer.SerializeTypeless(instance, w);
			w.Flush();
			return ms.ToArray();
		}
	}

	/// <summary>
	/// Skips Klei scene-dependent [OnSerializing]/[OnSerialized]/[OnDeserialized] callbacks ONLY during the
	/// ~5ms off-scene single-world .sav splice on Host so detached deserialized save structs round-trip cleanly.
	/// All targets are non-generic concrete methods (100% Moono .NET 10 safe).
	/// </summary>
	internal static class SingleWorldSpliceCallbackGuards
	{
		private static bool SkipDuringSplice() => !SingleWorldRollbackService.IsSplicingSave;

		[HarmonyPatch(typeof(ConduitFlow), "OnSerializing")]
		internal static class ConduitFlow_OnSerializing_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(ConduitFlow), "OnSerialized")]
		internal static class ConduitFlow_OnSerialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(ConduitFlow), "OnDeserialized")]
		internal static class ConduitFlow_OnDeserialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(FallingWater), "OnSerializing")]
		internal static class FallingWater_OnSerializing_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(FallingWater), "OnSerialized")]
		internal static class FallingWater_OnSerialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(BubbleManager), "OnDeserialized")]
		internal static class BubbleManager_OnDeserialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(UnstableGroundManager), "OnSerializing")]
		internal static class UnstableGround_OnSerializing_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(UnstableGroundManager), "OnSerialized")]
		internal static class UnstableGround_OnSerialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(UnstableGroundManager), "OnDeserialized")]
		internal static class UnstableGround_OnDeserialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(EntombedItemManager), "OnSerializing")]
		internal static class EntombedItem_OnSerializing_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(EntombedItemManager), "OnSerialized")]
		internal static class EntombedItem_OnSerialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(EntombedItemManager), "OnDeserialized")]
		internal static class EntombedItem_OnDeserialized_Guard { private static bool Prefix() => SkipDuringSplice(); }

		[HarmonyPatch(typeof(WorldGenSpawner), "OnSerializing")]
		internal static class WorldGenSpawner_OnSerializing_Guard { private static bool Prefix() => SkipDuringSplice(); }
	}
}
