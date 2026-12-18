using System;
using System.Collections.Generic;
using ONI_Together.Networking.Packets.World;
using ONI_Together.SharedUniverse;
using Shared.Sync;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>Slice 4b, client: applies the host's thermal packets while the native mirror is on.</summary>
    internal static partial class ThermalSync
    {
        private sealed class ClientCounters
        {
            public long Packets, Records, Applied, Unchanged, NotFound, Stale, Ignored, Invalid, SwapHeld;

            public void Reset() => Packets = Records = Applied = Unchanged = NotFound = Stale = Ignored = Invalid = SwapHeld = 0;
        }

        /// <summary>A cell of the world this client is swapping right now: the swap restores it, a packet from before it would not.</summary>
        private static bool InSwap(int cell) =>
            LiveWorldSwapGuard.IsSwapping && LiveWorldSwapGuard.SwappingRect.ContainsCell(cell, Grid.WidthInCells);

        private struct RotHold
        {
            public byte State;
            public GameObject Go;
            public double Seen;
        }

        /// <summary>The host refreshes an item in view at least every 30 s (age-out); a state not refreshed for this long goes.</summary>
        private const double RotHoldSeconds = 45.0;
        private const float ApplyEpsilonKelvin = 0.01f;
        private const float ApplyEpsilonRads = 0.05f;

        private static readonly ClientCounters[] Client = { new ClientCounters(), new ClientCounters(), new ClientCounters() };
        private static readonly Dictionary<int, RotHold> RotStates = new Dictionary<int, RotHold>();
        private static readonly List<int> RotScratch = new List<int>();
        /// <summary>The host's radiation values this client holds; written into Grid.radiation (see <see cref="RadiationOverlay"/>).</summary>
        private static readonly RadiationOverlay Overlay = new RadiationOverlay();
        public static long OverlayFrames, OverlayCellWrites;
        private static readonly uint[] ClientLastSeq = new uint[ThermalSyncRules.StreamCount];
        private static readonly bool[] ClientHasSeq = new bool[ThermalSyncRules.StreamCount];
        private static double _clientRunSeconds, _nextClientSweep;
        private static bool _clientActive;

        public static long RotOverrides, RotExpired, RotDropped;

        internal static void OnPacket(ThermalSyncPacket packet)
        {
            int s = (int)packet.Stream;
            var c = Client[s];
            c.Packets++;
            c.Records += packet.Records.Count;
            if (!ClientNativeMirror.Active || Game.Instance == null || !Game.Instance.isSpawned || Game.Instance.isLoading || Grid.WidthInCells <= 0)
            {
                c.Ignored++;
                return;
            }
            if (ThermalSyncRules.IsStaleScan(ClientHasSeq[s], ClientLastSeq[s], packet.ScanSeq))
            {
                c.Stale++;
                return;
            }
            ClientHasSeq[s] = true;
            ClientLastSeq[s] = packet.ScanSeq;
            _clientActive = true;
            try
            {
                using (ClientSimWriteFilter.Enter(MirrorWriteScope.Thermal))
                {
                    switch (packet.Stream)
                    {
                        case ThermalStream.Building: ApplyBuildings(packet.Records, c); break;
                        case ThermalStream.Item: ApplyItems(packet.Records, c); break;
                        default: ApplyRadiation(packet.Records, c); break;
                    }
                }
            }
            catch (Exception ex)
            {
                Fail("apply " + packet.Stream, ex);
            }
        }

        private static void ApplyBuildings(List<ThermalRecord> records, ClientCounters c)
        {
            int applied = 0;
            for (int i = 0; i < records.Count; i++)
            {
                var r = records[i];
                int cell = ThermalSyncRules.CellOfBuildingKey(r.Key), layer = ThermalSyncRules.LayerOfBuildingKey(r.Key);
                float kelvin = ThermalSyncRules.DequantizeKelvin(r.Step);
                if (!Grid.IsValidCell(cell) || layer >= (int)ObjectLayer.NumLayers || kelvin <= 0f)
                {
                    c.Invalid++;
                    continue;
                }
                if (InSwap(cell))
                {
                    c.SwapHeld++;
                    continue;
                }
                var go = Grid.Objects[cell, layer];
                if (go == null || !go.TryGetComponent<BuildingComplete>(out var building) || building.Def == null
                    || !building.Def.UseStructureTemperature || Grid.PosToCell(go) != cell || !go.TryGetComponent<PrimaryElement>(out var pe))
                {
                    c.NotFound++;
                    continue;
                }
                if (Math.Abs(pe.Temperature - kelvin) < ApplyEpsilonKelvin)
                {
                    c.Unchanged++;
                    continue;
                }
                // StructureTemperatureComponents.OnSetTemperature: the heat exchange goes to the native sim (now, or at the
                // next Sim200ms for an operating building); the getter shows it two native calls later.
                pe.Temperature = kelvin;
                FlushActiveBuilding(go);
                c.Applied++;
                applied++;
            }
            if (applied > 0) ClientSimFlush.MarkApplied(applied);
        }

        public static long ActiveFlushes;

        /// <summary>
        /// An operating building (StructureTemperatureHeader.isActiveBuilding) only marks itself dirty in OnSetTemperature;
        /// its heat exchange would reach the native sim at the next StructureTemperatureComponents.Sim200ms, which a paused
        /// game never runs (188, 2026-12-19: a heater 3.5 K off while paused). The vanilla UpdateSimState runs now instead,
        /// as OnSetTemperature does for an idle building.
        /// </summary>
        private static void FlushActiveBuilding(GameObject go)
        {
            var comps = GameComps.StructureTemperatures;
            var handle = comps.GetHandle(go);
            if (!handle.IsValid()) return;
            comps.GetData(handle, out var header, out var payload);
            if (!header.isActiveBuilding || !header.dirty || !Sim.IsValidHandle(payload.simHandleCopy)) return;
            StructureTemperatureComponents.UpdateSimState(ref payload);
            header.dirty = false;
            comps.SetHeader(handle, header);
            ActiveFlushes++;
        }

        private static void ApplyItems(List<ThermalRecord> records, ClientCounters c)
        {
            for (int i = 0; i < records.Count; i++)
            {
                var r = records[i];
                int netId = unchecked((int)r.Key);
                if (!NetworkIdentityRegistry.TryGetQuiet(netId, out var identity) || !identity.gameObject.TryGetComponent<PrimaryElement>(out var pe))
                {
                    c.NotFound++;
                    continue;
                }
                var go = identity.gameObject;
                if (LiveWorldSwapGuard.IsSwapping && InSwap(Grid.PosToCell(go)))
                {
                    c.SwapHeld++;
                    continue;
                }
                float kelvin = ThermalSyncRules.DequantizeKelvin(r.Step);
                if (kelvin > 0f && Math.Abs(pe.Temperature - kelvin) >= ApplyEpsilonKelvin)
                {
                    pe.Temperature = kelvin; // SimTemperatureTransfer.OnSetTemperature: SetElementChunkData + the current buffer
                    c.Applied++;
                }
                else
                {
                    c.Unchanged++;
                }
                int id = go.GetInstanceID();
                if (ThermalSyncRules.TryUnpackRot(r.State, out _, out _))
                    RotStates[id] = new RotHold { State = r.State, Go = go, Seen = _clientRunSeconds };
                else
                    RotStates.Remove(id);
            }
        }

        /// <summary>
        /// The host's radiation goes into <see cref="Overlay"/> and straight into the current Grid.radiation buffer; the
        /// overlay is written again after every StepTheSim (<see cref="OnNativeFrame"/>). Not ModifyRadiationOnCell: at elapsed
        /// 0 the native field never takes those deltas (188, 2026-12-19), they would only wait for the next real step.
        /// </summary>
        private static unsafe void ApplyRadiation(List<ThermalRecord> records, ClientCounters c)
        {
            if (Grid.radiation == null || !DlcManager.IsExpansion1Active())
            {
                c.Ignored++;
                return;
            }
            float* field = Grid.radiation;
            double now = _clientRunSeconds;
            for (int i = 0; i < records.Count; i++)
            {
                var r = records[i];
                float target = ThermalSyncRules.DequantizeRadiation(r.Step);
                int run = Math.Max(1, r.Run);
                for (int k = 0; k < run; k++)
                {
                    int cell = unchecked((int)(r.Key + (uint)k));
                    if (!Grid.IsValidCell(cell))
                    {
                        c.Invalid++;
                        continue;
                    }
                    if (InSwap(cell))
                    {
                        c.SwapHeld++;
                        continue;
                    }
                    float current = field[cell];
                    if (!Overlay.Set(cell, target, current, now))
                    {
                        c.Invalid++; // overlay full
                        continue;
                    }
                    if (Math.Abs(current - target) < ApplyEpsilonRads)
                    {
                        c.Unchanged++;
                        continue;
                    }
                    field[cell] = target;
                    c.Applied++;
                }
            }
        }

        /// <summary>BackwallManager.UpdateFromSim postfix (inside Game.StepTheSim, Grid.radiation just re-pointed): the overlay again.</summary>
        internal static unsafe void OnNativeFrame()
        {
            int n = Overlay.Count;
            if (n == 0 || Grid.radiation == null || !ClientNativeMirror.Active) return;
            float* field = Grid.radiation;
            int cells = Grid.CellCount;
            for (int i = 0; i < n; i++)
            {
                int cell = Overlay.CellAt(i);
                if ((uint)cell < (uint)cells) field[cell] = Overlay.ValueAt(i);
            }
            OverlayFrames++;
            OverlayCellWrites += n;
        }

        private static void ClientTick()
        {
            if (!ClientNativeMirror.Active)
            {
                if (_clientActive) ClientReset(); // mirror off: the client's own sim runs again
                return;
            }
            if (SpeedControlScreen.Instance == null || !SpeedControlScreen.Instance.IsPaused)
                _clientRunSeconds += Time.unscaledDeltaTime;
            double now = MonotonicClock.Seconds;
            if (now < _nextClientSweep) return;
            _nextClientSweep = now + 1.0;
            Overlay.Expire(_clientRunSeconds);
            if (RotStates.Count == 0) return;
            RotScratch.Clear();
            foreach (var kv in RotStates)
            {
                if (kv.Value.Go == null) { RotScratch.Add(kv.Key); RotDropped++; }
                else if (_clientRunSeconds - kv.Value.Seen > RotHoldSeconds) { RotScratch.Add(kv.Key); RotExpired++; }
            }
            for (int i = 0; i < RotScratch.Count; i++) RotStates.Remove(RotScratch[i]);
            RotScratch.Clear();
        }

        private static void ClientReset()
        {
            RotStates.Clear();
            Overlay.Clear();
            Array.Clear(ClientHasSeq, 0, ClientHasSeq.Length);
            _clientActive = false;
        }
    }
}
