using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;

namespace ONI_Together.Networking.Transport
{
    public abstract class TransportServer
    {
        public System.Action OnError;

        /// <summary>The host's own player id, when the transport can provide one.</summary>
        public virtual ulong LocalPlayerId => 0UL;

        /// <summary>All connected player ids, including the host when applicable.</summary>
        public virtual IReadOnlyList<ulong> GetConnectedPlayerIds() => System.Array.Empty<ulong>();

        public virtual void MarkClientLoading(ulong clientId) => MarkClientLoading(clientId, null);

        public virtual bool ConsumeReconnectFromLoad(ulong clientId) => ConsumeReconnectFromLoad(clientId, null);

        // Tracks clients that intentionally disconnected to load a received save file
        // (needed for transports like LiteNetLib / custom transports that remove the player on disconnect).
        public virtual void MarkClientLoading(ulong clientId, string playerName) { }
        public virtual bool ConsumeReconnectFromLoad(ulong clientId, string playerName) => false;
        public virtual bool HasPendingLoadingClients() => false;
        public virtual List<string> GetPendingLoadingClientNames() => new List<string>();

        public abstract void Prepare();

        public abstract void Start();

        public abstract void Stop();

        public abstract void CloseConnections();

        public abstract void Update();

        public abstract void OnMessageRecieved();

        public abstract void KickClient(ulong clientId);

        // Bandwidth tracking (bytes/sec, packets/sec)
        public virtual float IncomingBandwidth => 0f;
        public virtual float OutgoingBandwidth => 0f;
        public virtual int IncomingPps => 0;
        public virtual int OutgoingPps => 0;

        /// <summary>Live per-peer RTT (ms) and reliable send-queue depth for adaptive bandwidth governing.</summary>
        public virtual bool TryGetPeerMetrics(ulong clientId, out int rttMs, out int reliableQueueDepth)
        {
            rttMs = 0;
            reliableQueueDepth = 0;
            return false;
        }

        /// <summary>Protocol 39: reliable-ordered send-queue depth of one channel (LiteNetLib lanes 0-3); false when unknown.</summary>
        public virtual bool TryGetChannelQueueDepth(ulong clientId, byte channel, out int depth)
        {
            depth = 0;
            return false;
        }
    }
}
