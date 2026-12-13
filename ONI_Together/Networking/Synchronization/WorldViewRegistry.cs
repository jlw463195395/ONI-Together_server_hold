using System.Collections.Generic;
using ONI_Together.Misc;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync;
using ONI_Together.Networking.Packets.World;
using Shared.Time;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
    /// <summary>
    /// Which world each player is looking at (ClusterManager.activeWorldId), for the M5 interest tiers.
    /// Client: reports its active world to the host on change and every <see cref="ResendSeconds"/> (ClientViewPacket).
    /// Host: keeps the reports; a player that has not reported yet is taken to view the world under the centre
    /// of its viewport (PlayerCursorPacket), and -1 (unknown: full rate everywhere, the old behaviour) without one.
    /// </summary>
    internal static class WorldViewRegistry
    {
        public const double ResendSeconds = 2.0;

        private static readonly Dictionary<ulong, int> Reported = new Dictionary<ulong, int>();
        private static int _lastSentWorld = int.MinValue;
        private static double _lastSentAt;

        public static int ReportedCount => Reported.Count;

        /// <summary>Host: a ClientViewPacket arrived.</summary>
        public static void SetActiveWorld(ulong playerId, int world)
        {
            bool changed = !Reported.TryGetValue(playerId, out int old) || old != world;
            Reported[playerId] = world;
            if (changed)
            {
                DupeWorldInterest.OnViewerWorldChanged(playerId, world);
                ONI_Together.Patches.KleiPatches.KAnimControllerBase_Patches.SendCurrentWorldAnimsToPlayer(playerId, world);
            }
        }

        public static bool IsReported(ulong playerId) => Reported.ContainsKey(playerId);

        /// <summary>HOST: true when any connected remote client is currently viewing <paramref name="worldId"/> (or has unknown view).</summary>
        public static bool IsWorldViewedByAnyClient(int worldId)
        {
            if (worldId < 0)
                return true;
            ulong hostId = MultiplayerSession.HostUserID;
            foreach (var kv in MultiplayerSession.ConnectedPlayers)
            {
                if (kv.Key == hostId || kv.Value?.Connection == null)
                    continue;
                int active = GetActiveWorld(kv.Key);
                if (active < 0 || active == worldId)
                    return true;
            }
            return false;
        }

        public static int GetActiveWorld(ulong playerId)
        {
            if (Reported.TryGetValue(playerId, out int world))
                return world;
            var syncer = WorldStateSyncer.Instance;
            if (syncer != null && syncer.ClientViewports.TryGetValue(playerId, out var rect) && rect.width > 0 && rect.height > 0)
            {
                int cell = Grid.XYToCell(rect.x + rect.width / 2, rect.y + rect.height / 2);
                if (Grid.IsValidCell(cell) && Grid.WorldIdx != null)
                {
                    int idx = Grid.WorldIdx[cell];
                    if (idx != byte.MaxValue) return idx;
                }
            }
            return -1;
        }

        /// <summary>Host: the player left (MultiplayerSession.RemoveConnectedPlayer). LAN ids are reused.</summary>
        public static void Forget(ulong playerId) => Reported.Remove(playerId);

        public static void ResetOnLevelLoad()
        {
            Reported.Clear();
            _lastSentWorld = int.MinValue;
            _lastSentAt = 0.0;
        }

        /// <summary>Client, every frame in a session (WorldStateSyncer.Update).</summary>
        public static void ClientTick()
        {
            if (MultiplayerSession.IsHost || !Utils.IsInGame())
                return;
            var clusters = ClusterManager.Instance;
            if (clusters == null)
                return;
            int world = clusters.activeWorldId;
            double now = MonotonicClock.Seconds;
            if (world == _lastSentWorld && now - _lastSentAt < ResendSeconds)
                return;
            _lastSentWorld = world;
            _lastSentAt = now;
            PacketSender.SendToHost(new ClientViewPacket
            {
                PlayerId = MultiplayerSession.LocalUserID,
                ActiveWorldId = world,
            }, PacketSendMode.Reliable);
        }

        public static Dictionary<string, object> Describe()
        {
            var views = new Dictionary<string, object>();
            foreach (var player in MultiplayerSession.ConnectedPlayers.Values)
            {
                if (player.PlayerId == MultiplayerSession.HostUserID) continue;
                views[player.PlayerId.ToString()] = new Dictionary<string, object>
                {
                    ["world"] = GetActiveWorld(player.PlayerId),
                    ["reported"] = IsReported(player.PlayerId),
                };
            }
            return views;
        }
    }
}
