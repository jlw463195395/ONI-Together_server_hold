using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Rewrites GameClock day-phase calls inside vanilla methods to WorldClockService shims. Patching the tiny GameClock
	/// getters themselves would miss every caller the JIT inlined them into; rewriting the callers cannot be bypassed.
	/// </summary>
	internal static class WorldClockIl
	{
		private const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;

		private static readonly MethodInfo CyclePct = AccessTools.Method(typeof(GameClock), nameof(GameClock.GetCurrentCycleAsPercentage));
		private static readonly MethodInfo TimeInCycle = AccessTools.Method(typeof(GameClock), nameof(GameClock.GetTimeSinceStartOfCycle));
		private static readonly MethodInfo IsNight = AccessTools.Method(typeof(GameClock), nameof(GameClock.IsNighttime));
		private static readonly MethodInfo Cycle = AccessTools.Method(typeof(GameClock), nameof(GameClock.GetCycle));
		private static readonly MethodInfo CurrentCycle = AccessTools.Method(typeof(GameUtil), nameof(GameUtil.GetCurrentCycle));

		private static MethodInfo Shim(string name) => AccessTools.Method(typeof(WorldClockService), name);

		/// <summary>Every method of <paramref name="owners"/> and their nested (compiler-generated) types that reads the day phase.</summary>
		public static IEnumerable<MethodBase> FindPhaseCallers(IEnumerable<Type> owners)
		{
			var seen = new HashSet<MethodBase>();
			foreach (var owner in owners)
			{
				foreach (var method in MethodsOf(owner, 0))
				{
					if (ReadsPhase(method) && seen.Add(method))
						yield return method;
				}
			}
		}

		private static IEnumerable<MethodInfo> MethodsOf(Type type, int depth)
		{
			if (type == null || depth > 4 || type.ContainsGenericParameters)
				yield break;
			foreach (var m in type.GetMethods(All))
			{
				if (!m.IsAbstract && !m.ContainsGenericParameters && m.GetMethodBody() != null)
					yield return m;
			}
			foreach (var nested in type.GetNestedTypes(All))
			{
				foreach (var m in MethodsOf(nested, depth + 1))
					yield return m;
			}
		}

		private static bool ReadsPhase(MethodBase method)
		{
			try
			{
				foreach (var op in PatchProcessor.ReadMethodBody(method))
				{
					if (op.Value is MethodInfo mi && (mi == CyclePct || mi == TimeInCycle || mi == IsNight))
						return true;
				}
			}
			catch (Exception)
			{
				// Unreadable body: leave the method alone.
			}
			return false;
		}

		private static bool IsCtxType(Type t)
			=> t != null && !t.IsValueType && !t.IsByRef
				&& (typeof(StateMachine.Instance).IsAssignableFrom(t) || typeof(Component).IsAssignableFrom(t) || t == typeof(GameObject));

		/// <summary>The argument that names the entity (this, or the first state-machine / component parameter); -1 if none.</summary>
		private static int CtxArg(MethodBase method)
		{
			int offset = method.IsStatic ? 0 : 1;
			if (!method.IsStatic && IsCtxType(method.DeclaringType))
				return 0;
			var ps = method.GetParameters();
			for (int i = 0; i < ps.Length; i++)
			{
				if (IsCtxType(ps[i].ParameterType))
					return i + offset;
			}
			return -1;
		}

		private static CodeInstruction LoadArg(int index)
		{
			switch (index)
			{
				case 0: return new CodeInstruction(OpCodes.Ldarg_0);
				case 1: return new CodeInstruction(OpCodes.Ldarg_1);
				case 2: return new CodeInstruction(OpCodes.Ldarg_2);
				case 3: return new CodeInstruction(OpCodes.Ldarg_3);
				default: return new CodeInstruction(OpCodes.Ldarg_S, (byte)index);
			}
		}

		private static bool IsCall(CodeInstruction ins, out MethodInfo mi)
		{
			mi = ins.operand as MethodInfo;
			return mi != null && (ins.opcode == OpCodes.Call || ins.opcode == OpCodes.Callvirt);
		}

		/// <summary>Entity methods: the planet of the entity argument (or the open scope when there is none).</summary>
		public static IEnumerable<CodeInstruction> RewriteEntity(IEnumerable<CodeInstruction> instructions, MethodBase original)
		{
			int ctx = CtxArg(original);
			foreach (var ins in instructions)
			{
				MethodInfo shim = null;
				if (IsCall(ins, out var mi))
				{
					if (mi == CyclePct) shim = Shim(ctx >= 0 ? nameof(WorldClockService.EntityCyclePct) : nameof(WorldClockService.ScopedCyclePct));
					else if (mi == TimeInCycle) shim = Shim(ctx >= 0 ? nameof(WorldClockService.EntityTimeInCycle) : nameof(WorldClockService.ScopedTimeInCycle));
					else if (mi == IsNight) shim = Shim(ctx >= 0 ? nameof(WorldClockService.EntityIsNight) : nameof(WorldClockService.ScopedIsNight));
				}
				if (shim == null)
				{
					yield return ins;
					continue;
				}
				var call = new CodeInstruction(OpCodes.Call, shim);
				if (ctx >= 0)
				{
					var load = LoadArg(ctx);
					load.labels.AddRange(ins.labels);
					load.blocks.AddRange(ins.blocks);
					yield return load;
				}
				else
				{
					call.labels.AddRange(ins.labels);
					call.blocks.AddRange(ins.blocks);
				}
				yield return call;
			}
		}

		/// <summary>Clock UI: the planet in view.</summary>
		public static IEnumerable<CodeInstruction> RewriteViewed(IEnumerable<CodeInstruction> instructions)
		{
			foreach (var ins in instructions)
			{
				MethodInfo shim = null;
				if (IsCall(ins, out var mi))
				{
					if (mi == CyclePct) shim = Shim(nameof(WorldClockService.ViewedCyclePct));
					else if (mi == TimeInCycle) shim = Shim(nameof(WorldClockService.ViewedTimeInCycle));
					else if (mi == IsNight) shim = Shim(nameof(WorldClockService.ViewedIsNight));
					else if (mi == Cycle) shim = Shim(nameof(WorldClockService.ViewedCycle));
					else if (mi == CurrentCycle) shim = Shim(nameof(WorldClockService.ViewedCurrentCycle));
				}
				if (shim == null)
				{
					yield return ins;
					continue;
				}
				var call = new CodeInstruction(OpCodes.Call, shim);
				call.labels.AddRange(ins.labels);
				call.blocks.AddRange(ins.blocks);
				yield return call;
			}
		}
	}

	internal static class WorldClockPatches
	{
		// ---- GameClock phase rewrites, installed one method at a time after PatchAll (MultiplayerMod.OnLoad): a target
		// that cannot be rewritten on this game version only loses its per-planet clock, it never aborts the mod load ----

		private static readonly Type[] EntityOwners =
		{
			typeof(EarlyBird), typeof(NightOwl),
			typeof(CreatureSleepMonitor), typeof(CreatureSleepStates), typeof(BurrowMonitor),
			typeof(ConduitSleepMonitor), typeof(ConduitSleepStates),
			typeof(BeeHive), typeof(BeeHiveMonitor), typeof(RobotBatteryMonitor),
			typeof(LogicTimeOfDaySensor), typeof(Operational),
		};

		private static IEnumerable<MethodBase> ViewedTargets()
		{
			yield return AccessTools.Method(typeof(AsteroidClock), "Update");
			yield return AccessTools.Method(typeof(TimeOfDayPositioner), "Update");
			yield return AccessTools.Method(typeof(TimeOfDay), nameof(TimeOfDay.GetCurrentTimeRegion));
			yield return AccessTools.Method(typeof(TimeOfDay), "UpdateVisuals");
			yield return AccessTools.Method(typeof(MusicManager), "Update");
			yield return AccessTools.Method(typeof(MusicManager), nameof(MusicManager.SetDynamicMusicTimeOfDay));
			yield return AccessTools.Method(typeof(MusicManager), nameof(MusicManager.ShouldPlayDynamicMusicLoadedGame));
			yield return AccessTools.Method(typeof(global::DateTime), "Update");
			yield return AccessTools.Method(typeof(global::DateTime), "Days");
		}

		private static IEnumerable<CodeInstruction> EntityTranspiler(IEnumerable<CodeInstruction> instructions, MethodBase original)
			=> WorldClockIl.RewriteEntity(instructions, original);

		private static IEnumerable<CodeInstruction> ViewedTranspiler(IEnumerable<CodeInstruction> instructions)
			=> WorldClockIl.RewriteViewed(instructions);

		public static void InstallPhaseRewrites(Harmony harmony)
		{
			if (harmony == null)
				return;
			var entity = new HarmonyMethod(AccessTools.Method(typeof(WorldClockPatches), nameof(EntityTranspiler)));
			var viewed = new HarmonyMethod(AccessTools.Method(typeof(WorldClockPatches), nameof(ViewedTranspiler)));
			int entityOk = 0, entityAll = 0, viewedOk = 0, viewedAll = 0;
			List<MethodBase> entityTargets;
			try { entityTargets = new List<MethodBase>(WorldClockIl.FindPhaseCallers(EntityOwners)); }
			catch (Exception ex) { entityTargets = new List<MethodBase>(); DebugTools.DebugConsole.LogWarning($"[WorldClock] Finding phase readers failed: {ex.Message}"); }
			foreach (var m in entityTargets)
			{
				entityAll++;
				if (TryPatch(harmony, m, entity))
					entityOk++;
			}
			foreach (var m in ViewedTargets())
			{
				if (m == null)
					continue;
				viewedAll++;
				if (TryPatch(harmony, m, viewed))
					viewedOk++;
			}
			DebugTools.DebugConsole.Log($"[WorldClock] Day-phase rewrites installed: entities {entityOk}/{entityAll}, clock UI {viewedOk}/{viewedAll}.");
		}

		private static bool TryPatch(Harmony harmony, MethodBase target, HarmonyMethod transpiler)
		{
			try
			{
				harmony.Patch(target, transpiler: transpiler);
				return true;
			}
			catch (Exception ex)
			{
				DebugTools.DebugConsole.LogWarning($"[WorldClock] {target.DeclaringType?.FullName}.{target.Name} keeps the global clock: {ex.GetBaseException().Message}");
				return false;
			}
		}

		// ---- schedules ----

		[HarmonyPatch(typeof(Schedule), nameof(Schedule.GetCurrentBlockIdx))]
		internal static class Schedule_GetCurrentBlockIdx_Patch
		{
			private static bool Prefix(Schedule __instance, ref int __result)
			{
				if (!WorldClockService.IsActive || __instance == null)
					return true;
				try
				{
					int w = WorldClockService.ScopeWorld;
					if (w == WorldClockService.NoScope)
						w = WorldClockService.DefaultWorldFor(__instance);
					__result = WorldClockService.BlockIdxFor(__instance, w);
					return false;
				}
				catch (Exception ex)
				{
					WorldClockService.WarnOnce("schedule block", ex);
					return true;
				}
			}
		}

		[HarmonyPatch(typeof(ScheduleManager), nameof(ScheduleManager.Sim33ms))]
		internal static class ScheduleManager_Sim33ms_Patch
		{
			private static bool Prefix(ScheduleManager __instance)
			{
				if (!WorldClockService.IsActive)
					return true;
				try
				{
					WorldClockService.TickSchedules(__instance);
					// Vanilla's own hour stays current, so switching the clocks off later does not tick everyone at once.
					__instance.lastHour = ScheduleManager.GetCurrentHour();
				}
				catch (Exception ex)
				{
					WorldClockService.WarnOnce("schedule manager", ex);
				}
				return false;
			}
		}

		[HarmonyPatch(typeof(Schedule), nameof(Schedule.Tick))]
		internal static class Schedule_Tick_WorldFilter_Patch
		{
			[HarmonyPriority(Priority.First)]
			private static void Prefix(Schedule __instance, out List<Ref<Schedulable>> __state)
			{
				__state = null;
				try { __state = WorldClockService.FilterAssignedForTick(__instance); }
				catch (Exception ex) { WorldClockService.WarnOnce("schedule filter", ex); }
			}

			private static void Finalizer(Schedule __instance, List<Ref<Schedulable>> __state)
			{
				try { WorldClockService.RestoreAssigned(__instance, __state); }
				catch (Exception ex) { WorldClockService.WarnOnce("schedule restore", ex); }
			}
		}

		[HarmonyPatch(typeof(ScheduleManager), nameof(ScheduleManager.PlayScheduleAlarm))]
		internal static class ScheduleManager_PlayScheduleAlarm_Patch
		{
			private static bool Prefix() => WorldClockService.ShouldPlayAlarm();
		}

		// Schedule queries for one duplicant: open a scope on its planet so Schedule.GetCurrentBlockIdx reads that clock.

		[HarmonyPatch(typeof(ChoreConsumerState), MethodType.Constructor, new[] { typeof(ChoreConsumer) })]
		internal static class ChoreConsumerState_Ctor_Patch
		{
			private static void Prefix(ChoreConsumer consumer, out bool __state) => __state = WorldClockService.PushFor(consumer);
			private static void Finalizer(bool __state) { if (__state) WorldClockService.Pop(); }
		}

		[HarmonyPatch(typeof(ChoreConsumerState), nameof(ChoreConsumerState.Refresh))]
		internal static class ChoreConsumerState_Refresh_Patch
		{
			private static void Prefix(ChoreConsumerState __instance, out bool __state)
				=> __state = WorldClockService.PushFor(__instance?.schedulable != null ? (object)__instance.schedulable : __instance?.consumer);
			private static void Finalizer(bool __state) { if (__state) WorldClockService.Pop(); }
		}

		[HarmonyPatch(typeof(Schedulable), nameof(Schedulable.IsAllowed))]
		internal static class Schedulable_IsAllowed_Patch
		{
			private static void Prefix(Schedulable __instance, out bool __state) => __state = WorldClockService.PushFor(__instance);
			private static void Finalizer(bool __state) { if (__state) WorldClockService.Pop(); }
		}

		// Called directly by the mingle / balloon cell sensors and the bionic oxygen tank monitor.
		[HarmonyPatch(typeof(ScheduleManager), nameof(ScheduleManager.IsAllowed))]
		internal static class ScheduleManager_IsAllowed_Patch
		{
			private static void Prefix(Schedulable schedulable, out bool __state) => __state = schedulable != null && WorldClockService.PushFor(schedulable);
			private static void Finalizer(bool __state) { if (__state) WorldClockService.Pop(); }
		}

		[HarmonyPatch(typeof(RecreationTimeMonitor.Instance), nameof(RecreationTimeMonitor.Instance.OnScheduleBlocksTick))]
		internal static class RecreationTimeMonitor_OnScheduleBlocksTick_Patch
		{
			private static void Prefix(RecreationTimeMonitor.Instance __instance, out bool __state) => __state = WorldClockService.PushFor(__instance);
			private static void Finalizer(bool __state) { if (__state) WorldClockService.Pop(); }
		}

		[HarmonyPatch(typeof(MinionTodoSideScreen), "PopulateElements")]
		internal static class MinionTodoSideScreen_PopulateElements_Patch
		{
			private static void Prefix(out bool __state)
			{
				var target = DetailsScreen.Instance != null ? DetailsScreen.Instance.target : null;
				__state = target != null && WorldClockService.PushFor(target);
			}
			private static void Finalizer(bool __state) { if (__state) WorldClockService.Pop(); }
		}

		[HarmonyPatch(typeof(RecreationTimeMonitor.Instance), "RestoreFromSchedule")]
		internal static class RecreationTimeMonitor_RestoreFromSchedule_Patch
		{
			private static void Prefix(RecreationTimeMonitor.Instance __instance, out bool __state) => __state = WorldClockService.PushFor(__instance);
			private static void Finalizer(bool __state) { if (__state) WorldClockService.Pop(); }
		}

		// ---- decor of the planet's own day ----

		[HarmonyPatch(typeof(DecorMonitor.Instance), nameof(DecorMonitor.Instance.GetTodaysAverageDecor))]
		internal static class DecorMonitor_GetTodaysAverageDecor_Patch
		{
			private static bool Prefix(DecorMonitor.Instance __instance, ref float __result)
			{
				if (!WorldClockService.IsActive || __instance == null)
					return true;
				try
				{
					double seconds = WorldClockService.SecondsOf(WorldClockService.ClockWorldOf(__instance));
					__result = __instance.cycleTotalDecor / Mathf.Max(1f, WorldClockMath.GetTimeInCycle(seconds));
					return false;
				}
				catch (Exception ex)
				{
					WorldClockService.WarnOnce("decor average", ex);
					return true;
				}
			}
		}

		// ---- sunlight per planet ----

		[HarmonyPatch(typeof(TimeOfDay), "UpdateSunlightIntensity")]
		internal static class TimeOfDay_UpdateSunlightIntensity_Patch
		{
			private static bool Prefix(TimeOfDay __instance, ref float __result)
			{
				var clock = GameClock.Instance;
				var cm = ClusterManager.Instance;
				if (!WorldClockService.IsActive || __instance == null || clock == null || cm == null)
					return true;
				try
				{
					float globalPct = clock.GetCurrentCycleAsPercentage();
					bool eclipse = __instance.isEclipse;
					foreach (var world in cm.WorldContainers)
					{
						if (world == null)
							continue;
						int w = WorldClockService.ResolveClockWorldId(world.id);
						float pct = WorldClockService.TryGetSeconds(w, out double s) ? WorldClockMath.GetCyclePct(s) : globalPct;
						world.currentSunlightIntensity = WorldClockMath.SunlightFactor(pct, eclipse) * world.sunlight;
						world.currentCosmicIntensity = world.cosmicRadiation;
					}
					int viewed = WorldClockService.ViewedClockWorld();
					float viewedPct = WorldClockService.TryGetSeconds(viewed, out double vs) ? WorldClockMath.GetCyclePct(vs) : globalPct;
					float factor = WorldClockMath.SunlightFactor(viewedPct, eclipse);
					if (Game.Instance != null)
						Game.Instance.currentFallbackSunlightIntensity = factor * 80000f;
					__result = factor;
					return false;
				}
				catch (Exception ex)
				{
					WorldClockService.WarnOnce("sunlight", ex);
					return true;
				}
			}
		}

		// ---- the cycle sensor's side screen needle: the sensor's planet ----

		[HarmonyPatch(typeof(TimeRangeSideScreen), nameof(TimeRangeSideScreen.Render200ms))]
		internal static class TimeRangeSideScreen_Render200ms_Patch
		{
			private static bool Prefix(TimeRangeSideScreen __instance)
			{
				if (!WorldClockService.IsActive || __instance == null)
					return true;
				try
				{
					var sensor = __instance.targetTimedSwitch;
					var marker = __instance.currentTimeMarker;
					if (sensor == null || marker == null)
						return true;
					if (!WorldClockService.TryGetSeconds(WorldClockService.ClockWorldOf(sensor), out double s))
						return true;
					marker.rotation = Quaternion.identity;
					marker.Rotate(0f, 0f, __instance.NormalizedValueToDegrees(WorldClockMath.GetCyclePct(s)));
					return false;
				}
				catch (Exception ex)
				{
					WorldClockService.WarnOnce("time range needle", ex);
					return true;
				}
			}
		}

		// ---- NewDay / Nighttime / NewBlock: the global clock skips subscribers that live on a planet with its own clock ----

		[HarmonyPatch(typeof(GameClock), nameof(GameClock.AddTime))]
		internal static class GameClock_AddTime_Route_Patch
		{
			[HarmonyPriority(Priority.First)]
			private static void Prefix(out int __state)
			{
				__state = WorldClockService.RouteMode;
				if (WorldClockService.IsActive)
					WorldClockService.RouteMode = 1;
			}

			private static void Finalizer(int __state) => WorldClockService.RouteMode = __state;
		}

		[HarmonyPatch(typeof(EventSystem.Entry), nameof(EventSystem.Entry.Invoke))]
		internal static class EventSystem_Entry_Invoke_Patch
		{
			private static bool Prefix(ref EventSystem.Entry __instance)
				=> WorldClockService.RouteMode == 0 || WorldClockService.ShouldDeliver(ref __instance);
		}
	}
}
