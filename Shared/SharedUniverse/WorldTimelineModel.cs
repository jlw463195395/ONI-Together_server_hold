using System;
using System.Collections.Generic;
using System.IO;

namespace Shared.SharedUniverse
{
    [Flags]
    public enum WorldPauseReason : byte
    {
        None = 0,
        Player = 1 << 0,
        Offline = 1 << 1,
        Host = 1 << 2,
    }

    public enum WorldPauseOpKind : byte
    {
        ToggleWorld = 0,
        PauseWorld = 1,
        ResumeWorld = 2,
        PauseAllMine = 3,
        ResumeAllMine = 4,
        ClaimSecondary = 5,
        ReleaseSecondary = 6,
        ToggleGlobalPause = 7,
    }

    public sealed class WorldTimelineEntry
    {
        public int WorldId;
        public WorldPauseReason PauseReason;
        public double ActiveSeconds;
        public double TotalPausedSeconds;
        public double PausedSinceGlobalTime = -1.0;
        public double PendingTimeShiftSeconds;

        public bool IsPaused => PauseReason != WorldPauseReason.None;

        public int ActiveCycle => WorldTimelineModel.CycleNumber(ActiveSeconds);

        public int ActiveCyclePercent => WorldTimelineModel.CyclePercent(ActiveSeconds);

        public WorldTimelineEntry Clone() => new WorldTimelineEntry
        {
            WorldId = WorldId,
            PauseReason = PauseReason,
            ActiveSeconds = ActiveSeconds,
            TotalPausedSeconds = TotalPausedSeconds,
            PausedSinceGlobalTime = PausedSinceGlobalTime,
            PendingTimeShiftSeconds = PendingTimeShiftSeconds,
        };
    }

    public sealed class WorldTimelineSaveData
    {
        public const int CurrentVersion = 1;

        public int Version = CurrentVersion;
        public List<int> WorldIds = new List<int>();
        public List<int> PauseReasons = new List<int>();
        public List<double> ActiveSeconds = new List<double>();
        public List<double> TotalPausedSeconds = new List<double>();
        public List<double> PausedSinceGlobalTimes = new List<double>();
        public List<double> PendingTimeShiftSeconds = new List<double>();
        public List<int> SecondaryWorldIds = new List<int>();
        public List<string> SecondaryOwnerKeys = new List<string>();
    }

    /// <summary>
    /// Secondary (non-home) asteroid ownership alongside <see cref="HomeWorldClaims"/>.
    /// Each player still has at most one homeworld, plus any number of secondary asteroids they claim/colonize.
    /// </summary>
    public sealed class SecondaryWorldClaims
    {
        private readonly Dictionary<int, string> _ownerByWorld = new Dictionary<int, string>();

        public int Count => _ownerByWorld.Count;

        public void Clear() => _ownerByWorld.Clear();

        public bool TryGetOwner(int worldId, out string? ownerKey)
        {
            return _ownerByWorld.TryGetValue(worldId, out ownerKey);
        }

        public bool TryClaim(string? rawKey, int worldId, bool isClaimableHome, bool isModuleInterior, out string reason)
        {
            reason = string.Empty;
            if (worldId < 0)
            {
                reason = "invalid world id";
                return false;
            }
            if (isModuleInterior)
            {
                reason = "cannot claim rocket interior";
                return false;
            }
            if (isClaimableHome)
            {
                reason = "world is a homeworld; use home claim";
                return false;
            }
            if (!PlayerKey.TryNormalize(rawKey, out string? key) || !PlayerKey.IsPersistent(key))
            {
                reason = "invalid player key";
                return false;
            }
            if (_ownerByWorld.TryGetValue(worldId, out string? existing))
            {
                if (existing == key)
                    return true;
                reason = "already claimed by another player";
                return false;
            }
            _ownerByWorld[worldId] = key;
            return true;
        }

        public bool Release(string? requesterRawKey, int worldId, bool isHost, out string? previousOwner)
        {
            previousOwner = null;
            if (!_ownerByWorld.TryGetValue(worldId, out string? owner))
                return false;
            if (!isHost)
            {
                if (!PlayerKey.TryNormalize(requesterRawKey, out string? key) || key != owner)
                    return false;
            }
            previousOwner = owner;
            _ownerByWorld.Remove(worldId);
            return true;
        }

        public void SetDirect(int worldId, string ownerKey)
        {
            if (worldId < 0 || !PlayerKey.TryNormalize(ownerKey, out string? normalized) || !PlayerKey.IsPersistent(normalized))
                return;
            _ownerByWorld[worldId] = normalized;
        }

        public List<KeyValuePair<int, string>> GetAll()
        {
            var list = new List<KeyValuePair<int, string>>(_ownerByWorld);
            list.Sort((a, b) => a.Key.CompareTo(b.Key));
            return list;
        }

        public List<int> GetWorldsOwnedBy(string? rawKey)
        {
            var list = new List<int>();
            if (!PlayerKey.TryNormalize(rawKey, out string? key))
                return list;
            foreach (var kv in _ownerByWorld)
            {
                if (string.Equals(kv.Value, key, StringComparison.Ordinal))
                    list.Add(kv.Key);
            }
            list.Sort();
            return list;
        }
    }

    /// <summary>
    /// Pure state machine for per-planet independent pause/stasis, offline auto-freeze,
    /// independent per-planet active timeline/cycles, and secondary asteroid claims.
    /// </summary>
    public sealed class WorldTimelineModel
    {
        public const double SecondsPerCycle = 600.0;
        public const int MaxWireWorlds = 256;

        private readonly Dictionary<int, WorldTimelineEntry> _entries = new Dictionary<int, WorldTimelineEntry>();

        public SecondaryWorldClaims SecondaryClaims { get; } = new SecondaryWorldClaims();

        public int WorldCount => _entries.Count;

        public static int CycleNumber(double activeSeconds)
        {
            if (double.IsNaN(activeSeconds) || double.IsInfinity(activeSeconds) || activeSeconds <= 0.0)
                return 1;
            return (int)Math.Floor(activeSeconds / SecondsPerCycle) + 1;
        }

        public static int CyclePercent(double activeSeconds)
        {
            if (double.IsNaN(activeSeconds) || double.IsInfinity(activeSeconds) || activeSeconds <= 0.0)
                return 0;
            double rem = activeSeconds % SecondsPerCycle;
            int pct = (int)Math.Floor((rem / SecondsPerCycle) * 100.0);
            if (pct < 0) return 0;
            if (pct > 99) return 99;
            return pct;
        }

        public void Clear()
        {
            _entries.Clear();
            SecondaryClaims.Clear();
        }

        public WorldTimelineEntry GetOrCreate(int worldId, double initialActiveSeconds = 0.0)
        {
            if (!_entries.TryGetValue(worldId, out var entry))
            {
                entry = new WorldTimelineEntry
                {
                    WorldId = worldId,
                    ActiveSeconds = Math.Max(0.0, initialActiveSeconds),
                };
                _entries[worldId] = entry;
            }
            return entry;
        }

        public bool TryGetEntry(int worldId, out WorldTimelineEntry? entry)
        {
            return _entries.TryGetValue(worldId, out entry);
        }

        public bool IsWorldPaused(int worldId)
        {
            return _entries.TryGetValue(worldId, out var entry) && entry.IsPaused;
        }

        public bool HasAnyPausedWorld()
        {
            foreach (var entry in _entries.Values)
            {
                if (entry.IsPaused)
                    return true;
            }
            return false;
        }

        public List<int> GetPausedWorldIds()
        {
            var result = new List<int>();
            foreach (var kv in _entries)
            {
                if (kv.Value.IsPaused)
                    result.Add(kv.Key);
            }
            result.Sort();
            return result;
        }

        public List<WorldTimelineEntry> GetAllEntries()
        {
            var list = new List<WorldTimelineEntry>(_entries.Count);
            foreach (var entry in _entries.Values)
                list.Add(entry.Clone());
            list.Sort((a, b) => a.WorldId.CompareTo(b.WorldId));
            return list;
        }

        /// <summary>
        /// Ensures every known discovered world has a timeline entry, seeding brand-new entries
        /// with <paramref name="defaultActiveSeconds"/> (e.g. current global clock on legacy saves).
        /// </summary>
        public void EnsureWorlds(IEnumerable<int> worldIds, double defaultActiveSeconds)
        {
            if (worldIds == null)
                return;
            foreach (int id in worldIds)
            {
                if (id >= 0)
                    GetOrCreate(id, defaultActiveSeconds);
            }
        }

        /// <summary>
        /// Pauses <paramref name="worldId"/> with <paramref name="reason"/>.
        /// Returns true if the world transitioned from running -> paused.
        /// </summary>
        public bool PauseWorld(int worldId, WorldPauseReason reason, double globalTime, double seedActiveSeconds = 0.0)
        {
            if (worldId < 0 || reason == WorldPauseReason.None)
                return false;
            var entry = GetOrCreate(worldId, seedActiveSeconds);
            bool wasPaused = entry.IsPaused;
            entry.PauseReason |= reason;
            if (!wasPaused)
            {
                entry.PausedSinceGlobalTime = Math.Max(0.0, globalTime);
                return true;
            }
            return false;
        }

        /// <summary>
        /// Clears <paramref name="clearMask"/> from <paramref name="worldId"/>.
        /// Returns true if the world transitioned from paused -> running, and outputs the paused duration to shift timestamps by.
        /// </summary>
        public bool ResumeWorld(int worldId, WorldPauseReason clearMask, double globalTime, out double elapsedPausedSeconds)
        {
            elapsedPausedSeconds = 0.0;
            if (worldId < 0 || !_entries.TryGetValue(worldId, out var entry) || !entry.IsPaused)
                return false;

            entry.PauseReason &= ~clearMask;
            if (entry.IsPaused)
                return false;

            if (entry.PausedSinceGlobalTime >= 0.0)
            {
                double delta = globalTime - entry.PausedSinceGlobalTime;
                if (delta > 0.0 && !double.IsNaN(delta) && !double.IsInfinity(delta))
                {
                    elapsedPausedSeconds = delta;
                    entry.TotalPausedSeconds += delta;
                }
            }
            entry.PausedSinceGlobalTime = -1.0;
            return true;
        }

        /// <summary>
        /// Freezes all worlds owned by a disconnected player with <see cref="WorldPauseReason.Offline"/>.
        /// Returns world ids that newly transitioned to paused.
        /// </summary>
        public List<int> FreezePlayerOffline(IEnumerable<int> ownedWorldIds, double globalTime, double seedActiveSeconds = 0.0)
        {
            var newlyPaused = new List<int>();
            if (ownedWorldIds == null)
                return newlyPaused;
            foreach (int worldId in ownedWorldIds)
            {
                if (PauseWorld(worldId, WorldPauseReason.Offline, globalTime, seedActiveSeconds))
                    newlyPaused.Add(worldId);
            }
            newlyPaused.Sort();
            return newlyPaused;
        }

        /// <summary>
        /// When a player reconnects, converts their Offline-only freeze into Player pause so the planet
        /// remains safely frozen until they manually press Space/Resume (never ambushed during loading).
        /// </summary>
        public List<int> MarkPlayerReconnected(IEnumerable<int> ownedWorldIds)
        {
            var stillFrozen = new List<int>();
            if (ownedWorldIds == null)
                return stillFrozen;
            foreach (int worldId in ownedWorldIds)
            {
                if (_entries.TryGetValue(worldId, out var entry) && entry.IsPaused)
                {
                    if ((entry.PauseReason & WorldPauseReason.Offline) != 0)
                    {
                        entry.PauseReason = (entry.PauseReason & ~WorldPauseReason.Offline) | WorldPauseReason.Player;
                    }
                    stillFrozen.Add(worldId);
                }
            }
            stillFrozen.Sort();
            return stillFrozen;
        }

        /// <summary>
        /// Advances ActiveSeconds by <paramref name="dt"/> ONLY for discovered, non-paused worlds.
        /// </summary>
        /// <summary>Live entries (no copies) for main-thread readers; never add or remove entries while iterating.</summary>
        public Dictionary<int, WorldTimelineEntry>.ValueCollection LiveEntries => _entries.Values;

        /// <summary>Client: advances every running planet's clock locally between two host snapshots.</summary>
        public void TickAllUnpaused(double dt)
        {
            if (dt <= 0.0 || double.IsNaN(dt) || double.IsInfinity(dt))
                return;
            foreach (var entry in _entries.Values)
            {
                if (!entry.IsPaused)
                    entry.ActiveSeconds += dt;
            }
        }

        /// <summary>
        /// One-time per-planet phase migration (WorldClockMath.AlignPhaseOnce): every planet keeps its cycle number and
        /// takes the global time of day. Returns how many planets moved.
        /// </summary>
        public int AlignAllPhasesOnce(double globalSeconds)
        {
            int moved = 0;
            foreach (var entry in _entries.Values)
            {
                double aligned = WorldClockMath.AlignPhaseOnce(entry.ActiveSeconds, globalSeconds);
                if (Math.Abs(aligned - entry.ActiveSeconds) > 1e-6)
                {
                    entry.ActiveSeconds = aligned;
                    moved++;
                }
            }
            return moved;
        }

        public void TickActiveWorlds(double dt, IEnumerable<int> discoveredWorldIds, double fallbackSeedSeconds = 0.0)
        {
            if (dt <= 0.0 || double.IsNaN(dt) || double.IsInfinity(dt) || discoveredWorldIds == null)
                return;
            foreach (int id in discoveredWorldIds)
            {
                if (id < 0)
                    continue;
                var entry = GetOrCreate(id, fallbackSeedSeconds);
                if (!entry.IsPaused)
                    entry.ActiveSeconds += dt;
            }
        }

        /// <summary>
        /// True when there is at least one discovered world AND every discovered world is paused.
        /// Used to engage native global pause so SimMessages.NewGameFrame never sees an empty activeRegions list.
        /// </summary>
        public bool ShouldPauseGlobalSim(IReadOnlyCollection<int> discoveredWorldIds)
        {
            if (discoveredWorldIds == null || discoveredWorldIds.Count == 0)
                return false;
            foreach (int id in discoveredWorldIds)
            {
                if (!IsWorldPaused(id))
                    return false;
            }
            return true;
        }

        public static bool CanControlWorldPause(string? requesterKey, string? worldOwnerKey, bool isHost)
        {
            if (isHost)
                return true;
            if (string.IsNullOrEmpty(requesterKey) || string.IsNullOrEmpty(worldOwnerKey))
                return false;
            return string.Equals(requesterKey, worldOwnerKey, StringComparison.Ordinal);
        }

        public static bool CanRollbackWorld(string? requesterKey, string? worldOwnerKey, bool isHost)
        {
            return CanControlWorldPause(requesterKey, worldOwnerKey, isHost);
        }

        /// <summary>
        /// Computes how long a paused world has been paused up to <paramref name="globalTime"/> (including current freeze).
        /// </summary>
        public double GetCurrentPauseElapsed(int worldId, double globalTime)
        {
            if (!_entries.TryGetValue(worldId, out var entry) || !entry.IsPaused || entry.PausedSinceGlobalTime < 0.0)
                return 0.0;
            double delta = globalTime - entry.PausedSinceGlobalTime;
            return delta > 0.0 ? delta : 0.0;
        }

        /// <summary>
        /// Flushes accrued pause duration for all currently paused worlds right before a save so persisted
        /// timestamps (Geyser.serializedTimeShift, Durability, RecreationTimeMonitor, etc.) stay aligned with
        /// <paramref name="globalTime"/> if this save is reloaded later while still paused.
        /// Advances <see cref="WorldTimelineEntry.PausedSinceGlobalTime"/> to <paramref name="globalTime"/> and
        /// adds the accrued delta to <see cref="WorldTimelineEntry.TotalPausedSeconds"/>.
        /// </summary>
        public List<(int WorldId, double AccruedSeconds)> FlushPausedWorldsAtSave(double globalTime)
        {
            var flushed = new List<(int, double)>();
            if (double.IsNaN(globalTime) || double.IsInfinity(globalTime))
                return flushed;

            var ids = GetPausedWorldIds();
            for (int i = 0; i < ids.Count; i++)
            {
                int wid = ids[i];
                if (!_entries.TryGetValue(wid, out var entry) || !entry.IsPaused || entry.PausedSinceGlobalTime < 0.0)
                    continue;
                double accrued = globalTime - entry.PausedSinceGlobalTime;
                if (accrued > 0.01 && !double.IsNaN(accrued) && !double.IsInfinity(accrued))
                {
                    entry.TotalPausedSeconds += accrued;
                    entry.PausedSinceGlobalTime = Math.Max(0.0, globalTime);
                    flushed.Add((wid, accrued));
                }
            }
            return flushed;
        }

        public WorldTimelineSaveData Capture()
        {
            var data = new WorldTimelineSaveData();
            foreach (var entry in GetAllEntries())
            {
                data.WorldIds.Add(entry.WorldId);
                data.PauseReasons.Add((int)entry.PauseReason);
                data.ActiveSeconds.Add(entry.ActiveSeconds);
                data.TotalPausedSeconds.Add(entry.TotalPausedSeconds);
                data.PausedSinceGlobalTimes.Add(entry.PausedSinceGlobalTime);
                data.PendingTimeShiftSeconds.Add(entry.PendingTimeShiftSeconds);
            }
            foreach (var kv in SecondaryClaims.GetAll())
            {
                data.SecondaryWorldIds.Add(kv.Key);
                data.SecondaryOwnerKeys.Add(kv.Value);
            }
            return data;
        }

        public void Restore(WorldTimelineSaveData? data)
        {
            Clear();
            if (data == null)
                return;
            int n = data.WorldIds?.Count ?? 0;
            for (int i = 0; i < n; i++)
            {
                int id = data.WorldIds![i];
                if (id < 0)
                    continue;
                int reason = i < (data.PauseReasons?.Count ?? 0) ? data.PauseReasons![i] : 0;
                double active = i < (data.ActiveSeconds?.Count ?? 0) ? data.ActiveSeconds![i] : 0.0;
                double totalPaused = i < (data.TotalPausedSeconds?.Count ?? 0) ? data.TotalPausedSeconds![i] : 0.0;
                double pausedSince = i < (data.PausedSinceGlobalTimes?.Count ?? 0) ? data.PausedSinceGlobalTimes![i] : -1.0;
                double pendingShift = i < (data.PendingTimeShiftSeconds?.Count ?? 0) ? data.PendingTimeShiftSeconds![i] : 0.0;

                _entries[id] = new WorldTimelineEntry
                {
                    WorldId = id,
                    PauseReason = (WorldPauseReason)(reason & 0xFF),
                    ActiveSeconds = Math.Max(0.0, active),
                    TotalPausedSeconds = Math.Max(0.0, totalPaused),
                    PausedSinceGlobalTime = pausedSince,
                    PendingTimeShiftSeconds = Math.Max(0.0, pendingShift),
                };
            }

            int secCount = Math.Min(data.SecondaryWorldIds?.Count ?? 0, data.SecondaryOwnerKeys?.Count ?? 0);
            for (int i = 0; i < secCount; i++)
            {
                SecondaryClaims.SetDirect(data.SecondaryWorldIds![i], data.SecondaryOwnerKeys![i]);
            }
        }

        public WorldTimelineSnapshot BuildSnapshot(bool enabled, double hostGlobalTime, bool autoGlobalPauseFromAllWorlds = false)
        {
            var snap = new WorldTimelineSnapshot
            {
                Enabled = enabled,
                AutoGlobalPauseFromAllWorlds = autoGlobalPauseFromAllWorlds,
                HostGlobalTime = hostGlobalTime,
                Worlds = GetAllEntries(),
            };
            foreach (var kv in SecondaryClaims.GetAll())
                snap.SecondaryOwners.Add(kv);
            return snap;
        }

        /// <summary>
        /// Client-side apply: updates entries and returns the list of worlds that transitioned
        /// paused -> running along with their exact paused duration so client runs symmetrical timestamp shift.
        /// </summary>
        public List<(int WorldId, double ShiftSeconds)> ApplySnapshot(WorldTimelineSnapshot snapshot)
        {
            return ApplySnapshot(snapshot, out _, out _, out _);
        }

        public List<(int WorldId, double ShiftSeconds)> ApplySnapshot(
            WorldTimelineSnapshot snapshot,
            out List<(int WorldId, double AccruedSeconds)> flushedWhilePaused,
            out bool secondaryClaimsChanged,
            out bool pauseOrCycleChanged)
        {
            var resumed = new List<(int, double)>();
            flushedWhilePaused = new List<(int, double)>();
            secondaryClaimsChanged = false;
            pauseOrCycleChanged = false;
            if (snapshot == null)
                return resumed;

            var prev = new Dictionary<int, WorldTimelineEntry>(_entries);
            var prevSecondary = SecondaryClaims.GetAll();
            if (prev.Count != snapshot.Worlds.Count)
                pauseOrCycleChanged = true;

            _entries.Clear();
            foreach (var e in snapshot.Worlds)
            {
                var copy = e.Clone();
                if (prev.TryGetValue(copy.WorldId, out var old))
                {
                    // Preserve any unconsumed local rollback time shift so an early host snapshot never wipes it.
                    if (old.PendingTimeShiftSeconds > 0.0)
                        copy.PendingTimeShiftSeconds = old.PendingTimeShiftSeconds;

                    if (old.PauseReason != copy.PauseReason
                        || old.ActiveCycle != copy.ActiveCycle
                        || old.ActiveCyclePercent != copy.ActiveCyclePercent)
                    {
                        pauseOrCycleChanged = true;
                    }

                    if (old.IsPaused && !copy.IsPaused)
                    {
                        double shift = Math.Max(0.0, copy.TotalPausedSeconds - old.TotalPausedSeconds);
                        if (shift <= 0.0 && old.PausedSinceGlobalTime >= 0.0)
                            shift = Math.Max(0.0, snapshot.HostGlobalTime - old.PausedSinceGlobalTime);
                        resumed.Add((copy.WorldId, shift));
                    }
                    else if (old.IsPaused && copy.IsPaused)
                    {
                        double accrued = copy.TotalPausedSeconds - old.TotalPausedSeconds;
                        if (accrued > 0.01 && !double.IsNaN(accrued) && !double.IsInfinity(accrued))
                            flushedWhilePaused.Add((copy.WorldId, accrued));
                    }
                    else if (!old.IsPaused && !copy.IsPaused)
                    {
                        // Hot-join case: the planet was running at snapshot T_snap, paused briefly, and resumed
                        // BEFORE the joining client reached Ready -> TotalPausedSeconds grew monotonically, so
                        // the client still needs the exact pause timestamp shift to match host Geyser/Morale timers.
                        double missedShift = copy.TotalPausedSeconds - old.TotalPausedSeconds;
                        if (missedShift > 0.05 && !double.IsNaN(missedShift) && !double.IsInfinity(missedShift))
                            resumed.Add((copy.WorldId, missedShift));
                    }
                }
                else
                {
                    pauseOrCycleChanged = true;
                }
                _entries[copy.WorldId] = copy;
            }

            SecondaryClaims.Clear();
            foreach (var kv in snapshot.SecondaryOwners)
                SecondaryClaims.SetDirect(kv.Key, kv.Value);

            var newSecondary = SecondaryClaims.GetAll();
            if (prevSecondary.Count != newSecondary.Count)
            {
                secondaryClaimsChanged = true;
            }
            else
            {
                for (int i = 0; i < prevSecondary.Count; i++)
                {
                    if (prevSecondary[i].Key != newSecondary[i].Key
                        || !string.Equals(prevSecondary[i].Value, newSecondary[i].Value, StringComparison.Ordinal))
                    {
                        secondaryClaimsChanged = true;
                        break;
                    }
                }
            }

            return resumed;
        }
    }

    public sealed class WorldTimelineSnapshot
    {
        public const int WireVersion = 2;

        public bool Enabled;
        public bool AutoGlobalPauseFromAllWorlds;
        public double HostGlobalTime;
        public List<WorldTimelineEntry> Worlds = new List<WorldTimelineEntry>();
        public List<KeyValuePair<int, string>> SecondaryOwners = new List<KeyValuePair<int, string>>();

        public void Write(BinaryWriter w)
        {
            w.Write(WireVersion);
            w.Write(Enabled);
            w.Write(AutoGlobalPauseFromAllWorlds);
            w.Write(HostGlobalTime);

            int wc = Math.Min(Worlds?.Count ?? 0, WorldTimelineModel.MaxWireWorlds);
            w.Write(wc);
            for (int i = 0; i < wc; i++)
            {
                var e = Worlds![i];
                w.Write(e.WorldId);
                w.Write((byte)e.PauseReason);
                w.Write(e.ActiveSeconds);
                w.Write(e.TotalPausedSeconds);
                w.Write(e.PausedSinceGlobalTime);
            }

            int sc = Math.Min(SecondaryOwners?.Count ?? 0, WorldTimelineModel.MaxWireWorlds);
            w.Write(sc);
            for (int i = 0; i < sc; i++)
            {
                var kv = SecondaryOwners![i];
                w.Write(kv.Key);
                w.Write(kv.Value ?? string.Empty);
            }
        }

        public static WorldTimelineSnapshot Read(BinaryReader r)
        {
            int ver = r.ReadInt32();
            if (ver != 1 && ver != WireVersion)
                throw new InvalidDataException($"Unsupported WorldTimelineSnapshot version {ver}");

            var snap = new WorldTimelineSnapshot
            {
                Enabled = r.ReadBoolean(),
                AutoGlobalPauseFromAllWorlds = ver >= 2 && r.ReadBoolean(),
                HostGlobalTime = r.ReadDouble(),
            };

            int wc = r.ReadInt32();
            if (wc < 0 || wc > WorldTimelineModel.MaxWireWorlds)
                throw new InvalidDataException($"Invalid world count {wc}");
            snap.Worlds = new List<WorldTimelineEntry>(wc);
            for (int i = 0; i < wc; i++)
            {
                snap.Worlds.Add(new WorldTimelineEntry
                {
                    WorldId = r.ReadInt32(),
                    PauseReason = (WorldPauseReason)r.ReadByte(),
                    ActiveSeconds = r.ReadDouble(),
                    TotalPausedSeconds = r.ReadDouble(),
                    PausedSinceGlobalTime = r.ReadDouble(),
                });
            }

            int sc = r.ReadInt32();
            if (sc < 0 || sc > WorldTimelineModel.MaxWireWorlds)
                throw new InvalidDataException($"Invalid secondary owner count {sc}");
            snap.SecondaryOwners = new List<KeyValuePair<int, string>>(sc);
            for (int i = 0; i < sc; i++)
            {
                int wid = r.ReadInt32();
                string key = r.ReadString();
                snap.SecondaryOwners.Add(new KeyValuePair<int, string>(wid, key));
            }
            return snap;
        }
    }

    /// <summary>
    /// Resolves closed generic bucket types (e.g. <c>UpdateBucketWithUpdater&lt;ScaldingMonitor.Instance&gt;</c>)
    /// whose element type inherits <paramref name="requiredBaseElementType"/> (e.g. <c>StateMachine.Instance</c>).
    /// C# generic classes are invariant in <c>T</c>, so <c>bucket is UpdateBucketWithUpdater&lt;StateMachine.Instance&gt;</c>
    /// evaluates to <c>false</c> for every concrete <c>GameStateMachine</c> subclass; this helper binds a
    /// strongly-typed closed delegate once per bucket <see cref="Type"/> with zero per-frame allocations.
    /// </summary>
    public static class WorldTimelineBucketDispatch
    {
        public static Action<TBucketBase, float>? ResolveGenericSubtypeDispatcher<TBucketBase>(
            Type? bucketType,
            Type openBucketGenericDef,
            Type requiredBaseElementType,
            System.Reflection.MethodInfo? openGenericHandlerMethod)
        {
            if (bucketType == null
                || openBucketGenericDef == null
                || requiredBaseElementType == null
                || openGenericHandlerMethod == null)
            {
                return null;
            }

            if (!bucketType.IsGenericType || bucketType.GetGenericTypeDefinition() != openBucketGenericDef)
                return null;

            var args = bucketType.GetGenericArguments();
            if (args.Length != 1 || !requiredBaseElementType.IsAssignableFrom(args[0]))
                return null;

            var closed = openGenericHandlerMethod.MakeGenericMethod(args[0]);
            return (Action<TBucketBase, float>)Delegate.CreateDelegate(typeof(Action<TBucketBase, float>), closed);
        }
    }

    /// <summary>
    /// Pure scheduling rules for <c>WorldTimelineService.ApplyTimeShiftToWorld</c>.
    /// <para>
    /// <c>GameScheduler</c> is never serialized in ONI saves: on a single-world rollback reload
    /// (<c>isRollback = true</c>), every load-time <c>ScheduleGoTo</c> callback — including geysers
    /// whose <c>serializedTimeShift</c> was already pre-shifted in <c>Geyser.OnSpawn</c> before
    /// <c>StartSM()</c> — is created fresh relative to the live post-reload <c>GameClock</c>.
    /// Shifting <c>GameScheduler</c> again on rollback double-delays geysers (causing UI countdowns
    /// to hit 0 while the state machine stays stuck in <c>root.idle</c>) and delays all load-time
    /// state-machine timers on that world.
    /// </para>
    /// </summary>
    public static class WorldTimelineShiftRules
    {
        public static double ComputeSchedulerShiftDelta(
            double deltaSeconds,
            double flushedSchedulerDebtSeconds,
            bool shiftScheduler,
            bool isRollback)
        {
            if (!shiftScheduler || isRollback)
                return 0.0;
            double d = double.IsNaN(deltaSeconds) || double.IsInfinity(deltaSeconds) ? 0.0 : Math.Max(0.0, deltaSeconds);
            double debt = double.IsNaN(flushedSchedulerDebtSeconds) || double.IsInfinity(flushedSchedulerDebtSeconds) ? 0.0 : Math.Max(0.0, flushedSchedulerDebtSeconds);
            return d + debt;
        }

        public static bool ShouldShiftScheduler(
            bool shiftScheduler,
            bool isRollback,
            double effectiveSchedulerDelta,
            bool hasSuspendedEntries)
        {
            if (!shiftScheduler || isRollback)
                return false;
            return effectiveSchedulerDelta > 0.01 || hasSuspendedEntries;
        }

        /// <summary>
        /// Computes the resumed target timestamp for a suspended <c>GameScheduler</c> entry.
        /// Entries scheduled <b>while</b> a world is already paused carry <paramref name="isRelativeDelay"/> = true
        /// with their remaining delay so prior pause debt never pushes them into the far future;
        /// entries scheduled before pause shift strictly ONCE by <paramref name="effectiveSchedulerDelta"/>.
        /// </summary>
        public static double ComputeSuspendedResumeTime(
            double originalTime,
            double remainingSeconds,
            bool isRelativeDelay,
            double resumeGlobalTime,
            double effectiveSchedulerDelta,
            bool isCarePackage)
        {
            if (isCarePackage)
                return isRelativeDelay ? Math.Max(0.0, resumeGlobalTime) : originalTime;

            if (isRelativeDelay)
            {
                double rem = double.IsNaN(remainingSeconds) || double.IsInfinity(remainingSeconds)
                    ? 0.0
                    : Math.Max(0.0, remainingSeconds);
                double now = double.IsNaN(resumeGlobalTime) || double.IsInfinity(resumeGlobalTime)
                    ? 0.0
                    : Math.Max(0.0, resumeGlobalTime);
                return now + rem;
            }

            double delta = double.IsNaN(effectiveSchedulerDelta) || double.IsInfinity(effectiveSchedulerDelta)
                ? 0.0
                : Math.Max(0.0, effectiveSchedulerDelta);
            return originalTime + delta;
        }

        /// <summary>
        /// Pure two-phase live-resume scheduler model: live entries in <c>scheduler.entries</c>
        /// are shifted FIRST, and suspended entries are re-inserted ONCE AFTER so suspended
        /// callbacks (e.g. <c>Door.Controller.closedelay</c> <c>ScheduleGoTo(0.5f, closing)</c>)
        /// are never double-shifted by <c>2 * effectiveSchedulerDelta</c>.
        /// </summary>
        public static (List<double> LiveShifted, List<double> SuspendedResumed) PlanSchedulerResume(
            IReadOnlyList<(double DueTime, bool TargetWorld, bool IsCarePackage)> liveEntries,
            IReadOnlyList<(double OriginalTime, double RemainingSeconds, bool IsRelativeDelay, bool IsCarePackage)> suspendedEntries,
            double resumeGlobalTime,
            double effectiveSchedulerDelta)
        {
            double delta = double.IsNaN(effectiveSchedulerDelta) || double.IsInfinity(effectiveSchedulerDelta)
                ? 0.0
                : Math.Max(0.0, effectiveSchedulerDelta);

            var liveOut = new List<double>(liveEntries?.Count ?? 0);
            if (liveEntries != null)
            {
                for (int i = 0; i < liveEntries.Count; i++)
                {
                    var item = liveEntries[i];
                    bool shift = item.TargetWorld && !item.IsCarePackage && delta > 0.0;
                    liveOut.Add(shift ? item.DueTime + delta : item.DueTime);
                }
            }

            var suspendedOut = new List<double>(suspendedEntries?.Count ?? 0);
            if (suspendedEntries != null)
            {
                for (int i = 0; i < suspendedEntries.Count; i++)
                {
                    var item = suspendedEntries[i];
                    suspendedOut.Add(ComputeSuspendedResumeTime(
                        item.OriginalTime,
                        item.RemainingSeconds,
                        item.IsRelativeDelay,
                        resumeGlobalTime,
                        delta,
                        item.IsCarePackage));
                }
            }

            return (liveOut, suspendedOut);
        }
    }
}
