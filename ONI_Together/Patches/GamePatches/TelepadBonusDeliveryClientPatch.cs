using System.Collections;
using HarmonyLib;
using ONI_Together.Networking;

namespace ONI_Together.Patches.GamePatches
{
	/// <summary>
	/// The printing pod's bonus delivery for a bionic starter (five disposable power banks and a lubrication stick,
	/// Telepad.StatesInstance.SpawnExtraPowerBanks, run by the pod's bonusDelivery state) spawns on the host only; the items
	/// reach clients like every host spawn (Pickupable.OnSpawn -&gt; SpawnPrefabPacket). The pod's state machine is saved
	/// together with its current state (Telepad.States: SerializeType.Both_DEPRECATED), so a client that loads a save taken
	/// during the delivery runs the rest of it again: 188, shared universe with a bionic in the worldgen crew, the unattended
	/// host paused for hosting a few seconds after embarking, in the middle of the start pod's delivery; the client's copy of
	/// the pod resumed it after the first resume and spawned its own power banks and stick next to the host's (client-only
	/// objects in the per-entity diff). Pending "ExtraPowerBanks" events restored by Telepad.ScheduleNewBaseEvents end here
	/// as well; the pod still plays its delivery animation on the client.
	/// </summary>
	[HarmonyPatch(typeof(Telepad.StatesInstance), nameof(Telepad.StatesInstance.SpawnExtraPowerBanks))]
	internal static class TelepadBonusDeliveryClientPatch
	{
		private static bool Prefix(ref IEnumerator __result)
		{
			if (!MultiplayerSession.IsClient)
				return true;
			__result = HostSpawnsThem();
			return false;
		}

		private static IEnumerator HostSpawnsThem()
		{
			yield break;
		}
	}
}
