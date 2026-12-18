using Newtonsoft.Json;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Synchronization;
using Shared.Sync;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using UnityEngine;

namespace ONI_Together.DebugTools
{
    /// <summary>
    /// Slice 4c (test tooling): the rigs' per-frame counters, the same code on host and client and nothing hooked. Door
    /// open / close transitions: Door.IsOpen and the control state sampled every frame (a door needs at least its 0.5 s
    /// close delay between transitions). Droplets: FallingWater particles that appear in the watched box; a particle keeps
    /// its x for life (gravity only), so an x the last frame did not have is a new particle, and the new particles of one
    /// frame and column are one AddParticle event. Also runs the rig builder's delayed steps and, on the host, the drippers
    /// of running rigs (magmadrip).
    /// </summary>
    internal sealed class RigRuntime : MonoBehaviour
    {
        internal sealed class DoorTrack
        {
            internal int Cell;
            internal Door Door;
            internal string Prefab;
            internal bool WasOpen;
            internal int Control;
            internal long Opens, Closes, ControlChanges, OpenRequests, Rebinds;
        }

        private static RigRuntime _instance;
        internal static RigRuntime Instance => _instance;

        internal bool Watching;
        internal int X0, Y0, X1, Y1;
        internal readonly List<DoorTrack> Doors = new List<DoorTrack>();
        internal long DropEvents, DropParticles;
        internal double DropMassKg;
        internal int LiveDrops;
        internal string DropError;
        private Dictionary<float, int> _prev = new Dictionary<float, int>();
        private Dictionary<float, int> _cur = new Dictionary<float, int>();
        private readonly HashSet<int> _columns = new HashSet<int>();
        private int _rescan;
        private readonly List<KeyValuePair<float, System.Action>> _pending = new List<KeyValuePair<float, System.Action>>();

        internal static RigRuntime Ensure()
        {
            if (_instance == null)
                _instance = new GameObject("ONI_Together_RigRuntime").AddComponent<RigRuntime>();
            return _instance;
        }

        /// <summary>Runs <paramref name="action"/> once, <paramref name="seconds"/> of real time from now.</summary>
        internal void After(float seconds, System.Action action) =>
            _pending.Add(new KeyValuePair<float, System.Action>(Time.realtimeSinceStartup + seconds, action));

        internal void StartWatch(int x0, int y0, int x1, int y1)
        {
            Watching = true;
            X0 = x0; Y0 = y0; X1 = x1; Y1 = y1;
            Doors.Clear();
            DropEvents = DropParticles = 0;
            DropMassKg = 0;
            DropError = null;
            _rescan = 0;
            ScanDoors();
            _prev.Clear();
            try { LiveDrops = CollectDrops(_prev, false); } // what already falls is not new
            catch (Exception ex) { DropError = ex.GetType().Name + ": " + ex.Message; }
        }

        private readonly List<RigHarness.RigInstance> _drippers = new List<RigHarness.RigInstance>();
        private int _dripErrors;

        /// <summary>"rig run" / "rig hold" (host): the rig's dripper on or off (its clock starts over).</summary>
        internal void SetDripping(RigHarness.RigInstance rig, bool on)
        {
            rig.Dripping = on;
            rig.DripClock = 0f;
            _drippers.Remove(rig);
            if (on) _drippers.Add(rig);
        }

        /// <summary>
        /// A dripping rig drops DripKg of its element every DripPeriod seconds of game time, cycling over its drip cells:
        /// Dumpable's own call (a duplicant emptying a bottle), FallingWater.AddParticle, so the host's falling-water patch
        /// sends it to the clients that look there. 188 (2026-12-19): the native sim moves magma through an open airlock cell
        /// by cell and spawns no falling-liquid particle (a 0.4 s pulse passes nothing, 0.6 s pours the whole reservoir).
        /// A drip cell that turned solid is skipped: 2 kg drops freeze on the cold plates into igneous rock that grows up the
        /// column, and a drop added inside that rock lands above the closed airlock, in the reservoir.
        /// </summary>
        private void Drip()
        {
            if (SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused) return;
            var fw = FallingWater.instance;
            if (fw == null) return;
            float dt = Time.deltaTime; // game time: the speed's time scale, 0 while paused
            foreach (var rig in _drippers)
            {
                if (rig.DripCells.Count == 0 || rig.DripPeriod <= 0f) continue;
                rig.DripClock += dt;
                var element = ElementLoader.FindElementByHash(rig.DripElement);
                for (int guard = 0; rig.DripClock >= rig.DripPeriod && guard < 8; guard++)
                {
                    rig.DripClock -= rig.DripPeriod;
                    int cell = -1;
                    for (int k = 0; k < rig.DripCells.Count && cell < 0; k++)
                    {
                        int candidate = rig.DripCells[rig.DripNext];
                        rig.DripNext = (rig.DripNext + 1) % rig.DripCells.Count;
                        if (Grid.IsValidCell(candidate) && !Grid.Solid[candidate]) cell = candidate;
                    }
                    if (element == null || cell < 0)
                    {
                        rig.DripsBlocked++;
                        continue;
                    }
                    fw.AddParticle(cell, element.idx, rig.DripKg, rig.DripTempK, byte.MaxValue, 0, skip_sound: true);
                    rig.DripsAdded++;
                    rig.DripMassKg += rig.DripKg;
                }
            }
        }

        private void Update()
        {
            if (_drippers.Count > 0)
            {
                try { Drip(); }
                catch (Exception ex)
                {
                    if (_dripErrors++ == 0) DebugConsole.LogWarning("[RigHarness] dripper: " + ex.Message);
                }
            }
            if (_pending.Count == 0) return;
            float now = Time.realtimeSinceStartup;
            var due = _pending.Where(p => p.Key <= now).ToList();
            if (due.Count == 0) return;
            _pending.RemoveAll(p => p.Key <= now);
            foreach (var p in due)
            {
                try { p.Value(); }
                catch (Exception ex)
                {
                    DebugConsole.LogWarning("[RigHarness] delayed step failed: " + ex.Message);
                    TestHarness.Result("rig delayed step failed: " + ex.Message);
                }
            }
        }

        private void LateUpdate()
        {
            if (!Watching || Grid.WidthInCells <= 0) return;
            try { SampleDoors(); }
            catch (Exception ex)
            {
                // never let a frame callback throw: the game would show it as a crash
                if (_doorErrors++ == 0) DebugConsole.LogWarning("[RigHarness] door sampling: " + ex.Message);
            }
            if (DropError == null) SampleDrops();
        }

        private int _doorErrors;

        /// <summary>Door.IsOpen reads the door's state machine, which exists only once the door spawned.</summary>
        internal static bool TryIsOpen(Door door, out bool open)
        {
            open = false;
            if (door == null || door.controller == null) return false;
            open = door.IsOpen();
            return true;
        }

        private void ScanDoors()
        {
            for (int y = Y0; y <= Y1; y++)
                for (int x = X0; x <= X1; x++)
                {
                    int cell = Grid.XYToCell(x, y);
                    if (!Grid.IsValidCell(cell)) continue;
                    var go = Grid.Objects[cell, (int)ObjectLayer.Building];
                    var door = go != null ? go.GetComponent<Door>() : null;
                    if (door == null) continue;
                    if (!TryIsOpen(door, out bool open)) continue; // not spawned yet: the next scan takes it
                    int origin = Grid.PosToCell(door.gameObject);
                    bool known = false;
                    foreach (var t in Doors) known |= t.Cell == origin;
                    if (!known)
                        Doors.Add(new DoorTrack { Cell = origin, Door = door, Prefab = go.PrefabID().Name, WasOpen = open, Control = (int)door.CurrentState });
                }
        }

        private void SampleDoors()
        {
            if (++_rescan >= 30)
            {
                _rescan = 0;
                ScanDoors(); // a door the host's BuildCompletePacket brought after "rig watch"
            }
            foreach (var t in Doors)
            {
                if (t.Door == null)
                {
                    // destroyed (a client rebuild): follow the door that now stands there, from its current state
                    var go = Grid.IsValidCell(t.Cell) ? Grid.Objects[t.Cell, (int)ObjectLayer.Building] : null;
                    var door = go != null ? go.GetComponent<Door>() : null;
                    if (!TryIsOpen(door, out bool wasOpen)) continue;
                    t.Door = door;
                    t.Rebinds++;
                    t.WasOpen = wasOpen;
                    t.Control = (int)door.CurrentState;
                    continue;
                }
                if (!TryIsOpen(t.Door, out bool open)) continue;
                if (open != t.WasOpen)
                {
                    if (open) t.Opens++; else t.Closes++;
                    t.WasOpen = open;
                }
                int control = (int)t.Door.CurrentState;
                if (control != t.Control)
                {
                    t.ControlChanges++;
                    if (control == (int)Door.ControlState.Opened) t.OpenRequests++;
                    t.Control = control;
                }
            }
        }

        private void SampleDrops()
        {
            try
            {
                _cur.Clear();
                _columns.Clear();
                LiveDrops = CollectDrops(_cur, true);
                DropEvents += _columns.Count;
                var swap = _prev;
                _prev = _cur;
                _cur = swap;
            }
            catch (Exception ex)
            {
                DropError = ex.GetType().Name + ": " + ex.Message;
                DebugConsole.LogWarning("[RigHarness] droplet counter off: " + DropError);
            }
        }

        /// <summary>The particles in the box into <paramref name="into"/> (x to count); with <paramref name="count"/> also new ones.</summary>
        private int CollectDrops(Dictionary<float, int> into, bool count)
        {
            var fw = FallingWater.instance;
            if (fw == null) return 0;
            var physics = fw.physics;
            var props = fw.particleProperties;
            int live = 0;
            for (int i = 0; i < physics.Count; i++)
            {
                Vector2 pos = physics[i].position;
                int cell = Grid.PosToCell(pos);
                if (!Grid.IsValidCell(cell)) continue;
                Grid.CellToXY(cell, out int x, out int y);
                if (x < X0 || x > X1 || y < Y0 || y > Y1) continue;
                live++;
                into.TryGetValue(pos.x, out int n);
                into[pos.x] = n + 1;
                if (!count) continue;
                if (_prev.TryGetValue(pos.x, out int left) && left > 0)
                {
                    _prev[pos.x] = left - 1;
                    continue;
                }
                DropParticles++;
                if (i < props.Count) DropMassKg += props[i].mass;
                _columns.Add(x);
            }
            return live;
        }
    }

    /// <summary>TestHarness "rig watch | dump | compare" (Slice 4c): measurements on both sides, the comparison on one.</summary>
    internal static class RigProbe
    {
        private static readonly ObjectLayer[] BuildingLayers = { ObjectLayer.Building, ObjectLayer.FoundationTile, ObjectLayer.Backwall };

        internal static bool TryRect(string[] a, int start, out int x0, out int y0, out int x1, out int y1)
        {
            x0 = y0 = x1 = y1 = 0;
            if (a.Length < start + 4) return false;
            var v = new int[4];
            for (int i = 0; i < 4; i++)
                if (!int.TryParse(a[start + i], NumberStyles.Integer, CultureInfo.InvariantCulture, out v[i])) return false;
            x0 = Math.Min(v[0], v[2]); x1 = Math.Max(v[0], v[2]);
            y0 = Math.Min(v[1], v[3]); y1 = Math.Max(v[1], v[3]);
            return true;
        }

        /// <summary>rig watch X0 Y0 X1 Y1 (fresh counters) | rig watch off | rig watch (state).</summary>
        internal static string Watch(string[] a)
        {
            var rt = RigRuntime.Instance;
            if (a.Length == 2)
                return rt == null || !rt.Watching ? "not watching" : WatchText(rt);
            if (a[2] == "off")
            {
                if (rt != null) rt.Watching = false;
                return "watch off";
            }
            if (!TryRect(a, 2, out int x0, out int y0, out int x1, out int y1)) return "usage: rig watch X0 Y0 X1 Y1 | off";
            rt = RigRuntime.Ensure();
            rt.StartWatch(x0, y0, x1, y1);
            return WatchText(rt);
        }

        private static string WatchText(RigRuntime rt) =>
            $"watching {rt.X0},{rt.Y0}..{rt.X1},{rt.Y1} doors={rt.Doors.Count} [{string.Join(",", rt.Doors.Select(d => $"{d.Cell}:{d.Opens}/{d.Closes}"))}]"
            + $" drops events={rt.DropEvents} particles={rt.DropParticles} kg={rt.DropMassKg.ToString("F2", CultureInfo.InvariantCulture)} live={rt.LiveDrops}"
            + (rt.DropError != null ? " dropError=" + rt.DropError : string.Empty);

        /// <summary>rig dump TAG X0 Y0 X1 Y1: cells, buildings, doors, items / rottables, pipes, drops -> rigdump_TAG.json.</summary>
        internal static string Dump(string[] a, Func<string, object, string> writeJson)
        {
            if (a.Length < 7 || !TryRect(a, 3, out int x0, out int y0, out int x1, out int y1)) return "usage: rig dump TAG X0 Y0 X1 Y1";
            string tag = a[2];
            var snap = new RigSnapshot
            {
                Role = MultiplayerSession.IsHost ? "host" : "client",
                Tag = tag, X0 = x0, Y0 = y0, X1 = x1, Y1 = y1,
                GameTime = GameClock.Instance != null ? Math.Round(GameClock.Instance.GetTime(), 2) : 0,
                Paused = SpeedControlScreen.Instance != null && SpeedControlScreen.Instance.IsPaused,
                Mirror = ClientNativeMirror.Active,
            };
            int first = Grid.XYToCell(x0, y0);
            snap.World = Grid.IsValidCell(first) ? Grid.WorldIdx[first] : -1;
            var seen = new HashSet<GameObject>();
            var doorCells = new HashSet<int>();
            var doors = new List<Door>();
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    int cell = Grid.XYToCell(x, y);
                    if (!Grid.IsValidCell(cell)) continue;
                    foreach (var layer in BuildingLayers)
                    {
                        var go = Grid.Objects[cell, (int)layer];
                        if (go != null && seen.Add(go)) AddBuilding(snap, go, doorCells, doors);
                    }
                }
            var liquid = Game.Instance != null ? Game.Instance.liquidConduitFlow : null;
            var gas = Game.Instance != null ? Game.Instance.gasConduitFlow : null;
            for (int y = y0; y <= y1; y++)
                for (int x = x0; x <= x1; x++)
                {
                    int cell = Grid.XYToCell(x, y);
                    if (!Grid.IsValidCell(cell)) continue;
                    snap.Cells.Add(CellOf(cell, x, y, doorCells));
                    var head = Grid.Objects[cell, (int)ObjectLayer.Pickupables];
                    var item = head != null ? head.GetComponent<Pickupable>()?.objectLayerListItem : null;
                    int guard = 0;
                    while (item != null && guard++ < 1000)
                    {
                        if (item.gameObject != null) AddItem(snap, item.gameObject, cell);
                        item = item.nextItem;
                    }
                    AddPipe(snap, liquid, cell, true);
                    AddPipe(snap, gas, cell, false);
                }
            var rt = RigRuntime.Instance;
            bool watched = rt != null && rt.Watching && rt.X0 == x0 && rt.Y0 == y0 && rt.X1 == x1 && rt.Y1 == y1;
            foreach (var door in doors)
            {
                int origin = Grid.PosToCell(door.gameObject);
                RigRuntime.TryIsOpen(door, out bool open);
                var sample = new RigDoorSample { Cell = origin, Prefab = door.gameObject.PrefabID().Name, Open = open, Control = door.CurrentState.ToString() };
                var operational = door.GetComponent<Operational>();
                var consumer = door.GetComponent<EnergyConsumer>();
                sample.Operational = operational != null && operational.IsOperational;
                sample.Powered = consumer != null && consumer.IsPowered;
                sample.State = door.controller != null ? door.controller.GetCurrentState()?.name ?? string.Empty : string.Empty;
                var track = watched ? rt.Doors.Find(d => d.Cell == origin) : null;
                if (track != null)
                {
                    sample.Watched = true;
                    sample.Opens = track.Opens;
                    sample.Closes = track.Closes;
                    sample.ControlChanges = track.ControlChanges;
                    sample.OpenRequests = track.OpenRequests;
                }
                snap.Doors.Add(sample);
            }
            if (watched)
                snap.Drops = new RigDropSample { Watching = true, Events = rt.DropEvents, Particles = rt.DropParticles, MassKg = Math.Round(rt.DropMassKg, 4), Live = rt.LiveDrops };
            if (MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession)
                snap.Meta = RigHarness.MetaFor(x0, y0, x1, y1);
            string path = writeJson("rigdump_" + tag, snap);
            return $"{snap.Role} cells={snap.Cells.Count} buildings={snap.Buildings.Count} doors={snap.Doors.Count} items={snap.Items.Count} pipes={snap.Pipes.Count}"
                + $" drops={snap.Drops.Events}/{snap.Drops.Particles} paused={snap.Paused} mirror={snap.Mirror} meta={(snap.Meta != null ? snap.Meta.Name : "-")} -> {path}";
        }

        private static byte StateOf(Element e) =>
            e.IsVacuum ? RigCellState.Vacuum : e.IsGas ? RigCellState.Gas : e.IsLiquid ? RigCellState.Liquid : RigCellState.Solid;

        private static RigCellSample CellOf(int cell, int x, int y, HashSet<int> doorCells)
        {
            var e = Grid.Element[cell];
            float t = Grid.Temperature[cell];
            var c = new RigCellSample
            {
                Cell = cell, X = x, Y = y, El = e.id.ToString(), State = StateOf(e),
                Mass = Math.Round(Grid.Mass[cell], 6), Temp = Math.Round(t, 3),
                Door = doorCells.Contains(cell), Occ = Grid.Foundation[cell] && e.IsSolid,
            };
            if (!e.IsVacuum && e.id != SimHashes.Unobtanium)
                c.Phase = Math.Round(RigCompareRules.PhaseDistance(t, e.lowTempTransition != null, e.lowTemp, e.highTempTransition != null, e.highTemp), 3);
            return c;
        }

        private static void AddBuilding(RigSnapshot snap, GameObject go, HashSet<int> doorCells, List<Door> doors)
        {
            if (go.GetComponent<BuildingComplete>() == null) return; // a construction site, not a rig part
            var pe = go.GetComponent<PrimaryElement>();
            int origin = Grid.PosToCell(go);
            // A tile's heat is its cell's (SimCellOccupier, UseStructureTemperature off): its PrimaryElement keeps the build
            // temperature for life, so the tile is measured by the cell it fills (the cell stream brings that to a client).
            bool cellTemp = go.GetComponent<SimCellOccupier>() != null && Grid.IsValidCell(origin);
            double temp = cellTemp ? Grid.Temperature[origin] : pe != null ? pe.Temperature : 0;
            snap.Buildings.Add(new RigBuildingSample
            {
                Cell = origin, Prefab = go.PrefabID().Name, El = pe != null ? pe.ElementID.ToString() : string.Empty,
                Temp = Math.Round(temp, 3), NetId = go.GetExistingNetIdentity()?.NetId ?? 0, CellTemp = cellTemp,
            });
            var door = go.GetComponent<Door>();
            if (door == null) return;
            doors.Add(door);
            var building = go.GetComponent<Building>();
            if (building != null)
                foreach (int pc in building.PlacementCells) doorCells.Add(pc);
        }

        private static void AddItem(RigSnapshot snap, GameObject go, int cell)
        {
            var pe = go.GetComponent<PrimaryElement>();
            var sample = new RigItemSample
            {
                NetId = go.GetExistingNetIdentity()?.NetId ?? 0, Prefab = go.PrefabID().Name, Cell = cell,
                El = pe != null ? pe.ElementID.ToString() : string.Empty,
                Mass = pe != null ? Math.Round(pe.Mass, 4) : 0, Temp = pe != null ? Math.Round(pe.Temperature, 3) : 0,
            };
            var rot = go.GetSMI<Rottable.Instance>();
            if (rot != null)
            {
                try
                {
                    sample.Refrigeration = Rottable.RefrigerationLevel(rot).ToString();
                    sample.Atmosphere = Rottable.AtmosphereQuality(rot).ToString();
                    sample.RotState = rot.GetCurrentState()?.name ?? string.Empty;
                    sample.Rot = Math.Round(rot.RotValue, 2);
                }
                catch (Exception ex) { sample.RotState = "error: " + ex.GetType().Name; } // an item that has not spawned yet
            }
            snap.Items.Add(sample);
        }

        private static void AddPipe(RigSnapshot snap, ConduitFlow flow, int cell, bool liquid)
        {
            if (flow == null || !flow.HasConduit(cell)) return;
            var c = flow.GetContents(cell);
            snap.Pipes.Add(new RigPipeSample
            {
                Cell = cell, Liquid = liquid, El = c.element.ToString(), Mass = Math.Round(c.mass, 5), Temp = Math.Round(c.temperature, 3),
                Fine = ConduitFineCellRegistry.IsFine(cell, liquid),
            });
        }

        /// <summary>rig compare HOST_JSON CLIENT_JSON TAG [phase=t0|mid|end] [base=HOST0_JSON,CLIENT0_JSON] -> rigcmp_TAG.json.</summary>
        internal static string Compare(string[] a, Func<string, object, string> writeJson)
        {
            if (a.Length < 5) return "usage: rig compare HOST_JSON CLIENT_JSON TAG [phase=t0|mid|end] [base=HOST0_JSON,CLIENT0_JSON]";
            var host = Load(a[2], out string why);
            if (host == null) return why;
            var client = Load(a[3], out why);
            if (client == null) return why;
            string tag = a[4], phase = "end";
            RigSnapshot baseHost = null, baseClient = null;
            for (int i = 5; i < a.Length; i++)
            {
                if (a[i].StartsWith("phase=", StringComparison.Ordinal)) phase = a[i].Substring(6);
                else if (a[i].StartsWith("base=", StringComparison.Ordinal))
                {
                    var parts = a[i].Substring(5).Split(',');
                    if (parts.Length != 2) return "base=HOST0_JSON,CLIENT0_JSON";
                    baseHost = Load(parts[0], out why);
                    baseClient = Load(parts[1], out why);
                    if (baseHost == null || baseClient == null) return why;
                }
            }
            var limits = new RigLimits();
            var result = RigCompareRules.Compare(host, client, limits, baseHost, baseClient);
            var checks = RigCompareRules.Checks(result, limits, phase);
            string summary = RigCompareRules.Summary(result);
            int failed = checks.Count(c => !c.Ok && !c.Skip);
            string path = writeJson("rigcmp_" + tag, new Dictionary<string, object>
            {
                ["tag"] = tag,
                ["phase"] = phase,
                ["summary"] = summary,
                ["failed"] = failed,
                ["hostPaused"] = host.Paused,
                ["clientPaused"] = client.Paused,
                ["clientMirror"] = client.Mirror,
                ["checks"] = checks,
                ["result"] = result,
            });
            return $"{summary} checks={checks.Count} failed={failed} -> {path}";
        }

        private static RigSnapshot Load(string path, out string why)
        {
            why = null;
            try { return JsonConvert.DeserializeObject<RigSnapshot>(File.ReadAllText(path)); }
            catch (Exception ex)
            {
                why = $"cannot read {path}: {ex.Message}";
                return null;
            }
        }
    }
}
