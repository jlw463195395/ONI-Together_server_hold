using HarmonyLib;
using System;
using UnityEngine;

namespace ONI_Together.Patches.GamePatches
{
	[HarmonyPatch(typeof(EventExtensions))]
	public static class EventExtensionsPatch
	{
		// Vanilla callers occasionally pass a null or destroyed GameObject to this
		// extension method (e.g. a spawn whose client-side replication was skipped).
		// KObjectManager.Get would throw on it, so ignore those triggers.
		[HarmonyPrefix]
		[HarmonyPatch(nameof(EventExtensions.Trigger), new Type[] { typeof(GameObject), typeof(int), typeof(object) })]
		public static bool Prefix(GameObject go)
		{
			return go != null;
		}
	}
}
