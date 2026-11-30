using HarmonyLib;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Entry points for per-world printing pods. <c>Immigration</c> is one global object; vanilla code that reads it runs for a
	/// pod (its update, meter, side screen, delivery, rejection), so those methods open a world scope and the patched reads
	/// answer for that pod's world. Reads without a scope (global UI, the Printerceptor's animation) use the active world
	/// when it has a timer, else the start world. Without per-world mode every patch passes through to vanilla.
	/// </summary>
	internal static class WorldImmigration
	{
		/// <summary>Sentinel for "no scope was opened" in the patches' __state.</summary>
		public const int NoScope = int.MinValue;

		private static int _scopeWorld = -1;

		/// <summary>The world of the pod whose code runs now, or -1.</summary>
		public static int ScopeWorld => _scopeWorld;

		public static bool TryGet(out WorldImmigrationState state)
		{
			state = WorldImmigrationState.Instance;
			return state != null && state.IsPerWorld;
		}

		/// <summary>The loaded save runs per-world printing pods.</summary>
		public static bool IsPerWorld => TryGet(out _);

		/// <summary>Host or offline game in per-world mode (it ticks and ends the timers).</summary>
		public static bool IsPerWorldAuthority => TryGet(out var state) && state.IsAuthority;

		public static int EnterScope(int worldId)
		{
			int previous = _scopeWorld;
			_scopeWorld = worldId;
			return previous;
		}

		public static void ExitScope(int previous)
		{
			if (previous != NoScope)
				_scopeWorld = previous;
		}

		/// <summary>Opens a scope for <paramref name="worldId"/> when per-world mode runs; returns the value for <see cref="ExitScope"/>.</summary>
		public static int EnterIfPerWorld(int worldId) => IsPerWorld ? EnterScope(worldId) : NoScope;

		/// <summary>Like <see cref="EnterIfPerWorld"/>, but a world without a timer reads as global UI (active or start world).</summary>
		public static int EnterIfTracked(int worldId)
		{
			if (!TryGet(out var state))
				return NoScope;
			return EnterScope(state.Model.IsTracked(worldId) ? worldId : -1);
		}

		/// <summary>
		/// World whose printables a Printerceptor intercept consumes, -1 outside one. Vanilla's Intercept also calls
		/// ImmigrantScreen.ClearRejectedShuffleState, which rejects the screen's last pod: that must hit the same world.
		/// </summary>
		public static int InterceptWorld { get; private set; } = -1;

		public static void BeginIntercept()
		{
			InterceptWorld = TryGet(out var state) ? CurrentWorld(state) : -1;
		}

		public static void EndIntercept() => InterceptWorld = -1;

		public static int CurrentWorld(WorldImmigrationState state)
		{
			var cluster = ClusterManager.Instance;
			int active = cluster != null ? cluster.activeWorldId : -1;
			return ImmigrationRules.ResolveWorld(_scopeWorld, active, active >= 0 && state.Model.IsTracked(active), state.StartWorldId);
		}

		/// <summary>Printables at <paramref name="worldId"/>'s pod: its own in per-world mode, vanilla's global ones otherwise.</summary>
		public static bool IsAvailable(int worldId)
		{
			if (TryGet(out var state))
				return state.Model.IsAvailable(worldId);
			return Immigration.Instance != null && Immigration.Instance.ImmigrantsAvailable;
		}

		/// <summary>The host's value for this pod's world on a client in per-world mode; false otherwise (vanilla path).</summary>
		public static bool ApplyHost(int worldId, float? time, bool? available, int? printIndex)
		{
			if (!TryGet(out var state) || state.IsAuthority)
				return false;
			state.ApplyHost(worldId, time, available, printIndex);
			return true;
		}
	}

	internal static class WorldImmigrationPatches
	{
		// ---- Immigration: the timer itself ------------------------------------------------------------------

		/// <summary>Per-world: the host ticks every home (halting per world); a client never ticks, it copies the host.</summary>
		[HarmonyPatch(typeof(Immigration), nameof(Immigration.Sim200ms))]
		internal static class Immigration_Sim200ms_Patch
		{
			public static bool Prefix(float dt)
			{
				if (!WorldImmigration.TryGet(out var state))
					return true;
				if (state.IsAuthority)
					state.HostTick(dt);
				return false;
			}
		}

		[HarmonyPatch(typeof(Immigration), nameof(Immigration.ImmigrantsAvailable), MethodType.Getter)]
		internal static class Immigration_ImmigrantsAvailable_Patch
		{
			public static bool Prefix(ref bool __result)
			{
				if (!WorldImmigration.TryGet(out var state))
					return true;
				__result = state.Model.IsAvailable(WorldImmigration.CurrentWorld(state));
				return false;
			}
		}

		[HarmonyPatch(typeof(Immigration), nameof(Immigration.GetTimeRemaining))]
		internal static class Immigration_GetTimeRemaining_Patch
		{
			public static bool Prefix(ref float __result)
			{
				if (!WorldImmigration.TryGet(out var state))
					return true;
				__result = state.Model.TimeRemaining(WorldImmigration.CurrentWorld(state), state.Schedule);
				return false;
			}
		}

		[HarmonyPatch(typeof(Immigration), nameof(Immigration.GetTotalWaitTime))]
		internal static class Immigration_GetTotalWaitTime_Patch
		{
			public static bool Prefix(ref float __result)
			{
				if (!WorldImmigration.TryGet(out var state))
					return true;
				__result = state.Model.TotalWaitTime(WorldImmigration.CurrentWorld(state), state.Schedule);
				return false;
			}
		}

		/// <summary>Ends only the scoped world's printables. The mod's ImmigrationEndPatch postfix still runs (options cleanup).</summary>
		[HarmonyPatch(typeof(Immigration), nameof(Immigration.EndImmigration))]
		internal static class Immigration_EndImmigration_Patch
		{
			public static bool Prefix(ref int __result)
			{
				if (!WorldImmigration.TryGet(out var state))
					return true;
				__result = state.EndCurrentWorld();
				return false;
			}
		}

		/// <summary>The first pod to spawn resolves the save's mode; every pod's home gets its timer (host) while loading.</summary>
		[HarmonyPatch(typeof(Telepad), nameof(Telepad.OnSpawn))]
		internal static class Telepad_OnSpawn_Track
		{
			public static void Postfix(Telepad __instance) => WorldImmigrationState.OnPodSpawned(__instance);
		}

		// ---- scopes: vanilla code that reads Immigration for one pod ----------------------------------------

		/// <summary>Portal open/close, "printables available" notification (status item), "next print" status item.</summary>
		[HarmonyPatch(typeof(Telepad), nameof(Telepad.Update))]
		internal static class Telepad_Update_Scope
		{
			public static void Prefix(Telepad __instance, out int __state) => __state = WorldImmigration.EnterIfPerWorld(__instance.GetMyWorldId());
			public static void Finalizer(int __state) => WorldImmigration.ExitScope(__state);
		}

		/// <summary>Also behind the "next print" status item and the pod side screen's time label.</summary>
		[HarmonyPatch(typeof(Telepad), nameof(Telepad.GetTimeRemaining))]
		internal static class Telepad_GetTimeRemaining_Scope
		{
			public static void Prefix(Telepad __instance, out int __state) => __state = WorldImmigration.EnterIfPerWorld(__instance.GetMyWorldId());
			public static void Finalizer(int __state) => WorldImmigration.ExitScope(__state);
		}

		[HarmonyPatch(typeof(Telepad), nameof(Telepad.OnAcceptDelivery))]
		internal static class Telepad_OnAcceptDelivery_Scope
		{
			public static void Prefix(Telepad __instance, out int __state) => __state = WorldImmigration.EnterIfPerWorld(__instance.GetMyWorldId());
			public static void Finalizer(int __state) => WorldImmigration.ExitScope(__state);
		}

		[HarmonyPatch(typeof(Telepad), nameof(Telepad.RejectAll))]
		internal static class Telepad_RejectAll_Scope
		{
			public static void Prefix(Telepad __instance, out int __state)
			{
				int intercept = WorldImmigration.InterceptWorld;
				__state = WorldImmigration.EnterIfPerWorld(intercept >= 0 ? intercept : __instance.GetMyWorldId());
			}

			public static void Finalizer(int __state) => WorldImmigration.ExitScope(__state);
		}

		/// <summary>The pod's progress meter.</summary>
		[HarmonyPatch(typeof(Telepad.StatesInstance), nameof(Telepad.StatesInstance.UpdateMeter))]
		internal static class Telepad_UpdateMeter_Scope
		{
			public static void Prefix(Telepad.StatesInstance __instance, out int __state) => __state = WorldImmigration.EnterIfPerWorld(__instance.GetMyWorldId());
			public static void Finalizer(int __state) => WorldImmigration.ExitScope(__state);
		}

		/// <summary>The pod side screen's "view printables" button and time label.</summary>
		[HarmonyPatch(typeof(TelepadSideScreen), "Update")]
		internal static class TelepadSideScreen_Update_Scope
		{
			public static void Prefix(TelepadSideScreen __instance, out int __state)
			{
				var pad = __instance.targetTelepad;
				__state = pad != null ? WorldImmigration.EnterIfPerWorld(pad.GetMyWorldId()) : WorldImmigration.NoScope;
			}

			public static void Finalizer(int __state) => WorldImmigration.ExitScope(__state);
		}

		/// <summary>The printables screen's closing sound checks for remaining printables.</summary>
		[HarmonyPatch(typeof(ImmigrantScreen), nameof(ImmigrantScreen.OnShow))]
		internal static class ImmigrantScreen_OnShow_Scope
		{
			public static void Prefix(ImmigrantScreen __instance, out int __state)
			{
				var pad = __instance.Telepad;
				__state = pad != null ? WorldImmigration.EnterIfPerWorld(pad.GetMyWorldId()) : WorldImmigration.NoScope;
			}

			public static void Finalizer(int __state) => WorldImmigration.ExitScope(__state);
		}

		/// <summary>
		/// Hijacked Headquarters story trait: an intercept consumes the printables of the Printerceptor's own world when that is
		/// a home, else (an outer world) those of the active or start world, like vanilla's one pod. Its idle/intercept
		/// animation reads Immigration from state-machine callbacks without a scope (active or start world).
		/// </summary>
		[HarmonyPatch(typeof(HijackedHeadquarters.Instance), nameof(HijackedHeadquarters.Instance.Intercept))]
		internal static class HijackedHeadquarters_Intercept_Scope
		{
			public static void Prefix(HijackedHeadquarters.Instance __instance, out int __state)
			{
				__state = WorldImmigration.EnterIfTracked(__instance.GetMyWorldId());
				if (__state != WorldImmigration.NoScope)
					WorldImmigration.BeginIntercept();
			}

			public static void Finalizer(int __state)
			{
				if (__state != WorldImmigration.NoScope)
					WorldImmigration.EndIntercept();
				WorldImmigration.ExitScope(__state);
			}
		}

		[HarmonyPatch(typeof(PrinterceptorSideScreen), "RefreshDisplay")]
		internal static class PrinterceptorSideScreen_RefreshDisplay_Scope
		{
			public static void Prefix(PrinterceptorSideScreen __instance, out int __state)
			{
				var target = __instance.target;
				__state = target != null ? WorldImmigration.EnterIfTracked(target.GetMyWorldId()) : WorldImmigration.NoScope;
			}

			public static void Finalizer(int __state) => WorldImmigration.ExitScope(__state);
		}
	}
}
