using HarmonyLib;
using JetBrains.Annotations;

namespace ONI_Together.Patches.DevTool;

// Patch managed KImGuiUtil.KAssertHandler (RVA != 0) instead of native P/Invoke KImGuiUtil.SetKAssertCB (RVA = 0),
// which risks body-less method detour crashes under Moono .NET 10 CoreCLR.
[HarmonyPatch(typeof(KImGuiUtil), nameof(KImGuiUtil.KAssertHandler))]
public static class ImGuiPatch
{
    [UsedImplicitly]
    public static bool Prefix()
    {
        return false;
    }
}