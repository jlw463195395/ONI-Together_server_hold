#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace Shared.Sync
{
    /// <summary>Slice 4c (test tooling only): the cell state of a rig dump, Element.State without its flags.</summary>
    public static class RigCellState
    {
        public const byte Vacuum = 0, Gas = 1, Liquid = 2, Solid = 3;
    }

    /// <summary>One cell of a rig box as one side sees it (TestHarness "rig dump").</summary>
    public sealed class RigCellSample
    {
        public int Cell, X, Y;
        public string El = string.Empty;
        public byte State;
        /// <summary>kg.</summary>
        public double Mass;
        /// <summary>K.</summary>
        public double Temp;
        /// <summary>K from the cell's temperature to its element's nearest phase point; -1 when the element has none.</summary>
        public double Phase = -1;
        /// <summary>A door's placement cell (open or closed): doors are compared by their counts, not by the element check.</summary>
        public bool Door;
        /// <summary>A built tile or a closed door holds the cell: its solid is the building's, not the rig's.</summary>
        public bool Occ;
    }

    public sealed class RigDoorSample
    {
        public int Cell;
        public string Prefab = string.Empty;
        public bool Open;
        public string Control = string.Empty;
        /// <summary>Transitions since "rig watch" (sampled every frame); 0 when not watched.</summary>
        public long Opens, Closes, ControlChanges;
        /// <summary>Control-state changes into Opened (the logic latches that ask the door to open) since "rig watch".</summary>
        public long OpenRequests;
        public bool Watched;
        /// <summary>The door's Operational / EnergyConsumer state and its state machine state when dumped (diagnostics).</summary>
        public bool Operational, Powered;
        public string State = string.Empty;
    }

    public sealed class RigBuildingSample
    {
        public int Cell;
        public string Prefab = string.Empty;
        public string El = string.Empty;
        /// <summary>K: the structure temperature, or for a tile (<see cref="CellTemp"/>) the temperature of the cell it fills.</summary>
        public double Temp;
        public int NetId;
        /// <summary>A tile (SimCellOccupier): its heat is the cell's, its PrimaryElement keeps the build temperature.</summary>
        public bool CellTemp;
    }

    public sealed class RigItemSample
    {
        public int NetId;
        public string Prefab = string.Empty;
        public int Cell;
        public string El = string.Empty;
        public double Mass, Temp;
        /// <summary>Rottable.RefrigerationLevel / AtmosphereQuality / state machine state; empty when the item does not rot.</summary>
        public string Refrigeration = string.Empty, Atmosphere = string.Empty, RotState = string.Empty;
        public double Rot = -1;
    }

    public sealed class RigPipeSample
    {
        public int Cell;
        public bool Liquid;
        public string El = string.Empty;
        public double Mass, Temp;
        /// <summary>A Slice 3b fine pipe cell (conduit temperature sensor / thermo aquatuner neighbourhood).</summary>
        public bool Fine;
    }

    /// <summary>Falling-liquid particles that appeared in the watched box since "rig watch".</summary>
    public sealed class RigDropSample
    {
        public bool Watching;
        /// <summary>New particles grouped by frame and column (one AddParticle call splits into several particles).</summary>
        public long Events, Particles;
        public double MassKg;
        public int Live;
    }

    /// <summary>A named part of a rig: its fluid mass is compared; Gas set: any other gas there is foreign ("Vacuum": every gas).</summary>
    public sealed class RigRegion
    {
        public string Name = string.Empty;
        public int X0, Y0, X1, Y1;
        public string Gas = string.Empty;
        /// <summary>Count natural solids too (magma that froze), never the walls or a building's cells.</summary>
        public bool Solids;
    }

    /// <summary>What the host knows about a rig it made ("rig make"): embedded in the host's dump of the rig's box.</summary>
    public sealed class RigMeta
    {
        public string Name = string.Empty, Rig = string.Empty;
        public List<RigRegion> Regions = new List<RigRegion>();
        public List<int> Plates = new List<int>();
        public List<int> Doors = new List<int>();
    }

    public sealed class RigSnapshot
    {
        public string Role = string.Empty, Tag = string.Empty;
        public int World;
        public int X0, Y0, X1, Y1;
        public double GameTime;
        public bool Paused, Mirror;
        public List<RigCellSample> Cells = new List<RigCellSample>();
        public List<RigDoorSample> Doors = new List<RigDoorSample>();
        public List<RigBuildingSample> Buildings = new List<RigBuildingSample>();
        public List<RigItemSample> Items = new List<RigItemSample>();
        public List<RigPipeSample> Pipes = new List<RigPipeSample>();
        public RigDropSample Drops = new RigDropSample();
        public RigMeta? Meta;
    }

    /// <summary>The reviewer's limits (Slice 4c), one place.</summary>
    public sealed class RigLimits
    {
        /// <summary>Thin liquids: per cell max(1 g, 2 %).</summary>
        public double LiquidMassAbsKg = 0.001, LiquidMassRel = 0.02;
        /// <summary>Closed cavity / chamber mass: 1 % of the host's (floor 1 kg).</summary>
        public double RegionMassRel = 0.01, RegionFloorKg = 1.0;
        public double PlateDeltaK = 0.5;
        public double NearPhaseWindowK = 3.0, NearPhaseDeltaK = 0.3;
        public double ElementMismatchShare = 0.001;
        public double FinePipeDeltaK = 0.1;
        /// <summary>Droplets: the client shows the host's particles (mass within 5 %, AddParticle events within max(1, 10 %)).</summary>
        public double DropMassRel = 0.05, DropEventRel = 0.10;
        /// <summary>Temperature stream detection: the host moved more than this since the base dump ...</summary>
        public double StreamMovedK = 0.5;
        /// <summary>... while the client moved less than this: the client does not get the host's temperatures (Slice 4b absent).</summary>
        public double StreamStillK = 0.05;
    }

    public sealed class RigRegionResult
    {
        public string Name = string.Empty, Gas = string.Empty;
        public double HostKg, ClientKg, RelErr;
        /// <summary>Foreign gas cells (-1: the region has no gas rule).</summary>
        public int HostForeign = -1, ClientForeign = -1;
    }

    public sealed class RigCheck
    {
        public string Name = string.Empty;
        public bool Ok, Skip;
        /// <summary>The limit holds for nativemirror=0 too (host physics, replication); otherwise mirror=0 prints it as INFO.</summary>
        public bool Both;
        public string Detail = string.Empty;
    }

    public sealed class RigCompareResult
    {
        public string Rig = string.Empty, Name = string.Empty;
        public int Cells, MissingCells, ElementMismatches, DoorCellMismatches, VacuumMismatches;
        public double ElementMismatchShare;
        public int LiquidCells, LiquidMassBad;
        public double LiquidMaxErrG, LiquidMaxErrRel, GasMaxErrRel;
        public int NearPhaseCells, NearPhaseBad;
        public double NearPhaseMaxDeltaK;
        public List<RigRegionResult> Regions = new List<RigRegionResult>();
        public int Buildings, BuildingsMissing;
        public double BuildingMaxDeltaK;
        public int Plates, PlatesMissing;
        public double PlateMaxDeltaK;
        /// <summary>present | absent | unknown (no base dumps, or the host's plates did not move).</summary>
        public string ThermalStream = "unknown";
        /// <summary>The same detection over the items (present | absent | unknown); items are excused only while absent.</summary>
        public string ItemStream = "unknown";
        public int Items, ItemsMissing, RefrigerationMismatches, AtmosphereMismatches, ItemsAwaitingStream;
        public double ItemMaxDeltaK;
        public int Doors, DoorsMissing, DoorsIdle;
        public long DoorCountDiff, HostDoorTransitions, ClientDoorTransitions;
        /// <summary>Sum over doors of |host - client| control-state changes (the host's logic latches the client applied).</summary>
        public long DoorLatchDiff, HostOpenRequests, ClientOpenRequests;
        /// <summary>FinePipes: the host's fine pipe cells; FinePipeFilled: those with contents on both sides (the ones compared).</summary>
        public int Pipes, PipesMissing, PipeElementMismatches, FinePipes, FinePipeFilled, FinePipeBad;
        public double PipeMaxDeltaK, FinePipeMaxDeltaK;
        public RigDropSample HostDrops = new RigDropSample(), ClientDrops = new RigDropSample();
        public double DropMassRelErr;
        public int NonWallCells, HostSteamCells;
        public List<string> Notes = new List<string>();
    }

    /// <summary>
    /// Slice 4c: host against client for one rig box, cell by cell and entity by entity, with the reviewer's limits
    /// (RigLimits) and the checks of each rig kind. Pure: TestHarness "rig compare" reads the two dumps and writes the result.
    /// </summary>
    public static class RigCompareRules
    {
        public const string WallElement = "Unobtanium";
        public const string VacuumElement = "Vacuum";
        private const int MaxNotes = 16;

        public static bool LiquidMassOk(double hostKg, double clientKg, RigLimits limits) =>
            Math.Abs(clientKg - hostKg) <= Math.Max(limits.LiquidMassAbsKg, limits.LiquidMassRel * Math.Abs(hostKg));

        /// <summary>|client - host| / max(|host|, floor): the floor keeps an almost empty region from dividing by about 0.</summary>
        public static double RelativeError(double hostValue, double clientValue, double floor) =>
            Math.Abs(clientValue - hostValue) / Math.Max(Math.Abs(hostValue), floor);

        /// <summary>K to the nearest phase point the element has (its low / high transition temperature); -1: none.</summary>
        public static double PhaseDistance(double temperature, bool hasLow, double lowTemp, bool hasHigh, double highTemp)
        {
            double best = double.MaxValue;
            if (hasLow) best = Math.Min(best, Math.Abs(temperature - lowTemp));
            if (hasHigh) best = Math.Min(best, Math.Abs(temperature - highTemp));
            return best == double.MaxValue ? -1 : best;
        }

        public static bool InRegion(RigCellSample c, RigRegion r) => c.X >= r.X0 && c.X <= r.X1 && c.Y >= r.Y0 && c.Y <= r.Y1;

        public static double RegionMass(List<RigCellSample> cells, RigRegion region)
        {
            double kg = 0;
            foreach (var c in cells)
            {
                if (!InRegion(c, region)) continue;
                if (c.State == RigCellState.Gas || c.State == RigCellState.Liquid) kg += c.Mass;
                else if (region.Solids && c.State == RigCellState.Solid && !c.Occ && !c.Door && c.El != WallElement) kg += c.Mass;
            }
            return kg;
        }

        /// <summary>Gas cells of another element than the region's (every gas cell for "Vacuum"); -1 without a gas rule.</summary>
        public static int RegionForeignGas(List<RigCellSample> cells, RigRegion region)
        {
            if (string.IsNullOrEmpty(region.Gas)) return -1;
            int n = 0;
            foreach (var c in cells)
                if (InRegion(c, region) && c.State == RigCellState.Gas && c.El != region.Gas) n++;
            return n;
        }

        /// <summary>
        /// Whether a client gets the host's building / item temperatures (Slice 4b). Each track: host base, host now, client
        /// base, client now. "absent": every track the host moved stayed still on the client; "present": one followed;
        /// "unknown": the host moved none.
        /// </summary>
        public static string StreamState(List<double[]> tracks, RigLimits limits)
        {
            bool moved = false, followed = false;
            foreach (var t in tracks)
            {
                if (Math.Abs(t[1] - t[0]) <= limits.StreamMovedK) continue;
                moved = true;
                if (Math.Abs(t[3] - t[2]) >= limits.StreamStillK) followed = true;
            }
            return !moved ? "unknown" : followed ? "present" : "absent";
        }

        public static RigCompareResult Compare(RigSnapshot host, RigSnapshot client, RigLimits limits, RigSnapshot? baseHost = null, RigSnapshot? baseClient = null)
        {
            var r = new RigCompareResult { Rig = host.Meta?.Rig ?? string.Empty, Name = host.Meta?.Name ?? host.Tag };
            CompareCells(host, client, limits, r);
            if (host.Meta != null)
            {
                foreach (var region in host.Meta.Regions)
                {
                    var rr = new RigRegionResult { Name = region.Name, Gas = region.Gas };
                    rr.HostKg = Math.Round(RegionMass(host.Cells, region), 4);
                    rr.ClientKg = Math.Round(RegionMass(client.Cells, region), 4);
                    rr.RelErr = RelativeError(rr.HostKg, rr.ClientKg, limits.RegionFloorKg);
                    rr.HostForeign = RegionForeignGas(host.Cells, region);
                    rr.ClientForeign = RegionForeignGas(client.Cells, region);
                    r.Regions.Add(rr);
                }
            }
            CompareBuildings(host, client, limits, baseHost, baseClient, r);
            CompareItems(host, client, limits, baseHost, baseClient, r);
            CompareDoors(host, client, r);
            ComparePipes(host, client, limits, r);
            r.HostDrops = host.Drops ?? new RigDropSample();
            r.ClientDrops = client.Drops ?? new RigDropSample();
            r.DropMassRelErr = RelativeError(r.HostDrops.MassKg, r.ClientDrops.MassKg, 1.0);
            return r;
        }

        private static void CompareCells(RigSnapshot host, RigSnapshot client, RigLimits limits, RigCompareResult r)
        {
            var byCell = new Dictionary<int, RigCellSample>(client.Cells.Count);
            foreach (var c in client.Cells) byCell[c.Cell] = c;
            foreach (var h in host.Cells)
            {
                if (h.El == "Steam") r.HostSteamCells++;
                if (!byCell.TryGetValue(h.Cell, out var c)) { r.MissingCells++; continue; }
                r.Cells++;
                if (h.El != WallElement) r.NonWallCells++;
                bool door = h.Door || c.Door;
                if (h.El != c.El)
                {
                    if (door) r.DoorCellMismatches++;
                    else { r.ElementMismatches++; Note(r, $"el {h.X},{h.Y} host={h.El} {G(h.Mass)}g client={c.El} {G(c.Mass)}g"); }
                }
                if (h.State == RigCellState.Vacuum && c.State != RigCellState.Vacuum && !door)
                {
                    r.VacuumMismatches++;
                    Note(r, $"vac {h.X},{h.Y} client={c.El} {G(c.Mass)}g");
                }
                if (h.El != c.El) continue;
                if (h.State == RigCellState.Liquid)
                {
                    r.LiquidCells++;
                    double err = Math.Abs(c.Mass - h.Mass);
                    double rel = h.Mass > 0 ? err / h.Mass : 0;
                    r.LiquidMaxErrG = Math.Max(r.LiquidMaxErrG, err * 1000.0);
                    r.LiquidMaxErrRel = Math.Max(r.LiquidMaxErrRel, rel);
                    if (!LiquidMassOk(h.Mass, c.Mass, limits))
                    {
                        r.LiquidMassBad++;
                        Note(r, $"liq {h.X},{h.Y} {h.El} host={G(h.Mass)}g client={G(c.Mass)}g");
                    }
                }
                else if (h.State == RigCellState.Gas && h.Mass > 0)
                    r.GasMaxErrRel = Math.Max(r.GasMaxErrRel, Math.Abs(c.Mass - h.Mass) / h.Mass);
                if (h.Phase >= 0 && h.Phase <= limits.NearPhaseWindowK)
                {
                    r.NearPhaseCells++;
                    double d = Math.Abs(c.Temp - h.Temp);
                    r.NearPhaseMaxDeltaK = Math.Max(r.NearPhaseMaxDeltaK, d);
                    if (d > limits.NearPhaseDeltaK)
                    {
                        r.NearPhaseBad++;
                        Note(r, $"phase {h.X},{h.Y} {h.El} host={F(h.Temp, 2)}K client={F(c.Temp, 2)}K");
                    }
                }
            }
            r.ElementMismatchShare = r.NonWallCells > 0 ? (double)r.ElementMismatches / r.NonWallCells : 0;
        }

        private static string Key(string prefab, int cell) => prefab + "@" + cell.ToString(CultureInfo.InvariantCulture);

        private static void CompareBuildings(RigSnapshot host, RigSnapshot client, RigLimits limits, RigSnapshot? baseHost, RigSnapshot? baseClient, RigCompareResult r)
        {
            var clientBy = new Dictionary<string, RigBuildingSample>();
            foreach (var b in client.Buildings) clientBy[Key(b.Prefab, b.Cell)] = b;
            Dictionary<string, RigBuildingSample>? baseHostBy = null, baseClientBy = null;
            if (baseHost != null && baseClient != null)
            {
                baseHostBy = new Dictionary<string, RigBuildingSample>();
                baseClientBy = new Dictionary<string, RigBuildingSample>();
                foreach (var b in baseHost.Buildings) baseHostBy[Key(b.Prefab, b.Cell)] = b;
                foreach (var b in baseClient.Buildings) baseClientBy[Key(b.Prefab, b.Cell)] = b;
            }
            var plates = new HashSet<int>(host.Meta != null ? host.Meta.Plates : new List<int>());
            var tracks = new List<double[]>();
            foreach (var h in host.Buildings)
            {
                string key = Key(h.Prefab, h.Cell);
                bool plate = plates.Contains(h.Cell);
                r.Buildings++;
                if (plate) r.Plates++;
                if (!clientBy.TryGetValue(key, out var c))
                {
                    r.BuildingsMissing++;
                    if (plate) r.PlatesMissing++;
                    Note(r, "missing building " + key);
                    continue;
                }
                double d = Math.Abs(c.Temp - h.Temp);
                r.BuildingMaxDeltaK = Math.Max(r.BuildingMaxDeltaK, d);
                if (!plate) continue;
                r.PlateMaxDeltaK = Math.Max(r.PlateMaxDeltaK, d);
                if (baseHostBy != null && baseClientBy != null && baseHostBy.TryGetValue(key, out var bh) && baseClientBy.TryGetValue(key, out var bc))
                    tracks.Add(new[] { bh.Temp, h.Temp, bc.Temp, c.Temp });
            }
            r.ThermalStream = tracks.Count > 0 ? StreamState(tracks, limits) : "unknown";
        }

        private static Dictionary<string, RigItemSample> ItemIndex(List<RigItemSample> items)
        {
            var by = new Dictionary<string, RigItemSample>();
            foreach (var i in items)
            {
                if (i.NetId != 0) by["#" + i.NetId.ToString(CultureInfo.InvariantCulture)] = i;
                by[Key(i.Prefab, i.Cell)] = i;
            }
            return by;
        }

        private static RigItemSample? FindItem(Dictionary<string, RigItemSample>? by, RigItemSample i)
        {
            if (by == null) return null;
            if (i.NetId != 0 && by.TryGetValue("#" + i.NetId.ToString(CultureInfo.InvariantCulture), out var found)) return found;
            return by.TryGetValue(Key(i.Prefab, i.Cell), out found) ? found : null;
        }

        private static void CompareItems(RigSnapshot host, RigSnapshot client, RigLimits limits, RigSnapshot? baseHost, RigSnapshot? baseClient, RigCompareResult r)
        {
            var clientBy = ItemIndex(client.Items);
            var baseHostBy = baseHost != null && baseClient != null ? ItemIndex(baseHost.Items) : null;
            var baseClientBy = baseHost != null && baseClient != null ? ItemIndex(baseClient.Items) : null;
            // The item temperature stream (Slice 4b) over every item with base dumps: once one item the host moved followed
            // on the client the stream is there, and no item is excused (an item under the stream's 1 K threshold only looks
            // "still"; a refrigeration level difference is then a real mismatch).
            var tracks = new List<double[]>();
            foreach (var h in host.Items)
            {
                var c = FindItem(clientBy, h);
                var bh = FindItem(baseHostBy, h);
                var bc = c != null ? FindItem(baseClientBy, c) : null;
                if (c != null && bh != null && bc != null) tracks.Add(new[] { bh.Temp, h.Temp, bc.Temp, c.Temp });
            }
            r.ItemStream = tracks.Count > 0 ? StreamState(tracks, limits) : "unknown";
            foreach (var h in host.Items)
            {
                r.Items++;
                var c = FindItem(clientBy, h);
                if (c == null) { r.ItemsMissing++; Note(r, $"missing item {h.Prefab}#{h.NetId}@{h.Cell}"); continue; }
                r.ItemMaxDeltaK = Math.Max(r.ItemMaxDeltaK, Math.Abs(c.Temp - h.Temp));
                bool awaiting = false;
                var bh = FindItem(baseHostBy, h);
                var bc = FindItem(baseClientBy, c);
                if (r.ItemStream == "absent" && bh != null && bc != null && Math.Abs(h.Temp - bh.Temp) > limits.StreamMovedK && Math.Abs(c.Temp - bc.Temp) < limits.StreamStillK)
                {
                    awaiting = true;
                    r.ItemsAwaitingStream++;
                }
                if (h.Refrigeration != c.Refrigeration && !awaiting)
                {
                    r.RefrigerationMismatches++;
                    Note(r, $"refr {h.Prefab}#{h.NetId} host={h.Refrigeration} {F(h.Temp, 2)}K client={c.Refrigeration} {F(c.Temp, 2)}K");
                }
                if (h.Atmosphere != c.Atmosphere)
                {
                    r.AtmosphereMismatches++;
                    Note(r, $"atm {h.Prefab}#{h.NetId} host={h.Atmosphere} client={c.Atmosphere}");
                }
            }
        }

        private static void CompareDoors(RigSnapshot host, RigSnapshot client, RigCompareResult r)
        {
            var clientBy = new Dictionary<int, RigDoorSample>();
            foreach (var d in client.Doors) clientBy[d.Cell] = d;
            foreach (var h in host.Doors)
            {
                r.Doors++;
                if (h.Opens == 0) r.DoorsIdle++;
                r.HostDoorTransitions += h.Opens + h.Closes;
                r.HostOpenRequests += h.OpenRequests;
                if (!clientBy.TryGetValue(h.Cell, out var c)) { r.DoorsMissing++; Note(r, $"missing door {h.Prefab}@{h.Cell}"); continue; }
                r.ClientDoorTransitions += c.Opens + c.Closes;
                r.ClientOpenRequests += c.OpenRequests;
                long diff = Math.Abs(h.Opens - c.Opens) + Math.Abs(h.Closes - c.Closes);
                long latch = Math.Abs(h.ControlChanges - c.ControlChanges);
                r.DoorCountDiff += diff;
                r.DoorLatchDiff += latch;
                if (diff != 0 || latch != 0)
                    Note(r, $"door {h.Cell} host opens={h.Opens} closes={h.Closes} latches={h.ControlChanges} openRequests={h.OpenRequests} {h.State} powered={h.Powered}"
                        + $" client opens={c.Opens} closes={c.Closes} latches={c.ControlChanges} openRequests={c.OpenRequests} {c.State} powered={c.Powered}");
            }
        }

        private static void ComparePipes(RigSnapshot host, RigSnapshot client, RigLimits limits, RigCompareResult r)
        {
            var clientBy = new Dictionary<long, RigPipeSample>();
            foreach (var p in client.Pipes) clientBy[PipeKey(p)] = p;
            foreach (var h in host.Pipes)
            {
                r.Pipes++;
                if (h.Fine) r.FinePipes++;
                if (!clientBy.TryGetValue(PipeKey(h), out var c)) { r.PipesMissing++; Note(r, $"missing pipe {h.Cell}"); continue; }
                bool hostEmpty = h.Mass <= 0, clientEmpty = c.Mass <= 0;
                bool same = h.El == c.El || (hostEmpty && clientEmpty);
                if (!same)
                {
                    r.PipeElementMismatches++;
                    Note(r, $"pipe {h.Cell} host={h.El} {G(h.Mass)}g client={c.El} {G(c.Mass)}g");
                    continue;
                }
                if (hostEmpty || clientEmpty) continue;
                double d = Math.Abs(c.Temp - h.Temp);
                r.PipeMaxDeltaK = Math.Max(r.PipeMaxDeltaK, d);
                if (!h.Fine) continue;
                r.FinePipeFilled++;
                r.FinePipeMaxDeltaK = Math.Max(r.FinePipeMaxDeltaK, d);
                if (d > limits.FinePipeDeltaK) r.FinePipeBad++;
            }
        }

        private static long PipeKey(RigPipeSample p) => ((long)p.Cell << 1) | (p.Liquid ? 1L : 0L);

        public static RigRegionResult? Region(RigCompareResult r, string name)
        {
            foreach (var rr in r.Regions)
                if (rr.Name == name) return rr;
            return null;
        }

        /// <summary>
        /// The reviewer's limits for one rig kind at one measurement: phase "t0" (just built, timers held), "mid" (running:
        /// door and droplet counts are printed, not checked) or "end" (timers held and settled: everything checked).
        /// </summary>
        public static List<RigCheck> Checks(RigCompareResult r, RigLimits l, string phase)
        {
            var list = new List<RigCheck>();
            bool t0 = phase == "t0", end = phase == "end";
            Add(list, "rig replicated on the client (cells, buildings, doors, items)", r.MissingCells == 0 && r.BuildingsMissing == 0 && r.DoorsMissing == 0 && r.ItemsMissing == 0, true,
                $"missing cells={r.MissingCells} buildings={r.BuildingsMissing}/{r.Buildings} doors={r.DoorsMissing}/{r.Doors} items={r.ItemsMissing}/{r.Items}");
            string el = $"mismatches={r.ElementMismatches}/{r.NonWallCells} ({Pct(r.ElementMismatchShare)}) doorCells={r.DoorCellMismatches}";
            switch (r.Rig)
            {
                case "vacuumfood":
                {
                    Add(list, "vacuum stays vacuum on the client (host vacuum, client not: 0)", r.VacuumMismatches == 0, false, $"cells={r.VacuumMismatches}");
                    var vacuum = Region(r, "vacuum");
                    if (vacuum != null) Add(list, "host vacuum chamber holds no gas", vacuum.HostForeign == 0, true, $"host gas cells={vacuum.HostForeign} client={vacuum.ClientForeign}");
                    string items = $"items={r.Items} refrigeration={r.RefrigerationMismatches} atmosphere={r.AtmosphereMismatches} awaiting={r.ItemsAwaitingStream} maxItemDT={F(r.ItemMaxDeltaK, 2)}K itemStream={r.ItemStream}";
                    Add(list, "rottable refrigeration level equal (frozen < 255.15 K / refrigerated < 277.15 K / normal)", r.Items > 0 && r.RefrigerationMismatches == 0, false, items);
                    Add(list, "rottable atmosphere quality equal", r.Items > 0 && r.AtmosphereMismatches == 0, false, items);
                    if (r.ItemsAwaitingStream > 0)
                        Skip(list, "item temperatures follow the host", $"{r.ItemsAwaitingStream} item(s) moved on the host and stayed on the client: needs the Slice 4b temperature stream");
                    var co2 = Region(r, "co2");
                    if (co2 != null) Add(list, "CO2 chamber gas mass within 1 %", co2.RelErr <= l.RegionMassRel, false, RegionText(co2));
                    break;
                }
                case "liquidlock":
                    Add(list, "element per cell equal (0 diff)", r.ElementMismatches == 0, false, el);
                    Add(list, "thin liquid mass per cell within max(1 g, 2 %)", r.LiquidCells > 0 && r.LiquidMassBad == 0, false,
                        $"bad={r.LiquidMassBad}/{r.LiquidCells} maxErr={F(r.LiquidMaxErrG, 2)}g/{Pct(r.LiquidMaxErrRel)}");
                    foreach (var rr in r.Regions)
                    {
                        if (rr.HostForeign < 0) continue;
                        Add(list, $"lock holds on the host: no foreign gas in {rr.Name}", rr.HostForeign == 0, true, RegionText(rr));
                        Add(list, $"lock holds on the client: no foreign gas in {rr.Name}", rr.ClientForeign == 0, false, RegionText(rr));
                    }
                    break;
                case "doorcompress":
                {
                    var cavity = Region(r, "cavity");
                    Add(list, "closed cavity fluid mass within 1 % of the host", cavity != null && cavity.RelErr <= l.RegionMassRel, false, cavity != null ? RegionText(cavity) : "no cavity region");
                    DoorChecks(list, r, t0, end);
                    break;
                }
                case "magmadrip":
                {
                    DoorChecks(list, r, t0, end);
                    string drops = $"host events={r.HostDrops.Events} particles={r.HostDrops.Particles} mass={F(r.HostDrops.MassKg, 2)}kg | client events={r.ClientDrops.Events} particles={r.ClientDrops.Particles} mass={F(r.ClientDrops.MassKg, 2)}kg err={Pct(r.DropMassRelErr)}";
                    if (!t0) Add(list, "magma drips on the host", r.HostDrops.Watching && r.HostDrops.Particles > 0, true, drops);
                    if (end)
                    {
                        long eventTolerance = Math.Max(1L, (long)Math.Ceiling(l.DropEventRel * r.HostDrops.Events));
                        bool events = Math.Abs(r.ClientDrops.Events - r.HostDrops.Events) <= eventTolerance;
                        Add(list, "droplets: the client shows the host's (mass within 5 %, events within max(1, 10 %))", r.HostDrops.Particles > 0 && events && r.DropMassRelErr <= l.DropMassRel, false, drops);
                    }
                    else if (!t0) Skip(list, "droplets: the client shows the host's", "mid-run, checked at the end: " + drops);
                    Add(list, "magma / rock elements agree (0 diff)", r.ElementMismatches == 0, false, el);
                    PlateCheck(list, r, l);
                    break;
                }
                case "pump":
                {
                    Add(list, "outlet pipe contents element equal (0 diff)", r.Pipes > 0 && r.PipesMissing == 0 && r.PipeElementMismatches == 0, false,
                        $"pipes={r.Pipes} missing={r.PipesMissing} mismatches={r.PipeElementMismatches} maxDT={F(r.PipeMaxDeltaK, 2)}K");
                    foreach (var name in new[] { "pool", "outlet" })
                    {
                        var rr = Region(r, name);
                        if (rr != null) Add(list, $"{name} chamber mass within 1 %", rr.RelErr <= l.RegionMassRel, false, RegionText(rr));
                    }
                    var outlet = Region(r, "outlet");
                    if (!t0) Add(list, "pump moves liquid on the host (outlet fills)", outlet != null && outlet.HostKg > 1.0, true, outlet != null ? RegionText(outlet) : "no outlet region");
                    // class 8, conduit cooling: the pipe thermo sensor's fine cells (Slice 3b) within 0.1 K
                    if (r.FinePipeFilled > 0)
                        Add(list, "fine pipe cells |dT| <= 0.1 K (conduit cooling past a pipe thermo sensor)", r.FinePipeBad == 0, false, $"bad={r.FinePipeBad}/{r.FinePipeFilled} filled of {r.FinePipes} maxDT={F(r.FinePipeMaxDeltaK, 3)}K");
                    else Skip(list, "fine pipe cells |dT| <= 0.1 K (conduit cooling past a pipe thermo sensor)", $"no filled fine pipe cell on both sides (fine cells={r.FinePipes})");
                    break;
                }
                case "boiler":
                    Add(list, "element mismatch <= 0.1 % of cells", r.ElementMismatchShare <= l.ElementMismatchShare, false, el);
                    if (r.NearPhaseCells > 0)
                        Add(list, "cells within 3 K of a phase point: |dT| <= 0.3 K", r.NearPhaseBad == 0, false, $"bad={r.NearPhaseBad}/{r.NearPhaseCells} maxDT={F(r.NearPhaseMaxDeltaK, 3)}K");
                    else Skip(list, "cells within 3 K of a phase point: |dT| <= 0.3 K", "no cell within 3 K of a phase point at this moment");
                    // checked at the end: whether a 0.2 s pulse lets water past the airlock is a race of the door's own state
                    // machine (188: the host's chamber was still empty at mid in one of three runs)
                    if (end) Add(list, "water flashes to steam on the host", r.HostSteamCells > 0, true, $"host steam cells={r.HostSteamCells}");
                    else if (!t0) Skip(list, "water flashes to steam on the host", $"mid-run, checked at the end: host steam cells={r.HostSteamCells}");
                    DoorChecks(list, r, t0, end);
                    break;
                default:
                    Add(list, "element per cell equal (0 diff)", r.ElementMismatches == 0, false, el);
                    if (r.FinePipeFilled > 0)
                        Add(list, "fine pipe cells |dT| <= 0.1 K", r.FinePipeBad == 0, false, $"bad={r.FinePipeBad}/{r.FinePipeFilled} filled of {r.FinePipes} maxDT={F(r.FinePipeMaxDeltaK, 3)}K");
                    else Skip(list, "fine pipe cells |dT| <= 0.1 K", $"no filled fine pipe cell in the box (fine cells={r.FinePipes})");
                    break;
            }
            return list;
        }

        private static void DoorChecks(List<RigCheck> list, RigCompareResult r, bool t0, bool end)
        {
            string doors = $"doors={r.Doors} idle={r.DoorsIdle} diff={r.DoorCountDiff} host transitions={r.HostDoorTransitions} client={r.ClientDoorTransitions}"
                + $" | latchDiff={r.DoorLatchDiff} openRequests host={r.HostOpenRequests} client={r.ClientOpenRequests}";
            if (t0) return;
            Add(list, "doors cycle on the host", r.Doors > 0 && r.DoorsIdle == 0, true, doors);
            if (end)
            {
                Add(list, "door open/close counts equal", r.Doors > 0 && r.DoorCountDiff == 0, false, doors);
                // Diagnostic beside the limit: every host logic latch applied once on the client (Slice 3c), whatever the
                // door's own state machine made of it.
                Add(list, "door latches equal (control-state changes, Slice 3c)", r.Doors > 0 && r.DoorLatchDiff == 0, false, doors);
            }
            else Skip(list, "door open/close counts equal", "mid-cycle, checked at the end: " + doors);
        }

        private static void PlateCheck(List<RigCheck> list, RigCompareResult r, RigLimits l)
        {
            const string name = "plate / tile temperature within 0.5 K";
            string detail = $"plates={r.Plates} missing={r.PlatesMissing} maxDT={F(r.PlateMaxDeltaK, 3)}K stream={r.ThermalStream}";
            if (r.Plates == 0 || r.PlatesMissing > 0) Add(list, name, false, false, detail);
            else if (r.ThermalStream == "absent") Skip(list, name, "building temperature stream absent (Slice 4b not in this build): " + detail);
            else Add(list, name, r.PlateMaxDeltaK <= l.PlateDeltaK, false, detail);
        }

        private static string RegionText(RigRegionResult rr)
        {
            string text = $"{rr.Name} host={F(rr.HostKg, 3)}kg client={F(rr.ClientKg, 3)}kg err={Pct(rr.RelErr)}";
            return rr.HostForeign >= 0 ? text + $" foreign gas host={rr.HostForeign} client={rr.ClientForeign} (allowed {rr.Gas})" : text;
        }

        private static void Add(List<RigCheck> list, string name, bool ok, bool both, string detail) =>
            list.Add(new RigCheck { Name = name, Ok = ok, Both = both, Detail = detail });

        private static void Skip(List<RigCheck> list, string name, string detail) =>
            list.Add(new RigCheck { Name = name, Ok = true, Skip = true, Detail = detail });

        /// <summary>One line: every metric of the comparison (the scenario prints it as "RIG name mirror=N :: ...").</summary>
        public static string Summary(RigCompareResult r)
        {
            var sb = new StringBuilder();
            sb.Append("rig=").Append(r.Rig.Length > 0 ? r.Rig : "-").Append(" cells=").Append(r.Cells);
            if (r.MissingCells > 0) sb.Append(" missingCells=").Append(r.MissingCells);
            sb.Append(" el=").Append(r.ElementMismatches).Append(" (").Append(Pct(r.ElementMismatchShare)).Append(") doorCellEl=").Append(r.DoorCellMismatches);
            sb.Append(" vac=").Append(r.VacuumMismatches);
            sb.Append(" liq=").Append(r.LiquidMassBad).Append('/').Append(r.LiquidCells).Append(" maxErr=").Append(F(r.LiquidMaxErrG, 2)).Append("g/").Append(Pct(r.LiquidMaxErrRel));
            sb.Append(" gasMaxErr=").Append(Pct(r.GasMaxErrRel));
            sb.Append(" near=").Append(r.NearPhaseBad).Append('/').Append(r.NearPhaseCells).Append(" nearMaxDT=").Append(F(r.NearPhaseMaxDeltaK, 3));
            if (r.Regions.Count > 0)
            {
                sb.Append(" regions=[");
                for (int i = 0; i < r.Regions.Count; i++)
                {
                    var rr = r.Regions[i];
                    if (i > 0) sb.Append(' ');
                    sb.Append(rr.Name).Append(':').Append(F(rr.HostKg, 2)).Append('/').Append(F(rr.ClientKg, 2)).Append("kg(").Append(Pct(rr.RelErr)).Append(')');
                    if (rr.HostForeign >= 0) sb.Append("foreign=").Append(rr.HostForeign).Append('/').Append(rr.ClientForeign);
                }
                sb.Append(']');
            }
            sb.Append(" doors=").Append(r.Doors).Append(" doorDiff=").Append(r.DoorCountDiff).Append(" (h=").Append(r.HostDoorTransitions).Append(" c=").Append(r.ClientDoorTransitions).Append(')')
                .Append(" latchDiff=").Append(r.DoorLatchDiff);
            sb.Append(" drops=h").Append(r.HostDrops.Events).Append('/').Append(r.HostDrops.Particles).Append('/').Append(F(r.HostDrops.MassKg, 1))
                .Append("kg,c").Append(r.ClientDrops.Events).Append('/').Append(r.ClientDrops.Particles).Append('/').Append(F(r.ClientDrops.MassKg, 1)).Append("kg");
            sb.Append(" plates=").Append(r.Plates).Append(" plateMaxDT=").Append(F(r.PlateMaxDeltaK, 3)).Append(" stream=").Append(r.ThermalStream);
            sb.Append(" bldMaxDT=").Append(F(r.BuildingMaxDeltaK, 2));
            sb.Append(" items=").Append(r.Items).Append(" refr=").Append(r.RefrigerationMismatches).Append(" atm=").Append(r.AtmosphereMismatches).Append(" awaiting=").Append(r.ItemsAwaitingStream).Append(" itemStream=").Append(r.ItemStream);
            sb.Append(" pipes=").Append(r.Pipes).Append(" pipeEl=").Append(r.PipeElementMismatches).Append(" pipeMaxDT=").Append(F(r.PipeMaxDeltaK, 3))
                .Append(" fine=").Append(r.FinePipeBad).Append('/').Append(r.FinePipeFilled).Append('/').Append(r.FinePipes).Append(" fineMaxDT=").Append(F(r.FinePipeMaxDeltaK, 3));
            return sb.ToString();
        }

        private static void Note(RigCompareResult r, string text)
        {
            if (r.Notes.Count < MaxNotes) r.Notes.Add(text);
        }

        internal static string F(double value, int digits) => value.ToString("F" + digits.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
        private static string G(double kg) => F(kg * 1000.0, 1);
        private static string Pct(double share) => F(share * 100.0, 3) + "%";
    }
}
