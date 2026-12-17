using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using Klei.AI;
using ONI_Together.DebugTools;
using Shared.SharedUniverse;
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
		internal static void ClearStaticBuffers()
		{
			AmountInstance_BatchUpdate_Patch.ClearBuffer();
			SolidTransferArm_BatchUpdate_Patch.ClearBuffer();
			StructureTemperatureComponents_Sim200ms_Patch.ClearBuffer();
			DiseaseContainers_Sim200ms_Patch.ClearBuffer();
		}

		// ---- 1. Native C++ SimDLL activeRegions gating (freezes gases/liquids/heat/phase/disease/rad/7 SimComponents) ----

		[HarmonyPatch(typeof(SimMessages), nameof(SimMessages.NewGameFrame))]
		internal static class SimMessages_NewGameFrame_Patch
		{
			[HarmonyPrefix]
			private static bool Prefix(ref float elapsed_seconds, List<Game.SimActiveRegion> activeRegions)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || activeRegions == null || activeRegions.Count == 0)
					return true;

				// Never strip regions or swallow dt<=0 idle frames (Game.UnsafeSim200ms pairs NewGameFrame(0f) with StepTheSim(0f)).
				if (elapsed_seconds <= 0f)
					return true;

				var fallback = activeRegions[0];
				for (int i = activeRegions.Count - 1; i >= 0; i--)
				{
					var region = activeRegions[i].region;
					int sampleCell = Grid.XYToCell(region.first.x, region.first.y);
					if (!Grid.IsValidCell(sampleCell) || Grid.WorldIdx[sampleCell] == ClusterManager.INVALID_WORLD_IDX)
						sampleCell = Grid.XYToCell((region.first.x + region.second.x) / 2, (region.first.y + region.second.y) / 2);
					if (Grid.IsValidCell(sampleCell) && WorldTimelineService.IsCellPaused(sampleCell))
						activeRegions.RemoveAt(i);
				}

				// SimMessages.NewGameFrame asserts activeRegions.Count > 0 and uses stackalloc;
				// if all regions were paused, keep 1 fallback region and set elapsed_seconds = 0f so SimDLL advances 0s cleanly!
				if (activeRegions.Count == 0)
				{
					activeRegions.Add(fallback);
					elapsed_seconds = 0f;
				}
				return true;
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

			internal static void ClearBuffer() => _filtered.Clear();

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

			private static void Finalizer() => _filtered.Clear();
		}

		[HarmonyPatch(typeof(SolidTransferArm), nameof(SolidTransferArm.BatchUpdate))]
		internal static class SolidTransferArm_BatchUpdate_Patch
		{
			private static readonly List<UpdateBucketWithUpdater<ISim1000ms>.Entry> _filtered = new List<UpdateBucketWithUpdater<ISim1000ms>.Entry>(64);

			internal static void ClearBuffer() => _filtered.Clear();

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

			private static void Finalizer() => _filtered.Clear();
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

		// ---- 4. StateMachineUpdater.BucketGroup.AdvanceOneSubTick (NON-GENERIC Harmony patch, handles ALL closed UpdateBucketWithUpdater<SpecificSMI>!) ----

		[HarmonyPatch(typeof(StateMachineUpdater.BucketGroup), nameof(StateMachineUpdater.BucketGroup.AdvanceOneSubTick))]
		internal static class BucketGroup_AdvanceOneSubTick_Patch
		{
			// Per-closed-generic-type cache: maps UpdateBucketWithUpdater<DerivedSMI> -> strongly-typed filtered updater,
			// and non-StateMachine buckets (e.g. UpdateBucketWithUpdater<ISim200ms>) -> null (fall through to bucket.Update).
			private static readonly Dictionary<Type, Action<StateMachineUpdater.BaseUpdateBucket, float>> _typedSmBucketDispatchers =
				new Dictionary<Type, Action<StateMachineUpdater.BaseUpdateBucket, float>>(256);

			private static readonly MethodInfo _updateTypedSmBucketMethod =
				typeof(BucketGroup_AdvanceOneSubTick_Patch).GetMethod(
					nameof(UpdateTypedStateMachineBucket),
					BindingFlags.NonPublic | BindingFlags.Static);

			private static class TypedSmBucketBuffer<T> where T : StateMachine.Instance
			{
				public static readonly List<UpdateBucketWithUpdater<T>.Entry> Active = new List<UpdateBucketWithUpdater<T>.Entry>(64);
				public static readonly List<int> ActiveIndices = new List<int>(64);
				public static bool InUse;
			}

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

					var dispatcher = GetOrCreateSmDispatcher(bucket.GetType());
					if (dispatcher != null)
					{
						dispatcher(bucket, dt);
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

			private static Action<StateMachineUpdater.BaseUpdateBucket, float> GetOrCreateSmDispatcher(Type bucketType)
			{
				if (_typedSmBucketDispatchers.TryGetValue(bucketType, out var cached))
					return cached;

				Action<StateMachineUpdater.BaseUpdateBucket, float> resolved = null;
				try
				{
					resolved = WorldTimelineBucketDispatch.ResolveGenericSubtypeDispatcher<StateMachineUpdater.BaseUpdateBucket>(
						bucketType,
						typeof(UpdateBucketWithUpdater<>),
						typeof(StateMachine.Instance),
						_updateTypedSmBucketMethod);
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning($"[WorldTimeline] Failed to bind typed SM bucket dispatcher for {bucketType.FullName}: {ex.Message}");
				}

				_typedSmBucketDispatchers[bucketType] = resolved;
				return resolved;
			}

			private static void UpdateTypedStateMachineBucket<T>(StateMachineUpdater.BaseUpdateBucket rawBucket, float dt)
				where T : StateMachine.Instance
			{
				if (KMonoBehaviour.isLoadingScene)
					return;

				var bucket = (UpdateBucketWithUpdater<T>)rawBucket;
				var entries = bucket.entries;
				if (bucket.pendingRemovals != null && bucket.pendingRemovals.Count > 0)
				{
					for (int r = 0; r < bucket.pendingRemovals.Count; r++)
						entries.Free(bucket.pendingRemovals[r]);
					bucket.pendingRemovals.Clear();
				}

				var dataList = entries.GetDataList();
				int num = dataList.Count;
				if (bucket.batch_update_delegate != null)
				{
					bool useShared = !TypedSmBucketBuffer<T>.InUse;
					var active = useShared ? TypedSmBucketBuffer<T>.Active : new List<UpdateBucketWithUpdater<T>.Entry>(num);
					var activeIndices = useShared ? TypedSmBucketBuffer<T>.ActiveIndices : new List<int>(num);
					if (useShared)
					{
						TypedSmBucketBuffer<T>.InUse = true;
						active.Clear();
						activeIndices.Clear();
						if (active.Capacity < num) active.Capacity = num;
						if (activeIndices.Capacity < num) activeIndices.Capacity = num;
					}
					try
					{
						for (int i = 0; i < num; i++)
						{
							var e = dataList[i];
							if (e.data != null && WorldTimelineService.IsStateMachinePaused(e.data))
								continue;
							active.Add(e);
							activeIndices.Add(i);
						}
						if (active.Count > 0)
						{
							bucket.batch_update_delegate(active, dt);
							int writeBack = Math.Min(active.Count, activeIndices.Count);
							for (int k = 0; k < writeBack; k++)
							{
								int idx = activeIndices[k];
								if (idx < dataList.Count)
									dataList[idx] = active[k];
							}
						}
					}
					finally
					{
						if (useShared)
						{
							active.Clear();
							activeIndices.Clear();
							TypedSmBucketBuffer<T>.InUse = false;
						}
					}
					return;
				}

				for (int i = 0; i < num; i++)
				{
					var entry = dataList[i];
					if (entry.updater == null)
						continue;
					if (entry.data != null && WorldTimelineService.IsStateMachinePaused(entry.data))
						continue;
					// Vanilla UpdateBucketWithUpdater<T>.Update computes (dt - entry.lastUpdateTime) and resets lastUpdateTime = 0f.
					entry.updater.Update(entry.data, dt - entry.lastUpdateTime);
					entry.lastUpdateTime = 0f;
					dataList[i] = entry;
				}
			}
		}

		// ---- 5. GameScheduler / Scheduler: park paused-world callbacks and hold due callbacks instead of firing ----

		[HarmonyPatch(typeof(Scheduler), "Schedule", new[] { typeof(SchedulerEntry) })]
		internal static class Scheduler_ScheduleEntry_Patch
		{
			private static bool Prefix(Scheduler __instance, SchedulerEntry entry, ref SchedulerHandle __result)
			{
				if (!WorldTimelineService.HasAnyPausedWorld)
					return true;
				if (__instance == null || __instance.clock == null || entry.details == null || entry.details.callback == null)
					return true;

				var gameSched = GameScheduler.Instance?.GetScheduler();
				if (gameSched == null || !ReferenceEquals(__instance, gameSched))
					return true;

				int wid = WorldTimelineService.TryResolveSchedulerEntryWorldId(entry);
				if (wid >= 0 && WorldTimelineService.IsWorldPaused(wid) && !WorldTimelineService.IsCarePackageSchedulerEntry(entry))
				{
					double now = __instance.clock.GetTimeAsDouble();
					double remaining = Math.Max(0.0, entry.time - now);
					WorldTimelineService.SuspendNewSchedulerEntry(wid, entry, remaining);
					__result = new SchedulerHandle(__instance, entry);
					return false;
				}
				return true;
			}
		}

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

				// Match vanilla Scheduler.Update: snapshot entry count so 0-delay self-rescheduling callbacks cannot spin forever!
				int count = __instance.entries.Count;
				for (int i = 0; i < count && __instance.entries.Count > 0; i++)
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

		// ---- 5b. Stateless ConduitTemperatureManager freeze (SimDLL mass=0f, temperature=T preserved) ----

		[HarmonyPatch(typeof(ConduitTemperatureManager), nameof(ConduitTemperatureManager.SetData))]
		internal static class ConduitTemperatureManager_SetData_Patch
		{
			private static bool Prefix(ConduitTemperatureManager __instance, HandleVector<int>.Handle handle, ref ConduitFlow.ConduitContents contents)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || __instance == null || !handle.IsValid() || contents.mass <= 0f)
					return true;

				int hIdx = Sim.GetHandleIndex(handle.index);
				if (__instance.conduitInfo == null || hIdx < 0 || hIdx >= __instance.conduitInfo.Length)
					return true;
				var ci = __instance.conduitInfo[hIdx];
				var flow = Conduit.GetFlowManager(ci.type);
				if (flow?.soaInfo?.cells == null || ci.idx < 0 || ci.idx >= flow.soaInfo.cells.Count)
					return true;

				int cell = flow.soaInfo.GetCell(ci.idx);
				if (!WorldTimelineService.IsCellPaused(cell))
					return true;

				// Keep managed temperatures[hIdx] = contents.temperature (tooltips & saves read T intact!)
				// and pass mass = 0f with T preserved to native SimDLL (0x180003510 skips heat transfer & phase change while preserving outputTemperatures[hIdx] = T).
				// NEVER mutate ref contents.mass!
				__instance.temperatures[hIdx] = contents.temperature;
				ConduitTemperatureManager.ConduitTemperatureManager_Set(handle.index, contents.temperature, 0f, (int)contents.element);
				return false;
			}
		}

		[HarmonyPatch(typeof(ConduitFlow), nameof(ConduitFlow.RebuildConnections))]
		internal static class ConduitFlow_RebuildConnections_Patch
		{
			private static void Postfix(ConduitFlow __instance)
			{
				// SOAInfo.AddConduit invokes ConduitTemperatureManager.Allocate BEFORE cells.Add(cell),
				// so re-apply native SimDLL mass=0 freeze cleanly AFTER RebuildConnections finishes populating SOAInfo.
				if (!WorldTimelineService.HasAnyPausedWorld || __instance == null)
					return;
				WorldTimelineService.SyncNativeConduitFreezeStateForFlow(__instance);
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
					if (flow?.soaInfo?.cells == null || ci.idx < 0 || ci.idx >= flow.soaInfo.cells.Count)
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
				public float WattsUsed;
				public float MinBatteryPercentFull;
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
						WattsUsed = ci.wattsUsed,
						MinBatteryPercentFull = ci.minBatteryPercentFull,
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
					ci.wattsUsed = s.WattsUsed;
					ci.minBatteryPercentFull = s.MinBatteryPercentFull;
					__instance.circuitInfo[s.Index] = ci;
				}
			}

			internal static bool IsCircuitInPausedWorld(CircuitManager.CircuitInfo ci)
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

		[HarmonyPatch(typeof(CircuitManager), "CheckCircuitOverloaded")]
		internal static class CircuitManager_CheckCircuitOverloaded_Patch
		{
			private static bool Prefix(CircuitManager __instance, int id)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || __instance?.circuitInfo == null)
					return true;
				if (id >= 0 && id < __instance.circuitInfo.Count && CircuitManager_Sim200msLast_Patch.IsCircuitInPausedWorld(__instance.circuitInfo[id]))
					return false;
				return true;
			}
		}

		internal static class LogicCircuitPauseHelper
		{
			public static bool IsLogicNetworkPaused(LogicCircuitNetwork net)
			{
				if (net == null)
					return false;
				if (net.wireGroups != null)
				{
					for (int i = 0; i < net.wireGroups.Length; i++)
					{
						var grp = net.wireGroups[i];
						if (grp != null && grp.Count > 0 && grp[0] != null)
							return WorldTimelineService.IsComponentPaused(grp[0]);
					}
				}
				if (net.Senders != null && net.Senders.Count > 0 && net.Senders[0] != null)
					return WorldTimelineService.IsCellPaused(net.Senders[0].GetLogicCell());
				if (net.Receivers != null && net.Receivers.Count > 0 && net.Receivers[0] != null)
					return WorldTimelineService.IsCellPaused(net.Receivers[0].GetLogicCell());
				return false;
			}
		}

		[HarmonyPatch(typeof(LogicCircuitManager), "PropagateSignals")]
		internal static class LogicCircuitManager_PropagateSignals_Patch
		{
			private static bool Prefix(bool force_send_events)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || Game.Instance?.logicCircuitSystem == null)
					return true;

				var networks = Game.Instance.logicCircuitSystem.GetNetworks();
				for (int i = 0; i < networks.Count; i++)
				{
					if (networks[i] is LogicCircuitNetwork lcn && !LogicCircuitPauseHelper.IsLogicNetworkPaused(lcn))
						lcn.UpdateLogicValue();
				}
				for (int j = 0; j < networks.Count; j++)
				{
					if (networks[j] is LogicCircuitNetwork lcn && !LogicCircuitPauseHelper.IsLogicNetworkPaused(lcn))
						lcn.SendLogicEvents(force_send_events, lcn.id);
				}
				return false;
			}
		}

		[HarmonyPatch(typeof(LogicCircuitManager), "CheckCircuitOverloaded")]
		internal static class LogicCircuitManager_CheckCircuitOverloaded_Patch
		{
			private static bool Prefix(int id)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || Game.Instance?.logicCircuitSystem == null)
					return true;
				if (Game.Instance.logicCircuitSystem.GetNetworkByID(id) is LogicCircuitNetwork lcn && LogicCircuitPauseHelper.IsLogicNetworkPaused(lcn))
					return false;
				return true;
			}
		}

		[HarmonyPatch(typeof(LogicCircuitManager), "Refresh")]
		internal static class LogicCircuitManager_Refresh_Patch
		{
			private static void Prefix(LogicCircuitManager __instance, out System.Action __state)
			{
				__state = null;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance?.onLogicTick == null)
					return;
				var list = __instance.onLogicTick.GetInvocationList();
				bool anyPaused = false;
				for (int i = 0; i < list.Length; i++)
				{
					if (list[i].Target != null && WorldTimelineService.IsObjectPaused(list[i].Target))
					{
						anyPaused = true;
						break;
					}
				}
				if (!anyPaused)
					return;

				__state = __instance.onLogicTick;
				System.Action filtered = null;
				for (int i = 0; i < list.Length; i++)
				{
					if (list[i].Target == null || !WorldTimelineService.IsObjectPaused(list[i].Target))
						filtered += (System.Action)list[i];
				}
				__instance.onLogicTick = filtered;
			}

			private static void Finalizer(LogicCircuitManager __instance, System.Action __state)
			{
				if (__state != null && __instance != null)
					__instance.onLogicTick = __state;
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

		[HarmonyPatch(typeof(BubbleManager), nameof(BubbleManager.Sim33ms))]
		internal static class BubbleManager_Sim33ms_Patch
		{
			private static void Prefix(BubbleManager __instance, out List<KeyValuePair<BubbleManager.WorldArchetype, BubbleManager.InstanceData>> __state)
			{
				__state = null;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance?.bubbles == null || __instance.bubbles.Count == 0)
					return;

				foreach (var kv in __instance.bubbles)
				{
					if (WorldTimelineService.IsWorldPaused(kv.Key.worldIdx))
					{
						__state ??= new List<KeyValuePair<BubbleManager.WorldArchetype, BubbleManager.InstanceData>>();
						__state.Add(kv);
					}
				}
				if (__state != null)
				{
					for (int i = 0; i < __state.Count; i++)
						__instance.bubbles.Remove(__state[i].Key);
				}
			}

			private static void Finalizer(BubbleManager __instance, List<KeyValuePair<BubbleManager.WorldArchetype, BubbleManager.InstanceData>> __state)
			{
				if (__state == null || __instance?.bubbles == null)
					return;
				for (int i = 0; i < __state.Count; i++)
					__instance.bubbles[__state[i].Key] = __state[i].Value;
			}
		}

		[HarmonyPatch(typeof(WorldDamage), nameof(WorldDamage.ApplyDamage), new[] { typeof(int), typeof(float), typeof(int), typeof(WorldDamage.DamageType), typeof(string), typeof(string) })]
		internal static class WorldDamage_ApplyDamage_Patch
		{
			private static bool Prefix(int cell, ref float __result)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsCellPaused(cell))
					return true;
				__result = 0f;
				return false;
			}
		}

		[HarmonyPatch(typeof(GravityComponents), nameof(GravityComponents.FixedUpdate))]
		internal static class GravityComponents_FixedUpdate_Patch
		{
			private const float PausedSentinelOffset = 1000000f;

			private static void Prefix(GravityComponents __instance, out bool __state)
			{
				__state = false;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance?.data == null || __instance.data.Count == 0)
					return;
				var data = __instance.data;
				for (int i = 0; i < data.Count; i++)
				{
					var gc = data[i];
					if (gc.elapsedTime >= 0f && gc.transform != null && WorldTimelineService.IsGameObjectPaused(gc.transform.gameObject))
					{
						// GravityComponents.FixedUpdate skips items with elapsedTime < 0f; encoding original value inside the struct is 100% immune to swap-and-pop!
						gc.elapsedTime = -PausedSentinelOffset - gc.elapsedTime;
						data[i] = gc;
						__state = true;
					}
				}
			}

			private static void Finalizer(GravityComponents __instance, bool __state)
			{
				if (!__state || __instance?.data == null)
					return;
				var data = __instance.data;
				for (int i = 0; i < data.Count; i++)
				{
					var gc = data[i];
					if (gc.elapsedTime <= -(PausedSentinelOffset - 1f))
					{
						gc.elapsedTime = Math.Max(0f, -(gc.elapsedTime + PausedSentinelOffset));
						data[i] = gc;
					}
				}
			}
		}

		[HarmonyPatch(typeof(PlantElementAbsorbers), nameof(PlantElementAbsorbers.Sim200ms))]
		internal static class PlantElementAbsorbers_Sim200ms_Patch
		{
			private static bool Prefix(PlantElementAbsorbers __instance, float dt)
			{
				if (__instance == null)
					return true;

				// On multiplayer clients, ConduitConsumer.Consume and local storage chunk creation are
				// disabled so building storages mirror the host authoritatively. Letting PlantElementAbsorbers
				// drain HydroponicFarm / FarmTile / PlanterBox storages locally starves plants out from under
				// the host and leaves IrrigationMonitor / FertilizationMonitor stuck in red starved state.
				if (ONI_Together.Networking.MultiplayerSession.IsClientOrLoadingMultiplayer)
				{
					if (__instance.queuedRemoves != null && __instance.queuedRemoves.Count > 0)
					{
						for (int j = 0; j < __instance.queuedRemoves.Count; j++)
							__instance.Remove(__instance.queuedRemoves[j]);
						__instance.queuedRemoves.Clear();
					}
					return false;
				}

				if (!WorldTimelineService.HasAnyPausedWorld)
					return true;

				// Run exact vanilla loop while cleanly skipping paused plants without mutating shared consumedElements or breaking KCompactedVector swap-and-pop!
				int count = __instance.data.Count;
				__instance.updating = true;
				var pooledList = ListPool<PlantElementAbsorber.Planner.ConsumeCommand, PlantElementAbsorbers>.Allocate();
				try
				{
					for (int i = 0; i < count; i++)
					{
						PlantElementAbsorber value = __instance.data[i];
						if (value.storage != null && WorldTimelineService.IsComponentPaused(value.storage))
							continue;
						pooledList.Clear();
						if (!value.PlanConsume(dt, pooledList))
							continue;
						foreach (var item in pooledList)
						{
							item.primaryElement.Mass -= item.deltaMass;
							value.storage.Trigger(-1697596308, item.primaryElement.gameObject);
						}
						__instance.data[i] = value;
					}
				}
				finally
				{
					pooledList.Recycle();
					__instance.updating = false;
				}
				for (int j = 0; j < __instance.queuedRemoves.Count; j++)
					__instance.Remove(__instance.queuedRemoves[j]);
				__instance.queuedRemoves.Clear();
				return false;
			}
		}

		// ---- 8b. Global KComponentManagers & MonoBehaviour.Update() leaks on paused worlds ----

		/// <summary>
		/// Prevents active buildings on paused planets from injecting ExhaustHeat / ModifyBuildingEnergy into SimDLL
		/// every 200ms while SimDLL heat diffusion on that world is frozen (otherwise running buildings superheat
		/// their own tiles during pause).
		/// </summary>
		[HarmonyPatch(typeof(StructureTemperatureComponents), nameof(StructureTemperatureComponents.Sim200ms))]
		internal static class StructureTemperatureComponents_Sim200ms_Patch
		{
			private struct SavedHeader
			{
				public int Index;
				public bool Dirty;
				public bool IsActiveBuilding;
			}

			private static readonly List<SavedHeader> _sharedSaved = new List<SavedHeader>(256);
			private static bool _inUse;

			internal static void ClearBuffer()
			{
				_sharedSaved.Clear();
				_inUse = false;
			}

			private static void Prefix(StructureTemperatureComponents __instance, out List<SavedHeader> __state)
			{
				__state = null;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance == null)
					return;

				__instance.GetDataLists(out var headers, out var payloads);
				if (headers == null || payloads == null)
					return;

				int count = Math.Min(headers.Count, payloads.Count);
				List<SavedHeader> saved = null;
				bool useShared = !_inUse;
				for (int i = 0; i < count; i++)
				{
					var h = headers[i];
					if (!h.dirty && !h.isActiveBuilding)
						continue;

					var p = payloads[i];
					Component target = p.building != null ? (Component)p.building : p.primaryElement;
					if (target == null || !WorldTimelineService.IsComponentPaused(target))
						continue;

					if (saved == null)
					{
						if (useShared)
						{
							_inUse = true;
							_sharedSaved.Clear();
							saved = _sharedSaved;
						}
						else
						{
							saved = new List<SavedHeader>(32);
						}
					}

					saved.Add(new SavedHeader { Index = i, Dirty = h.dirty, IsActiveBuilding = h.isActiveBuilding });
					h.dirty = false;
					h.isActiveBuilding = false;
					headers[i] = h;
				}
				__state = saved;
			}

			private static void Finalizer(StructureTemperatureComponents __instance, List<SavedHeader> __state)
			{
				if (__state == null)
					return;
				try
				{
					if (__instance != null)
					{
						__instance.GetDataLists(out var headers, out _);
						if (headers != null)
						{
							for (int i = 0; i < __state.Count; i++)
							{
								var s = __state[i];
								if (s.Index < headers.Count)
								{
									var h = headers[s.Index];
									h.dirty = s.Dirty;
									h.isActiveBuilding = s.IsActiveBuilding;
									headers[s.Index] = h;
								}
							}
						}
					}
				}
				finally
				{
					if (ReferenceEquals(__state, _sharedSaved))
					{
						_sharedSaved.Clear();
						_inUse = false;
					}
				}
			}
		}

		/// <summary>
		/// Freezes germ growth/decay on items and buildings belonging to paused worlds inside DiseaseContainers.Sim200ms.
		/// </summary>
		[HarmonyPatch(typeof(DiseaseContainers), nameof(DiseaseContainers.Sim200ms))]
		internal static class DiseaseContainers_Sim200ms_Patch
		{
			private struct SavedDisease
			{
				public int Index;
				public byte DiseaseIdx;
			}

			private static readonly List<SavedDisease> _sharedSaved = new List<SavedDisease>(256);
			private static bool _inUse;

			internal static void ClearBuffer()
			{
				_sharedSaved.Clear();
				_inUse = false;
			}

			private static void Prefix(DiseaseContainers __instance, out List<SavedDisease> __state)
			{
				__state = null;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance == null)
					return;

				__instance.GetDataLists(out var headers, out _);
				if (headers == null)
					return;

				int count = headers.Count;
				List<SavedDisease> saved = null;
				bool useShared = !_inUse;
				for (int i = 0; i < count; i++)
				{
					var h = headers[i];
					if (h.diseaseIdx == byte.MaxValue || h.primaryElement == null)
						continue;
					if (!WorldTimelineService.IsComponentPaused(h.primaryElement))
						continue;

					if (saved == null)
					{
						if (useShared)
						{
							_inUse = true;
							_sharedSaved.Clear();
							saved = _sharedSaved;
						}
						else
						{
							saved = new List<SavedDisease>(32);
						}
					}

					saved.Add(new SavedDisease { Index = i, DiseaseIdx = h.diseaseIdx });
					h.diseaseIdx = byte.MaxValue;
					headers[i] = h;
				}
				__state = saved;
			}

			private static void Finalizer(DiseaseContainers __instance, List<SavedDisease> __state)
			{
				if (__state == null)
					return;
				try
				{
					if (__instance != null)
					{
						__instance.GetDataLists(out var headers, out _);
						if (headers != null)
						{
							for (int i = 0; i < __state.Count; i++)
							{
								var s = __state[i];
								if (s.Index < headers.Count)
								{
									var h = headers[s.Index];
									h.diseaseIdx = s.DiseaseIdx;
									headers[s.Index] = h;
								}
							}
						}
					}
				}
				finally
				{
					if (ReferenceEquals(__state, _sharedSaved))
					{
						_sharedSaved.Clear();
						_inUse = false;
					}
				}
			}
		}

		[HarmonyPatch(typeof(EffectArea), "Update")]
		internal static class EffectArea_Update_Patch
		{
			private static bool Prefix(EffectArea __instance) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsComponentPaused(__instance);
		}

		[HarmonyPatch(typeof(LogicMassSensor), "Update")]
		internal static class LogicMassSensor_Update_Patch
		{
			private static bool Prefix(LogicMassSensor __instance) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsComponentPaused(__instance);
		}

		[HarmonyPatch(typeof(DissolvingElementDiseaseEmitter), "Update")]
		internal static class DissolvingElementDiseaseEmitter_Update_Patch
		{
			private static bool Prefix(DissolvingElementDiseaseEmitter __instance) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsComponentPaused(__instance);
		}

		[HarmonyPatch(typeof(CreatureSimTemperatureTransfer), "Update")]
		internal static class CreatureSimTemperatureTransfer_Update_Patch
		{
			private static bool Prefix(CreatureSimTemperatureTransfer __instance) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsComponentPaused(__instance);
		}

		// ---- 9. Animations freeze cleanly on paused worlds (preserves list cleanup, UI anims, and paused blueprint forceRebuild!) ----

		[HarmonyPatch(typeof(KBatchedAnimUpdater), nameof(KBatchedAnimUpdater.UpdateRegisteredAnims))]
		internal static class KBatchedAnimUpdater_Patch
		{
			private static bool Prefix(List<KBatchedAnimController> list, float dt)
			{
				if (!WorldTimelineService.HasAnyPausedWorld || list == null || list.Count == 0)
					return true;

				for (int num = list.Count - 1; num >= 0; num--)
				{
					KBatchedAnimController ctrl = list[num];
					if (ctrl == null)
					{
						list[num] = list[list.Count - 1];
						list.RemoveAt(list.Count - 1);
					}
					else if (ctrl.updateRegistrationState != KBatchedAnimUpdater.RegistrationState.Registered)
					{
						ctrl.updateRegistrationState = KBatchedAnimUpdater.RegistrationState.Unregistered;
						list[num] = list[list.Count - 1];
						list.RemoveAt(list.Count - 1);
					}
					else if (ctrl.GetComponent<RectTransform>() == null && WorldTimelineService.IsComponentPaused(ctrl))
					{
						// Keep newly placed dig/build blueprint first-frame mesh submission working while paused without advancing animation time!
						if (ctrl.forceRebuild)
							ctrl.UpdateAnim(0f);
					}
					else if (ctrl.forceUseGameTime)
					{
						ctrl.UpdateAnim(Time.deltaTime);
					}
					else
					{
						ctrl.UpdateAnim(dt);
					}
				}
				return false;
			}
		}

		// ---- 10. Suppress schedule ticks & night-time germ checks for paused worlds (zero global Trigger hook overhead!) ----

		[HarmonyPatch(typeof(Schedule), nameof(Schedule.Tick))]
		internal static class Schedule_Tick_Patch
		{
			private static void Prefix(Schedule __instance, out List<Ref<Schedulable>> __state)
			{
				__state = null;
				// A per-planet tick (WorldClockService) only reaches duplicants on a running planet already.
				if (WorldClockService.TickWorld != WorldClockService.NoScope)
					return;
				if (!WorldTimelineService.HasAnyPausedWorld || __instance?.assigned == null || __instance.assigned.Count == 0)
					return;
				for (int i = __instance.assigned.Count - 1; i >= 0; i--)
				{
					var r = __instance.assigned[i];
					var schedulable = r?.Get();
					if (schedulable != null && WorldTimelineService.IsComponentPaused(schedulable))
					{
						__state ??= new List<Ref<Schedulable>>();
						__state.Add(r);
						__instance.assigned.RemoveAt(i);
					}
				}
			}

			private static void Finalizer(Schedule __instance, List<Ref<Schedulable>> __state)
			{
				if (__state == null || __instance?.assigned == null)
					return;
				for (int i = __state.Count - 1; i >= 0; i--)
					__instance.assigned.Add(__state[i]);
			}
		}

		[HarmonyPatch(typeof(GermExposureMonitor.Instance), "OnNightTime")]
		internal static class GermExposureMonitor_OnNightTime_Patch
		{
			private static bool Prefix(GermExposureMonitor.Instance __instance) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsStateMachinePaused(__instance);
		}

		// ---- 10b. Pre-StartSM rollback timestamp shifts (prevents morale purge & wrong geyser phase on rollback load!) ----

		[HarmonyPatch(typeof(Geyser), "OnSpawn")]
		internal static class Geyser_OnSpawn_Patch
		{
			private static void Prefix(Geyser __instance)
			{
				if (__instance == null || GameClock.Instance == null)
					return;
				int wid = __instance.GetMyWorldId();
				if (WorldTimelineService.TryTakePreSpawnRollbackShift(__instance, wid, out double shift))
				{
					float minShift = -GameClock.Instance.GetTime();
					__instance.serializedTimeShift = Mathf.Max(__instance.serializedTimeShift - (float)shift, minShift);
				}
			}
		}

		[HarmonyPatch(typeof(RecreationTimeMonitor.Instance), nameof(RecreationTimeMonitor.Instance.StartSM))]
		internal static class RecreationTimeMonitor_StartSM_Patch
		{
			private static void Prefix(RecreationTimeMonitor.Instance __instance)
			{
				if (__instance?.moraleAddedTimes == null || __instance.moraleAddedTimes.Count == 0)
					return;
				int wid = WorldTimelineService.TryResolveWorldId(__instance);
				if (WorldTimelineService.TryTakePreSpawnRollbackShift(__instance, wid, out double shift))
				{
					float deltaF = (float)shift;
					for (int i = 0; i < __instance.moraleAddedTimes.Count; i++)
						__instance.moraleAddedTimes[i] += deltaF;
				}
			}
		}

		// ---- 11. Hold incoming meteors/impactors & rocket landings targeting a paused planet ----

		[HarmonyPatch(typeof(ClusterTraveler), nameof(ClusterTraveler.Sim200ms))]
		internal static class ClusterTraveler_Sim200ms_Patch
		{
			private static bool Prefix(ClusterTraveler __instance) =>
				!WorldTimelineService.HasAnyPausedWorld || !WorldTimelineService.IsComponentPaused(__instance);
		}

		[HarmonyPatch(typeof(Clustercraft), nameof(Clustercraft.CanLandAtAsteroid))]
		internal static class Clustercraft_CanLandAtAsteroid_Patch
		{
			private static void Postfix(AxialI location, bool mustLandImmediately, ref bool __result)
			{
				if (!__result || !mustLandImmediately || !WorldTimelineService.HasAnyPausedWorld || ClusterGrid.Instance == null)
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
					// CanLandEventually keeps the rocket safely holding in orbit & lets players pre-select pads without false Stranded warnings.
					__result = Clustercraft.PadLandingStatus.CanLandEventually;
					failReason = "目标星球已暂停，解冻后自动着陆。";
				}
			}
		}

		// ---- 12. Flush accrued pause debt to persisted fields before SaveLoader.Save (Save-While-Paused safety!) ----

		[HarmonyPatch(typeof(SaveLoader), nameof(SaveLoader.Save), new[] { typeof(string), typeof(bool), typeof(bool) })]
		internal static class SaveLoader_Save_PreFlushPausedWorlds_Patch
		{
			private static void Prefix() => WorldTimelineService.OnBeforeSaveFlushPausedWorlds();
		}
	}
}
