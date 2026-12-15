using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Perf;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.DebugTools
{
    /// <summary>Why a SyncVar went out (perf/net M1 attribution).</summary>
    public enum SyncSendReason : byte { Delta = 0, FullState = 1, FullStateRepeat = 2, CatchUp = 3 }

    /// <summary>Host animation traffic kinds per prefab.</summary>
    public enum AnimSendKind : byte { Play = 0, Queue = 1, PlayRange = 2, Snapshot = 3, AnimSync = 4, NestedLeak = 5, Deduped = 6, Culled = 7, ClearQueue = 8 }

    /// <summary>Client animation events per prefab.</summary>
    public enum AnimRxKind : byte { Replay = 0, Rewind = 1, ReconcileRestart = 2, Applied = 3 }

    /// <summary>
    /// perf/net M1: lightweight host/client counters for the "eats bandwidth, stutters" investigation. Every 30 s it
    /// writes one <c>[NetStats]</c> line to Player.log (per packet type msgs/bytes/reliable share, SyncVars per
    /// behaviour type and field, animation packets per prefab, resends of unchanged values, OxySync tick cost and
    /// allocation, frame time P99/P999 and spikes, save durations, client receive backlog and anim replays) and keeps
    /// the same numbers as a JSON-ready report for the dedicated bridge, <c>netstats</c> and the snapshot header.
    /// Main thread only; one dictionary update per record, labels resolved once per new row.
    /// </summary>
    public static class NetPerf
    {
        public static bool Enabled = true;
        private const double WindowSeconds = 30.0;
        private static readonly PerfWindow Window = new PerfWindow(WindowSeconds);
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private static double Now => Clock.Elapsed.TotalSeconds;

        private static readonly KeyedRates<(Type Type, int Field, SyncSendReason Reason)> SyncVars = new KeyedRates<(Type, int, SyncSendReason)>();
        private static readonly KeyedRates<(int Prefab, AnimSendKind Kind)> AnimSends = new KeyedRates<(int, AnimSendKind)>();
        private static readonly KeyedRates<(int Prefab, AnimRxKind Kind)> AnimRx = new KeyedRates<(int, AnimRxKind)>();
        private static readonly Dictionary<int, string> PrefabNames = new Dictionary<int, string>();

        // Sends of a value that did not change (or changed only in display text).
        public static long StatusTextOnly, StatusSigChange, AnimSyncUnchanged, DupStateHeartbeats, FullStateGroups, FullStateRepeats, FullStateSkipped;
        // M2+: deferred/paced work.
        public static long FullStatePacedBytes, FullStateDeferredFrames, SyncFramesMerged, SyncFrameMsgsSaved;
        // M7: automatic quick checkpoints skipped because another save ran within 5 minutes, and those that copied
        // that recent colony save in instead of saving again.
        public static long CheckpointsSkipped, CheckpointsAdopted;
        // M8: duplicate symbol override operations not sent; client storage flip back-offs.
        public static long SymbolOverridesDeduped, StorageFlipBackoffs;
        private static bool _gcModeApplied;

        private static readonly LatencyHistogram OxyTick = new LatencyHistogram(0.05, 2000);
        private static readonly LatencyHistogram Frames = new LatencyHistogram(1.0, 3000);
        private static long _oxyAlloc, _oxyVisited, _oxySubscribed, _oxyTicks;
        private static long _frames100, _frames250, _frames1000;
        private static int _lastGen2 = -1;
        private static bool _saveInFrame;
        private static long _saves;
        private static double _saveMsMax, _saveMsSum;
        private static int _rxBacklogMax;
        private static long _rxCapFrames, _rxFrames, _rxMsgs;
        private static readonly Queue<string> Spikes = new Queue<string>();
        private static readonly Queue<string> SaveLog = new Queue<string>();

        private static readonly Dictionary<(int Id, int Inner, TrafficDirection Dir, TrafficChannel Channel), (long Msgs, long Bytes)> PrevTypes = new();
        private static readonly Dictionary<(int Id, int Inner, TrafficDirection Dir, TrafficChannel Channel), (long Msgs, long Bytes)> CurTypes = new();

        public static string LastLine { get; private set; } = string.Empty;
        public static Dictionary<string, object> LastReport { get; private set; } = new Dictionary<string, object>();

        private static readonly Func<long> AllocatedBytes = ResolveAllocatedBytes();

        private static Func<long> ResolveAllocatedBytes()
        {
            try
            {
                var m = typeof(GC).GetMethod("GetAllocatedBytesForCurrentThread", Type.EmptyTypes);
                if (m != null && m.ReturnType == typeof(long))
                {
                    var f = (Func<long>)Delegate.CreateDelegate(typeof(Func<long>), m);
                    f();
                    return f;
                }
            }
            catch { }
            return null;
        }

        /// <summary>Thread allocation counter, or -1 where the runtime does not expose one.</summary>
        public static long ThreadAllocatedBytes()
        {
            try { return AllocatedBytes != null ? AllocatedBytes() : -1; }
            catch { return -1; }
        }

        // ---------------- recording ----------------

        public static void RecordSyncVar(Type behaviourType, int fieldHash, int bytes, int recipients, SyncSendReason reason)
        {
            if (!Enabled || recipients <= 0 || behaviourType == null) return;
            var row = SyncVars.Add((behaviourType, fieldHash, reason), recipients, (long)bytes * recipients, out bool isNew);
            if (isNew) row.Label = behaviourType.Name + "." + FieldName(behaviourType, fieldHash) + "/" + reason;
        }

        private static string FieldName(Type type, int hash)
        {
            try
            {
                for (var t = type; t != null && t != typeof(object); t = t.BaseType)
                {
                    foreach (var f in t.GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly))
                    {
                        if (Shared.Helpers.DeterministicHash.Hash32(f.Name) == hash)
                            return f.Name;
                    }
                }
            }
            catch { }
            return "0x" + hash.ToString("X8");
        }

        public static int PrefabKey(GameObject go)
        {
            if (go == null || !go.TryGetComponent<KPrefabID>(out var id) || id == null)
                return 0;
            int key = id.PrefabTag.GetHash();
            if (!PrefabNames.ContainsKey(key))
                PrefabNames[key] = id.PrefabTag.Name ?? key.ToString();
            return key;
        }

        private static string PrefabName(int key) => PrefabNames.TryGetValue(key, out var n) ? n : (key == 0 ? "?" : key.ToString());

        public static void RecordAnimSend(GameObject go, AnimSendKind kind, int recipients, int bytes)
        {
            if (!Enabled || recipients <= 0) return;
            int prefab = PrefabKey(go);
            var row = AnimSends.Add((prefab, kind), recipients, (long)bytes * recipients, out bool isNew);
            if (isNew) row.Label = PrefabName(prefab) + "." + kind;
        }

        /// <summary>Counts a host animation event that was not sent (dedup / viewport cull); no bytes.</summary>
        public static void RecordAnimSkip(GameObject go, AnimSendKind kind)
        {
            if (!Enabled) return;
            int prefab = PrefabKey(go);
            var row = AnimSends.Add((prefab, kind), 1, 0, out bool isNew);
            if (isNew) row.Label = PrefabName(prefab) + "." + kind;
        }

        public static void RecordAnimRx(GameObject go, AnimRxKind kind)
        {
            if (!Enabled) return;
            int prefab = PrefabKey(go);
            var row = AnimRx.Add((prefab, kind), 1, 0, out bool isNew);
            if (isNew) row.Label = PrefabName(prefab) + "." + kind;
        }

        public static void RecordOxyTick(double ms, long allocBytes, int visited, int subscribedVisited)
        {
            if (!Enabled) return;
            OxyTick.Record(ms);
            if (allocBytes > 0) _oxyAlloc += allocBytes;
            _oxyVisited += visited;
            _oxySubscribed += subscribedVisited;
            _oxyTicks++;
        }

        public static void RecordRxDrain(int backlogBefore, int processed, bool hitCap)
        {
            if (!Enabled) return;
            if (backlogBefore > _rxBacklogMax) _rxBacklogMax = backlogBefore;
            if (hitCap) _rxCapFrames++;
            if (processed > 0) { _rxFrames++; _rxMsgs += processed; }
        }

        public static void RecordSave(string kind, double ms, int gen2Delta, long bytes)
        {
            _saves++;
            _saveMsSum += ms;
            if (ms > _saveMsMax) _saveMsMax = ms;
            _saveInFrame = true;
            string line = $"kind={kind} ms={ms:F0} gen2+={gen2Delta} heapMB={GC.GetTotalMemory(false) / (1024 * 1024)}" + (bytes > 0 ? $" bytes={bytes}" : "");
            SaveLog.Enqueue(System.DateTime.UtcNow.ToString("HH:mm:ss") + " " + line);
            while (SaveLog.Count > 8) SaveLog.Dequeue();
            DebugConsole.Log("[Perf] save " + line);
        }

        /// <summary>Every frame (OxySyncManager.Update, host and client): frame time, spikes and the 30 s report.</summary>
        public static void OnFrame()
        {
            if (!_gcModeApplied)
                ApplyDedicatedGcMode();
            if (!Enabled) return;
            double ms = Time.unscaledDeltaTime * 1000.0;
            Frames.Record(ms);
            int gen2 = GC.CollectionCount(2);
            int gen2Delta = _lastGen2 >= 0 ? gen2 - _lastGen2 : 0;
            _lastGen2 = gen2;
            if (ms > 100) _frames100++;
            if (ms > 250)
            {
                _frames250++;
                Spikes.Enqueue($"{System.DateTime.UtcNow:HH:mm:ss} {ms:F0}ms save={(_saveInFrame ? 1 : 0)} gen2+={gen2Delta} oxyMax={OxyTick.Max:F1}");
                while (Spikes.Count > 16) Spikes.Dequeue();
            }
            if (ms > 1000) _frames1000++;
            _saveInFrame = false;

            double now = Now;
            if (Window.IsDue(now))
            {
                try { Emit(Window.Elapsed(now)); }
                catch (Exception ex) { DebugConsole.LogWarning("[NetStats] report failed: " + ex.Message); }
                ResetWindow();
                Window.Restart(now);
            }
        }

        /// <summary>perf/net M7 (B-F8): a dedicated host prefers background Gen2 over blocking ones (bigger heap, shorter pauses).</summary>
        private static void ApplyDedicatedGcMode()
        {
            if (!MultiplayerSession.IsDedicatedServer)
                return;
            _gcModeApplied = true;
            try
            {
                var before = System.Runtime.GCSettings.LatencyMode;
                System.Runtime.GCSettings.LatencyMode = System.Runtime.GCLatencyMode.SustainedLowLatency;
                DebugConsole.Log($"[Perf] GC latency mode {before} -> {System.Runtime.GCSettings.LatencyMode} (server GC: {System.Runtime.GCSettings.IsServerGC})");
            }
            catch (Exception ex)
            {
                DebugConsole.LogWarning("[Perf] GC latency mode unchanged: " + ex.Message);
            }
        }

        private static void ResetWindow()
        {
            SyncVars.Clear();
            AnimSends.Clear();
            AnimRx.Clear();
            StatusTextOnly = StatusSigChange = AnimSyncUnchanged = DupStateHeartbeats = FullStateGroups = FullStateRepeats = FullStateSkipped = 0;
            FullStatePacedBytes = FullStateDeferredFrames = SyncFramesMerged = SyncFrameMsgsSaved = 0;
            SymbolOverridesDeduped = 0;
            OxyTick.Reset();
            Frames.Reset();
            _oxyAlloc = _oxyVisited = _oxySubscribed = _oxyTicks = 0;
            _frames100 = _frames250 = _frames1000 = 0;
            _saves = 0;
            _saveMsMax = _saveMsSum = 0;
            _rxBacklogMax = 0;
            _rxCapFrames = _rxFrames = _rxMsgs = 0;
        }

        // ---------------- reporting ----------------

        private static string PacketName(int id)
        {
            if (id == 0) return string.Empty;
            return PacketRegistry.TryGetPacketType(id, out var type) ? type.Name : "id:" + id;
        }

        private static void Emit(double seconds)
        {
            bool host = MultiplayerSession.IsHost;
            int peers = Math.Max(1, MultiplayerSession.RemotePlayerCount);

            // Per packet type deltas since the last window (bulk packets are keyed by the packets they carry).
            CurTypes.Clear();
            NetStats.CopyTypeTotals(CurTypes);
            var byName = new KeyedRates<(string Name, TrafficDirection Dir)>();
            var reliableByName = new Dictionary<(string, TrafficDirection), long>();
            long txMsgs = 0, txBytes = 0, txRel = 0, rxMsgs = 0, rxBytes = 0, rxRel = 0;
            foreach (var kv in CurTypes)
            {
                PrevTypes.TryGetValue(kv.Key, out var prev);
                long dm = kv.Value.Msgs - prev.Msgs, db = kv.Value.Bytes - prev.Bytes;
                if (dm < 0 || db < 0) { dm = kv.Value.Msgs; db = kv.Value.Bytes; } // NetStats was reset
                if (dm == 0) continue;
                string name = kv.Key.Inner != 0 ? PacketName(kv.Key.Inner) + "*" : PacketName(kv.Key.Id);
                var key = (name, kv.Key.Dir);
                var row = byName.Add(key, dm, db, out bool isNew);
                if (isNew) row.Label = name;
                bool rel = kv.Key.Channel == TrafficChannel.Reliable;
                if (rel)
                {
                    reliableByName.TryGetValue(key, out long r);
                    reliableByName[key] = r + dm;
                }
                if (kv.Key.Dir == TrafficDirection.Sent) { txMsgs += dm; txBytes += db; if (rel) txRel += dm; }
                else { rxMsgs += dm; rxBytes += db; if (rel) rxRel += dm; }
            }
            PrevTypes.Clear();
            foreach (var kv in CurTypes) PrevTypes[kv.Key] = kv.Value;

            var dir = host ? TrafficDirection.Sent : TrafficDirection.Received;
            var typeRows = new List<(string Name, long Msgs, long Bytes, long Rel)>();
            foreach (var row in byName.Top(64))
            {
                var key = (row.Label, dir);
                if (!byName.TryGet(key, out var mine) || !ReferenceEquals(mine, row)) continue;
                reliableByName.TryGetValue(key, out long rel);
                typeRows.Add((row.Label, row.Msgs, row.Bytes, rel));
                if (typeRows.Count >= 14) break;
            }

            var sb = new StringBuilder(1024);
            sb.Append("[NetStats] ").Append(host ? "host" : "client")
              .Append(" win=").Append(seconds.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture)).Append('s')
              .Append(" peers=").Append(MultiplayerSession.RemotePlayerCount);
            sb.Append(" tx=").Append(NetPerfFormat.ByteRate(txBytes, seconds)).Append(' ').Append(NetPerfFormat.MsgRate(txMsgs, seconds))
              .Append(" rel=").Append(NetPerfFormat.Percent(txRel, txMsgs)).Append('%');
            sb.Append(" rx=").Append(NetPerfFormat.ByteRate(rxBytes, seconds)).Append(' ').Append(NetPerfFormat.MsgRate(rxMsgs, seconds))
              .Append(" rel=").Append(NetPerfFormat.Percent(rxRel, rxMsgs)).Append('%');
            // Transport level (UDP payload incl. LiteNetLib headers, acks, merges, resends; last second): the gap to
            // tx is overhead, not an unknown packet type (the audit's "~94 KB/s unattributed").
            double wireOut = 0;
            try { wireOut = host ? (NetworkConfig.TransportServer?.OutgoingBandwidth ?? 0) : (NetworkConfig.TransportClient?.IncomingBandwidth ?? 0); }
            catch { }
            sb.Append(host ? " wireOut=" : " wireIn=").Append(NetPerfFormat.ByteRate((long)wireOut, 1.0));
            if (host)
                sb.Append(" perClient=").Append(NetPerfFormat.ByteRate(txBytes / peers, seconds)).Append(' ').Append(NetPerfFormat.MsgRate(txMsgs / peers, seconds));
            sb.Append(" | types:");
            foreach (var t in typeRows)
                sb.Append(' ').Append(t.Name).Append(' ').Append(NetPerfFormat.ByteRate(t.Bytes, seconds)).Append(' ')
                  .Append(NetPerfFormat.MsgRate(t.Msgs, seconds)).Append(" r").Append(NetPerfFormat.Percent(t.Rel, t.Msgs)).Append("%;");

            if (host)
            {
                sb.Append(" | syncvar: ").Append(NetPerfFormat.Rows<(Type, int, SyncSendReason)>(SyncVars.Top(8), seconds));
                sb.Append(" | anim: ").Append(NetPerfFormat.Rows<(int, AnimSendKind)>(AnimSends.Top(8, byBytes: false), seconds));
                sb.Append(" | resend: statusTextOnly=").Append(NetPerfFormat.MsgRate(StatusTextOnly, seconds))
                  .Append(" statusSig=").Append(NetPerfFormat.MsgRate(StatusSigChange, seconds))
                  .Append(" animSyncSame=").Append(NetPerfFormat.MsgRate(AnimSyncUnchanged, seconds))
                  .Append(" dupHb=").Append(NetPerfFormat.MsgRate(DupStateHeartbeats, seconds))
                  .Append(" fullGroups=").Append(NetPerfFormat.MsgRate(FullStateGroups, seconds))
                  .Append(" fullRepeat=").Append(NetPerfFormat.MsgRate(FullStateRepeats, seconds))
                  .Append(" fullSkipped=").Append(NetPerfFormat.MsgRate(FullStateSkipped, seconds))
                  .Append(" paced=").Append(NetPerfFormat.ByteRate(FullStatePacedBytes, seconds))
                  .Append(" deferredFrames=").Append(FullStateDeferredFrames)
                  .Append(" merged=").Append(NetPerfFormat.MsgRate(SyncFramesMerged, seconds))
                  .Append(" msgsSaved=").Append(NetPerfFormat.MsgRate(SyncFrameMsgsSaved, seconds))
                  .Append(" symDedup=").Append(NetPerfFormat.MsgRate(SymbolOverridesDeduped, seconds));
                double ticks = Math.Max(1, _oxyTicks);
                sb.Append(" | oxy: ticks=").Append(NetPerfFormat.MsgRate(_oxyTicks, seconds))
                  .Append(" p50=").Append(NetPerfFormat.Ms(OxyTick.Percentile(0.5)))
                  .Append(" p99=").Append(NetPerfFormat.Ms(OxyTick.Percentile(0.99)))
                  .Append(" max=").Append(NetPerfFormat.Ms(OxyTick.Max)).Append("ms")
                  .Append(" alloc=").Append(AllocatedBytes != null ? NetPerfFormat.ByteRate(_oxyAlloc, seconds) : "n/a")
                  .Append(" visit=").Append((_oxyVisited / ticks).ToString("0")).Append("/t sub=").Append((_oxySubscribed / ticks).ToString("0")).Append("/t");
            }
            else
            {
                sb.Append(" | rxq: backlogMax=").Append(_rxBacklogMax).Append(" capFrames=").Append(_rxCapFrames)
                  .Append(" perFrame=").Append(_rxFrames > 0 ? (_rxMsgs / (double)_rxFrames).ToString("0.0") : "0");
                sb.Append(" | anim: ").Append(NetPerfFormat.Rows<(int, AnimRxKind)>(AnimRx.Top(8, byBytes: false), seconds));
                sb.Append(" | storageFlipBackoffs=").Append(StorageFlipBackoffs);
            }
            sb.Append(" | frame: p50=").Append(NetPerfFormat.Ms(Frames.Percentile(0.5)))
              .Append(" p99=").Append(NetPerfFormat.Ms(Frames.Percentile(0.99)))
              .Append(" p999=").Append(NetPerfFormat.Ms(Frames.Percentile(0.999)))
              .Append(" max=").Append(NetPerfFormat.Ms(Frames.Max))
              .Append(" >100=").Append(_frames100).Append(" >250=").Append(_frames250).Append(" >1000=").Append(_frames1000)
              .Append(" gen2=").Append(GC.CollectionCount(2));
            if (_saves > 0 || CheckpointsSkipped > 0 || CheckpointsAdopted > 0)
                sb.Append(" | save: n=").Append(_saves).Append(" max=").Append(_saveMsMax.ToString("0")).Append("ms avg=")
                  .Append(_saves > 0 ? (_saveMsSum / _saves).ToString("0") : "0").Append("ms cpSkipped=").Append(CheckpointsSkipped)
                  .Append(" cpCopied=").Append(CheckpointsAdopted);

            LastLine = sb.ToString();
            DebugConsole.Log(LastLine);

            var report = new Dictionary<string, object>
            {
                ["windowSec"] = Math.Round(seconds, 1),
                ["role"] = host ? "host" : "client",
                ["peers"] = MultiplayerSession.RemotePlayerCount,
                ["txBytesPerSec"] = Math.Round(NetPerfFormat.PerSecond(txBytes, seconds), 1),
                ["txMsgsPerSec"] = Math.Round(NetPerfFormat.PerSecond(txMsgs, seconds), 1),
                ["txReliablePct"] = NetPerfFormat.Percent(txRel, txMsgs),
                ["rxBytesPerSec"] = Math.Round(NetPerfFormat.PerSecond(rxBytes, seconds), 1),
                ["rxMsgsPerSec"] = Math.Round(NetPerfFormat.PerSecond(rxMsgs, seconds), 1),
                ["perClientBytesPerSec"] = Math.Round(NetPerfFormat.PerSecond(txBytes / peers, seconds), 1),
                ["wireBytesPerSec"] = Math.Round(wireOut, 1),
                ["perClientMsgsPerSec"] = Math.Round(NetPerfFormat.PerSecond(txMsgs / peers, seconds), 1),
                ["types"] = Rows(typeRows, seconds),
                ["syncVarTop"] = KeyedRows(SyncVars.Top(12), seconds),
                ["animTop"] = KeyedRows(AnimSends.Top(12, byBytes: false), seconds),
                ["animRxTop"] = KeyedRows(AnimRx.Top(12, byBytes: false), seconds),
                ["notChangedResends"] = new Dictionary<string, object>
                {
                    ["statusTextOnlyPerSec"] = Math.Round(NetPerfFormat.PerSecond(StatusTextOnly, seconds), 2),
                    ["statusSigChangePerSec"] = Math.Round(NetPerfFormat.PerSecond(StatusSigChange, seconds), 2),
                    ["animSyncUnchangedPerSec"] = Math.Round(NetPerfFormat.PerSecond(AnimSyncUnchanged, seconds), 2),
                    ["dupStateHeartbeatPerSec"] = Math.Round(NetPerfFormat.PerSecond(DupStateHeartbeats, seconds), 2),
                    ["fullStateGroupsPerSec"] = Math.Round(NetPerfFormat.PerSecond(FullStateGroups, seconds), 2),
                    ["fullStateRepeatPerSec"] = Math.Round(NetPerfFormat.PerSecond(FullStateRepeats, seconds), 2),
                    ["fullStateSkippedPerSec"] = Math.Round(NetPerfFormat.PerSecond(FullStateSkipped, seconds), 2),
                },
                ["fullStatePacedBytesPerSec"] = Math.Round(NetPerfFormat.PerSecond(FullStatePacedBytes, seconds), 1),
                ["fullStateDeferredFrames"] = FullStateDeferredFrames,
                ["syncFramesMergedPerSec"] = Math.Round(NetPerfFormat.PerSecond(SyncFramesMerged, seconds), 1),
                ["syncFrameMsgsSavedPerSec"] = Math.Round(NetPerfFormat.PerSecond(SyncFrameMsgsSaved, seconds), 1),
                ["oxyTick"] = new Dictionary<string, object>
                {
                    ["ticksPerSec"] = Math.Round(NetPerfFormat.PerSecond(_oxyTicks, seconds), 1),
                    ["p50"] = Math.Round(OxyTick.Percentile(0.5), 3),
                    ["p99"] = Math.Round(OxyTick.Percentile(0.99), 3),
                    ["max"] = Math.Round(OxyTick.Max, 3),
                    ["allocBytesPerSec"] = AllocatedBytes != null ? Math.Round(NetPerfFormat.PerSecond(_oxyAlloc, seconds), 0) : -1,
                    ["visitedPerTick"] = _oxyTicks > 0 ? Math.Round(_oxyVisited / (double)_oxyTicks, 1) : 0,
                    ["subscribedVisitedPerTick"] = _oxyTicks > 0 ? Math.Round(_oxySubscribed / (double)_oxyTicks, 1) : 0,
                },
                ["frameMs"] = new Dictionary<string, object>
                {
                    ["p50"] = Math.Round(Frames.Percentile(0.5), 1),
                    ["p99"] = Math.Round(Frames.Percentile(0.99), 1),
                    ["p999"] = Math.Round(Frames.Percentile(0.999), 1),
                    ["max"] = Math.Round(Frames.Max, 1),
                    ["over100"] = _frames100,
                    ["over250"] = _frames250,
                    ["over1000"] = _frames1000,
                },
                ["gcGen2"] = GC.CollectionCount(2),
                ["saves"] = new Dictionary<string, object>
                {
                    ["count"] = _saves,
                    ["maxMs"] = Math.Round(_saveMsMax, 0),
                    ["checkpointsSkipped"] = CheckpointsSkipped,
                    ["checkpointsCopied"] = CheckpointsAdopted,
                    ["recent"] = new List<string>(SaveLog),
                },
                ["spikes"] = new List<string>(Spikes),
                ["rx"] = new Dictionary<string, object>
                {
                    ["backlogMax"] = _rxBacklogMax,
                    ["capFrames"] = _rxCapFrames,
                    ["msgsPerFrame"] = _rxFrames > 0 ? Math.Round(_rxMsgs / (double)_rxFrames, 1) : 0,
                },
                ["line"] = LastLine,
            };
            LastReport = report;
        }

        private static List<object> Rows(List<(string Name, long Msgs, long Bytes, long Rel)> rows, double seconds)
        {
            var list = new List<object>(rows.Count);
            foreach (var r in rows)
                list.Add(new Dictionary<string, object>
                {
                    ["type"] = r.Name,
                    ["msgsPerSec"] = Math.Round(NetPerfFormat.PerSecond(r.Msgs, seconds), 2),
                    ["bytesPerSec"] = Math.Round(NetPerfFormat.PerSecond(r.Bytes, seconds), 1),
                    ["reliablePct"] = NetPerfFormat.Percent(r.Rel, r.Msgs),
                });
            return list;
        }

        private static List<object> KeyedRows<TKey>(List<KeyedRates<TKey>.Row> rows, double seconds) where TKey : notnull
        {
            var list = new List<object>(rows.Count);
            foreach (var r in rows)
                list.Add(new Dictionary<string, object>
                {
                    ["name"] = r.Label,
                    ["msgsPerSec"] = Math.Round(NetPerfFormat.PerSecond(r.Msgs, seconds), 2),
                    ["bytesPerSec"] = Math.Round(NetPerfFormat.PerSecond(r.Bytes, seconds), 1),
                });
            return list;
        }

        // ---------------- size estimates ----------------

        /// <summary>Serialized size of a Variant (type byte + payload), matching Variant.Write.</summary>
        public static int VariantSize(in ONI_Together.Misc.Variant v)
        {
            switch (v.Type)
            {
                case ONI_Together.Misc.Variant.TypeCode.Float:
                case ONI_Together.Misc.Variant.TypeCode.Int:
                case ONI_Together.Misc.Variant.TypeCode.HashedString:
                case ONI_Together.Misc.Variant.TypeCode.KAnimHashedString:
                case ONI_Together.Misc.Variant.TypeCode.UInt:
                    return 5;
                case ONI_Together.Misc.Variant.TypeCode.Byte:
                case ONI_Together.Misc.Variant.TypeCode.Boolean:
                case ONI_Together.Misc.Variant.TypeCode.SByte:
                    return 2;
                case ONI_Together.Misc.Variant.TypeCode.Short:
                case ONI_Together.Misc.Variant.TypeCode.UShort:
                case ONI_Together.Misc.Variant.TypeCode.Char:
                    return 3;
                case ONI_Together.Misc.Variant.TypeCode.Long:
                case ONI_Together.Misc.Variant.TypeCode.ULong:
                case ONI_Together.Misc.Variant.TypeCode.Double:
                case ONI_Together.Misc.Variant.TypeCode.Vector2:
                    return 9;
                case ONI_Together.Misc.Variant.TypeCode.Vector3: return 13;
                case ONI_Together.Misc.Variant.TypeCode.Quaternion:
                case ONI_Together.Misc.Variant.TypeCode.Color:
                case ONI_Together.Misc.Variant.TypeCode.Decimal:
                    return 17;
                case ONI_Together.Misc.Variant.TypeCode.String: return 2 + (v.String?.Length ?? 0);
                case ONI_Together.Misc.Variant.TypeCode.ByteArray: return 5 + (v.ByteArray?.Length ?? 0);
                case ONI_Together.Misc.Variant.TypeCode.IntArray: return 5 + 4 * (v.IntArray?.Length ?? 0);
                case ONI_Together.Misc.Variant.TypeCode.FloatArray: return 5 + 4 * (v.FloatArray?.Length ?? 0);
                case ONI_Together.Misc.Variant.TypeCode.DoubleArray: return 5 + 8 * (v.DoubleArray?.Length ?? 0);
                case ONI_Together.Misc.Variant.TypeCode.VariantArray:
                    int n = 5;
                    var arr = v.VariantArray;
                    if (arr != null)
                        for (int i = 0; i < arr.Length; i++) n += VariantSize(in arr[i]);
                    return n;
                default: return 1;
            }
        }

        /// <summary>netstats JSON: the last full window.</summary>
        public static Dictionary<string, object> Describe() => LastReport;
    }
}
