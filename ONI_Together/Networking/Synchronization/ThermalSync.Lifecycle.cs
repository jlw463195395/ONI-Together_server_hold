using System;
using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.DebugTools;
using Shared.Sync;
using Shared.SharedUniverse;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>Slice 4b: level load, live world swap, the rot-state lookup, netstats.</summary>
    internal static partial class ThermalSync
    {
        /// <summary>Game.OnLoadLevel (LogicStateSyncer.ResetOnLevelLoad), both roles.</summary>
        internal static void ResetOnLevelLoad()
        {
            foreach (var peer in Peers.Values) peer.Clear();
            Peers.Clear();
            Clock.Reset();
            for (int s = 0; s < Gates.Length; s++) Gates[s].Reset();
            Array.Clear(ScanSeq, 0, ScanSeq.Length);
            _hostActive = false;
            ClientReset();
        }

        /// <summary>
        /// LiveWorldSwapService Phase 5 step 7. Host: every client's shadow entries of the world go (the client is sent nothing
        /// of that world until it ACKs, then everything in view again). Client: the host radiation values (overlay) and host rot
        /// states inside the world's rect go.
        /// </summary>
        internal static void OnWorldLiveSwapped(int worldId, WorldRect rect, bool isHost)
        {
            LiveSwaps++;
            try
            {
                int width = Grid.WidthInCells;
                if (width <= 0) return;
                if (isHost)
                {
                    if (worldId < 0 || worldId >= ClusterManager.INVALID_WORLD_IDX) return;
                    int forgotten = 0;
                    foreach (var peer in Peers.Values)
                        forgotten += peer.ForgetWorld((byte)worldId, rect.OffsetX, rect.OffsetY, rect.MaxXExclusive - 1, rect.MaxYExclusive - 1, width);
                    SwapForgotten += forgotten;
                    DebugConsole.Log($"[ThermalSync] live swap w{worldId}: forgot {forgotten} shadow entries of {Peers.Count} clients");
                    return;
                }
                int pending = Overlay.ForgetWhere(cell => rect.ContainsCell(cell, width));
                RotScratch.Clear();
                foreach (var kv in RotStates)
                {
                    var go = kv.Value.Go;
                    if (go == null || rect.ContainsCell(Grid.PosToCell(go), width)) RotScratch.Add(kv.Key);
                }
                for (int i = 0; i < RotScratch.Count; i++) RotStates.Remove(RotScratch[i]);
                SwapForgotten += pending + RotScratch.Count;
                DebugConsole.Log($"[ThermalSync] live swap w{worldId}: dropped {pending} host radiation values and {RotScratch.Count} host rot states");
                RotScratch.Clear();
            }
            catch (Exception ex)
            {
                Fail("live swap", ex);
            }
        }

        /// <summary>The Rottable prefixes (client): the host's rot state of this object, if one is held.</summary>
        internal static bool TryRotOverride(IRottable rottable, out int refrigerationLevel, out int atmosphereQuality)
        {
            refrigerationLevel = atmosphereQuality = 0;
            if (RotStates.Count == 0 || rottable == null) return false;
            var go = rottable.gameObject;
            if (go == null || !RotStates.TryGetValue(go.GetInstanceID(), out var hold)) return false;
            if (!ThermalSyncRules.TryUnpackRot(hold.State, out refrigerationLevel, out atmosphereQuality)) return false;
            RotOverrides++;
            return true;
        }

        private static void Fail(string where, Exception ex)
        {
            Errors++;
            if (Errors <= 5 || Errors % 100 == 0)
                DebugConsole.LogWarning($"[ThermalSync] {where} failed (#{Errors}): {ex}");
        }

        internal static void ResetCounters()
        {
            for (int s = 0; s < Host.Length; s++) Host[s].Reset();
            for (int s = 0; s < Client.Length; s++) Client[s].Reset();
            HostResets = PeersDropped = SwapForgotten = LiveSwaps = Errors = 0;
            RotOverrides = RotExpired = RotDropped = 0;
            OverlayFrames = OverlayCellWrites = 0;
            ActiveFlushes = 0;
        }

        private static readonly string[] StreamNames = { "buildings", "items", "radiation" };

        /// <summary>netstats "thermalSync" (both roles).</summary>
        internal static Dictionary<string, object> Describe()
        {
            bool host = MultiplayerSession.IsHost;
            var d = new Dictionary<string, object>
            {
                ["role"] = host ? "host" : MultiplayerSession.IsClient ? "client" : "none",
                ["hostStreams"] = ClientNativeMirror.HostStreams,
                ["active"] = ClientNativeMirror.Active,
                ["liveSwaps"] = LiveSwaps,
                ["swapForgotten"] = SwapForgotten,
                ["errors"] = Errors,
            };
            if (host)
            {
                int entries = 0, confirmed = 0;
                foreach (var peer in Peers.Values)
                {
                    entries += peer.Count;
                    confirmed += peer.RadiationConfirmed.CountSet;
                }
                d["peers"] = Peers.Count;
                d["shadowEntries"] = entries;
                d["radiationConfirmed"] = confirmed;
                d["resets"] = HostResets;
                d["peersDropped"] = PeersDropped;
                for (int s = 0; s < ThermalSyncRules.StreamCount; s++)
                {
                    var h = Host[s];
                    d[StreamNames[s]] = new Dictionary<string, object>
                    {
                        ["scans"] = h.Scans,
                        ["entriesSent"] = h.Entries,
                        ["packets"] = h.Packets,
                        ["bytes"] = h.Bytes,
                        ["capped"] = h.Capped,
                        ["skippedPaused"] = h.SkippedPaused,
                        ["skippedSwap"] = h.SkippedSwap,
                        ["pausedScans"] = h.PausedScans,
                        ["sendFailed"] = h.SendFailed,
                        ["forgotten"] = h.Forgotten,
                        ["unknown"] = h.ByReason[(int)ThermalSendReason.Unknown],
                        ["delta"] = h.ByReason[(int)ThermalSendReason.Delta],
                        ["crossing"] = h.ByReason[(int)ThermalSendReason.Crossing],
                        ["state"] = h.ByReason[(int)ThermalSendReason.State],
                        ["aged"] = h.ByReason[(int)ThermalSendReason.Aged],
                    };
                }
                return d;
            }
            for (int s = 0; s < ThermalSyncRules.StreamCount; s++)
            {
                var c = Client[s];
                d[StreamNames[s]] = new Dictionary<string, object>
                {
                    ["packets"] = c.Packets,
                    ["records"] = c.Records,
                    ["applied"] = c.Applied,
                    ["unchanged"] = c.Unchanged,
                    ["notFound"] = c.NotFound,
                    ["stale"] = c.Stale,
                    ["ignored"] = c.Ignored,
                    ["invalid"] = c.Invalid,
                    ["swapHeld"] = c.SwapHeld,
                };
            }
            d["rotStates"] = RotStates.Count;
            d["activeFlushes"] = ActiveFlushes; // operating buildings written to the native sim at once (not at the next Sim200ms)
            d["rotOverrides"] = RotOverrides;
            d["rotExpired"] = RotExpired;
            d["rotDropped"] = RotDropped;
            d["radiationOverlay"] = Overlay.Count; // the host values written into Grid.radiation after every native frame
            d["radiationOverlayFrames"] = OverlayFrames;
            d["radiationOverlayWrites"] = OverlayCellWrites;
            d["radiationOverlayExpired"] = Overlay.Expired;
            d["radiationOverlayRefused"] = Overlay.Refused;
            return d;
        }
    }

    /// <summary>
    /// Slice 4b: Rottable.RefrigerationLevel and Rottable.AtmosphereQuality (static, declared on Rottable) on a mirror client:
    /// the host's state for an item the host told it about (RefreshModifiers, SetStatusItems and the tooltips all ask
    /// these), so preserved / refrigerated / deep-frozen and the rot modifiers are the host's even near the thresholds.
    /// </summary>
    internal static class ThermalRotPatches
    {
        [HarmonyPatch(typeof(Rottable), nameof(Rottable.RefrigerationLevel))]
        internal static class Rottable_RefrigerationLevel_ThermalPatch
        {
            private static bool Prefix(IRottable rottable, ref Rottable.RotRefrigerationLevel __result)
            {
                if (!ClientNativeMirror.Active || !ThermalSync.TryRotOverride(rottable, out int level, out _)) return true;
                __result = (Rottable.RotRefrigerationLevel)level;
                return false;
            }
        }

        [HarmonyPatch(typeof(Rottable), nameof(Rottable.AtmosphereQuality))]
        internal static class Rottable_AtmosphereQuality_ThermalPatch
        {
            private static bool Prefix(IRottable rottable, ref Rottable.RotAtmosphereQuality __result)
            {
                if (!ClientNativeMirror.Active || !ThermalSync.TryRotOverride(rottable, out _, out int atmosphere)) return true;
                __result = (Rottable.RotAtmosphereQuality)atmosphere;
                return false;
            }
        }
    }
}
