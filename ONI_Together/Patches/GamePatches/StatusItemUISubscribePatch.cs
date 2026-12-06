using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.GamePatches
{
    public static class StatusItemUISubscribePatch
    {
        private static int _subscribedNetId;

        // StatusItemsSyncer (OxySync) replaced the legacy StatusBroadcaster component;
        // StatusItemsSubscribePacket is retained in PacketRegistry for wire compatibility only.
        public static class DetailsScreen_Refresh_Patch
        {
            public static void Postfix(GameObject go)
            {
            }
        }
    }
}
