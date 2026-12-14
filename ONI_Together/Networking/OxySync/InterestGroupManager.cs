using System.Collections.Generic;
using ONI_Together.Networking.OxySync.Packets;
using Steamworks;

namespace ONI_Together.Networking.OxySync
{
    public static class InterestGroupManager
    {
        private static readonly Dictionary<ulong, HashSet<int>> _playerGroups = new();
        private static readonly Dictionary<int, HashSet<ulong>> _groupMembers = new();
        private static readonly HashSet<ulong> EmptyMembers = new();

        public static void AddPlayerToGroup(ulong playerId, int groupId)
        {
            if (!_playerGroups.TryGetValue(playerId, out var groups))
            {
                groups = new HashSet<int>();
                _playerGroups[playerId] = groups;
            }
            if (groups.Add(groupId))
            {
                if (!_groupMembers.TryGetValue(groupId, out var members))
                {
                    members = new HashSet<ulong>();
                    _groupMembers[groupId] = members;
                }
                members.Add(playerId);
            }
        }

        public static void RemovePlayerFromGroup(ulong playerId, int groupId)
        {
            if (_playerGroups.TryGetValue(playerId, out var groups))
            {
                if (groups.Remove(groupId) && _groupMembers.TryGetValue(groupId, out var members))
                {
                    members.Remove(playerId);
                    if (members.Count == 0)
                        _groupMembers.Remove(groupId);
                }
                if (groups.Count == 0)
                    _playerGroups.Remove(playerId);
            }
        }

        public static void ClearPlayer(ulong playerId)
        {
            ONI_Together.Networking.OxySync.Components.OxySyncManager.ForgetPlayerInterest(playerId); // perf/net M2
            if (_playerGroups.TryGetValue(playerId, out var groups))
            {
                foreach (int groupId in groups)
                {
                    if (_groupMembers.TryGetValue(groupId, out var members))
                    {
                        members.Remove(playerId);
                        if (members.Count == 0)
                            _groupMembers.Remove(groupId);
                    }
                }
                _playerGroups.Remove(playerId);
            }
        }

        public static void Clear()
        {
            ONI_Together.Networking.OxySync.Components.OxySyncManager.ClearAllInterest(); // perf/net M2
            _playerGroups.Clear();
            _groupMembers.Clear();
        }

        /// <summary>O(1) allocation-free subscriber check for per-tick host sync loops.</summary>
        public static bool HasPlayersInGroup(int groupId)
        {
            if (groupId == -1)
                return MultiplayerSession.HasRemotePlayers;

            return _groupMembers.TryGetValue(groupId, out var members) && members.Count > 0;
        }

        public static bool IsPlayerInGroup(ulong playerId, int groupId)
        {
            if (groupId == -1) return true;
            return _playerGroups.TryGetValue(playerId, out var groups) && groups.Contains(groupId);
        }

        /// <summary>Zero-allocation direct view of group member ids (do not mutate).</summary>
        public static HashSet<ulong> GetGroupMembersDirect(int groupId)
        {
            return _groupMembers.TryGetValue(groupId, out var members) ? members : EmptyMembers;
        }

        public static IEnumerable<ulong> GetGroupMemberIds(int groupId)
        {
            if (groupId == -1)
                return MultiplayerSession.ConnectedPlayers.Keys;

            return _groupMembers.TryGetValue(groupId, out var members) ? members : EmptyMembers;
        }

        public static List<ulong> GetPlayersInGroup(int groupId)
        {
            var result = new List<ulong>();
            if (groupId == -1)
            {
                result.AddRange(MultiplayerSession.ConnectedPlayers.Keys);
                return result;
            }

            foreach (var kvp in _playerGroups)
            {
                if (kvp.Value.Contains(groupId))
                    result.Add(kvp.Key);
            }
            return result;
        }

        public static List<int> GetGroupsPlayerIsIn(ulong playerId)
        {
            if (_playerGroups.TryGetValue(playerId, out var groups))
                return new List<int>(groups);
            return new List<int>();
        }

        public static void SubscribeToGroup(int groupId)
        {
            AddPlayerToGroup(MultiplayerSession.LocalUserID, groupId);
            if (MultiplayerSession.InActiveSession && !MultiplayerSession.IsHost)
            {
                PacketSender.SendToHost(new InterestGroupSubscribePacket
                {
                    SenderId = MultiplayerSession.LocalUserID,
                    GroupId = groupId,
                    Subscribe = true,
                });
            }
        }

        public static void UnsubscribeFromGroup(int groupId)
        {
            RemovePlayerFromGroup(MultiplayerSession.LocalUserID, groupId);
            if (MultiplayerSession.InActiveSession && !MultiplayerSession.IsHost)
            {
                PacketSender.SendToHost(new InterestGroupSubscribePacket
                {
                    SenderId = MultiplayerSession.LocalUserID,
                    GroupId = groupId,
                    Subscribe = false,
                });
            }
        }
    }
}
