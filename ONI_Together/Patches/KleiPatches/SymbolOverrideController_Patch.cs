using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Animation;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shared.Profiling;

namespace ONI_Together.Patches.KleiPatches
{
	internal class SymbolOverrideController_Patch
	{
		// Throttle counters: first 5 errors full log, then 1/100 to avoid flooding
		// under a patch storm (Invariant #10 — unhandled Prefix exception = game crash).
		private static long _addErrorCount;
		private static long _removeErrorCount;
		private static long _removeAllErrorCount;

		// perf/net M8 (B-F7): an identical override operation for the same controller within this window is not re-sent;
		// the opposite operation clears it, so add / remove / add still all go out.
		private const double DuplicateWindowSeconds = 2.0;
		// Key without the source symbol: the last Add per target wins, so Add A, Add B, Add A sends all three.
		private static readonly Dictionary<(int Controller, int Mode, int Target, int Priority), (double At, int Source)> LastSent = new Dictionary<(int, int, int, int), (double, int)>();
		private static readonly List<(int Controller, int Mode, int Target, int Priority)> _forgetScratch = new List<(int, int, int, int)>();

		private static bool IsDuplicate(SymbolOverrideController soc, SymbolOverridePacket.Mode mode, int target, int source, int priority)
		{
			double now = Shared.Time.MonotonicClock.Seconds;
			var key = (soc.GetInstanceID(), (int)mode, target, priority);
			if (LastSent.TryGetValue(key, out var last) && last.Source == source && now >= last.At && now - last.At < DuplicateWindowSeconds)
			{
				NetPerf.SymbolOverridesDeduped++;
				return true;
			}
			if (LastSent.Count > 4096)
				LastSent.Clear();
			LastSent[key] = (now, source);
			return false;
		}

		private static void ForgetAdds(SymbolOverrideController soc, int target, int priority)
			=> Forget(soc.GetInstanceID(), (int)SymbolOverridePacket.Mode.AddSymbolOverride, target, priority, anyTarget: false, anyPriority: false);

		private static void ForgetRemovals(SymbolOverrideController soc, int target, int priority)
		{
			Forget(soc.GetInstanceID(), (int)SymbolOverridePacket.Mode.RemoveSymbolOverride, target, priority, anyTarget: false, anyPriority: false);
			Forget(soc.GetInstanceID(), (int)SymbolOverridePacket.Mode.RemoveAllSymbolsOverrides, 0, priority, anyTarget: true, anyPriority: false);
		}

		private static void ForgetController(SymbolOverrideController soc)
		{
			Forget(soc.GetInstanceID(), (int)SymbolOverridePacket.Mode.AddSymbolOverride, 0, 0, anyTarget: true, anyPriority: true);
			Forget(soc.GetInstanceID(), (int)SymbolOverridePacket.Mode.RemoveSymbolOverride, 0, 0, anyTarget: true, anyPriority: true);
		}

		private static void Forget(int controller, int mode, int target, int priority, bool anyTarget, bool anyPriority)
		{
			if (LastSent.Count == 0)
				return;
			_forgetScratch.Clear();
			foreach (var k in LastSent.Keys)
				if (k.Controller == controller && k.Mode == mode && (anyTarget || k.Target == target) && (anyPriority || k.Priority == priority))
					_forgetScratch.Add(k);
			for (int i = 0; i < _forgetScratch.Count; i++)
				LastSent.Remove(_forgetScratch[i]);
			_forgetScratch.Clear();
		}

		private static bool ShouldBroadcast(SymbolOverrideController soc)
		{
			// Broader than IsHostMinion: covers bottlers / storage bins / any networked
			// building that uses SymbolOverrideController for visual state (Bug-G).
			// Rejects non-networked GameObjects (previews, particles) via NetId==0 and
			// UI preview duplicants (Printing Pod / DGSM cards) via addToIdentityList==false.
			if (soc == null)
				return false;
			if (soc.TryGetComponent<MinionIdentity>(out var minion) && !minion.addToIdentityList)
				return false;
			return Utils.IsHostEntityWithNetId(soc, out _);
		}

		[HarmonyPatch(typeof(SymbolOverrideController), nameof(SymbolOverrideController.AddSymbolOverride))]
		public class SymbolOverrideController_AddSymbolOverride_Patch
		{
			public static void Prefix(SymbolOverrideController __instance, HashedString target_symbol, KAnim.Build.Symbol source_symbol, int priority = 0)
			{
				using var _ = Profiler.Scope();
				try
				{
					if (!ShouldBroadcast(__instance))
						return;
					int source = source_symbol != null ? System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(source_symbol) : 0;
					if (IsDuplicate(__instance, SymbolOverridePacket.Mode.AddSymbolOverride, target_symbol.HashValue, source, priority))
						return;
					ForgetRemovals(__instance, target_symbol.HashValue, priority);
					PacketSender.SendToAllClients(new SymbolOverridePacket(__instance, SymbolOverridePacket.Mode.AddSymbolOverride, target_symbol, source_symbol, priority));
				}
				catch (Exception ex)
				{
					long n = System.Threading.Interlocked.Increment(ref _addErrorCount);
					if (n <= 5 || n % 100 == 0)
						DebugConsole.LogError($"[SymbolOverride.Add] #{n} {ex}");
				}
			}
		}

		[HarmonyPatch(typeof(SymbolOverrideController), nameof(SymbolOverrideController.RemoveSymbolOverride))]
		public class SymbolOverrideController_RemoveSymbolOverride_Patch
		{
			public static void Prefix(SymbolOverrideController __instance, HashedString target_symbol, int priority)
			{
				using var _ = Profiler.Scope();
				try
				{
					if (!ShouldBroadcast(__instance))
						return;
					if (IsDuplicate(__instance, SymbolOverridePacket.Mode.RemoveSymbolOverride, target_symbol.HashValue, 0, priority))
						return;
					ForgetAdds(__instance, target_symbol.HashValue, priority);
					PacketSender.SendToAllClients(new SymbolOverridePacket(__instance, SymbolOverridePacket.Mode.RemoveSymbolOverride, target_symbol, priority: priority));
				}
				catch (Exception ex)
				{
					long n = System.Threading.Interlocked.Increment(ref _removeErrorCount);
					if (n <= 5 || n % 100 == 0)
						DebugConsole.LogError($"[SymbolOverride.Remove] #{n} {ex}");
				}
			}
		}

		[HarmonyPatch(typeof(SymbolOverrideController), nameof(SymbolOverrideController.RemoveAllSymbolOverrides))]
		public class SymbolOverrideController_RemoveAllSymbolOverrides_Patch
		{
			public static void Prefix(SymbolOverrideController __instance, int priority)
			{
				using var _ = Profiler.Scope();
				try
				{
					if (!ShouldBroadcast(__instance))
						return;
					if (IsDuplicate(__instance, SymbolOverridePacket.Mode.RemoveAllSymbolsOverrides, 0, 0, priority))
						return;
					ForgetController(__instance);
					PacketSender.SendToAllClients(new SymbolOverridePacket(__instance, SymbolOverridePacket.Mode.RemoveAllSymbolsOverrides, priority: priority));
				}
				catch (Exception ex)
				{
					long n = System.Threading.Interlocked.Increment(ref _removeAllErrorCount);
					if (n <= 5 || n % 100 == 0)
						DebugConsole.LogError($"[SymbolOverride.RemoveAll] #{n} {ex}");
				}
			}
		}
	}
}
