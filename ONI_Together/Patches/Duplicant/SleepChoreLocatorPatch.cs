using HarmonyLib;
using Shared.Profiling;

namespace ONI_Together.Patches.Duplicant
{
	/// <summary>
	/// A floor-sleep / passed-out <see cref="SleepChore"/> owns a SleepLocator (SleepChoreMonitor creates it with the
	/// chore and reserves its cell), and only its state machine's root exit destroys it. A chore cancelled before it
	/// ever began never ran that exit, so its locator stayed for good, cell reservation included. Clients never begin
	/// chores (ChoreConsumer/ChoreDriver are off there) while SleepChoreMonitor still toggles them every time a sleepy
	/// duplicant's bed state changes: snapshot c366 found 1404 and 1668 stray SleepLocators on the two clients (283 on one
	/// cell) and 5 on the host. A cancelled sleep chore now destroys a locator its state machine left behind.
	/// </summary>
	[HarmonyPatch(typeof(StandardChoreBase), nameof(StandardChoreBase.Cancel))]
	internal static class SleepChore_Cancel_LocatorPatch
	{
		internal static int Destroyed;

		private static void Postfix(StandardChoreBase __instance)
		{
			if (!(__instance is SleepChore chore))
				return;
			using var _ = Profiler.Scope();
			try
			{
				var smi = chore.smi;
				// A chore that ran stopped its state machine in End (root exit destroyed the locator and cleared it).
				if (smi == null || smi.locator == null || smi.IsRunning())
					return;
				smi.DestroyLocator();
				Destroyed++;
			}
			catch (System.Exception ex)
			{
				ONI_Together.DebugTools.DebugConsole.LogWarning($"[SleepChoreLocator] could not remove a cancelled chore's locator: {ex.Message}");
			}
		}
	}
}
