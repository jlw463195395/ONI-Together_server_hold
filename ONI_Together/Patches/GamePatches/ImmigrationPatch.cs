using HarmonyLib;

namespace ONI_Together.Patches.GamePatches
{
    [HarmonyPatch(typeof(Immigration), nameof(Immigration.EndImmigration))]
    public static class ImmigrationEndPatch
    {
        public static void Postfix()
        {
            ImmigrantScreenPatch.OnImmigrationEnded();
        }
    }

    [HarmonyPatch(typeof(Telepad), nameof(Telepad.OnAcceptDelivery))]
    public static class TelepadAcceptDeliveryPatch
    {
        public static void Postfix(Telepad __instance)
        {
            ImmigrantScreenPatch.ClearOptionsLock(__instance.GetMyWorldId());
        }
    }

    [HarmonyPatch(typeof(Telepad), nameof(Telepad.RejectAll))]
    public static class TelepadRejectAllPatch
    {
        public static void Postfix(Telepad __instance)
        {
            // A Printerceptor intercept rejects through the printables screen's last pod; the intercepted world ends.
            int intercept = ONI_Together.SharedUniverse.WorldImmigration.InterceptWorld;
            ImmigrantScreenPatch.ClearOptionsLock(intercept >= 0 ? intercept : __instance.GetMyWorldId());
        }
    }
}
