using HarmonyLib;
using System.Collections.Generic;
using Shared.Profiling;

namespace ONI_Together.Networking.Trackers
{
	/// <summary>
	/// Legacy tracker retained for compile compatibility; Harmony patches on KPrefabID.OnSpawn/OnCleanUp
	/// were removed because SyncDisinfectImpl is unused and patching every KPrefabID added unnecessary spawn overhead.
	/// </summary>
	public static class DisinfectTracker
	{
		public static readonly HashSet<Disinfectable> Disinfectables = new HashSet<Disinfectable>();
	}
}
