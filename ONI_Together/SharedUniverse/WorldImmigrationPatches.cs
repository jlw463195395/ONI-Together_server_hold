using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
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

		/// <summary>
		/// Opens a scope for a Printerceptor (<c>HijackedHeadquarters</c>): preserves any explicit caller scope
		/// (e.g., requesting player's home world), otherwise uses <paramref name="worldId"/> directly so an
		/// unclaimed outer asteroid never falls back to <c>-1</c> and consumes the host's <c>activeWorldId</c> pod.
		/// </summary>
		public static int EnterIfTracked(int worldId)
		{
			if (!TryGet(out _))
				return NoScope;
			if (_scopeWorld >= 0)
				return EnterScope(_scopeWorld);
			return EnterScope(worldId);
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

		/// <summary>The local player's home: the claim client's on a client, the local key's claim on a host (-1: none).</summary>
		public static int LocalHomeWorld()
		{
			if (MultiplayerSession.IsClient)
				return HomeClaimClient.State.HomeWorldId;
			var universe = SharedUniverseState.Instance;
			return universe != null && universe.Model.Claims.TryGetHome(LocalPlayerKey.Get(), out int home) ? home : -1;
		}

		/// <summary>Whether the pod of <paramref name="worldId"/> notifies this player (<see cref="ImmigrationRules.NotifiesLocalPlayer"/>).</summary>
		public static bool NotifiesLocalPlayer(int worldId)
		{
			var cluster = ClusterManager.Instance;
			return ImmigrationRules.NotifiesLocalPlayer(worldId, LocalHomeWorld(), cluster != null ? cluster.activeWorldId : -1, MultiplayerSession.InActiveSession);
		}

		private static readonly MethodInfo MemberwiseCloneMethod = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic);
		private static StatusItem _quietSource;
		private static StatusItem _quiet;

		/// <summary>
		/// Telepad.Update's "printables available" status item (transpiled in for <c>BuildingStatusItems.NewDuplicantsAvailable</c>):
		/// vanilla's for a pod that notifies this player, else a copy with the same id, text, icon and tooltip but without the
		/// notification. Telepad.Update sets it every frame, so the notification follows claims and the viewed world.
		/// </summary>
		public static StatusItem PrintablesStatusItem(Database.BuildingStatusItems items)
		{
			var item = items.NewDuplicantsAvailable;
			if (_scopeWorld < 0 || NotifiesLocalPlayer(_scopeWorld))
				return item;
			return QuietCopy(item);
		}

		/// <summary>The status item is the notification-less copy of <c>NewDuplicantsAvailable</c>.</summary>
		public static bool IsQuiet(StatusItem item) => item != null && ReferenceEquals(item, _quiet);

		private static StatusItem QuietCopy(StatusItem item)
		{
			if (!ReferenceEquals(item, _quietSource))
			{
				var copy = (StatusItem)MemberwiseCloneMethod.Invoke(item, null);
				copy.shouldNotify = false;
				_quiet = copy;
				_quietSource = item;
			}
			return _quiet;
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

		/// <summary>
		/// Portal open/close, "printables available" status item, "next print" status item. The printables status item
		/// carries the notification; it notifies only the home's owner and players viewing that world
		/// (<see cref="WorldImmigration.PrintablesStatusItem"/>).
		/// </summary>
		[HarmonyPatch(typeof(Telepad), nameof(Telepad.Update))]
		internal static class Telepad_Update_Scope
		{
			public static void Prefix(Telepad __instance, out int __state) => __state = WorldImmigration.EnterIfPerWorld(__instance.GetMyWorldId());
			public static void Finalizer(int __state) => WorldImmigration.ExitScope(__state);

			public static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> instructions)
			{
				var field = AccessTools.Field(typeof(Database.BuildingStatusItems), nameof(Database.BuildingStatusItems.NewDuplicantsAvailable));
				var choose = AccessTools.Method(typeof(WorldImmigration), nameof(WorldImmigration.PrintablesStatusItem));
				int replaced = 0;
				foreach (var instruction in instructions)
				{
					if (instruction.LoadsField(field))
					{
						replaced++;
						yield return new CodeInstruction(OpCodes.Call, choose).MoveLabelsFrom(instruction).MoveBlocksFrom(instruction);
						continue;
					}
					yield return instruction;
				}
				if (replaced != 1)
					DebugConsole.LogWarning($"[SharedUniverse] Telepad.Update reads NewDuplicantsAvailable {replaced} times (expected 1); printables notifications are not filtered per player.");
			}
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

		/// <summary>Scope the skill-points-available badge on TelepadSideScreen to the selected pod's world.</summary>
		[HarmonyPatch(typeof(TelepadSideScreen), "UpdateSkills")]
		internal static class TelepadSideScreen_UpdateSkills_Scope
		{
			public static bool Prefix(TelepadSideScreen __instance)
			{
				if (__instance == null || __instance.skillPointsAvailable == null)
					return true;
				if (!MultiplayerSession.InActiveSession && !WorldImmigration.IsPerWorld)
					return true;
				var pad = __instance.targetTelepad;
				int targetWorld = pad != null
					? PerPlayerOwnership.HomeWorldOf(pad.GetMyWorldId())
					: (ClusterManager.Instance != null ? PerPlayerOwnership.HomeWorldOf(ClusterManager.Instance.activeWorldId) : -1);
				if (targetWorld < 0)
					return true;

				bool hasSkillPoints = false;
				var resumes = global::Components.MinionResumes;
				if (resumes != null)
				{
					for (int i = 0; i < resumes.Count; i++)
					{
						var resume = resumes[i];
						if (resume == null || resume.HasTag(GameTags.Dead))
							continue;
						if (PerPlayerOwnership.HomeWorldOf(resume.gameObject.GetMyWorldId()) != targetWorld)
							continue;
						if (resume.TotalSkillPointsGained - resume.SkillsMastered > 0)
						{
							hasSkillPoints = true;
							break;
						}
					}
				}
				__instance.skillPointsAvailable.gameObject.SetActive(hasSkillPoints);
				return false;
			}
		}
	}
}
