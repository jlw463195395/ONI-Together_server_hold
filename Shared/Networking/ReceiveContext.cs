#nullable enable
using Shared.Sync;

namespace Shared.Networking
{
    /// <summary>
    /// Tracks the peer and channel of the incoming packet currently being dispatched on the main thread.
    /// Transports MUST always pair <see cref="Set(ulong, TrafficChannel)"/> with <see cref="Clear"/> in a
    /// <c>finally</c> block so synchronous host-side calls never inherit a stale remote client peer id.
    /// </summary>
    public static class ReceiveContext
    {
        private static ulong _rxPeer;
        private static TrafficChannel _rxChannel = TrafficChannel.Unknown;

        public static ulong CurrentRxPeer => _rxPeer;
        public static TrafficChannel CurrentRxChannel => _rxChannel;

        public static void Set(ulong peer, bool reliable)
        {
            _rxPeer = peer;
            _rxChannel = reliable ? TrafficChannel.Reliable : TrafficChannel.Unreliable;
        }

        public static void Set(ulong peer, TrafficChannel channel = TrafficChannel.Unknown)
        {
            _rxPeer = peer;
            _rxChannel = channel;
        }

        public static void Clear()
        {
            _rxPeer = 0;
            _rxChannel = TrafficChannel.Unknown;
        }

        /// <summary>
        /// Resolves the authoritative sender peer id: when a remote packet is being dispatched
        /// (<see cref="CurrentRxPeer"/> != 0), always uses the transport-authenticated peer;
        /// otherwise, on the host, attributes synchronous local calls unambiguously to <paramref name="hostUserId"/>.
        /// </summary>
        public static ulong ResolveAuthoritativePeer(ulong fallbackPeerId, ulong hostUserId, bool isHost)
        {
            if (_rxPeer != 0)
                return _rxPeer;
            if (isHost && hostUserId != 0)
                return hostUserId;
            return fallbackPeerId;
        }

        /// <summary>
        /// True only when currently dispatching a packet received from a remote client peer
        /// (never true for local host synchronous calls where <see cref="CurrentRxPeer"/> == 0).
        /// </summary>
        public static bool IsRemoteClientDispatch(ulong hostUserId)
        {
            return _rxPeer != 0 && _rxPeer != hostUserId;
        }
    }
}
