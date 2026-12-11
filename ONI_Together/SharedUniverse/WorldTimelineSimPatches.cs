using System;
using System.Collections.Generic;
using HarmonyLib;
using Klei.AI;
using ONI_Together.DebugTools;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// 100% NON-GENERIC Moono (.NET 10 CoreCLR) &amp; Vanilla Mono safe Harmony patches that freeze
	/// native SimDLL regions + C# simulation pipelines strictly for paused worlds while keeping
	/// rendering, camera viewing, and paused blueprint/errand planning intact.
	/// Zero overhead when <see cref="WorldTimelineService.HasAnyPausedWorld"/> is false.
	/// </summary>
	internal static class WorldTimelineSimPatches
	{
		// ---- 1. Native C++ SimDLL activeRegions gating (freezes gases/liquids/heat/phase/disease/rad/7 SimComponents) ----

		[HarmonyPatch(typeof(SimMessages), nameof(SimMessages.NewGameFrame))]
		internal static class SimMessages_NewGameFrame_Patch
		{
			[HarmonyPrefix]
			private static bool Prefix(float elapsed_seconds, List<Game.SimActiveRegion> activeRegions)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || activeRegions == null || activeRegions.Count == 0)
					return true;

				for (int i = activeRegions.Count - 1; i >= 0; i--)
				{
					var region = activeRegions[i].region;
					int sampleCell = Grid.XYToCell(region.first.x, region.first.y);
					if (Grid.IsValidCell(sampleCell) && WorldTimelineService.IsCellPaused(sampleCell))
						activeRegions.RemoveAt(i);
				}

				// Never call into SimMessages.NewGameFrame with 0 regions (triggers Debug.Assert inside Klei).
				return activeRegions.Count > 0;
			}
		}

		// ---- 2. SimAndRenderScheduler non-generic ISim* updaters ----

		[HarmonyPatch(typeof(SimAndRenderScheduler.SimEveryTickUpdater), nameof(SimAndRenderScheduler.SimEveryTickUpdater.Update))]
		internal static class SimEveryTickUpdater_Patch
		{
			private static bool Prefix(ISimEveryTick updater) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsObjectPaused(updater);
		}

		[HarmonyPatch(typeof(SimAndRenderScheduler.Sim33msUpdater), nameof(SimAndRenderScheduler.Sim33msUpdater.Update))]
		internal static class Sim33msUpdater_Patch
		{
			private static bool Prefix(ISim33ms updater) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsObjectPaused(updater);
		}

		[HarmonyPatch(typeof(SimAndRenderScheduler.Sim200msUpdater), nameof(SimAndRenderScheduler.Sim200msUpdater.Update))]
		internal static class Sim200msUpdater_Patch
		{
			private static bool Prefix(ISim200ms updater) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsObjectPaused(updater);
		}

		[HarmonyPatch(typeof(SimAndRenderScheduler.Sim1000msUpdater), nameof(SimAndRenderScheduler.Sim1000msUpdater.Update))]
		internal static class Sim1000msUpdater_Patch
		{
			private static bool Prefix(ISim1000ms updater) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsObjectPaused(updater);
		}

		[HarmonyPatch(typeof(SimAndRenderScheduler.Sim4000msUpdater), nameof(SimAndRenderScheduler.Sim4000msUpdater.Update))]
		internal static class Sim4000msUpdater_Patch
		{
			private static bool Prefix(ISim4000ms updater) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsObjectPaused(updater);
		}

		// ---- 3. Non-generic Batch Updaters (AmountInstance, SolidTransferArm, ReachabilityMonitor, Rottable) ----

		[HarmonyPatch(typeof(AmountInstance), nameof(AmountInstance.BatchUpdate))]
		internal static class AmountInstance_BatchUpdate_Patch
		{
			private static readonly List<UpdateBucketWithUpdater<ISim200ms>.Entry> _filtered = new List<UpdateBucketWithUpdater<ISim200ms>.Entry>(512);

			private static void Prefix(ref List<UpdateBucketWithUpdater<ISim200ms>.Entry> amount_instances)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || amount_instances == null || amount_instances.Count == 0)
					return;

				_filtered.Clear();
				if (_filtered.Capacity < amount_instances.Count)
					_filtered.Capacity = amount_instances.Count;

				for (int i = 0; i < amount_instances.Count; i++)
				{
					var entry = amount_instances[i];
					if (entry.data is AmountInstance ai && ai.gameObject != null && WorldTimelineService.IsGameObjectPaused(ai.gameObject))
						continue;
					_filtered.Add(entry);
				}
				amount_instances = _filtered;
			}
		}

		[HarmonyPatch(typeof(SolidTransferArm), nameof(SolidTransferArm.BatchUpdate))]
		internal static class SolidTransferArm_BatchUpdate_Patch
		{
			private static readonly List<UpdateBucketWithUpdater<ISim1000ms>.Entry> _filtered = new List<UpdateBucketWithUpdater<ISim1000ms>.Entry>(64);

			private static void Prefix(ref List<UpdateBucketWithUpdater<ISim1000ms>.Entry> solid_transfer_arms)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || solid_transfer_arms == null || solid_transfer_arms.Count == 0)
					return;

				_filtered.Clear();
				for (int i = 0; i < solid_transfer_arms.Count; i++)
				{
					var entry = solid_transfer_arms[i];
					if (entry.data is Component c && WorldTimelineService.IsComponentPaused(c))
						continue;
					_filtered.Add(entry);
				}
				solid_transfer_arms = _filtered;
			}
		}

		[HarmonyPatch(typeof(ReachabilityMonitor.UpdateReachabilityCB), nameof(ReachabilityMonitor.UpdateReachabilityCB.Update))]
		internal static class ReachabilityMonitor_Patch
		{
			private static bool Prefix(ReachabilityMonitor.Instance smi) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsStateMachinePaused(smi);
		}

		[HarmonyPatch(typeof(Rottable.RotCB), nameof(Rottable.RotCB.Update))]
		internal static class Rottable_RotCB_Patch
		{
			private static bool Prefix(Rottable.Instance smi) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsStateMachinePaused(smi);
		}

		// ---- 4. StateMachineUpdater.BucketGroup.AdvanceOneSubTick (NON-GENERIC, skips paused StateMachine buckets!) ----

		[HarmonyPatch(typeof(StateMachineUpdater.BucketGroup), nameof(StateMachineUpdater.BucketGroup.AdvanceOneSubTick))]
		internal static class BucketGroup_AdvanceOneSubTick_Patch
		{
			private static bool Prefix(StateMachineUpdater.BucketGroup __instance, float dt)
			{
				if (!WorldTimelineService.HasAnyPausedWorld)
					return true;

				// Only filter sim bucket groups; render bucket groups keep running so UI/camera stays responsive.
				if (__instance.updateRate == UpdateRate.RENDER_EVERY_TICK
					|| __instance.updateRate == UpdateRate.RENDER_200ms
					|| __instance.updateRate == UpdateRate.RENDER_1000ms)
				{
					return true;
				}

				var frameBuckets = __instance.bucketFrames[__instance.nextUpdateIndex];
				for (int b = 0; b < frameBuckets.Count; b++)
				{
					var bucket = frameBuckets[b];
					if (bucket.count <= 0)
						continue;

					if (bucket is UpdateBucketWithUpdater<StateMachine.Instance> smBucket)
					{
						UpdateStateMachineBucketFiltered(smBucket, dt);
					}
					else
					{
						// ISim* buckets are already filtered by Sim*Updater & BatchUpdate patches above.
						bucket.Update(dt);
					}
				}

				__instance.nextUpdateIndex = (__instance.nextUpdateIndex + 1) % __instance.bucketFrames.Count;
				return false;
			}

			private static void UpdateStateMachineBucketFiltered(UpdateBucketWithUpdater<StateMachine.Instance> bucket, float dt)
			{
				if (KMonoBehaviour.isLoadingScene)
					return;

				var entries = bucket.entries;
				if (bucket.pendingRemovals != null && bucket.pendingRemovals.Count > 0)
				{
					for (int r = 0; r < bucket.pendingRemovals.Count; r++)
						entries.Free(bucket.pendingRemovals[r]);
					bucket.pendingRemovals.Clear();
				}

				var dataList = entries.GetDataList();
				if (bucket.batch_update_delegate != null)
				{
					// Rare batch SM updater: fall back to filtered list.
					var active = new List<UpdateBucketWithUpdater<StateMachine.Instance>.Entry>(dataList.Count);
					for (int i = 0; i < dataList.Count; i++)
					{
						var e = dataList[i];
						if (e.data != null && WorldTimelineService.IsStateMachinePaused(e.data))
							continue;
						active.Add(e);
					}
					bucket.batch_update_delegate(active, dt);
					return;
				}

				for (int i = 0; i < dataList.Count; i++)
				{
					var entry = dataList[i];
					if (entry.updater == null)
						continue;
					if (entry.data != null && WorldTimelineService.IsStateMachinePaused(entry.data))
						continue;
					entry.updater.Update(entry.data, dt + entry.lastUpdateTime);
					entry.lastUpdateTime = 0f;
					dataList[i] = entry;
				}
			}
		}

		// ---- 5. GameScheduler / Scheduler: hold due callbacks for paused worlds instead of firing ----

		[HarmonyPatch(typeof(Scheduler), nameof(Scheduler.Update))]
		internal static class Scheduler_Update_Patch
		{
			private static bool Prefix(Scheduler __instance)
			{
				if (!WorldTimelineService.HasAnyPausedWorld)
					return true;
				if (__instance == null || __instance.Count == 0 || __instance.clock == null)
					return true;

				// Only filter the game-clock scheduler (GameScheduler.Instance.scheduler), not real-time UI schedulers!
				var gameSched = GameScheduler.Instance?.GetScheduler();
				if (gameSched == null || !ReferenceEquals(__instance, gameSched))
					return true;

				double now = __instance.clock.GetTimeAsDouble();
				if (now == __instance.previousTime)
					return false;
				__instance.previousTime = now;

				while (__instance.entries.Count > 0)
				{
					var top = __instance.entries.Peek();
					if (top.Key > now)
						break;
					__instance.entries.Dequeue();
					var entry = top.Value;
					if (entry.callback == null)
						continue;

					int wid = WorldTimelineService.TryResolveSchedulerEntryWorldId(entry);
					if (wid >= 0 && WorldTimelineService.IsWorldPaused(wid))
					{
						WorldTimelineService.SuspendSchedulerEntry(wid, entry, top.Key);
						continue;
					}
					entry.callback(entry.callbackData);
				}
				return false;
			}
		}

		// ---- 6. ConduitFlow (Gas & Liquid) & SolidConduitFlow & ConduitDiseaseManager ----

		[HarmonyPatch(typeof(ConduitFlow), nameof(ConduitFlow.Sim200ms))]
		internal static class ConduitFlow_Sim200ms_Patch
		{
			private sealed class SavedState
			{
				public List<ConduitFlow.Network> HiddenNetworks;
				public List<ConduitFlow.ConduitUpdater> HiddenUpdaters;
			}

			private static void Prefix(ConduitFlow __instance, out SavedState __state)
			{
				__state = null;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance == null)
					return;

				List<ConduitFlow.Network> hiddenNets = null;
				if (__instance.networks != null)
				{
					for (int i = __instance.networks.Count - 1; i >= 0; i--)
					{
						var net = __instance.networks[i];
						if (net.cells != null && net.cells.Count > 0 && WorldTimelineService.IsCellPaused(net.cells[0]))
						{
							hiddenNets ??= new List<ConduitFlow.Network>();
							hiddenNets.Add(net);
							__instance.networks.RemoveAt(i);
						}
					}
				}

				List<ConduitFlow.ConduitUpdater> hiddenUpd = null;
				if (__instance.conduitUpdaters != null)
				{
					for (int i = __instance.conduitUpdaters.Count - 1; i >= 0; i--)
					{
						var upd = __instance.conduitUpdaters[i];
						if (upd.callback != null && WorldTimelineService.IsObjectPaused(upd.callback.Target))
						{
							hiddenUpd ??= new List<ConduitFlow.ConduitUpdater>();
							hiddenUpd.Add(upd);
							__instance.conduitUpdaters.RemoveAt(i);
						}
					}
				}

				if (hiddenNets != null || hiddenUpd != null)
					__state = new SavedState { HiddenNetworks = hiddenNets, HiddenUpdaters = hiddenUpd };
			}

			private static void Finalizer(ConduitFlow __instance, SavedState __state)
			{
				if (__state == null || __instance == null)
					return;
				if (__state.HiddenNetworks != null)
				{
					for (int i = __state.HiddenNetworks.Count - 1; i >= 0; i--)
						__instance.networks.Add(__state.HiddenNetworks[i]);
				}
				if (__state.HiddenUpdaters != null)
				{
					for (int i = __state.HiddenUpdaters.Count - 1; i >= 0; i--)
						__instance.conduitUpdaters.Add(__state.HiddenUpdaters[i]);
					__instance.dirtyConduitUpdaters = true;
				}
			}
		}

		[HarmonyPatch(typeof(SolidConduitFlow), nameof(SolidConduitFlow.Sim200ms))]
		internal static class SolidConduitFlow_Sim200ms_Patch
		{
			private sealed class SavedState
			{
				public List<List<SolidConduitFlow.Conduit>> HiddenPaths;
				public List<SolidConduitFlow.ConduitUpdater> HiddenUpdaters;
			}

			private static void Prefix(SolidConduitFlow __instance, out SavedState __state)
			{
				__state = null;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance == null)
					return;

				List<List<SolidConduitFlow.Conduit>> hiddenPaths = null;
				if (__instance.pathList != null)
				{
					for (int i = __instance.pathList.Count - 1; i >= 0; i--)
					{
						var path = __instance.pathList[i];
						if (path != null && path.Count > 0)
						{
							int cell = __instance.soaInfo.GetCell(path[0].idx);
							if (WorldTimelineService.IsCellPaused(cell))
							{
								hiddenPaths ??= new List<List<SolidConduitFlow.Conduit>>();
								hiddenPaths.Add(path);
								__instance.pathList.RemoveAt(i);
							}
						}
					}
				}

				List<SolidConduitFlow.ConduitUpdater> hiddenUpd = null;
				if (__instance.conduitUpdaters != null)
				{
					for (int i = __instance.conduitUpdaters.Count - 1; i >= 0; i--)
					{
						var upd = __instance.conduitUpdaters[i];
						if (upd.callback != null && WorldTimelineService.IsObjectPaused(upd.callback.Target))
						{
							hiddenUpd ??= new List<SolidConduitFlow.ConduitUpdater>();
							hiddenUpd.Add(upd);
							__instance.conduitUpdaters.RemoveAt(i);
						}
					}
				}

				if (hiddenPaths != null || hiddenUpd != null)
					__state = new SavedState { HiddenPaths = hiddenPaths, HiddenUpdaters = hiddenUpd };
			}

			private static void Finalizer(SolidConduitFlow __instance, SavedState __state)
			{
				if (__state == null || __instance == null)
					return;
				if (__state.HiddenPaths != null)
				{
					for (int i = __state.HiddenPaths.Count - 1; i >= 0; i--)
						__instance.pathList.Add(__state.HiddenPaths[i]);
				}
				if (__state.HiddenUpdaters != null)
				{
					for (int i = __state.HiddenUpdaters.Count - 1; i >= 0; i--)
						__instance.conduitUpdaters.Add(__state.HiddenUpdaters[i]);
					__instance.dirtyConduitUpdaters = true;
				}
			}
		}

		[HarmonyPatch(typeof(ConduitDiseaseManager), nameof(ConduitDiseaseManager.Sim200ms))]
		internal static class ConduitDiseaseManager_Sim200ms_Patch
		{
			private static void Prefix(ConduitDiseaseManager __instance, out List<(int idx, ConduitDiseaseManager.Data saved)> __state)
			{
				__state = null;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance == null || __instance.temperatureManager == null)
					return;
				var data = __instance.data;
				if (data == null || data.Count == 0)
					return;
				var ctm = __instance.temperatureManager;
				for (int i = 0; i < data.Count; i++)
				{
					var d = data[i];
					if (d.diseaseIdx == byte.MaxValue || !d.temperatureHandle.IsValid())
						continue;
					int hIdx = Sim.GetHandleIndex(d.temperatureHandle.index);
					if (ctm.conduitInfo == null || hIdx < 0 || hIdx >= ctm.conduitInfo.Length)
						continue;
					var ci = ctm.conduitInfo[hIdx];
					var flow = Conduit.GetFlowManager(ci.type);
					if (flow == null || ci.idx < 0 || ci.idx >= flow.soaInfo.NumEntries)
						continue;
					int cell = flow.soaInfo.GetCell(ci.idx);
					if (WorldTimelineService.IsCellPaused(cell))
					{
						__state ??= new List<(int, ConduitDiseaseManager.Data)>();
						__state.Add((i, d));
					}
				}
			}

			private static void Postfix(ConduitDiseaseManager __instance, List<(int idx, ConduitDiseaseManager.Data saved)> __state)
			{
				if (__state == null || __instance?.data == null)
					return;
				for (int i = 0; i < __state.Count; i++)
				{
					var (idx, saved) = __state[i];
					if (idx < __instance.data.Count)
						__instance.data[idx] = saved;
				}
			}
		}

		// ---- 7. Power (EnergySim & CircuitManager) & LogicCircuitManager ----

		[HarmonyPatch(typeof(EnergySim), nameof(EnergySim.EnergySim200ms))]
		internal static class EnergySim_EnergySim200ms_Patch
		{
			private static bool Prefix(EnergySim __instance, float dt)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || __instance == null)
					return true;

				foreach (var g in __instance.generators)
					if (g != null && !WorldTimelineService.IsComponentPaused(g))
						g.EnergySim200ms(dt);
				foreach (var mg in __instance.manualGenerators)
					if (mg != null && !WorldTimelineService.IsComponentPaused(mg))
						mg.EnergySim200ms(dt);
				foreach (var b in __instance.batteries)
					if (b != null && !WorldTimelineService.IsComponentPaused(b))
						b.EnergySim200ms(dt);
				foreach (var c in __instance.energyConsumers)
					if (c != null && !WorldTimelineService.IsComponentPaused(c))
						c.EnergySim200ms(dt);
				return false;
			}
		}

		[HarmonyPatch(typeof(CircuitManager), nameof(CircuitManager.Sim200msLast))]
		internal static class CircuitManager_Sim200msLast_Patch
		{
			private static readonly List<Generator> EmptyGens = new List<Generator>(0);
			private static readonly List<IEnergyConsumer> EmptyCons = new List<IEnergyConsumer>(0);
			private static readonly List<Battery> EmptyBats = new List<Battery>(0);
			private static readonly List<Battery> EmptyInT = new List<Battery>(0);
			private static readonly List<Generator> EmptyOutT = new List<Generator>(0);

			private struct SavedCircuit
			{
				public int Index;
				public List<Generator> Gens;
				public List<IEnergyConsumer> Cons;
				public List<Battery> Bats;
				public List<Battery> InT;
				public List<Generator> OutT;
			}

			private static void Prefix(CircuitManager __instance, out List<SavedCircuit> __state)
			{
				__state = null;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance?.circuitInfo == null)
					return;

				for (int i = 0; i < __instance.circuitInfo.Count; i++)
				{
					var ci = __instance.circuitInfo[i];
					if (!IsCircuitInPausedWorld(ci))
						continue;
					__state ??= new List<SavedCircuit>();
					__state.Add(new SavedCircuit
					{
						Index = i,
						Gens = ci.generators,
						Cons = ci.consumers,
						Bats = ci.batteries,
						InT = ci.inputTransformers,
						OutT = ci.outputTransformers,
					});
					ci.generators = EmptyGens;
					ci.consumers = EmptyCons;
					ci.batteries = EmptyBats;
					ci.inputTransformers = EmptyInT;
					ci.outputTransformers = EmptyOutT;
					__instance.circuitInfo[i] = ci;
				}
			}

			private static void Finalizer(CircuitManager __instance, List<SavedCircuit> __state)
			{
				if (__state == null || __instance?.circuitInfo == null)
					return;
				for (int i = 0; i < __state.Count; i++)
				{
					var s = __state[i];
					if (s.Index >= __instance.circuitInfo.Count)
						continue;
					var ci = __instance.circuitInfo[s.Index];
					ci.generators = s.Gens;
					ci.consumers = s.Cons;
					ci.batteries = s.Bats;
					ci.inputTransformers = s.InT;
					ci.outputTransformers = s.OutT;
					__instance.circuitInfo[s.Index] = ci;
				}
			}

			private static bool IsCircuitInPausedWorld(CircuitManager.CircuitInfo ci)
			{
				if (ci.generators != null && ci.generators.Count > 0 && ci.generators[0] != null)
					return WorldTimelineService.IsComponentPaused(ci.generators[0]);
				if (ci.batteries != null && ci.batteries.Count > 0 && ci.batteries[0] != null)
					return WorldTimelineService.IsComponentPaused(ci.batteries[0]);
				if (ci.consumers != null && ci.consumers.Count > 0 && ci.consumers[0] is Component c && c != null)
					return WorldTimelineService.IsComponentPaused(c);
				if (ci.inputTransformers != null && ci.inputTransformers.Count > 0 && ci.inputTransformers[0] != null)
					return WorldTimelineService.IsComponentPaused(ci.inputTransformers[0]);
				if (ci.outputTransformers != null && ci.outputTransformers.Count > 0 && ci.outputTransformers[0] != null)
					return WorldTimelineService.IsComponentPaused(ci.outputTransformers[0]);
				return false;
			}
		}

		// ---- 8. Brains (Duplicants & Critters), FallingWater, BubbleManager, UnstableGround, WorldDamage, PlantElementAbsorbers ----

		[HarmonyPatch(typeof(Brain), nameof(Brain.UpdateBrain))]
		internal static class Brain_UpdateBrain_Patch
		{
			private static bool Prefix(Brain __instance) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsComponentPaused(__instance);
		}

		[HarmonyPatch(typeof(FallingWater), nameof(FallingWater.UpdateParticles))]
		internal static class FallingWater_UpdateParticles_Patch
		{
			private static void Prefix(FallingWater __instance, out List<(FallingWater.ParticlePhysics p, FallingWater.ParticleProperties prop)> __state)
			{
				__state = null;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance?.physics == null || __instance.physics.Count == 0)
					return;
				for (int i = __instance.physics.Count - 1; i >= 0; i--)
				{
					if (WorldTimelineService.IsPositionPaused(__instance.physics[i].position))
					{
						__state ??= new List<(FallingWater.ParticlePhysics, FallingWater.ParticleProperties)>();
						__state.Add((__instance.physics[i], __instance.particleProperties[i]));
						__instance.physics.RemoveAt(i);
						__instance.particleProperties.RemoveAt(i);
					}
				}
			}

			private static void Finalizer(FallingWater __instance, List<(FallingWater.ParticlePhysics p, FallingWater.ParticleProperties prop)> __state)
			{
				if (__state == null || __instance == null)
					return;
				for (int i = __state.Count - 1; i >= 0; i--)
				{
					__instance.physics.Add(__state[i].p);
					__instance.particleProperties.Add(__state[i].prop);
				}
			}
		}

		[HarmonyPatch(typeof(UnstableGroundManager), nameof(UnstableGroundManager.Update))]
		internal static class UnstableGroundManager_Update_Patch
		{
			private static void Prefix(UnstableGroundManager __instance, out List<GameObject> __state)
			{
				__state = null;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance?.fallingObjects == null || __instance.fallingObjects.Count == 0)
					return;
				for (int i = __instance.fallingObjects.Count - 1; i >= 0; i--)
				{
					var go = __instance.fallingObjects[i];
					if (go != null && WorldTimelineService.IsGameObjectPaused(go))
					{
						__state ??= new List<GameObject>();
						__state.Add(go);
						__instance.fallingObjects.RemoveAt(i);
					}
				}
			}

			private static void Finalizer(UnstableGroundManager __instance, List<GameObject> __state)
			{
				if (__state == null || __instance?.fallingObjects == null)
					return;
				for (int i = __state.Count - 1; i >= 0; i--)
					__instance.fallingObjects.Add(__state[i]);
			}
		}

		[HarmonyPatch(typeof(PlantElementAbsorbers), nameof(PlantElementAbsorbers.Sim200ms))]
		internal static class PlantElementAbsorbers_Sim200ms_Patch
		{
			private struct SavedAbsorber
			{
				public int Idx;
				public float LocalRate;
				public float[] ConsumedRates;
			}

			private static void Prefix(PlantElementAbsorbers __instance, out List<SavedAbsorber> __state)
			{
				__state = null;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance == null)
					return;
				var list = __instance.data;
				if (list == null || list.Count == 0)
					return;
				for (int i = 0; i < list.Count; i++)
				{
					var item = list[i];
					if (item.storage != null && WorldTimelineService.IsComponentPaused(item.storage))
					{
						__state ??= new List<SavedAbsorber>();
						float[] subRates = null;
						if (item.consumedElements != null && item.consumedElements.Length > 0)
						{
							subRates = new float[item.consumedElements.Length];
							for (int k = 0; k < item.consumedElements.Length; k++)
							{
								subRates[k] = item.consumedElements[k].massConsumptionRate;
								item.consumedElements[k].massConsumptionRate = 0f;
							}
						}
						__state.Add(new SavedAbsorber
						{
							Idx = i,
							LocalRate = item.localInfo.massConsumptionRate,
							ConsumedRates = subRates,
						});
						item.localInfo.massConsumptionRate = 0f;
						list[i] = item;
					}
				}
			}

			private static void Finalizer(PlantElementAbsorbers __instance, List<SavedAbsorber> __state)
			{
				if (__state == null || __instance?.data == null)
					return;
				for (int i = 0; i < __state.Count; i++)
				{
					var saved = __state[i];
					if (saved.Idx < __instance.data.Count)
					{
						var item = __instance.data[saved.Idx];
						item.localInfo.massConsumptionRate = saved.LocalRate;
						if (saved.ConsumedRates != null && item.consumedElements != null)
						{
							int n = Math.Min(saved.ConsumedRates.Length, item.consumedElements.Length);
							for (int k = 0; k < n; k++)
								item.consumedElements[k].massConsumptionRate = saved.ConsumedRates[k];
						}
						__instance.data[saved.Idx] = item;
					}
				}
			}
		}

		// ---- 9. Animations freeze cleanly on paused worlds (still rendered statically!) ----

		[HarmonyPatch(typeof(KBatchedAnimUpdater), nameof(KBatchedAnimUpdater.UpdateRegisteredAnims))]
		internal static class KBatchedAnimUpdater_Patch
		{
			private static readonly List<KBatchedAnimController> _filtered = new List<KBatchedAnimController>(256);

			private static void Prefix(ref List<KBatchedAnimController> list)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || list == null || list.Count == 0)
					return;

				_filtered.Clear();
				if (_filtered.Capacity < list.Count)
					_filtered.Capacity = list.Count;

				for (int i = 0; i < list.Count; i++)
				{
					var anim = list[i];
					if (anim != null && WorldTimelineService.IsComponentPaused(anim))
						continue;
					_filtered.Add(anim);
				}
				list = _filtered;
			}
		}

		// ---- 10. Suppress NewDay / Nighttime / NewBlock events targeting paused WorldContainers ----

		[HarmonyPatch(typeof(KMonoBehaviour), nameof(KMonoBehaviour.Trigger), new[] { typeof(int), typeof(object) })]
		internal static class WorldContainer_ClockEventSuppression_Patch
		{
			private static bool Prefix(KMonoBehaviour __instance, int hash)
			{
				if (!WorldTimelineService.HasAnyPausedWorld)
					return true;
				if (hash != (int)GameHashes.NewDay && hash != (int)GameHashes.Nighttime && hash != (int)GameHashes.NewBlock)
					return true;
				if (__instance is WorldContainer wc && WorldTimelineService.IsWorldPaused(wc.id))
					return false;
				return true;
			}
		}

		// ---- 11. Block incoming rocket landings onto a paused planet (holds in orbit safely!) ----

		[HarmonyPatch(typeof(Clustercraft), nameof(Clustercraft.CanLandAtAsteroid))]
		internal static class Clustercraft_CanLandAtAsteroid_Patch
		{
			private static void Postfix(AxialI location, ref bool __result)
			{
				if (!__result || !WorldTimelineService.HasAnyPausedWorld || ClusterGrid.Instance == null)
					return;
				var entity = ClusterGrid.Instance.GetVisibleEntityOfLayerAtCell(location, EntityLayer.Asteroid);
				if (entity != null && entity.TryGetComponent<WorldContainer>(out var wc) && WorldTimelineService.IsWorldPaused(wc.id))
					__result = false;
			}
		}

		[HarmonyPatch(typeof(Clustercraft), nameof(Clustercraft.CanLandAtPad))]
		internal static class Clustercraft_CanLandAtPad_Patch
		{
			private static void Postfix(LaunchPad pad, ref Clustercraft.PadLandingStatus __result, ref string failReason)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || pad == null)
					return;
				if (__result == Clustercraft.PadLandingStatus.CanLandImmediately && WorldTimelineService.IsComponentPaused(pad))
				{
					__result = Clustercraft.PadLandingStatus.CanNeverLand;
					failReason = "目标星球已暂停，解冻后方可着陆。";
				}
			}
		}

		// ---- 12. Temporarily restore frozen ConduitTemperatureManager masses during SaveLoader.Save ----

		[HarmonyPatch(typeof(SaveLoader), nameof(SaveLoader.Save), new[] { typeof(string), typeof(bool), typeof(bool) })]
		internal static class SaveLoader_Save_ConduitFreezeGuard_Patch
		{
			private static void Prefix() => WorldTimelineService.BeginSaveRestoreConduits();
			private static void Finalizer() => WorldTimelineService.EndSaveRefreezeConduits();
		}
	}
}
