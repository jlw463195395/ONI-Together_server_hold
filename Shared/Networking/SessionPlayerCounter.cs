using System.Collections.Generic;

namespace Shared.Networking
{
    /// <summary>
    /// Pure helper for Ghost-Host (CLIENT_ID = 1) exclusion and session player counts,
    /// keeping listen-server and dedicated-server counts consistent and unit-testable.
    /// </summary>
    public static class SessionPlayerCounter
    {
        public static int CountRemotePlayers(IEnumerable<ulong>? connectedPlayerIds, ulong hostUserId)
        {
            if (connectedPlayerIds == null)
                return 0;
            int count = 0;
            foreach (ulong id in connectedPlayerIds)
            {
                if (id != hostUserId)
                    count++;
            }
            return count;
        }

        public static bool HasRemotePlayers(IEnumerable<ulong>? connectedPlayerIds, ulong hostUserId)
        {
            if (connectedPlayerIds == null)
                return false;
            foreach (ulong id in connectedPlayerIds)
            {
                if (id != hostUserId)
                    return true;
            }
            return false;
        }

        public static int VisiblePlayerCount(int connectedCount, int remotePlayerCount, bool isHost, bool isDedicatedServer)
        {
            if (!isHost)
                return connectedCount + 1;
            return isDedicatedServer ? remotePlayerCount : connectedCount;
        }
    }
}
