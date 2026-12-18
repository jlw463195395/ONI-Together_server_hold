using Shared.Sync;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ONI_Together.DebugTools
{
    /// <summary>
    /// Slice 4c: the six rigs as maps (top row first, x from the left, y from the bottom; 'U' Unobtanium wall, '.' vacuum,
    /// 'D' / 'T' vacuum under a door / tile) plus their buildings, wire sets, items and regions. "rig make" paints the map
    /// (its walls seal the box), builds, holds every timer off ("rig run" starts them), registers the rig and writes
    /// rig_NAME.json; items follow 1.5 s later, once the box's cells exist. The progress doc repeats the maps.
    /// </summary>
    internal static class RigLayouts
    {
        internal struct Fill
        {
            internal SimHashes Element;
            internal float Kg, TempK;
        }

        internal sealed class Part
        {
            internal string Prefab, Element;
            internal int X, Y;
            internal Orientation Orientation;
            internal float TempK;
            internal bool Timer, Plate;
        }

        internal sealed class Wires
        {
            internal string Prefab, Element;
            internal int[] Xy;
        }

        internal sealed class Item
        {
            internal string Prefab;
            internal int X, Y;
            internal float TempK;
        }

        internal sealed class Layout
        {
            internal string Kind;
            internal string[] Map;
            internal readonly Dictionary<char, Fill> Fills = new Dictionary<char, Fill>();
            internal readonly List<Part> Parts = new List<Part>();
            internal readonly List<Wires> WireSets = new List<Wires>();
            internal readonly List<Item> Items = new List<Item>();
            internal readonly List<RigRegion> Regions = new List<RigRegion>();
            internal float TimerOn, TimerOff, CameraSize = 8f;
            internal int CameraX, CameraY;
            internal readonly List<int> DripXy = new List<int>();
            internal SimHashes DripElement;
            internal float DripKg, DripTempK, DripPeriod;
            internal int Width => Map[0].Length;
            internal int Height => Map.Length;
            internal char At(int x, int y) => Map[Height - 1 - y][x];

            internal Layout(string kind, params string[] map)
            {
                Kind = kind;
                Map = map;
                F('U', SimHashes.Unobtanium, 1000f, 300f).F('.', SimHashes.Vacuum, 0f, 0f).F('D', SimHashes.Vacuum, 0f, 0f).F('T', SimHashes.Vacuum, 0f, 0f);
            }

            internal Layout F(char c, SimHashes element, float kg, float tempK)
            {
                Fills[c] = new Fill { Element = element, Kg = kg, TempK = tempK };
                return this;
            }

            internal Layout P(string prefab, int x, int y, string element, Orientation orientation = Orientation.Neutral, float tempK = 300f, bool timer = false, bool plate = false)
            {
                Parts.Add(new Part { Prefab = prefab, X = x, Y = y, Element = element, Orientation = orientation, TempK = tempK, Timer = timer, Plate = plate });
                return this;
            }

            internal Layout W(string prefab, string element, params int[] xy)
            {
                WireSets.Add(new Wires { Prefab = prefab, Element = element, Xy = xy });
                return this;
            }

            internal Layout I(string prefab, int x, int y, float tempK)
            {
                Items.Add(new Item { Prefab = prefab, X = x, Y = y, TempK = tempK });
                return this;
            }

            internal Layout R(string name, int x0, int y0, int x1, int y1, string gas = "", bool solids = false)
            {
                Regions.Add(new RigRegion { Name = name, X0 = x0, Y0 = y0, X1 = x1, Y1 = y1, Gas = gas, Solids = solids });
                return this;
            }

            internal Layout Timer(float on, float off)
            {
                TimerOn = on;
                TimerOff = off;
                return this;
            }

            /// <summary>While the rig runs, <paramref name="kg"/> of <paramref name="element"/> falls every <paramref name="period"/> game seconds, alternating over the cells.</summary>
            internal Layout Dripper(SimHashes element, float kg, float tempK, float period, params int[] xy)
            {
                DripElement = element;
                DripKg = kg;
                DripTempK = tempK;
                DripPeriod = period;
                DripXy.AddRange(xy);
                return this;
            }

            internal Layout Camera(int x, int y, float size)
            {
                CameraX = x;
                CameraY = y;
                CameraSize = size;
                return this;
            }
        }

        internal static readonly string[] Kinds = { "vacuumfood", "liquidlock", "doorcompress", "magmadrip", "pump", "boiler" };

        internal static Layout Get(string kind)
        {
            switch (kind)
            {
                case "vacuumfood": return VacuumFood();
                case "liquidlock": return LiquidLock();
                case "doorcompress": return DoorCompress();
                case "magmadrip": return MagmaDrip();
                case "pump": return Pump();
                case "boiler": return Boiler();
                default: return null;
            }
        }

        /// <summary>1: a vacuum chamber and a CO2 chamber (270 K), the same three foods in each at 240 / 266 / 300 K.</summary>
        private static Layout VacuumFood() =>
            new Layout("vacuumfood",
                "UUUUUUUUUUUUUUU",
                "U.....UcccccccU",
                "U.....UcccccccU",
                "U.....UcccccccU",
                "U.....UcccccccU",
                "U.....UcccccccU",
                "UUUUUUUUUUUUUUU")
            .F('c', SimHashes.CarbonDioxide, 1.5f, 270f)
            .I("MushBar", 1, 1, 240f).I("Meat", 3, 1, 266f).I("CookedMeat", 5, 1, 300f)
            .I("MushBar", 8, 1, 240f).I("Meat", 10, 1, 266f).I("CookedMeat", 12, 1, 300f)
            .R("vacuum", 1, 1, 5, 5, "Vacuum").R("co2", 7, 1, 13, 5, "CarbonDioxide")
            .Camera(7, 3, 7f);

        /// <summary>
        /// 2: oxygen (left) and hydrogen (right) apart behind a liquid lock: a 3-cell pit under the wall holding 15 / 30 / 45 g
        /// water droplets; thin trays of water (left) and petroleum (right) at 50-700 g per cell.
        /// </summary>
        private static Layout LiquidLock() =>
            new Layout("liquidlock",
                "UUUUUUUUUUUUUUUUU",
                "UoooooooUhhhhhhhU",
                "UoooooooUhhhhhhhU",
                "UoooooooUhhhhhhhU",
                "UoooooooUhhhhhhhU",
                "UoooooooUhhhhhhhU",
                "U12345UabcU67890U",
                "UUUUUUUUUUUUUUUUU")
            .F('o', SimHashes.Oxygen, 1.0f, 300f).F('h', SimHashes.Hydrogen, 0.5f, 300f)
            .F('1', SimHashes.Water, 0.05f, 300f).F('2', SimHashes.Water, 0.15f, 300f).F('3', SimHashes.Water, 0.30f, 300f)
            .F('4', SimHashes.Water, 0.45f, 300f).F('5', SimHashes.Water, 0.70f, 300f)
            .F('6', SimHashes.Petroleum, 0.70f, 300f).F('7', SimHashes.Petroleum, 0.45f, 300f).F('8', SimHashes.Petroleum, 0.30f, 300f)
            .F('9', SimHashes.Petroleum, 0.15f, 300f).F('0', SimHashes.Petroleum, 0.05f, 300f)
            .F('a', SimHashes.Water, 0.015f, 300f).F('b', SimHashes.Water, 0.030f, 300f).F('c', SimHashes.Water, 0.045f, 300f)
            .R("left", 1, 1, 7, 6, "Oxygen").R("right", 9, 1, 15, 6, "Hydrogen").R("pit", 7, 1, 9, 1)
            .Camera(8, 4, 7f);

        /// <summary>
        /// 3: a closed cavity: CO2 above two horizontal airlocks, oxygen over 400 kg/cell water below, split by a vertical
        /// airlock standing in the water; one timer drives all three (powered by a dev generator).
        /// </summary>
        private static Layout DoorCompress() =>
            new Layout("doorcompress",
                "UUUUUUUUUUUU",
                "UccccccccccU",
                "UccccccccccU",
                "UccccccccccU",
                "UUDDUUUDDUUU",
                "UooooDoooooU",
                "UwwwwDwwwwwU",
                "UwwwwUwwwwwU",
                "UUUUUUUUUUUU")
            .F('c', SimHashes.CarbonDioxide, 2.0f, 300f).F('o', SimHashes.Oxygen, 1.0f, 300f).F('w', SimHashes.Water, 400f, 300f)
            .P("PressureDoor", 2, 4, "Steel", Orientation.R90).P("PressureDoor", 7, 4, "Steel", Orientation.R90).P("PressureDoor", 5, 2, "Steel")
            .P("LogicTimerSensor", 3, 3, "Copper", timer: true).P("DevGenerator", 1, 3, "Copper")
            .W("LogicWire", "Copper", 2, 4, 2, 3, 3, 3, 4, 3, 4, 2, 5, 2, 6, 2, 6, 3, 7, 3, 7, 4)
            .W("Wire", "Copper", 1, 3, 2, 3, 2, 4, 3, 3, 4, 3, 4, 2, 5, 2, 6, 2, 6, 3, 7, 3, 7, 4)
            .Timer(1.5f, 1.5f)
            .R("cavity", 1, 1, 10, 7).R("upper", 1, 5, 10, 7).R("lowerLeft", 1, 1, 4, 3).R("lowerRight", 6, 1, 10, 3)
            .Camera(6, 4, 7f);

        /// <summary>
        /// 4: 2000 K magma over a horizontal airlock (built at 1900 K) pulsed 0.4 s by a timer; under it a dripper drops
        /// 2 kg of 2000 K magma every 0.4 s, cycling over the five shaft columns of the row under the airlock (a column whose
        /// drip cell froze shut is skipped), 4 cells onto two tempshift plates on two steel tiles and the Unobtanium floor
        /// beside them (steel wires: the drops pass the airlock's port cell). 188 (2026-12-19): the native sim passes no
        /// magma through a 0.4 s airlock pulse, pours the whole reservoir at 0.6 s, and spawns no falling-liquid particle
        /// for that flow (vacuum or CO2 shaft), so the droplets come from Dumpable's call (FallingWater.AddParticle).
        /// </summary>
        private static Layout MagmaDrip() =>
            new Layout("magmadrip",
                "UUUUUUU",
                "UmmmmmU",
                "UmmmmmU",
                "UmmmmmU",
                "UUDDUUU",
                "U.....U",
                "U.....U",
                "U.....U",
                "U.....U",
                "U.....U",
                "UUTTUUU",
                "UUUUUUU")
            .F('m', SimHashes.Magma, 600f, 2000f)
            .P("PressureDoor", 2, 7, "Steel", Orientation.R90, 1900f) // built hot: a 300 K airlock would freeze the magma above it
            .P("MetalTile", 2, 1, "Steel", plate: true).P("MetalTile", 3, 1, "Steel", plate: true)
            .P("ThermalBlock", 2, 2, "Steel", plate: true).P("ThermalBlock", 3, 2, "Steel", plate: true)
            .P("LogicTimerSensor", 5, 6, "Steel", timer: true).P("DevGenerator", 5, 5, "Steel")
            .W("LogicWire", "Steel", 5, 6, 4, 6, 3, 6, 2, 6, 2, 7)
            .W("Wire", "Steel", 5, 5, 5, 6, 4, 6, 3, 6, 2, 6, 2, 7)
            .Timer(0.4f, 4.0f)
            .Dripper(SimHashes.Magma, 2f, 2000f, 0.4f, 2, 6, 4, 6, 1, 6, 3, 6, 5, 6)
            .R("reservoir", 1, 8, 5, 10, solids: true).R("shaft", 1, 2, 5, 6, solids: true)
            .Camera(3, 6, 8f);

        /// <summary>
        /// 5: a liquid pump on the floor of a petroleum-over-water pool, its pipe through a steel tile in the divider to a
        /// vent in an empty outlet chamber. Also class 8 (conduit cooling): the pool is 340 K, the pipe runs down through two
        /// 260 K steel tiles in the outlet chamber and past a liquid pipe thermo sensor (its cell and neighbours are Slice 3b
        /// fine pipe cells, compared within 0.1 K).
        /// </summary>
        private static Layout Pump() =>
            new Layout("pump",
                "UUUUUUUUUUUUUU",
                "U......T.....U",
                "U......U..T..U",
                "UppppppU..T..U",
                "UppppppU.....U",
                "UwwwwwwU.....U",
                "UwwwwwwU.....U",
                "UwwwwwwU.....U",
                "UUUUUUUUUUUUUU")
            .F('p', SimHashes.Petroleum, 500f, 340f).F('w', SimHashes.Water, 600f, 340f)
            .P("LiquidPump", 2, 1, "Steel").P("LiquidVent", 10, 1, "Steel").P("MetalTile", 7, 7, "Steel").P("DevGenerator", 1, 6, "Steel")
            .P("MetalTile", 10, 6, "Steel", tempK: 260f).P("MetalTile", 10, 5, "Steel", tempK: 260f)
            .P("LiquidConduitTemperatureSensor", 10, 3, "Copper")
            .W("LiquidConduit", "SandStone", 3, 2, 3, 3, 3, 4, 3, 5, 3, 6, 3, 7, 4, 7, 5, 7, 6, 7, 7, 7, 8, 7, 9, 7, 10, 7, 10, 6, 10, 5, 10, 4, 10, 3, 10, 2, 10, 1)
            .W("Wire", "Steel", 1, 6, 1, 5, 1, 4, 1, 3, 1, 2, 2, 2)
            .R("pool", 1, 1, 6, 7).R("outlet", 8, 1, 12, 7)
            .Camera(7, 4, 7f);

        /// <summary>
        /// 6: a 300 K water reservoir over a horizontal airlock pulsed 0.2 s, dripping onto 1000 K iron: drops flash to steam,
        /// the steam rises against the airlock and the reservoir (timer and generator in an oxygen pocket on top).
        /// </summary>
        private static Layout Boiler() =>
            new Layout("boiler",
                "UUUUUUUUU",
                "UoooooooU",
                "UwwwwwwwU",
                "UwwwwwwwU",
                "UUUDDUUUU",
                "U.......U",
                "U.......U",
                "U.......U",
                "U.......U",
                "U.......U",
                "UIIIIIIIU",
                "UUUUUUUUU")
            .F('o', SimHashes.Oxygen, 1.0f, 300f).F('w', SimHashes.Water, 500f, 300f).F('I', SimHashes.Iron, 1000f, 1000f)
            .P("PressureDoor", 3, 7, "Steel", Orientation.R90)
            .P("LogicTimerSensor", 1, 10, "Copper", timer: true).P("DevGenerator", 2, 10, "Copper")
            .W("LogicWire", "Copper", 1, 10, 1, 9, 1, 8, 2, 8, 3, 8, 3, 7)
            .W("Wire", "Copper", 2, 10, 3, 10, 3, 9, 3, 8, 3, 7)
            .Timer(0.2f, 1.0f)
            .R("reservoir", 1, 8, 7, 10).R("chamber", 1, 2, 7, 6)
            .Camera(4, 6, 8f);

        /// <summary>rig make KIND [X Y] [as=NAME] [world=W] [on=S] [off=S] [force] (host): one whole rig, its timers held off.</summary>
        internal static string Make(string[] a, Func<string, object, string> writeJson)
        {
            if (a.Length < 3) return $"usage: rig make {string.Join("|", Kinds)} [X Y] [as=NAME] [world=W] [on=S] [off=S] [force]";
            string kind = a[2].ToLowerInvariant();
            var layout = Get(kind);
            if (layout == null) return $"unknown rig '{kind}' ({string.Join("|", Kinds)})";
            string name = kind;
            int world = RigHarness.ActiveWorld();
            float on = layout.TimerOn, off = layout.TimerOff;
            bool force = false;
            var positional = new List<int>();
            for (int i = 3; i < a.Length; i++)
            {
                int eq = a[i].IndexOf('=');
                if (eq < 0)
                {
                    if (a[i] == "force") force = true;
                    else positional.Add(RigHarness.ParseInt(a[i]));
                    continue;
                }
                string value = a[i].Substring(eq + 1);
                switch (a[i].Substring(0, eq).ToLowerInvariant())
                {
                    case "as": name = value; break;
                    case "world": world = RigHarness.ParseInt(value); break;
                    case "on": on = RigHarness.ParseFloat(value); break;
                    case "off": off = RigHarness.ParseFloat(value); break;
                    default: return $"unknown option '{a[i]}'";
                }
            }
            int w = layout.Width, h = layout.Height, bx, by, cost = -1;
            if (positional.Count >= 2)
            {
                bx = positional[0];
                by = positional[1];
                string occupant = RigHarness.Occupant(bx, by, bx + w - 1, by + h - 1);
                if (occupant != null && !force) return $"rect {bx},{by}..{bx + w - 1},{by + h - 1} is not free: {occupant} (add force to build anyway)";
                int origin = Grid.XYToCell(bx, by);
                if (Grid.IsValidCell(origin)) world = Grid.WorldIdx[origin];
            }
            else if (!RigHarness.FindFree(world, w, h, 2, out bx, out by, out cost, out string findWhy))
                return $"no free {w}x{h} rectangle in world {world}: {findWhy}";

            var rig = new RigHarness.RigInstance
            {
                Name = name, Kind = kind, World = world, X0 = bx, Y0 = by, X1 = bx + w - 1, Y1 = by + h - 1,
                Camera = Grid.XYToCell(bx + layout.CameraX, by + layout.CameraY), CameraSize = layout.CameraSize, TimerOn = on, TimerOff = off,
            };
            // Open sky is a space zone, where the native step deletes gases and liquids (188, 2026-12-19: the CO2 chamber
            // emptied in 15 s): zone 0 as under a backwall. Clients with their own sim need "rig zone" too.
            rig.SpaceZoneCells = RigHarness.SpaceCells(rig.X0, rig.Y0, rig.X1, rig.Y1);
            RigHarness.SetZone(rig.X0, rig.Y0, rig.X1, rig.Y1, 0);
            for (int y = 0; y < h; y++)
                for (int x = 0; x < w; x++)
                {
                    char ch = layout.At(x, y);
                    if (!layout.Fills.TryGetValue(ch, out var fill)) return $"layout {kind}: no fill for '{ch}'";
                    RigHarness.Paint(Grid.XYToCell(bx + x, by + y), fill.Element, fill.Kg, fill.TempK);
                }
            foreach (var part in layout.Parts)
            {
                rig.Parts++;
                int cell = Grid.XYToCell(bx + part.X, by + part.Y);
                var go = RigHarness.Place(part.Prefab, cell, part.Orientation, part.Element, part.TempK, 0, out string placeWhy);
                if (go == null)
                {
                    rig.Failures.Add(placeWhy);
                    continue;
                }
                rig.Built++;
                if (go.GetComponent<Door>() != null) rig.Doors.Add(cell);
                if (part.Plate) rig.Plates.Add(cell);
                if (part.Timer)
                {
                    rig.Timers.Add(cell);
                    RigHarness.SetTimer(cell, 0f, RigHarness.HoldOffSeconds); // "rig run" starts it
                }
            }
            foreach (var set in layout.WireSets)
            {
                var cells = new List<int>();
                for (int i = 0; i + 1 < set.Xy.Length; i += 2) cells.Add(Grid.XYToCell(bx + set.Xy[i], by + set.Xy[i + 1]));
                rig.Parts += cells.Count;
                rig.Built += RigHarness.PlaceSet(set.Prefab, set.Element, cells, 300f, rig.Failures);
                if (set.Prefab.EndsWith("Conduit", StringComparison.Ordinal)) rig.Pipes.AddRange(cells);
            }
            foreach (var r in layout.Regions)
                rig.Regions.Add(new RigRegion { Name = r.Name, X0 = bx + r.X0, Y0 = by + r.Y0, X1 = bx + r.X1, Y1 = by + r.Y1, Gas = r.Gas, Solids = r.Solids });
            for (int i = 0; i + 1 < layout.DripXy.Count; i += 2) rig.DripCells.Add(Grid.XYToCell(bx + layout.DripXy[i], by + layout.DripXy[i + 1]));
            rig.DripElement = layout.DripElement;
            rig.DripKg = layout.DripKg;
            rig.DripTempK = layout.DripTempK;
            rig.DripPeriod = layout.DripPeriod;
            RigHarness.Register(rig);
            rig.ItemsPlanned = layout.Items.Count;
            if (layout.Items.Count > 0)
            {
                var items = layout.Items.Select(i => (Cell: Grid.XYToCell(bx + i.X, by + i.Y), i.Prefab, i.TempK)).ToList();
                RigRuntime.Ensure().After(1.5f, () => Stock(rig, items)); // the painted cells exist by then
            }
            string path = writeJson("rig_" + name, Info(rig, layout));
            return RigHarness.Describe(rig) + $" cost={cost} -> {path}";
        }

        private static void Stock(RigHarness.RigInstance rig, List<(int Cell, string Prefab, float TempK)> items)
        {
            var failures = new List<string>();
            foreach (var item in items)
            {
                if (RigHarness.SpawnItem(item.Cell, item.Prefab, item.TempK, 1f, out string why) != null) rig.ItemsStocked++;
                else failures.Add(why);
            }
            rig.Failures.AddRange(failures);
            TestHarness.Result($"rig {rig.Name} stocked {rig.ItemsStocked}/{rig.ItemsPlanned} items" + (failures.Count > 0 ? ": " + string.Join("; ", failures) : string.Empty));
        }

        private static Dictionary<string, object> Info(RigHarness.RigInstance rig, Layout layout) => new Dictionary<string, object>
        {
            ["name"] = rig.Name,
            ["rig"] = rig.Kind,
            ["world"] = rig.World,
            ["rect"] = new[] { rig.X0, rig.Y0, rig.X1, rig.Y1 },
            ["camera"] = rig.Camera,
            ["cameraSize"] = rig.CameraSize,
            ["timerOn"] = rig.TimerOn,
            ["timerOff"] = rig.TimerOff,
            ["timers"] = rig.Timers,
            ["doors"] = rig.Doors,
            ["plates"] = rig.Plates,
            ["pipes"] = rig.Pipes,
            ["parts"] = rig.Parts,
            ["built"] = rig.Built,
            ["failures"] = rig.Failures,
            ["items"] = rig.ItemsPlanned,
            ["spaceZoneCells"] = rig.SpaceZoneCells,
            ["dripCells"] = rig.DripCells,
            ["dripKg"] = rig.DripKg,
            ["dripPeriod"] = rig.DripPeriod,
            ["regions"] = rig.Regions,
            ["map"] = layout.Map,
        };
    }
}
