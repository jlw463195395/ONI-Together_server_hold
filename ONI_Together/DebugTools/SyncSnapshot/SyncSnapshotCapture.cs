using System;
using System.Collections;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using Shared.Diagnostics;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.DebugTools.SyncSnapshot
{
	/// <summary>Per-world, per-chunk cell digests computed a slice of cells per call (same rows as "cells TAG").</summary>
	internal sealed class CellDigestBuilder
	{
		private const int CellsPerStep = 131072;
		private readonly Dictionary<long, CellChunkDigest> _digests = new Dictionary<long, CellChunkDigest>();
		private readonly CellPhase[] _phases = CellDigestDump.Phases();
		private readonly int _width = Grid.WidthInCells, _count = Grid.WidthInCells * Grid.HeightInCells;
		private int _next;
		public List<CellDigestEntry> Rows { get; private set; }

		/// <summary>Digests the next slice; true once every cell is done and <see cref="Rows"/> is set.</summary>
		public bool Step()
		{
			if (Rows != null) return true;
			int end = Math.Min(_count, _next + CellsPerStep);
			for (int cell = _next; cell < end; cell++)
			{
				int world = Grid.WorldIdx[cell];
				if (world == byte.MaxValue) continue;
				long key = ((long)world << 32) | (uint)EntityDigest.ChunkOf(cell, _width);
				_digests.TryGetValue(key, out var digest);
				int element = Grid.ElementIdx[cell];
				digest.Add(cell, element, element < _phases.Length ? _phases[element] : CellPhase.Vacuum, Grid.Mass[cell], Grid.Temperature[cell]);
				_digests[key] = digest;
			}
			_next = end;
			if (_next < _count) return false;
			int perRow = EntityDigest.ChunksPerRow(_width);
			Rows = _digests.Select(kv => CellDigestEntry.From((int)(kv.Key >> 32), (int)(kv.Key & 0xFFFFFFFF) % perRow, (int)(kv.Key & 0xFFFFFFFF) / perRow, kv.Value))
				.OrderBy(e => e.World).ThenBy(e => e.ChunkY).ThenBy(e => e.ChunkX).ToList();
			return true;
		}
	}

	/// <summary>
	/// Builds one peer's sync snapshot text (<see cref="SyncSnapshotFormat"/>) from the live game, one section per
	/// <see cref="Step"/> so no frame does all of it: header and objects (with their visible state), storages,
	/// duplicants, SyncVars, then cell digests and every cell of the requested detail chunks. Reads only.
	/// </summary>
	internal sealed class SyncSnapshotCapture
	{
		private const int MaxItemsPerStorage = 300;
		private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

		private readonly StringBuilder _sb = new StringBuilder(1 << 20);
		private readonly Dictionary<string, object> _header;
		private readonly List<CellDigestEntry> _cells;
		private readonly IList<int> _detail;
		private readonly System.Diagnostics.Stopwatch _watch = System.Diagnostics.Stopwatch.StartNew();
		private int _stage;
		public int Objects, States, Storages, Minions, SyncVars, DetailChunks, Failures;
		public string Text { get; private set; }

		/// <summary>Host: each client's subscribed interest groups by player id, written as G records.</summary>
		public readonly Dictionary<string, List<int>> Views = new Dictionary<string, List<int>>();

		public SyncSnapshotCapture(Dictionary<string, object> header, List<CellDigestEntry> cells, IList<int> detailChunks)
		{
			_header = header;
			_cells = cells ?? new List<CellDigestEntry>();
			_detail = detailChunks ?? Array.Empty<int>();
		}

		public string Stats => $"objects={Objects} states={States} storages={Storages} dupes={Minions} syncvars={SyncVars} chunks={_cells.Count} detail={DetailChunks} failures={Failures} ms={_watch.ElapsedMilliseconds}";

		public bool Step()
		{
			switch (_stage++)
			{
				case 0: WriteHeader(); WriteObjects(); return false;
				case 1: WriteStorages(); return false;
				case 2: WriteMinions(); return false;
				case 3: WriteSyncVars(); return false;
				case 4:
					foreach (var row in _cells) SyncSnapshotFormat.Cell(_sb, row);
					WriteDetailChunks();
					return false;
				default:
					SyncSnapshotFormat.Header(_sb, "captureMs", _watch.ElapsedMilliseconds);
					SyncSnapshotFormat.Header(_sb, "stats", Stats);
					Text = _sb.ToString();
					return true;
			}
		}

		private void Fail(string what, Exception ex)
		{
			if (++Failures <= 3) DebugConsole.LogWarning($"[SyncSnapshot] capture {what}: {ex.Message}");
		}

		private void WriteHeader()
		{
			_sb.Append(SyncSnapshotFormat.Magic).Append('\n');
			_header["cycle"] = GameClock.Instance != null ? GameClock.Instance.GetCycle() : 0;
			_header["time"] = GameClock.Instance != null ? Math.Round(GameClock.Instance.GetTime(), 2) : 0;
			_header["paused"] = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused ? 1 : 0;
			_header["frame"] = Time.frameCount;
			_header["grid"] = Grid.WidthInCells + "x" + Grid.HeightInCells;
			_header["registry"] = NetworkIdentityRegistry.Count;
			_header["protocol"] = ProtocolCompatibility.CurrentProtocolVersion;
			_header["activeWorld"] = ClusterManager.Instance != null ? ClusterManager.Instance.activeWorldId : -1;
			_header["utc"] = System.DateTime.UtcNow.ToString("o", Inv);
			if (MultiplayerSession.IsHost)
				_header["storageStepMarks"] = Networking.Synchronization.StorageReconciler.StepMarks;
			if (!string.IsNullOrEmpty(NetPerf.LastLine))
				_header["netPerf"] = NetPerf.LastLine.Replace('\t', ' ').Replace('\n', ' ');
			foreach (var kv in _header) SyncSnapshotFormat.Header(_sb, kv.Key, kv.Value);
			foreach (var view in Views)
				SyncSnapshotFormat.View(_sb, view.Key, view.Value.OrderBy(g => g));
		}

		private void WriteObjects()
		{
			var registry = new Dictionary<int, NetworkIdentity>();
			foreach (var identity in NetworkIdentityRegistry.AllIdentities)
				if (identity != null) registry[identity.NetId] = identity;
			foreach (var identity in UnityEngine.Object.FindObjectsByType<NetworkIdentity>(FindObjectsInactive.Include, FindObjectsSortMode.None))
			{
				if (identity == null || (identity.NetId == 0 && !identity.isSpawned)) continue;
				string objName = "NetId#" + identity.NetId.ToString(Inv);
				try
				{
					objName = identity.name;
					var record = EntityDump.Describe(identity, registry);
					if (record == null) continue;
					SyncSnapshotFormat.Entity(_sb, record);
					Objects++;
					if (record.Kind == "stored" || record.Kind == "carried") continue;
					var state = DescribeState(identity.gameObject, record);
					if (state.Fields.Count == 0) continue;
					SyncSnapshotFormat.State(_sb, state);
					States++;
				}
				catch (Exception ex) { Fail("object " + objName, ex); }
			}
		}

		internal static string Ref(GameObject go)
		{
			if (go == null) return "(none)";
			var id = go.GetExistingNetIdentity();
			return EntityDump.PrefabOf(go) + "#" + (id != null ? id.NetId : 0).ToString(Inv);
		}

		/// <summary>Visible state: only fields that differ from the common default are written (active, anim on, selectable).</summary>
		private static SnapshotState DescribeState(GameObject go, EntityRecord record)
		{
			var s = new SnapshotState { NetId = record.NetId, Instance = record.Instance, Prefab = record.Prefab };
			var f = s.Fields;
			if (!go.activeSelf) f["active"] = "0";
			if (go.TryGetComponent<KSelectable>(out var selectable) && !selectable.enabled) f["selectable"] = "0";
			bool rich = record.Kind != "item" && record.Kind != "dig";
			if (go.TryGetComponent<KBatchedAnimController>(out var kbac))
			{
				if (!kbac.enabled) f["animOff"] = "1";
				if (rich)
				{
					f["anim"] = kbac.CurrentAnim != null ? kbac.CurrentAnim.name : "(none)";
					f["mode"] = kbac.mode.ToString();
				}
			}
			if (!rich) return s;
			if (go.TryGetComponent<Operational>(out var op))
			{
				f["op"] = op.IsOperational ? "1" : "0";
				f["working"] = op.IsActive ? "1" : "0";
			}
			if (go.TryGetComponent<BuildingEnabledButton>(out var button)) f["enabled"] = button.IsEnabled ? "1" : "0";
			if (go.TryGetComponent<Prioritizable>(out var prio))
			{
				var p = prio.GetMasterPriority();
				f["prio"] = p.priority_class + ":" + p.priority_value.ToString(Inv);
			}
			if (go.TryGetComponent<Assignable>(out var assignable) && assignable.assignee != null)
				f["owner"] = SyncSnapshotFormat.Clean(assignable.assignee.GetProperName(), 48);
			if (go.TryGetComponent<Door>(out var door)) f["door"] = door.CurrentState.ToString();
			if (go.TryGetComponent<SuitLocker>(out var locker))
			{
				var suit = locker.GetStoredOutfit();
				f["suit"] = suit != null ? Ref(suit.gameObject) : "(none)";
				if (suit != null && suit.TryGetComponent<Storage>(out var tank)) f["suitTank"] = SyncSnapshotFormat.F(tank.MassStored(), "0.##");
			}
			if (record.Kind == "building" && kbac != null)
			{
				int meters = 0;
				foreach (var child in go.GetComponentsInChildren<KBatchedAnimController>(true))
				{
					if (child == null || child == kbac || meters >= 4) continue;
					meters++;
					string anim = child.CurrentAnim != null ? child.CurrentAnim.name : "-";
					f["m." + SyncSnapshotFormat.Clean(child.gameObject.name, 32).Replace(' ', '_')] = anim + "@" + SyncSnapshotFormat.F(child.GetPositionPercent(), "0.##");
				}
			}
			return s;
		}

		private void WriteStorages()
		{
			foreach (var storage in Networking.Synchronization.StorageReconciler.AllStorages.ToList())
			{
				try
				{
					if (storage == null || storage.gameObject == null) continue;
					var holder = storage.gameObject.GetExistingNetIdentity();
					var entry = new SnapshotStorage
					{
						Holder = holder != null ? holder.NetId : 0,
						HolderPrefab = EntityDump.PrefabOf(storage.gameObject),
						Index = Array.IndexOf(storage.gameObject.GetComponents<Storage>(), storage),
						Cell = Grid.PosToCell(storage.gameObject),
						World = storage.gameObject.GetMyWorldId(),
						Mass = storage.MassStored(),
					};
					var items = new StringBuilder();
					foreach (var go in storage.items)
					{
						if (go == null) continue;
						entry.Count++;
						if (entry.Count > MaxItemsPerStorage) continue;
						var pe = go.GetComponent<PrimaryElement>();
						if (items.Length > 0) items.Append(';');
						items.Append(Ref(go)).Append(':').Append(SyncSnapshotFormat.F(pe != null ? pe.Mass : 0f));
					}
					entry.Items = items.ToString();
					SyncSnapshotFormat.Storage(_sb, entry);
					Storages++;
				}
				catch (Exception ex) { Fail("storage", ex); }
			}
		}

		private void WriteMinions()
		{
			foreach (var mi in global::Components.LiveMinionIdentities.Items.ToList())
			{
				try
				{
					if (mi == null) continue;
					var id = mi.gameObject.GetExistingNetIdentity();
					var m = new SnapshotMinion { NetId = id != null ? id.NetId : 0, Name = mi.GetProperName(), Cell = Grid.PosToCell(mi.gameObject), World = mi.gameObject.GetMyWorldId() };
					var equipment = mi.GetEquipment();
					if (equipment?.Slots != null)
						foreach (var slot in equipment.Slots)
							if (slot?.slot != null) m.Fields["eq." + slot.slot.Id] = slot.assignable != null ? Ref(slot.assignable.gameObject) : "(none)";
					var ownables = mi.GetSoleOwner();
					if (ownables?.slots != null)
						foreach (var slot in ownables.slots)
							if (slot?.slot != null && slot.assignable != null)
								m.Fields["own." + slot.slot.Id] = EntityDump.PrefabOf(slot.assignable.gameObject) + "@" + Grid.PosToCell(slot.assignable.gameObject).ToString(Inv);
					SyncSnapshotFormat.Minion(_sb, m);
					Minions++;
				}
				catch (Exception ex) { Fail("duplicant", ex); }
			}
		}

		private void WriteSyncVars()
		{
			var manager = OxySyncManager.Instance;
			if (manager == null) return;
			foreach (var behaviour in manager.AllBehaviours.ToList())
			{
				try
				{
					if (behaviour == null || behaviour.IsDestroyed || behaviour.NetId == 0) continue;
					behaviour.RefreshSyncVars();
					string type = behaviour.UnderlyingType?.Name ?? "?";
					for (int i = 0; i < behaviour.SyncVarCount; i++)
					{
						var field = behaviour.GetSyncVar(i);
						SyncSnapshotFormat.SyncVar(_sb, new SnapshotSyncVar
						{
							NetId = behaviour.NetId, Type = type, BehaviourId = behaviour.BehaviourId,
							Group = field.InterestGroup == -1 ? behaviour.InterestGroup : field.InterestGroup,
							Field = field.Name ?? "", Value = FormatValue(field.GetValue()),
						});
						SyncVars++;
					}
				}
				catch (Exception ex) { Fail("syncvar", ex); }
			}
		}

		private void WriteDetailChunks()
		{
			int width = Grid.WidthInCells, height = Grid.HeightInCells;
			var elements = ElementLoader.elements;
			foreach (int key in _detail.Distinct())
			{
				try
				{
					SnapshotDetailChunks.Unpack(key, out int world, out int cx, out int cy);
					var chunk = new SnapshotCellChunk { World = world, ChunkX = cx, ChunkY = cy };
					for (int y = cy * EntityDigest.ChunkSize; y < Math.Min(height, (cy + 1) * EntityDigest.ChunkSize); y++)
						for (int x = cx * EntityDigest.ChunkSize; x < Math.Min(width, (cx + 1) * EntityDigest.ChunkSize); x++)
						{
							int cell = y * width + x;
							if (Grid.WorldIdx[cell] != world) continue;
							int e = Grid.ElementIdx[cell];
							string name = elements != null && e < elements.Count && elements[e] != null ? elements[e].id.ToString() : "e" + e.ToString(Inv);
							chunk.Cells[cell] = SyncSnapshotFormat.CellValue(name, Grid.Mass[cell], Grid.Temperature[cell]);
						}
					SyncSnapshotFormat.CellChunk(_sb, chunk);
					DetailChunks++;
				}
				catch (Exception ex) { Fail("cells", ex); }
			}
		}

		/// <summary>A SyncVar value as a short comparable string: numbers rounded, long strings and collections hashed.</summary>
		internal static string FormatValue(object value)
		{
			switch (value)
			{
				case null: return "null";
				case float f: return SyncSnapshotFormat.F(f, "0.###");
				case double d: return double.IsNaN(d) ? "nan" : d.ToString("0.###", Inv);
				case bool b: return b ? "1" : "0";
				case string s: return s.Length <= 100 ? s : s.Substring(0, 60) + "~" + Hash(s);
				case Vector3 v: return SyncSnapshotFormat.F(v.x, "0.##") + "," + SyncSnapshotFormat.F(v.y, "0.##") + "," + SyncSnapshotFormat.F(v.z, "0.##");
				case Vector2 v: return SyncSnapshotFormat.F(v.x, "0.##") + "," + SyncSnapshotFormat.F(v.y, "0.##");
				case byte[] bytes: return "bytes:" + bytes.Length.ToString(Inv) + ":" + Hash(Convert.ToBase64String(bytes));
				case IEnumerable list:
				{
					var sb = new StringBuilder();
					int n = 0;
					foreach (var item in list)
					{
						if (n++ < 64) sb.Append(Convert.ToString(item, Inv)).Append('|');
					}
					return "n=" + n.ToString(Inv) + ":" + Hash(sb.ToString());
				}
				default:
				{
					string text = Convert.ToString(value, Inv) ?? "";
					return text.Length <= 100 ? text : text.Substring(0, 60) + "~" + Hash(text);
				}
			}
		}

		private static string Hash(string text)
		{
			uint h = 2166136261;
			foreach (char c in text) { h ^= c; h *= 16777619; }
			return h.ToString("x8", Inv);
		}
	}
}
