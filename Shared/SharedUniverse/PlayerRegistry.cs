using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Shared.SharedUniverse
{
    public enum BindOutcome
    {
        /// <summary>The key was malformed; nothing changed.</summary>
        Rejected,
        /// <summary>First time this key was seen.</summary>
        NewPlayer,
        /// <summary>Known key, was offline, now bound to a connection.</summary>
        Reconnected,
        /// <summary>Same key on the same connection (e.g. the second handshake after loading).</summary>
        Refreshed,
        /// <summary>Key was still bound to another connection; that stale binding was dropped.</summary>
        Moved,
    }

    public readonly struct BindResult
    {
        public BindResult(BindOutcome outcome, string? key, ulong? previousConnectionId, string? displacedKey)
        {
            Outcome = outcome;
            Key = key;
            PreviousConnectionId = previousConnectionId;
            DisplacedKey = displacedKey;
        }

        public BindOutcome Outcome { get; }
        public string? Key { get; }
        /// <summary>Set for <see cref="BindOutcome.Moved"/>: the connection the key was bound to before.</summary>
        public ulong? PreviousConnectionId { get; }
        /// <summary>Another key that held this connection id (LAN peer ids are recycled) and went offline.</summary>
        public string? DisplacedKey { get; }
        public bool Accepted => Outcome != BindOutcome.Rejected;
    }

    public sealed class PlayerInfo
    {
        public PlayerInfo(string key, string displayName, bool isOnline, ulong connectionId, int firstSeenOrder)
        {
            Key = key;
            DisplayName = displayName;
            IsOnline = isOnline;
            ConnectionId = connectionId;
            FirstSeenOrder = firstSeenOrder;
        }

        public string Key { get; }
        public string DisplayName { get; }
        public bool IsOnline { get; }
        /// <summary>Meaningful only while <see cref="IsOnline"/>.</summary>
        public ulong ConnectionId { get; }
        public int FirstSeenOrder { get; }
    }

    /// <summary>
    /// Host-side registry: persistent player key &lt;-&gt; current connection id &lt;-&gt; display name (pure).
    /// Remembered players (from the save) stay listed while offline, so names and home worlds survive
    /// reconnects that change the transport id.
    /// </summary>
    public sealed class PlayerRegistry
    {
        public const int MaxDisplayNameLength = 48;
        public const string DefaultDisplayName = "Player";

        private sealed class Entry
        {
            public Entry(string key, string name, int order)
            {
                Key = key;
                Name = name;
                Order = order;
            }

            public string Key { get; }
            public string Name { get; set; }
            public int Order { get; }
            public bool Online { get; set; }
            public ulong Connection { get; set; }
        }

        private readonly Dictionary<string, Entry> _byKey = new Dictionary<string, Entry>(StringComparer.Ordinal);
        private readonly Dictionary<ulong, Entry> _byConnection = new Dictionary<ulong, Entry>();
        private int _nextOrder;

        public int Count => _byKey.Count;
        public int OnlineCount => _byConnection.Count;

        /// <summary>Binds a handshake: the key is now reachable at <paramref name="connectionId"/>.</summary>
        public BindResult Bind(string? rawKey, ulong connectionId, string? displayName)
        {
            if (!PlayerKey.TryNormalize(rawKey, out string? key))
                return new BindResult(BindOutcome.Rejected, null, null, null);

            string? displaced = null;
            if (_byConnection.TryGetValue(connectionId, out Entry? holder) && holder.Key != key)
            {
                holder.Online = false;
                _byConnection.Remove(connectionId);
                displaced = holder.Key;
            }

            BindOutcome outcome;
            ulong? previous = null;
            if (!_byKey.TryGetValue(key, out Entry? entry))
            {
                entry = new Entry(key, SanitizeName(displayName, null), _nextOrder++);
                _byKey[key] = entry;
                outcome = BindOutcome.NewPlayer;
            }
            else
            {
                entry.Name = SanitizeName(displayName, entry.Name);
                if (!entry.Online)
                {
                    outcome = BindOutcome.Reconnected;
                }
                else if (entry.Connection == connectionId)
                {
                    outcome = BindOutcome.Refreshed;
                }
                else
                {
                    previous = entry.Connection;
                    _byConnection.Remove(entry.Connection);
                    outcome = BindOutcome.Moved;
                }
            }

            entry.Online = true;
            entry.Connection = connectionId;
            _byConnection[connectionId] = entry;
            return new BindResult(outcome, key, previous, displaced);
        }

        /// <summary>The connection closed; its player (if any) stays remembered but goes offline.</summary>
        public bool Unbind(ulong connectionId, [NotNullWhen(true)] out string? key)
        {
            key = null;
            if (!_byConnection.TryGetValue(connectionId, out Entry? entry))
                return false;

            _byConnection.Remove(connectionId);
            entry.Online = false;
            key = entry.Key;
            return true;
        }

        /// <summary>Session ended: everyone goes offline, nobody is forgotten.</summary>
        public void UnbindAll()
        {
            foreach (var entry in _byConnection.Values)
                entry.Online = false;
            _byConnection.Clear();
        }

        /// <summary>Adds or renames an offline record (save import). Returns false for a malformed key.</summary>
        public bool Remember(string? rawKey, string? displayName)
        {
            if (!PlayerKey.TryNormalize(rawKey, out string? key))
                return false;

            if (_byKey.TryGetValue(key, out Entry? entry))
                entry.Name = SanitizeName(displayName, entry.Name);
            else
                _byKey[key] = new Entry(key, SanitizeName(displayName, null), _nextOrder++);
            return true;
        }

        /// <summary>Removes an offline player. Online players cannot be forgotten.</summary>
        public bool Forget(string? rawKey)
        {
            if (!PlayerKey.TryNormalize(rawKey, out string? key) || !_byKey.TryGetValue(key, out Entry? entry) || entry.Online)
                return false;
            return _byKey.Remove(key);
        }

        public void Clear()
        {
            _byKey.Clear();
            _byConnection.Clear();
            _nextOrder = 0;
        }

        public bool TryGetKey(ulong connectionId, [NotNullWhen(true)] out string? key)
        {
            key = _byConnection.TryGetValue(connectionId, out Entry? entry) ? entry.Key : null;
            return key != null;
        }

        public bool TryGetConnection(string? rawKey, out ulong connectionId)
        {
            connectionId = 0;
            if (!PlayerKey.TryNormalize(rawKey, out string? key) || !_byKey.TryGetValue(key, out Entry? entry) || !entry.Online)
                return false;
            connectionId = entry.Connection;
            return true;
        }

        public bool TryGetPlayer(string? rawKey, [NotNullWhen(true)] out PlayerInfo? player)
        {
            player = null;
            if (!PlayerKey.TryNormalize(rawKey, out string? key) || !_byKey.TryGetValue(key, out Entry? entry))
                return false;
            player = ToInfo(entry);
            return true;
        }

        public bool IsKnown(string? rawKey) => PlayerKey.TryNormalize(rawKey, out string? key) && _byKey.ContainsKey(key);

        /// <summary>All known players in first-seen order.</summary>
        public List<PlayerInfo> Snapshot()
        {
            var list = new List<PlayerInfo>(_byKey.Count);
            foreach (var entry in _byKey.Values)
                list.Add(ToInfo(entry));
            list.Sort((a, b) => a.FirstSeenOrder.CompareTo(b.FirstSeenOrder));
            return list;
        }

        /// <summary>Trims, drops control characters, caps the length; falls back to the previous or default name.</summary>
        public static string SanitizeName(string? name, string? fallback)
        {
            if (name != null)
            {
                var sb = new StringBuilder(Math.Min(name.Length, MaxDisplayNameLength));
                foreach (char c in name)
                {
                    if (char.IsControl(c))
                        continue;
                    sb.Append(c);
                }

                string cleaned = sb.ToString().Trim();
                if (cleaned.Length > MaxDisplayNameLength)
                {
                    int cut = char.IsHighSurrogate(cleaned[MaxDisplayNameLength - 1]) ? MaxDisplayNameLength - 1 : MaxDisplayNameLength;
                    cleaned = cleaned.Substring(0, cut).TrimEnd();
                }
                if (cleaned.Length > 0)
                    return cleaned;
            }

            return string.IsNullOrWhiteSpace(fallback) ? DefaultDisplayName : fallback!;
        }

        private static PlayerInfo ToInfo(Entry entry) => new PlayerInfo(entry.Key, entry.Name, entry.Online, entry.Connection, entry.Order);
    }
}
