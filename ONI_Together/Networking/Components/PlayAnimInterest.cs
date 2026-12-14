using System.Collections.Generic;
using ONI_Together.Patches.KleiPatches;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
    /// <summary>
    /// perf/net M3 (B-F5): which duplicants and critters each client can see, for the reliable PlayAnim stream.
    /// PlayAnim used to go to every client on the entity's world (224 pkt/s per client); now it goes to clients
    /// that have the entity within their viewport plus <see cref="MarginCells"/>. When an entity comes within that
    /// area the client gets its current anim once (PlayAnim snapshot with elapsed time and effective speed), before
    /// it scrolls on screen, so what is visible is never late. Clients whose viewport is not known yet get
    /// everything as before. Swept from AnimSyncCoordinator's 50 ms tick, two shards (each entity every ~100 ms).
    /// </summary>
    internal static class PlayAnimInterest
    {
        public static bool Enabled = true;
        public const int MarginCells = 16;
        private const int Shards = 2;

        private static readonly Dictionary<ulong, HashSet<int>> InView = new Dictionary<ulong, HashSet<int>>();
        private static readonly Dictionary<int, double> LastPlayAnimSent = new Dictionary<int, double>();
        private static readonly HashSet<int> SeenThisCycle = new HashSet<int>();
        private static readonly List<int> PruneScratch = new List<int>();
        private static readonly List<(ulong Player, RectInt Rect)> Viewports = new List<(ulong, RectInt)>();
        private static int _shard;

        public static void ClearAll()
        {
            InView.Clear();
            LastPlayAnimSent.Clear();
            SeenThisCycle.Clear();
            _shard = 0;
        }

        public static void ForgetPlayer(ulong playerId) => InView.Remove(playerId);

        /// <summary>World switch: the player's view starts over (the sweep sends what comes into view).</summary>
        public static void ResetPlayer(ulong playerId)
        {
            if (InView.TryGetValue(playerId, out var set))
                set.Clear();
        }

        public static void NotePlayAnimSent(int netId) => LastPlayAnimSent[netId] = MonotonicClock.Seconds;

        /// <summary>AnimSync stays quiet for critters whose PlayAnim stream spoke within <paramref name="seconds"/>.</summary>
        public static bool PlayAnimSentWithin(int netId, double seconds) =>
            LastPlayAnimSent.TryGetValue(netId, out double t) && MonotonicClock.Seconds - t < seconds;

        public static bool ShouldSend(ulong playerId, int netId)
        {
            if (!Enabled)
                return true;
            var ws = WorldStateSyncer.Instance;
            if (ws == null || !ws.ClientViewports.ContainsKey(playerId))
                return true;
            return InView.TryGetValue(playerId, out var set) && set.Contains(netId);
        }

        /// <summary>Host, AnimSyncCoordinator.RunTick.</summary>
        public static void Tick()
        {
            if (!Enabled || !MultiplayerSession.IsHost)
                return;
            var ws = WorldStateSyncer.Instance;
            if (ws == null)
                return;
            ws.GetActiveClientViewports(Viewports);
            if (Viewports.Count == 0)
                return;

            int index = 0;
            var minions = global::Components.LiveMinionIdentities?.Items;
            if (minions != null)
                for (int i = 0; i < minions.Count; i++, index++)
                    if (index % Shards == _shard && minions[i] != null)
                        Visit(minions[i].gameObject);
            var brains = global::Components.Brains?.Items;
            if (brains != null)
                for (int i = 0; i < brains.Count; i++, index++)
                    if (index % Shards == _shard && brains[i] is CreatureBrain && brains[i] != null)
                        Visit(brains[i].gameObject);

            _shard = (_shard + 1) % Shards;
            if (_shard == 0)
                PruneUnseen();
        }

        private static void Visit(GameObject go)
        {
            if (go == null)
                return;
            var identity = go.GetExistingNetIdentity();
            if (identity == null || identity.NetId == 0)
                return;
            int netId = identity.NetId;
            SeenThisCycle.Add(netId);
            int cell = Grid.PosToCell(go);
            bool valid = Grid.IsValidCell(cell);
            int x = 0, y = 0;
            if (valid)
                Grid.CellToXY(cell, out x, out y);

            for (int i = 0; i < Viewports.Count; i++)
            {
                var (player, rect) = Viewports[i];
                if (!InView.TryGetValue(player, out var set))
                    InView[player] = set = new HashSet<int>();
                bool inView = valid
                    && x >= rect.xMin - MarginCells && x < rect.xMax + MarginCells
                    && y >= rect.yMin - MarginCells && y < rect.yMax + MarginCells;
                if (inView)
                {
                    // Only a ready client is marked: one still loading gets the snapshot once it is ready.
                    if (!set.Contains(netId) && IsReady(player))
                    {
                        set.Add(netId);
                        KAnimControllerBase_Patches.SendCurrentAnimSnapshot(player, go);
                    }
                }
                else
                {
                    set.Remove(netId);
                }
            }
        }

        private static bool IsReady(ulong playerId)
        {
            return MultiplayerSession.ConnectedPlayers.TryGetValue(playerId, out var player)
                && player != null && player.ProtocolVerified && player.Connection != null
                && player.readyState == ONI_Together.Networking.States.ClientReadyState.Ready;
        }

        private static void PruneUnseen()
        {
            foreach (var set in InView.Values)
            {
                PruneScratch.Clear();
                foreach (int id in set)
                    if (!SeenThisCycle.Contains(id))
                        PruneScratch.Add(id);
                for (int i = 0; i < PruneScratch.Count; i++)
                    set.Remove(PruneScratch[i]);
            }
            PruneScratch.Clear();
            foreach (var kv in LastPlayAnimSent)
                if (!SeenThisCycle.Contains(kv.Key))
                    PruneScratch.Add(kv.Key);
            // Doors are not swept; keep their stamps (bounded by the number of doors).
            if (LastPlayAnimSent.Count > 8192)
                for (int i = 0; i < PruneScratch.Count; i++)
                    LastPlayAnimSent.Remove(PruneScratch[i]);
            PruneScratch.Clear();
            SeenThisCycle.Clear();
        }
    }
}
