using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Rockets;
using ONI_Together.SharedUniverse;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.DebugTools
{
	/// <summary>
	/// TestHarness-only live verification probes for Protocol 30 state synchronization.
	/// Inactive unless ONI_TOGETHER_TEST_DIR is set.
	/// </summary>
	internal static class Protocol30Harness
	{
		internal static string Execute(string[] a)
		{
			if (a.Length < 2)
				return "usage: p30 <op|plants|reconstruct_find|reconstruct|reconstruct_complete|reconstruct_status|farmdecon|workables|suits|dehydrated|rockethep|progress>";

			string sub = a[1].ToLowerInvariant();
			switch (sub)
			{
				case "op":
					return InspectOperational();
				case "plants":
					return InspectPlants();
				case "reconstruct_find":
					return FindReconstructable();
				case "reconstruct":
					return RequestReconstruct(a);
				case "reconstruct_complete":
					return CompleteReconstruct(a);
				case "reconstruct_status":
					return ReconstructStatus(a);
				case "farmdecon":
					return FindOrRunFarmDecon(a);
				case "workables":
					return InspectOrExerciseWorkables(a);
				case "suits":
					return InspectOrSpawnSuits(a);
				case "dehydrated":
					return InspectOrSpawnDehydrated(a);
				case "rockethep":
					return InspectRocketSyncers();
				case "progress":
					return InspectProgress(a);
				case "instantbuild":
					DebugHandler.InstantBuildMode = a.Length >= 3 && a[2] == "on";
					return $"instantbuild={DebugHandler.InstantBuildMode}";
				case "logic_toggle":
					return ToggleOrInspectLogic(a);
				case "find_open":
					return FindOpenBuildCells(a);
				case "build_direct":
					return BuildDirectFixture(a);
				case "artable":
					return InspectArtables();
				case "attr":
					return InspectOrBumpAttributes(a);
				case "fog":
					return InspectOrRevealFog(a);
				case "meters":
					return InspectOrSetMeters(a);
				default:
					return $"unknown p30 subcommand: {sub}";
			}
		}

		private static string InspectOperational()
		{
			int elecTotal = 0, elecOp = 0, elecPow = 0, nonElecTotal = 0, nonElecOp = 0;
			int hash = 17;
			var items = new List<(int netId, bool elec, bool op, bool func, bool act, bool pow)>();

			var nonOpSamples = new List<string>();
			foreach (var op in UnityEngine.Object.FindObjectsByType<Operational>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
			{
				if (op == null || op.gameObject == null) continue;
				var nid = op.gameObject.GetExistingNetIdentity();
				if (nid == null || nid.NetId == 0) continue;
				bool elec = op.GetComponent<EnergyConsumer>() != null;
				bool pow = elec && op.GetFlag(EnergyConsumer.PoweredFlag);
				items.Add((nid.NetId, elec, op.IsOperational, op.IsFunctional, op.IsActive, pow));
				if (!elec && !op.IsOperational && nonOpSamples.Count < 8)
					nonOpSamples.Add($"{op.PrefabID().Name}#{nid.NetId}");
			}

			items.Sort((x, y) => x.netId.CompareTo(y.netId));
			foreach (var it in items)
			{
				if (it.elec)
				{
					elecTotal++;
					if (it.op) elecOp++;
					if (it.pow) elecPow++;
				}
				else
				{
					nonElecTotal++;
					if (it.op) nonElecOp++;
				}
				unchecked
				{
					hash = hash * 31 + it.netId;
					hash = hash * 31 + ((it.elec ? 16 : 0) | (it.op ? 8 : 0) | (it.func ? 4 : 0) | (it.act ? 2 : 0) | (it.pow ? 1 : 0));
				}
			}

			return $"elec={elecTotal}/{elecOp}/{elecPow} nonElec={nonElecTotal}/{nonElecOp} total={items.Count} hash={hash:X8} nonOp=[{string.Join(",", nonOpSamples)}]";
		}

		private static string InspectPlants()
		{
			int total = 0, wilting = 0, withMask = 0;
			int hash = 17;
			var items = new List<(int netId, bool wilt, int mask)>();

			foreach (var wc in UnityEngine.Object.FindObjectsByType<WiltCondition>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
			{
				if (wc == null || wc.gameObject == null) continue;
				var nid = wc.gameObject.GetExistingNetIdentity();
				if (nid == null || nid.NetId == 0) continue;
				bool w = wc.IsWilting();
				int mask = WiltConditionMask.Encode(wc.WiltConditions);
				items.Add((nid.NetId, w, mask));
			}

			items.Sort((x, y) => x.netId.CompareTo(y.netId));
			var samples = new List<string>();
			foreach (var it in items)
			{
				total++;
				if (it.wilt) wilting++;
				if (it.mask != WiltConditionMask.AllHealthyMask) withMask++;
				if (it.wilt && samples.Count < 4)
					samples.Add($"{it.netId}:m{it.mask:X}");
				unchecked
				{
					hash = hash * 31 + it.netId;
					hash = hash * 31 + (it.wilt ? 1 : 0);
					hash = hash * 31 + it.mask;
				}
			}

			return $"total={total} wilting={wilting} withMask={withMask} hash={hash:X8} sample=[{string.Join(",", samples)}]";
		}

		private static GameObject FindReconstructableAt(int cell)
		{
			if (!Grid.IsValidCell(cell)) return null;
			var a = Grid.Objects[cell, (int)ObjectLayer.FoundationTile];
			if (a != null && a.GetComponent<Reconstructable>() != null) return a;
			var b = Grid.Objects[cell, (int)ObjectLayer.Building];
			if (b != null && b.GetComponent<Reconstructable>() != null) return b;
			return null;
		}

		private static string FindReconstructable()
		{
			foreach (var rec in UnityEngine.Object.FindObjectsByType<Reconstructable>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
			{
				if (rec == null || !rec.AllowReconstruct || rec.ReconstructRequested) continue;
				var b = rec.GetComponent<BuildingComplete>();
				if (b == null || b.Def == null) continue;
				if (b.Def.PrefabID != "Tile" && b.Def.PrefabID != "InsulationTile" && b.Def.PrefabID != "Ladder") continue;
				int cell = Grid.PosToCell(rec.gameObject);
				if (!Grid.IsValidCell(cell)) continue;
				var pe = rec.GetComponent<PrimaryElement>();
				var nid = rec.gameObject.GetExistingNetIdentity();
				return $"cell={cell} prefab={b.Def.PrefabID} elem={pe?.ElementID} netId={nid?.NetId ?? 0}";
			}
			return "none";
		}

		private static string RequestReconstruct(string[] a)
		{
			if (a.Length < 4) return "usage: p30 reconstruct CELL ELEMENT";
			int cell = int.Parse(a[2], CultureInfo.InvariantCulture);
			var go = FindReconstructableAt(cell);
			var rec = go != null ? go.GetComponent<Reconstructable>() : null;
			if (rec == null) return $"no reconstructable at {cell}";
			rec.RequestReconstruct(TagManager.Create(a[3]));
			return $"requested={rec.ReconstructRequested} elem={a[3]} cell={cell}";
		}

		private static string CompleteReconstruct(string[] a)
		{
			if (a.Length < 3) return "usage: p30 reconstruct_complete CELL";
			int cell = int.Parse(a[2], CultureInfo.InvariantCulture);
			var go = FindReconstructableAt(cell);
			var decon = go != null ? go.GetComponent<Deconstructable>() : null;
			if (decon == null) return $"no deconstructable at {cell}";
			// Invoke OnCompleteWork on host to execute real Reconstructable.TryCommenceReconstruct() + next-tick BuildPacket!
			var m = HarmonyLib.AccessTools.Method(typeof(Deconstructable), "OnCompleteWork", new[] { typeof(WorkerBase) });
			m?.Invoke(decon, new object[] { null });
			return $"completed cell={cell}";
		}

		private static string ReconstructStatus(string[] a)
		{
			if (a.Length < 3) return "usage: p30 reconstruct_status CELL";
			int cell = int.Parse(a[2], CultureInfo.InvariantCulture);
			var recGo = FindReconstructableAt(cell);
			var rec = recGo != null ? recGo.GetComponent<Reconstructable>() : null;
			GameObject site = null;
			foreach (var layer in new[] { ObjectLayer.FoundationTile, ObjectLayer.Building, ObjectLayer.ReplacementTile })
			{
				var cand = Grid.Objects[cell, (int)layer];
				if (cand != null && cand.GetComponent<Constructable>() != null)
				{
					site = cand;
					break;
				}
			}
			var siteNid = site != null ? site.GetExistingNetIdentity() : null;
			return $"cell={cell} hasRec={rec != null} req={rec?.ReconstructRequested ?? false} hasSite={site != null} sitePrefab={site?.PrefabID().Name ?? "none"} siteNetId={siteNid?.NetId ?? 0}";
		}

		private static string FindOrRunFarmDecon(string[] a)
		{
			if (a.Length >= 3 && a[2] == "find")
			{
				foreach (var plot in UnityEngine.Object.FindObjectsByType<PlantablePlot>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
				{
					if (plot == null || plot.Occupant == null) continue;
					if (plot.GetComponent<Deconstructable>() == null) continue;
					int cell = Grid.PosToCell(plot.gameObject);
					var plotNid = plot.gameObject.GetExistingNetIdentity();
					var occNid = plot.Occupant.GetExistingNetIdentity();
					return $"cell={cell} plot={plot.PrefabID().Name} plotNetId={plotNid?.NetId ?? 0} occ={plot.Occupant.PrefabID().Name} occNetId={occNid?.NetId ?? 0}";
				}
				return "none";
			}
			if (a.Length >= 4 && a[2] == "complete")
			{
				int cell = int.Parse(a[3], CultureInfo.InvariantCulture);
				var go = Grid.Objects[cell, (int)ObjectLayer.FoundationTile] ?? Grid.Objects[cell, (int)ObjectLayer.Building];
				var decon = go != null ? go.GetComponent<Deconstructable>() : null;
				if (decon == null) return $"no deconstructable at {cell}";
				var m = HarmonyLib.AccessTools.Method(typeof(Deconstructable), "OnCompleteWork", new[] { typeof(WorkerBase) });
				m?.Invoke(decon, new object[] { null });
				return $"farm_deconstructed cell={cell}";
			}
			if (a.Length >= 4 && a[2] == "check")
			{
				int cell = int.Parse(a[3], CultureInfo.InvariantCulture);
				var go = Grid.Objects[cell, (int)ObjectLayer.FoundationTile] ?? Grid.Objects[cell, (int)ObjectLayer.Building];
				var plot = go != null ? go.GetComponent<PlantablePlot>() : null;
				int plantAbove = Grid.CellAbove(cell);
				var plantAt = Grid.IsValidCell(plantAbove) ? Grid.Objects[plantAbove, (int)ObjectLayer.Building] : null;
				return $"cell={cell} hasPlot={plot != null} occ={plot?.Occupant != null} above={plantAt?.PrefabID().Name ?? "none"}";
			}
			return "usage: p30 farmdecon <find|complete CELL|check CELL>";
		}

		private static string InspectOrExerciseWorkables(string[] a)
		{
			if (a.Length >= 3 && a[2] == "exercise")
			{
				// Build or find Disinfectable, DropAllWorkable, Artable, Gantry, ObjectDispenser, LogicWattageSensor, EmptySolidConduitWorkable
				int triggered = 0;
				var notes = new List<string>();

				// 1. Disinfectable: mark then complete on a BuildingComplete
				var dis = UnityEngine.Object.FindObjectsByType<Disinfectable>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).FirstOrDefault();
				if (dis != null)
				{
					dis.MarkForDisinfect(force: true);
					var m = HarmonyLib.AccessTools.Method(typeof(Disinfectable), "OnCompleteWork", new[] { typeof(WorkerBase) });
					m?.Invoke(dis, new object[] { null });
					triggered++;
					notes.Add($"dis={dis.GetExistingNetIdentity()?.NetId ?? 0}");
				}

				// 2. DropAllWorkable: trigger DropAll then complete on first found
				var drop = UnityEngine.Object.FindObjectsByType<DropAllWorkable>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).FirstOrDefault();
				if (drop != null)
				{
					var m = HarmonyLib.AccessTools.Method(typeof(DropAllWorkable), "OnCompleteWork", new[] { typeof(WorkerBase) });
					m?.Invoke(drop, new object[] { null });
					triggered++;
					notes.Add($"drop={drop.GetExistingNetIdentity()?.NetId ?? 0}");
				}

				// 3. Artable: apply a real registered ArtableStage (not "Default") to verify ArtableStage sync
				var art = UnityEngine.Object.FindObjectsByType<Artable>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).FirstOrDefault();
				if (art != null)
				{
					var stages = Db.GetArtableStages().GetPrefabStages(art.PrefabID());
					string stageId = stages?.FirstOrDefault(s => s != null && !string.Equals(s.id, "Default", StringComparison.Ordinal))?.id;
					if (!string.IsNullOrEmpty(stageId))
					{
						art.SetStage(stageId, skip_effect: true);
						triggered++;
						notes.Add($"art={art.GetExistingNetIdentity()?.NetId ?? 0}:{stageId}");
					}
				}

				// 4. EmptySolidConduitWorkable: mark then cancel on first found
				var esc = UnityEngine.Object.FindObjectsByType<EmptySolidConduitWorkable>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).FirstOrDefault();
				if (esc != null)
				{
					esc.MarkForEmptying();
					triggered++;
					notes.Add($"esc={esc.GetExistingNetIdentity()?.NetId ?? 0}");
				}

				return $"triggered={triggered} [{string.Join(",", notes)}]";
			}

			int disCnt = UnityEngine.Object.FindObjectsByType<Disinfectable>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			int dropCnt = UnityEngine.Object.FindObjectsByType<DropAllWorkable>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			int artCnt = UnityEngine.Object.FindObjectsByType<Artable>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			int escCnt = UnityEngine.Object.FindObjectsByType<EmptySolidConduitWorkable>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			int gantryCnt = UnityEngine.Object.FindObjectsByType<Gantry>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			int dispCnt = UnityEngine.Object.FindObjectsByType<ObjectDispenser>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			int wattCnt = UnityEngine.Object.FindObjectsByType<LogicWattageSensor>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			return $"dis={disCnt} drop={dropCnt} art={artCnt} esc={escCnt} gantry={gantryCnt} disp={dispCnt} watt={wattCnt}";
		}

		private static string InspectOrSpawnSuits(string[] a)
		{
			if (a.Length >= 4 && (a[2] == "spawn" || a[2] == "spawn_jet" || a[2] == "spawn_lead"))
			{
				int cell = int.Parse(a[3], CultureInfo.InvariantCulture);
				string prefabName = a[2] == "spawn_jet" ? "Jet_Suit" : (a[2] == "spawn_lead" ? "Lead_Suit" : "Atmo_Suit");
				var prefab = Assets.TryGetPrefab(new Tag(prefabName));
				if (prefab == null) return $"no {prefabName} prefab";
				var go = Util.KInstantiate(prefab, Grid.CellToPosCCC(cell, Grid.SceneLayer.Ore));
				go.SetActive(true);
				if (go.TryGetComponent<SuitTank>(out var tank) && tank != null)
				{
					tank.storage?.AddGasChunk(SimHashes.Oxygen, 37.5f, 293.15f, byte.MaxValue, 0, keep_zero_mass: false, do_disease_transfer: false);
				}
				if (go.TryGetComponent<JetSuitTank>(out var jet) && jet != null)
				{
					jet.amount = 42.5f;
				}
				if (go.TryGetComponent<LeadSuitTank>(out var lead) && lead != null)
				{
					lead.batteryCharge = 0.63f;
				}
				var nid = go.GetExistingNetIdentity();
				return $"spawned {prefabName} netId={nid?.NetId ?? 0} o2={go.GetComponent<SuitTank>()?.GetTankAmount() ?? 0f:F2}";
			}

			var tanks = UnityEngine.Object.FindObjectsByType<SuitTank>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
			var parts = new List<string>();
			foreach (var t in tanks.OrderBy(x => x.gameObject.GetExistingNetIdentity()?.NetId ?? 0))
			{
				int nid = t.gameObject.GetExistingNetIdentity()?.NetId ?? 0;
				float o2 = t.GetTankAmount();
				var dur = t.GetComponent<Durability>();
				float d = dur != null ? dur.GetDurability() : -1f;
				var jet = t.GetComponent<JetSuitTank>();
				var lead = t.GetComponent<LeadSuitTank>();
				string extra = jet != null ? $":j{jet.amount:F1}" : (lead != null ? $":b{lead.batteryCharge:F2}" : string.Empty);
				// Where the suit is (Worn(dupe)/Stored(holder:index)/Loose/Carried) and its facade: compare host and client.
				string where = ONI_Together.Networking.Packets.World.SuitStateApplier.Describe(t.gameObject).ToString();
				string facade = ONI_Together.Networking.Packets.World.SuitStateApplier.FacadeOf(t.gameObject);
				parts.Add($"{nid}:{o2:F1}:{d:F2}{extra}@{where}{(facade.Length > 0 ? "#" + facade : string.Empty)}");
			}
			return $"count={tanks.Length} suits=[{string.Join(",", parts)}]";
		}

		private static string InspectOrSpawnDehydrated(string[] a)
		{
			if (a.Length >= 4 && a[2] == "spawn")
			{
				int cell = int.Parse(a[3], CultureInfo.InvariantCulture);
				var prefab = Assets.TryGetPrefab(DehydratedFoodPackageConfig.ID);
				if (prefab == null) return "no DehydratedFoodPackage prefab";
				var go = Util.KInstantiate(prefab, Grid.CellToPosCCC(cell, Grid.SceneLayer.Ore));
				go.SetActive(true);
				var pkg = go.GetComponent<DehydratedFoodPackage>();
				var nid = go.GetExistingNetIdentity();
				return $"spawned DehydratedFoodPackage netId={nid?.NetId ?? 0} innerItems={pkg?.storage?.items?.Count ?? -1}";
			}

			var pkgs = UnityEngine.Object.FindObjectsByType<DehydratedFoodPackage>(FindObjectsInactive.Exclude, FindObjectsSortMode.None);
			var parts = new List<string>();
			foreach (var p in pkgs.OrderBy(x => x.gameObject.GetExistingNetIdentity()?.NetId ?? 0))
			{
				int nid = p.gameObject.GetExistingNetIdentity()?.NetId ?? 0;
				int inner = p.storage?.items?.Count ?? -1;
				parts.Add($"{nid}:inner={inner}");
			}
			return $"count={pkgs.Length} pkgs=[{string.Join(",", parts)}]";
		}

		private static string InspectRocketSyncers()
		{
			int mods = UnityEngine.Object.FindObjectsByType<RocketModuleCluster>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			int storageSyncers = UnityEngine.Object.FindObjectsByType<StorageSyncer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			int hepSyncers = UnityEngine.Object.FindObjectsByType<HighEnergyParticleStorageSyncer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			int landerSyncers = UnityEngine.Object.FindObjectsByType<LanderDeploySyncer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			int payloadSyncers = UnityEngine.Object.FindObjectsByType<PayloadSyncer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			int dupeLanders = UnityEngine.Object.FindObjectsByType<DupeLanderSyncer>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).Length;
			return $"modules={mods} storageSyncers={storageSyncers} hepSyncers={hepSyncers} landerDeploy={landerSyncers} payload={payloadSyncers} dupeLander={dupeLanders}";
		}

		private static string InspectProgress(string[] a)
		{
			int worldId = a.Length >= 3 ? int.Parse(a[2], CultureInfo.InvariantCulture) : 0;
			bool paused = WorldTimelineService.IsWorldPaused(worldId);
			return $"world={worldId} isWorldPaused={paused}";
		}

		private static string ToggleOrInspectLogic(string[] a)
		{
			bool doToggle = a.Length >= 3 && a[2] == "toggle";
			var parts = new List<string>();
			foreach (var g in UnityEngine.Object.FindObjectsByType<Gantry>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
			{
				if (doToggle) g.SetState(!g.IsSwitchedOn);
				parts.Add($"Gantry#{g.GetExistingNetIdentity()?.NetId ?? 0}={g.IsSwitchedOn}");
			}
			foreach (var d in UnityEngine.Object.FindObjectsByType<ObjectDispenser>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
			{
				if (doToggle) d.SetState(!d.IsSwitchedOn);
				parts.Add($"ObjDisp#{d.GetExistingNetIdentity()?.NetId ?? 0}={d.IsSwitchedOn}");
			}
			foreach (var w in UnityEngine.Object.FindObjectsByType<LogicWattageSensor>(FindObjectsInactive.Exclude, FindObjectsSortMode.None))
			{
				parts.Add($"Watt#{w.GetExistingNetIdentity()?.NetId ?? 0}={w.IsSwitchedOn}:{w.GetWattageUsed():F0}W");
			}
			return $"count={parts.Count} [{string.Join(",", parts)}]";
		}

		private static string FindOpenBuildCells(string[] a)
		{
			int width = a.Length >= 3 ? Math.Max(1, int.Parse(a[2], CultureInfo.InvariantCulture)) : 2;
			var hq = UnityEngine.Object.FindObjectsByType<Telepad>(FindObjectsInactive.Exclude, FindObjectsSortMode.None).FirstOrDefault();
			if (hq == null) return "none";
			int origin = Grid.PosToCell(hq.gameObject);
			Grid.CellToXY(origin, out int ox, out int oy);
			var found = new List<int>();
			for (int dy = -8; dy <= 12 && found.Count < 8; dy++)
			{
				for (int dx = -24; dx <= 24 && found.Count < 8; dx++)
				{
					int c = Grid.XYToCell(ox + dx, oy + dy);
					if (!Grid.IsValidCell(c)) continue;
					bool ok = true;
					int minWx = width / 2 - width + 1;
					int maxWx = minWx + width - 1;
					for (int wx = minWx; wx <= maxWx && ok; wx++)
					{
						int cur = Grid.XYToCell(ox + dx + wx, oy + dy);
						int below = Grid.CellBelow(cur);
						int above = Grid.CellAbove(cur);
						if (!Grid.IsValidCell(cur) || !Grid.IsValidCell(below) || !Grid.IsValidCell(above)) { ok = false; break; }
						if (!Grid.Solid[below]) { ok = false; break; }
						if (Grid.Solid[cur] || Grid.Solid[above]) { ok = false; break; }
						if (Grid.Objects[cur, (int)ObjectLayer.Building] != null || Grid.Objects[above, (int)ObjectLayer.Building] != null) { ok = false; break; }
					}
					if (!ok) continue;
					bool farEnough = true;
					foreach (int prev in found)
					{
						Grid.CellToXY(prev, out int px, out int py);
						if (Math.Abs(px - (ox + dx)) < Math.Max(3, width) && Math.Abs(py - (oy + dy)) < 3) { farEnough = false; break; }
					}
					if (farEnough) found.Add(c);
				}
			}
			return $"cells=[{string.Join(",", found)}]";
		}

		private static string BuildDirectFixture(string[] a)
		{
			if (a.Length < 5) return "usage: p30 build_direct PREFAB CELL ELEMENT";
			var def = Assets.GetBuildingDef(a[2]);
			if (def == null) return $"unknown def {a[2]}";
			int cell = int.Parse(a[3], CultureInfo.InvariantCulture);
			var elements = new List<Tag> { TagManager.Create(a[4]) };
			var tool = BuildTool.Instance;
			if (tool == null) return "no BuildTool";
			bool prevInstant = DebugHandler.InstantBuildMode;
			DebugHandler.InstantBuildMode = true;
			try
			{
				tool.Activate(def, elements);
				tool.buildingOrientation = Orientation.Neutral;
				tool.lastDragCell = -1;
				if (tool.visualizer != null)
					tool.visualizer.transform.SetPosition(Grid.CellToPosCBC(cell, Grid.SceneLayer.Building));
				tool.TryBuild(cell);
				PlayerController.Instance.ActivateTool(SelectTool.Instance);
			}
			finally
			{
				DebugHandler.InstantBuildMode = prevInstant;
			}
			var built = Grid.Objects[cell, (int)def.ObjectLayer];
			return (built != null && string.Equals(built.PrefabID().Name, a[2], StringComparison.Ordinal))
				? $"built {built.PrefabID().Name}#{built.GetExistingNetIdentity()?.NetId ?? 0}@{cell}"
				: $"not placed @{cell}";
		}

		private static string InspectArtables()
		{
			var refField = HarmonyLib.AccessTools.Field(typeof(Prioritizable), "refCount");
			var parts = new List<string>();
			foreach (var art in UnityEngine.Object.FindObjectsByType<Artable>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
				.OrderBy(x => x.gameObject.GetExistingNetIdentity()?.NetId ?? 0))
			{
				int nid = art.gameObject.GetExistingNetIdentity()?.NetId ?? 0;
				var prio = art.GetComponent<Prioritizable>();
				int rc = prio != null && refField != null ? (int)refField.GetValue(prio) : -99;
				parts.Add($"{nid}:{art.CurrentStage}:rc={rc}");
			}
			return $"count={parts.Count} [{string.Join(",", parts)}]";
		}

		private static string InspectOrBumpAttributes(string[] a)
		{
			var minions = global::Components.LiveMinionIdentities?.Items;
			if (minions == null || minions.Count == 0) return "none";
			var first = minions.OrderBy(m => m.GetExistingNetIdentity()?.NetId ?? 0).FirstOrDefault();
			if (first == null || !first.TryGetComponent<Klei.AI.AttributeLevels>(out var levels) || levels == null)
				return "no_levels";
			if (a.Length >= 3 && a[2] == "bump")
			{
				var al = levels.GetAttributeLevel("Digging");
				if (al != null)
				{
					levels.SetLevel("Digging", al.GetLevel() + 1);
					levels.AddExperience("Digging", 120f, 1f);
				}
			}
			var cur = levels.GetAttributeLevel("Digging");
			return $"netId={first.GetExistingNetIdentity()?.NetId ?? 0} digging=L{cur?.GetLevel() ?? -1}:xp{cur?.experience ?? -1f:F1}";
		}

		private static string InspectOrRevealFog(string[] a)
		{
			if (a.Length >= 3 && a[2] == "reveal")
			{
				var w = ClusterManager.Instance?.GetWorld(0);
				if (w == null) return "no_world0";
				int minX = w.WorldOffset.x + 12, maxX = w.WorldOffset.x + w.WorldSize.x - 13;
				int minY = w.WorldOffset.y + 12, maxY = w.WorldOffset.y + w.WorldSize.y - 13;
				for (int y = minY; y <= maxY; y += 2)
				{
					for (int x = minX; x <= maxX; x += 2)
					{
						int c = Grid.XYToCell(x, y);
						if (Grid.IsValidCell(c) && Grid.Visible[c] == 0 && !Grid.PreventFogOfWarReveal[c])
						{
							GridVisibility.Reveal(x, y, 4, 2f);
							return $"revealed cell={c} ({x},{y}) vis={Grid.Visible[c]} now={Grid.Revealed[c]}";
						}
					}
				}
				return "no_unrevealed";
			}
			if (a.Length >= 4 && a[2] == "check")
			{
				int c = int.Parse(a[3], CultureInfo.InvariantCulture);
				return $"cell={c} vis={(Grid.IsValidCell(c) ? Grid.Visible[c] : 0)} revealed={(Grid.IsValidCell(c) && Grid.Revealed[c])}";
			}
			return "usage: p30 fog <reveal|check CELL>";
		}

		private static string InspectOrSetMeters(string[] a)
		{
			bool doSet = a.Length >= 3 && a[2] == "set";
			var parts = new List<string>();
			foreach (var b in UnityEngine.Object.FindObjectsByType<BuildingComplete>(FindObjectsInactive.Exclude, FindObjectsSortMode.None)
				.OrderBy(x => x.gameObject.GetExistingNetIdentity()?.NetId ?? 0))
			{
				var ml = b.GetSMI<MercuryLight.Instance>();
				if (ml != null)
				{
					if (doSet) ml.SetChargeLevel(0.65f);
					parts.Add($"ML#{b.GetExistingNetIdentity()?.NetId ?? 0}={ml.ChargeLevel:F2}");
				}
				if (b.TryGetComponent<DataMiner>(out var dm) && dm != null)
				{
					var mf = HarmonyLib.AccessTools.Field(typeof(DataMiner), "meter");
					var minF = HarmonyLib.AccessTools.Field(typeof(DataMiner), "minEfficiency");
					var meter = mf?.GetValue(dm) as MeterController;
					float pct = meter?.meterController != null ? meter.meterController.GetPositionPercent() : -1f;
					float minEff = minF != null ? (float)minF.GetValue(dm) : -1f;
					parts.Add($"DM#{b.GetExistingNetIdentity()?.NetId ?? 0}=m{pct:F2}:min{minEff:F2}");
				}
			}
			return $"count={parts.Count} [{string.Join(",", parts)}]";
		}
	}
}
