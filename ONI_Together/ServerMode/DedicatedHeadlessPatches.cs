#nullable enable
using System;
using System.Reflection;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;

namespace ONI_Together.ServerMode
{
    /// <summary>
    /// Pure-mod headless CPU/GPU/audio savings strictly gated on dedicated server mode +
    /// <see cref="Shared.ServerMode.DedicatedServerConfigData.EnableHeadlessPatches"/>.
    /// Every target method is resolved null-safely at runtime so game updates never crash patching.
    /// HARD RED LINE: NEVER skips <c>Global.Update</c> (<c>AnimEventManager</c>) or <c>KBatchedAnimUpdater</c> time stepping!
    /// </summary>
    internal static class DedicatedHeadlessPatches
    {
        private static bool _installed;
        private static int _installedPatchCount;

        public static int InstalledPatchCount => _installedPatchCount;

        public static bool ShouldSkipVisuals()
        {
            return MultiplayerSession.IsDedicatedServer && DedicatedServerConfig.Current.EnableHeadlessPatches;
        }

        public static void Install(Harmony? harmony)
        {
            if (_installed || harmony == null)
                return;
            _installed = true;

            // 1. Force FMOD NOSOUND on early dedicated boot so headless Windows/Linux never opens audio devices.
            TryPatchFmodOutputType(harmony);

            // 2. Pure visual renderers & UI overlays verified against U60 Assembly-CSharp / Assembly-CSharp-firstpass.
            TryPatchSkipVoid(harmony, "PropertyTextures", "LateUpdate", Type.EmptyTypes);
            TryPatchSkipVoid(harmony, "KAnimBatchManager", "Render", Type.EmptyTypes);
            TryPatchSkipVoid(harmony, "Rendering.BlockTileRenderer", "LateUpdate", Type.EmptyTypes);
            TryPatchSkipVoid(harmony, "ConduitFlowVisualizer", "Render", new[] { typeof(float), typeof(int), typeof(float), typeof(bool) });
            TryPatchSkipVoid(harmony, "OverlayScreen", "LateUpdate", Type.EmptyTypes);
            TryPatchSkipVoid(harmony, "NameDisplayScreen", "LateUpdate", Type.EmptyTypes);

            // U60 SelectTool inherits LateUpdate from InterfaceTool; patch InterfaceTool.LateUpdate and filter to SelectTool.
            TryPatchSelectToolLateUpdate(harmony);

            // U60 SparkLayer inherits LineLayer.Update(); also probe RenderEveryTick null-safely for cross-build support.
            TryPatchSkipVoid(harmony, "LineLayer", "Update", Type.EmptyTypes);
            TryPatchSkipVoid(harmony, "SparkLayer", "RenderEveryTick", null);
            TryPatchSkipVoid(harmony, "LineLayer", "RenderEveryTick", null);

            // PopFXManager.SpawnFX (all overloads) -> return null on dedicated server.
            TryPatchAllPopFxSpawnOverloads(harmony);

            // Timelapser screenshot capture / preview encoding -> skip completely on dedicated server.
            TryPatchSkipVoid(harmony, "Timelapser", "RenderAndPrint", new[] { typeof(int) });
            TryPatchSkipVoid(harmony, "Timelapser", "SaveScreenshot", Type.EmptyTypes);
            TryPatchSkipVoid(harmony, "Timelapser", "SaveColonyPreview", new[] { typeof(string), typeof(bool) });

            DebugConsole.Log($"[DedicatedHeadless] Installed {_installedPatchCount} headless patch(es) (earlyAudioOff={DedicatedServerConfig.IsEarlyHeadlessAudioDisabled}).");
        }

        private static void TryPatchFmodOutputType(Harmony harmony)
        {
            try
            {
                var method = AccessTools.Method(typeof(FMODUnity.Platform), "GetOutputType", Type.EmptyTypes);
                if (method == null)
                    return;
                var prefix = new HarmonyMethod(typeof(DedicatedHeadlessPatches), nameof(Fmod_GetOutputType_Prefix));
                harmony.Patch(method, prefix: prefix);
                _installedPatchCount++;
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedHeadless] FMODUnity.Platform.GetOutputType patch skipped: {ex.Message}");
            }
        }

        private static bool Fmod_GetOutputType_Prefix(ref FMOD.OUTPUTTYPE __result)
        {
            if (!DedicatedServerConfig.IsEarlyHeadlessAudioDisabled && !ShouldSkipVisuals())
                return true;

            __result = FMOD.OUTPUTTYPE.NOSOUND;
            return false;
        }

        private static void TryPatchSkipVoid(Harmony harmony, string typeName, string methodName, Type[]? paramTypes)
        {
            try
            {
                Type? targetType = AccessTools.TypeByName(typeName);
                if (targetType == null)
                    return;

                MethodInfo? method = paramTypes != null
                    ? AccessTools.Method(targetType, methodName, paramTypes)
                    : AccessTools.Method(targetType, methodName);
                if (method == null || method.DeclaringType != targetType)
                    return;

                var prefix = new HarmonyMethod(typeof(DedicatedHeadlessPatches), nameof(SkipWhenDedicated_Prefix));
                harmony.Patch(method, prefix: prefix);
                _installedPatchCount++;
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedHeadless] Optional patch {typeName}.{methodName} skipped: {ex.Message}");
            }
        }

        private static void TryPatchSelectToolLateUpdate(Harmony harmony)
        {
            try
            {
                MethodInfo? direct = AccessTools.DeclaredMethod(typeof(SelectTool), "LateUpdate", Type.EmptyTypes);
                if (direct != null)
                {
                    harmony.Patch(direct, prefix: new HarmonyMethod(typeof(DedicatedHeadlessPatches), nameof(SkipWhenDedicated_Prefix)));
                    _installedPatchCount++;
                    return;
                }

                MethodInfo? baseLateUpdate = AccessTools.Method(typeof(InterfaceTool), "LateUpdate", Type.EmptyTypes);
                if (baseLateUpdate != null)
                {
                    harmony.Patch(baseLateUpdate, prefix: new HarmonyMethod(typeof(DedicatedHeadlessPatches), nameof(SelectTool_LateUpdate_Prefix)));
                    _installedPatchCount++;
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedHeadless] SelectTool/InterfaceTool.LateUpdate patch skipped: {ex.Message}");
            }
        }

        private static void TryPatchAllPopFxSpawnOverloads(Harmony harmony)
        {
            try
            {
                var methods = typeof(PopFXManager).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly);
                var prefix = new HarmonyMethod(typeof(DedicatedHeadlessPatches), nameof(PopFX_SpawnFX_Prefix));
                for (int i = 0; i < methods.Length; i++)
                {
                    var m = methods[i];
                    if (m.Name != nameof(PopFXManager.SpawnFX) || m.ReturnType != typeof(PopFX))
                        continue;
                    harmony.Patch(m, prefix: prefix);
                    _installedPatchCount++;
                }
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning($"[DedicatedHeadless] PopFXManager.SpawnFX patch skipped: {ex.Message}");
            }
        }

        private static bool SkipWhenDedicated_Prefix()
        {
            return !ShouldSkipVisuals();
        }

        private static bool SelectTool_LateUpdate_Prefix(InterfaceTool __instance)
        {
            if (__instance is SelectTool && ShouldSkipVisuals())
                return false;
            return true;
        }

        private static bool PopFX_SpawnFX_Prefix(ref PopFX? __result)
        {
            if (!ShouldSkipVisuals())
                return true;

            __result = null;
            return false;
        }
    }
}
