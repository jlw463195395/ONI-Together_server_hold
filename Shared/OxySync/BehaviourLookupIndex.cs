using System;
using System.Collections.Generic;

namespace Shared.OxySync
{
    /// <summary>
    /// Tracks active OxySync behaviours keyed by <c>(NetId, BehaviourId)</c>.
    /// Never indexes or resolves collisions under <c>NetId == 0</c> so behaviours that spawn
    /// before their <c>NetworkIdentity</c> receives a NetId cannot bump each other's
    /// <c>BehaviourId</c>, and cleanly re-keys entries whenever a NetId is assigned or overridden.
    /// </summary>
    public sealed class BehaviourLookupIndex<T> where T : class
    {
        private readonly Dictionary<(int NetId, int BehaviourId), T> _byKey = new();
        private readonly Dictionary<T, (int NetId, int BehaviourId)> _keyByItem = new();

        public int Count => _byKey.Count;

        public bool TryGet(int netId, int behaviourId, out T? item)
        {
            if (netId == 0)
            {
                item = null;
                return false;
            }

            return _byKey.TryGetValue((netId, behaviourId), out item);
        }

        public bool IsIndexedAt(T item, int netId)
        {
            if (item == null || netId == 0)
                return false;

            return _keyByItem.TryGetValue(item, out var key) && key.NetId == netId;
        }

        /// <summary>
        /// Indexes <paramref name="item"/> under <paramref name="netId"/> starting from
        /// <paramref name="baseBehaviourId"/> and returns its resolved BehaviourId.
        /// When <paramref name="netId"/> is 0, any previous index entry is removed and
        /// <paramref name="baseBehaviourId"/> is returned untouched without inserting into the table.
        /// </summary>
        public int Index(T item, int netId, int baseBehaviourId, Func<T, bool> isDead)
        {
            if (item == null)
                throw new ArgumentNullException(nameof(item));

            Remove(item);

            if (netId == 0)
                return baseBehaviourId;

            int id = baseBehaviourId;
            while (_byKey.TryGetValue((netId, id), out var existing))
            {
                if (existing == null || ReferenceEquals(existing, item) || (isDead != null && isDead(existing)))
                {
                    _byKey.Remove((netId, id));
                    if (existing != null)
                        _keyByItem.Remove(existing);
                    break;
                }
                id++;
            }

            var key = (netId, id);
            _byKey[key] = item;
            _keyByItem[item] = key;
            return id;
        }

        public bool Remove(T item)
        {
            if (item == null)
                return false;

            if (!_keyByItem.TryGetValue(item, out var key))
                return false;

            _keyByItem.Remove(item);
            if (_byKey.TryGetValue(key, out var current) && ReferenceEquals(current, item))
                _byKey.Remove(key);
            return true;
        }

        public void Clear()
        {
            _byKey.Clear();
            _keyByItem.Clear();
        }
    }
}
