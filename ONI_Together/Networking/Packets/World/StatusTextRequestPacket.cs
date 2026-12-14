using System.IO;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World
{
    /// <summary>
    /// perf/net M4 (G2): client -> host. The client met status item ids it cannot format itself (no such StatusItem
    /// on the client, or its data object is missing); from now on the host sends their formatted text in the
    /// StatusItemsSyncer blob. Sent once per id per session. New packet type: wire change.
    /// </summary>
    public class StatusTextRequestPacket : IPacket
    {
        private const int MaxIds = 64;
        public string[] ItemIds = System.Array.Empty<string>();

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();
            int n = System.Math.Min(ItemIds?.Length ?? 0, MaxIds);
            writer.Write((byte)n);
            for (int i = 0; i < n; i++)
                writer.Write(ItemIds[i] ?? string.Empty);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();
            int n = System.Math.Min((int)reader.ReadByte(), MaxIds);
            ItemIds = new string[n];
            for (int i = 0; i < n; i++)
                ItemIds[i] = reader.ReadString();
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();
            if (!MultiplayerSession.IsHost || ItemIds == null)
                return;
            StatusItemsSyncer.RequireText(ItemIds);
            DebugTools.DebugConsole.Log($"[StatusItems] client asked for text of {string.Join(",", ItemIds)} (now {StatusItemsSyncer.TextRequiredIds.Count} ids)");
        }
    }
}
