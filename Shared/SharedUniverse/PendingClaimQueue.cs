using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Host-side holding area for claim requests that arrive while another player is joining (pure).
    /// A claim prints duplicants; a client still loading the save would miss those spawn packets, so the host
    /// answers only when everyone is in the game. One request per player key (the newest wins), FIFO, bounded.
    /// </summary>
    public sealed class PendingClaimQueue<T> where T : class
    {
        private sealed class Entry
        {
            public Entry(string key, T request, double enqueuedAt)
            {
                Key = key;
                Request = request;
                EnqueuedAt = enqueuedAt;
            }

            public string Key { get; }
            public T Request { get; }
            public double EnqueuedAt { get; }
        }

        private readonly List<Entry> _entries = new List<Entry>();

        public PendingClaimQueue(int capacity)
        {
            if (capacity <= 0)
                throw new ArgumentOutOfRangeException(nameof(capacity), "capacity must be positive");
            Capacity = capacity;
        }

        public int Capacity { get; }
        public int Count => _entries.Count;

        /// <summary>
        /// Queues the request; a pending one of the same player is replaced (returned in <paramref name="replaced"/>)
        /// and the newcomer goes to the back. False (nothing queued) when full or the key is empty.
        /// </summary>
        public bool Enqueue(string key, T request, double now, out T? replaced)
        {
            replaced = null;
            if (string.IsNullOrEmpty(key) || request == null)
                return false;

            int existing = _entries.FindIndex(e => e.Key == key);
            if (existing >= 0)
            {
                replaced = _entries[existing].Request;
                _entries.RemoveAt(existing);
            }
            else if (_entries.Count >= Capacity)
            {
                return false;
            }
            _entries.Add(new Entry(key, request, now));
            return true;
        }

        public bool TryDequeue([NotNullWhen(true)] out string? key, [NotNullWhen(true)] out T? request)
        {
            if (_entries.Count == 0)
            {
                key = null;
                request = null;
                return false;
            }
            var entry = _entries[0];
            _entries.RemoveAt(0);
            key = entry.Key;
            request = entry.Request;
            return true;
        }

        /// <summary>Removes and returns requests older than <paramref name="maxAgeSeconds"/> (the host answers them as expired).</summary>
        public List<T> TakeExpired(double now, double maxAgeSeconds)
        {
            var expired = new List<T>();
            for (int i = _entries.Count - 1; i >= 0; i--)
            {
                if (now - _entries[i].EnqueuedAt > maxAgeSeconds)
                {
                    expired.Insert(0, _entries[i].Request);
                    _entries.RemoveAt(i);
                }
            }
            return expired;
        }

        /// <summary>Drops requests matching <paramref name="match"/> (e.g. from a connection that closed).</summary>
        public int RemoveAll(Predicate<T> match)
        {
            return _entries.RemoveAll(e => match(e.Request));
        }

        public bool Contains(string key) => _entries.Exists(e => e.Key == key);

        public void Clear() => _entries.Clear();
    }
}
