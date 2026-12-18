using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Tools.Build;
using Shared.Sync;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using UnityEngine;

namespace ONI_Together.DebugTools
{
    /// <summary>
    /// Slice 4c (test tooling, no sync behaviour): TestHarness "rig", the runtime rigs of the "8 classes of extreme
    /// engineering". The host carves a sealed box of Unobtanium (indestructible, conducts no heat) in a free rectangle of
    /// a world (open sky first), paints exact cells, instant-builds buildings the way RocketCommands builds a launch pad
    /// (BuildingDef.Build + the BuildCompletePacket a finished site sends; wires and pipes with their connections), and
    /// drops items; clients get all of it through the normal sync paths. Both sides measure ("rig watch", "rig dump"),
    /// the host compares ("rig compare", rules in Shared/Sync/RigCompareRules.cs). Commands (cells: index or "x,y"):
    ///   rig find W H [WORLD] | rig zone X0 Y0 X1 Y1 [ZONE] (both roles) | rig box X0 Y0 X1 Y1 [WALL] [TEMPK]
    ///   rig paint X0 Y0 X1 Y1 ELEMENT KG [TEMPK]
    ///   rig item CELL PREFAB [TEMPK] [UNITS] | rig place PREFAB CELL ELEMENT [ORIENT 0-3] [TEMPK]
    ///   rig wire PREFAB ELEMENT CELL CELL ... (a connected Wire / LogicWire / LiquidConduit set)
    ///   rig door CELL auto|open|locked | rig timer CELL ON OFF
    ///   rig make vacuumfood|liquidlock|doorcompress|magmadrip|pump|boiler [X Y] [as=NAME] [world=W] [on=S] [off=S]
    ///   rig run NAME [ON OFF] | rig hold NAME | rig list | rig info NAME
    ///   rig watch X0 Y0 X1 Y1|off | rig dump TAG X0 Y0 X1 Y1 | rig compare HOST_JSON CLIENT_JSON TAG [phase=..] [base=H0,C0]
    /// </summary>
    internal static class RigHarness
    {
        internal const float HoldOffSeconds = 100000f;

        internal sealed class RigInstance
        {
            internal string Name, Kind;
            internal int World, X0, Y0, X1, Y1, Camera;
            internal float CameraSize, TimerOn, TimerOff;
            internal readonly List<int> Doors = new List<int>(), Timers = new List<int>(), Plates = new List<int>(), Pipes = new List<int>();
            internal readonly List<RigRegion> Regions = new List<RigRegion>();
            internal readonly List<string> Failures = new List<string>();
            internal int Parts, Built, ItemsPlanned, ItemsStocked, SpaceZoneCells;
            /// <summary>The dripper (RigRuntime, host): DripKg of DripElement every DripPeriod game seconds while running.</summary>
            internal readonly List<int> DripCells = new List<int>();
            internal SimHashes DripElement;
            internal float DripKg, DripTempK, DripPeriod, DripClock;
            internal bool Dripping;
            internal int DripNext;
            internal long DripsAdded, DripsBlocked;
            internal double DripMassKg;
        }

        private static readonly Dictionary<string, RigInstance> Rigs = new Dictionary<string, RigInstance>();

        internal static void Register(RigInstance rig) => Rigs[rig.Name] = rig;

        /// <summary>The host's rig whose box is exactly this rectangle (embedded in its dump), or null.</summary>
        internal static RigMeta MetaFor(int x0, int y0, int x1, int y1)
        {
            foreach (var rig in Rigs.Values)
            {
                if (rig.X0 != x0 || rig.Y0 != y0 || rig.X1 != x1 || rig.Y1 != y1) continue;
                var meta = new RigMeta { Name = rig.Name, Rig = rig.Kind };
                meta.Regions.AddRange(rig.Regions);
                meta.Plates.AddRange(rig.Plates);
                meta.Doors.AddRange(rig.Doors);
                return meta;
            }
            return null;
        }

        internal static string Command(string[] a, Func<string, object, string> writeJson)
        {
            if (Grid.WidthInCells <= 0 || Game.Instance == null) return "no game";
            string sub = a.Length > 1 ? a[1].ToLowerInvariant() : "list";
            switch (sub)
            {
                case "watch": return RigProbe.Watch(a);
                case "dump": return RigProbe.Dump(a, writeJson);
                case "compare": return RigProbe.Compare(a, writeJson);
                case "list": return Rigs.Count == 0 ? "no rigs" : string.Join(" | ", Rigs.Values.Select(Describe));
                case "info": return a.Length > 2 && Rigs.TryGetValue(a[2], out var info) ? Describe(info) : $"no rig '{(a.Length > 2 ? a[2] : "")}'";
                case "find":
                {
                    if (a.Length < 4) return "usage: rig find W H [WORLD]";
                    int world = a.Length > 4 ? ParseInt(a[4]) : ActiveWorld();
                    return FindFree(world, ParseInt(a[2]), ParseInt(a[3]), 2, out int fx, out int fy, out int cost, out string why)
                        ? $"rect={fx},{fy},{fx + ParseInt(a[2]) - 1},{fy + ParseInt(a[3]) - 1} world={world} cost={cost}"
                        : $"no free rectangle in world {world}: {why}";
                }
                case "zone":
                {
                    // Both roles: the sim zone is native state no packet carries (a backwall's ZoneTile sets it on each side).
                    if (!RigProbe.TryRect(a, 2, out int x0, out int y0, out int x1, out int y1)) return "usage: rig zone X0 Y0 X1 Y1 [ZONE 0-255]";
                    byte zone = a.Length > 6 ? (byte)ParseInt(a[6]) : (byte)0;
                    int space = SpaceCells(x0, y0, x1, y1);
                    int cells = SetZone(x0, y0, x1, y1, zone);
                    return $"zone {x0},{y0}..{x1},{y1}={zone} cells={cells} spaceZoneCells={space}";
                }
            }
            if (MultiplayerSession.IsClient) return "host only: clients get the rig through the host's sync";
            switch (sub)
            {
                case "box":
                {
                    if (!RigProbe.TryRect(a, 2, out int x0, out int y0, out int x1, out int y1)) return "usage: rig box X0 Y0 X1 Y1 [WALL] [TEMPK]";
                    var wall = a.Length > 6 ? ParseElement(a[6]) : SimHashes.Unobtanium;
                    float temp = a.Length > 7 ? ParseFloat(a[7]) : 300f;
                    SetZone(x0, y0, x1, y1, 0);
                    for (int y = y0; y <= y1; y++)
                        for (int x = x0; x <= x1; x++)
                        {
                            bool edge = x == x0 || x == x1 || y == y0 || y == y1;
                            Paint(Grid.XYToCell(x, y), edge ? wall : SimHashes.Vacuum, 1000f, temp);
                        }
                    return $"box {x0},{y0}..{x1},{y1} wall={wall} interior=Vacuum zone=0 (clients: rig zone)";
                }
                case "paint":
                {
                    if (a.Length < 8 || !RigProbe.TryRect(a, 2, out int x0, out int y0, out int x1, out int y1)) return "usage: rig paint X0 Y0 X1 Y1 ELEMENT KG [TEMPK]";
                    var element = ParseElement(a[6]);
                    float kg = ParseFloat(a[7]), temp = a.Length > 8 ? ParseFloat(a[8]) : 300f;
                    for (int y = y0; y <= y1; y++)
                        for (int x = x0; x <= x1; x++)
                            Paint(Grid.XYToCell(x, y), element, kg, temp);
                    return $"painted {(x1 - x0 + 1) * (y1 - y0 + 1)} cells {element} {kg} kg {temp} K";
                }
                case "item":
                {
                    if (a.Length < 4) return "usage: rig item CELL PREFAB [TEMPK] [UNITS]";
                    var go = SpawnItem(ParseCell(a[2]), a[3], a.Length > 4 ? ParseFloat(a[4]) : 0f, a.Length > 5 ? ParseFloat(a[5]) : 0f, out string why);
                    return go != null ? $"item {go.PrefabID().Name} at {ParseCell(a[2])} temp={go.GetComponent<PrimaryElement>()?.Temperature}" : why;
                }
                case "place":
                {
                    if (a.Length < 5) return "usage: rig place PREFAB CELL ELEMENT [ORIENT 0-3] [TEMPK]";
                    var orientation = a.Length > 5 ? (Orientation)ParseInt(a[5]) : Orientation.Neutral;
                    var go = Place(a[2], ParseCell(a[3]), orientation, a[4], a.Length > 6 ? ParseFloat(a[6]) : 0f, 0, out string why);
                    return go != null ? $"placed {go.PrefabID().Name}#{go.GetExistingNetIdentity()?.NetId ?? 0}@{Grid.PosToCell(go)} {orientation}" : why;
                }
                case "wire":
                {
                    if (a.Length < 5) return "usage: rig wire PREFAB ELEMENT CELL CELL ...";
                    var cells = new List<int>();
                    for (int i = 4; i < a.Length; i++) cells.Add(ParseCell(a[i]));
                    var failures = new List<string>();
                    int built = PlaceSet(a[2], a[3], cells, 0f, failures);
                    return $"{a[2]} {built}/{cells.Count} cells" + (failures.Count > 0 ? " failed: " + string.Join("; ", failures) : string.Empty);
                }
                case "door":
                    return a.Length < 4 ? "usage: rig door CELL auto|open|locked" : SetDoor(ParseCell(a[2]), a[3].ToLowerInvariant());
                case "timer":
                    return a.Length < 5 ? "usage: rig timer CELL ON OFF" : SetTimer(ParseCell(a[2]), ParseFloat(a[3]), ParseFloat(a[4]));
                case "make":
                    return RigLayouts.Make(a, writeJson);
                case "run":
                case "hold":
                {
                    if (a.Length < 3 || !Rigs.TryGetValue(a[2], out var rig)) return $"usage: rig {sub} NAME (rigs: {string.Join(",", Rigs.Keys)})";
                    if (sub == "run" && a.Length > 4)
                    {
                        rig.TimerOn = ParseFloat(a[3]);
                        rig.TimerOff = ParseFloat(a[4]);
                    }
                    var results = rig.Timers.Select(cell => sub == "run" ? SetTimer(cell, rig.TimerOn, rig.TimerOff) : SetTimer(cell, 0f, HoldOffSeconds)).ToList();
                    if (rig.DripCells.Count > 0)
                    {
                        RigRuntime.Ensure().SetDripping(rig, sub == "run");
                        results.Add($"dripper {(sub == "run" ? "on" : "off")} {rig.DripElement} {rig.DripKg.ToString(CultureInfo.InvariantCulture)} kg every {rig.DripPeriod.ToString(CultureInfo.InvariantCulture)} s, dropped {rig.DripsAdded} ({rig.DripMassKg.ToString("F1", CultureInfo.InvariantCulture)} kg) blocked {rig.DripsBlocked}");
                    }
                    return $"{sub} {rig.Name}: " + (results.Count > 0 ? string.Join("; ", results) : "no timers");
                }
                default:
                    return "usage: rig find|box|paint|item|place|wire|door|timer|make|run|hold|list|info|watch|dump|compare";
            }
        }

        internal static string Describe(RigInstance rig) =>
            $"rig={rig.Kind} name={rig.Name} world={rig.World} rect={rig.X0},{rig.Y0},{rig.X1},{rig.Y1} camera={rig.Camera} size={rig.CameraSize.ToString(CultureInfo.InvariantCulture)}"
            + $" built={rig.Built}/{rig.Parts} timers=[{string.Join(",", rig.Timers)}] doors=[{string.Join(",", rig.Doors)}] plates=[{string.Join(",", rig.Plates)}]"
            + $" items={rig.ItemsStocked}/{rig.ItemsPlanned} spaceZoneCells={rig.SpaceZoneCells}"
            + (rig.DripCells.Count > 0 ? $" drips={rig.DripsAdded}/{rig.DripMassKg.ToString("F1", CultureInfo.InvariantCulture)}kg blocked={rig.DripsBlocked} dripping={rig.Dripping}" : string.Empty)
            + (rig.Failures.Count > 0 ? " failed=[" + string.Join("; ", rig.Failures) + "]" : string.Empty);

        internal static int ActiveWorld() => ClusterManager.Instance != null ? ClusterManager.Instance.activeWorldId : 0;

        internal static int ParseInt(string s) => int.Parse(s, NumberStyles.Integer, CultureInfo.InvariantCulture);

        internal static float ParseFloat(string s) => float.Parse(s, NumberStyles.Float, CultureInfo.InvariantCulture);

        internal static int ParseCell(string s)
        {
            int comma = s.IndexOf(',');
            return comma > 0 ? Grid.XYToCell(ParseInt(s.Substring(0, comma)), ParseInt(s.Substring(comma + 1))) : ParseInt(s);
        }

        internal static SimHashes ParseElement(string name)
        {
            var element = ElementLoader.FindElementByName(name);
            if (element == null) throw new ArgumentException("unknown element " + name);
            return element.id;
        }

        internal static bool InAnyRig(int x, int y, int margin)
        {
            foreach (var rig in Rigs.Values)
                if (x >= rig.X0 - margin && x <= rig.X1 + margin && y >= rig.Y0 - margin && y <= rig.Y1 + margin) return true;
            return false;
        }

        /// <summary>
        /// A free W x H rectangle of the world, its bottom-left in (x, y): no object on any layer and no Unobtanium (world
        /// border, other boxes) within <paramref name="margin"/> cells, not in the top border band; open sky first (cost:
        /// vacuum 0, gas 1, liquid / solid 8), the highest such rectangle (summed-area tables, one pass).
        /// </summary>
        internal static bool FindFree(int world, int w, int h, int margin, out int bx, out int by, out int bestCost, out string why)
        {
            bx = by = -1;
            bestCost = int.MaxValue;
            why = string.Empty;
            var container = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(world) : null;
            if (container == null) { why = $"no world {world}"; return false; }
            int minX = container.WorldOffset.x + 3, minY = container.WorldOffset.y + 3;
            int maxX = container.WorldOffset.x + container.WorldSize.x - 4;
            int maxY = container.WorldOffset.y + container.WorldSize.y - 1 - Grid.TopBorderHeight - 3;
            int width = maxX - minX + 1, height = maxY - minY + 1;
            if (w <= 0 || h <= 0 || width < w + 2 * margin || height < h + 2 * margin) { why = $"world {width}x{height} too small for {w}x{h}"; return false; }
            var occupied = new HashSet<int>();
            foreach (var layer in Grid.ObjectLayers)
            {
                if (layer == null) continue;
                foreach (var kv in layer)
                    if (kv.Value != null) occupied.Add(kv.Key);
            }
            int stride = width + 1;
            var blocked = new int[stride * (height + 1)];
            var cost = new int[stride * (height + 1)];
            for (int y = 0; y < height; y++)
                for (int x = 0; x < width; x++)
                {
                    int cell = Grid.XYToCell(minX + x, minY + y);
                    int b = 0, c = 0;
                    if (!Grid.IsValidCell(cell) || Grid.WorldIdx[cell] != world || occupied.Contains(cell) || InAnyRig(minX + x, minY + y, margin)) b = 1;
                    else
                    {
                        var e = Grid.Element[cell];
                        if (e.id == SimHashes.Unobtanium) b = 1;
                        else c = e.IsVacuum ? 0 : e.IsGas ? 1 : 8;
                    }
                    int i = (y + 1) * stride + x + 1;
                    blocked[i] = b + blocked[i - 1] + blocked[i - stride] - blocked[i - stride - 1];
                    cost[i] = c + cost[i - 1] + cost[i - stride] - cost[i - stride - 1];
                }
            for (int y = height - h - margin; y >= margin; y--)
                for (int x = margin; x <= width - w - margin; x++)
                {
                    if (Sum(blocked, stride, x - margin, y - margin, x + w - 1 + margin, y + h - 1 + margin) > 0) continue;
                    int c = Sum(cost, stride, x, y, x + w - 1, y + h - 1);
                    if (c >= bestCost) continue;
                    bestCost = c;
                    bx = minX + x;
                    by = minY + y;
                    if (c == 0) return true;
                }
            if (bx < 0) { why = "every rectangle holds an object, a wall or another rig"; return false; }
            return true;
        }

        private static int Sum(int[] s, int stride, int x0, int y0, int x1, int y1) =>
            s[(y1 + 1) * stride + x1 + 1] - s[y0 * stride + x1 + 1] - s[(y1 + 1) * stride + x0] + s[y0 * stride + x0];

        /// <summary>Whether any object stands in the rectangle (an explicit "rig make KIND X Y").</summary>
        internal static string Occupant(int x0, int y0, int x1, int y1)
        {
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    int cell = Grid.XYToCell(x, y);
                    if (!Grid.IsValidCell(cell)) return $"invalid cell {x},{y}";
                    for (int layer = 0; layer < (int)ObjectLayer.NumLayers; layer++)
                    {
                        var go = Grid.Objects[cell, layer];
                        if (go != null) return $"{go.PrefabID().Name} at {x},{y}";
                    }
                }
            return null;
        }

        /// <summary>
        /// The native sim zone of every cell of the rectangle (ZoneTile's call: 0 under a backwall; 255 is space, where the
        /// native step deletes gases and liquids). A box in the open sky needs 0 on every side whose sim steps: the host
        /// ("rig make" / "rig box") and a client with its own sim ("rig zone" there; a mirror client never steps).
        /// </summary>
        internal static int SetZone(int x0, int y0, int x1, int y1, byte zone)
        {
            int n = 0;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    int cell = Grid.XYToCell(x, y);
                    if (!Grid.IsValidCell(cell)) continue;
                    SimMessages.ModifyCellWorldZone(cell, zone);
                    n++;
                }
            return n;
        }

        /// <summary>Cells of the rectangle in a space zone by the world's zone map (what the sim had before "rig zone").</summary>
        internal static int SpaceCells(int x0, int y0, int x1, int y1)
        {
            var zones = World.Instance != null ? World.Instance.zoneRenderData : null;
            if (zones == null) return -1;
            int n = 0;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    int cell = Grid.XYToCell(x, y);
                    if (Grid.IsValidCell(cell) && zones.GetSubWorldZoneType(cell) == ProcGen.SubWorld.ZoneType.Space) n++;
                }
            return n;
        }

        /// <summary>One cell, the sandbox brush's own call (vacuum: mass and temperature 0).</summary>
        internal static void Paint(int cell, SimHashes element, float kg, float tempK)
        {
            if (!Grid.IsValidCell(cell)) return;
            if (element == SimHashes.Vacuum) SimMessages.ReplaceElement(cell, SimHashes.Vacuum, CellEventLogger.Instance.SandBoxTool, 0f, 0f);
            else SimMessages.ReplaceElement(cell, element, CellEventLogger.Instance.SandBoxTool, kg, tempK);
        }

        /// <summary>
        /// Instant build on the host: BuildingDef.Build (a finished site's own call, utility connections set the way
        /// Constructable.FinishConstruction sets them), then the BuildCompletePacket a finished site sends, so clients build
        /// it without checking the location against cells they may not have yet.
        /// </summary>
        internal static GameObject Place(string prefab, int cell, Orientation orientation, string element, float tempK, UtilityConnections connections, out string why)
        {
            why = null;
            var def = Assets.GetBuildingDef(prefab);
            if (def == null) { why = $"unknown building {prefab}"; return null; }
            if (!Grid.IsValidCell(cell)) { why = $"{prefab}: bad cell {cell}"; return null; }
            var materials = new List<Tag> { TagManager.Create(element) };
            if (ElementLoader.GetElement(materials[0]) == null) { why = $"{prefab}: unknown element {element}"; return null; }
            float temp = tempK > 0f ? tempK : def.Temperature;
            var go = def.Build(cell, orientation, null, materials, temp, "DEFAULT_FACADE", playsound: false, GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f);
            if (go == null) { why = $"{prefab}@{cell} not built"; return null; }
            if (connections != 0 && go.TryGetComponent<KAnimGraphTileVisualizer>(out var vis))
            {
                vis.Connections = connections;
                vis.UpdateConnections(connections);
            }
            if (MultiplayerSession.IsHostInSession)
            {
                PacketSender.SendToAllClients(new BuildCompletePacket
                {
                    Cell = cell,
                    PrefabID = def.PrefabID,
                    Orientation = orientation,
                    MaterialTags = materials.Select(t => t.Name).ToList(),
                    Temperature = temp,
                    FacadeID = "DEFAULT_FACADE",
                    UtilityConnectionFlags = connections,
                    ObjectLayer = def.ObjectLayer,
                });
            }
            return go;
        }

        /// <summary>A wire, logic wire or pipe on every cell of the set, each connected to its neighbours in the set.</summary>
        internal static int PlaceSet(string prefab, string element, IList<int> cells, float tempK, List<string> failures)
        {
            var set = new HashSet<int>(cells);
            int built = 0;
            foreach (int cell in cells)
            {
                var flags = (UtilityConnections)0;
                if (set.Contains(Grid.CellLeft(cell))) flags |= UtilityConnections.Left;
                if (set.Contains(Grid.CellRight(cell))) flags |= UtilityConnections.Right;
                if (set.Contains(Grid.CellAbove(cell))) flags |= UtilityConnections.Up;
                if (set.Contains(Grid.CellBelow(cell))) flags |= UtilityConnections.Down;
                if (Place(prefab, cell, Orientation.Neutral, element, tempK, flags, out string why) != null) built++;
                else failures.Add(why);
            }
            return built;
        }

        /// <summary>
        /// A loose item at its temperature, set before it spawns: the host's Pickupable.OnSpawn announcement carries mass
        /// and temperature to the clients.
        /// </summary>
        internal static GameObject SpawnItem(int cell, string prefab, float tempK, float units, out string why)
        {
            why = null;
            var template = Assets.GetPrefab(new Tag(prefab));
            if (template == null) { why = $"unknown prefab {prefab}"; return null; }
            if (!Grid.IsValidCell(cell)) { why = $"{prefab}: bad cell {cell}"; return null; }
            var go = GameUtil.KInstantiate(template, Grid.CellToPosCBC(cell, Grid.SceneLayer.Ore), Grid.SceneLayer.Ore);
            var pe = go.GetComponent<PrimaryElement>();
            if (pe != null)
            {
                if (units > 0f) pe.Units = units;
                if (tempK > 0f) pe.Temperature = tempK;
            }
            go.SetActive(true);
            return go;
        }

        internal static string SetTimer(int cell, float on, float off)
        {
            var go = Grid.IsValidCell(cell) ? Grid.Objects[cell, (int)ObjectLayer.Building] : null;
            var timer = go != null ? go.GetComponent<LogicTimerSensor>() : null;
            if (timer == null) return $"no timer sensor at {cell}";
            timer.onDuration = on;
            timer.offDuration = off;
            timer.timeElapsedInCurrentState = 0f;
            return $"timer {cell} on={on.ToString(CultureInfo.InvariantCulture)} off={off.ToString(CultureInfo.InvariantCulture)} switchedOn={timer.IsSwitchedOn}";
        }

        /// <summary>The door side screen's call (Door.QueueStateChange; the door patches send it to the clients).</summary>
        internal static string SetDoor(int cell, string state)
        {
            var go = Grid.IsValidCell(cell) ? Grid.Objects[cell, (int)ObjectLayer.Building] : null;
            var door = go != null ? go.GetComponent<Door>() : null;
            if (door == null) return $"no door at {cell}";
            Door.ControlState next;
            switch (state)
            {
                case "auto": next = Door.ControlState.Auto; break;
                case "open": next = Door.ControlState.Opened; break;
                case "locked": next = Door.ControlState.Locked; break;
                default: return "usage: rig door CELL auto|open|locked";
            }
            door.QueueStateChange(next);
            return $"door {cell} requested={next} control={door.CurrentState} open={door.IsOpen()}";
        }
    }
}
