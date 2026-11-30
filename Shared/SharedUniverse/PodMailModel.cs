using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace Shared.SharedUniverse
{
    /// <summary>
    /// Shipments in transit (pure; the host owns it, the save component copies it in and out). Ids grow and are never
    /// reused within a save; a shipment's items are KPrefabID instance ids, which the game saves with the objects.
    /// </summary>
    public sealed class PodMailModel
    {
        public const int MaxShipments = 512;
        public const int MaxItemsPerShipment = 4096;

        private readonly List<MailShipment> _shipments = new List<MailShipment>();

        public int NextId { get; private set; } = 1;
        public IReadOnlyList<MailShipment> Shipments => _shipments;
        public int Count => _shipments.Count;

        public MailShipment Add(int fromWorld, int toWorld, float now, float transitSeconds, IEnumerable<int> itemIds)
        {
            var shipment = new MailShipment
            {
                Id = NextId++,
                FromWorld = fromWorld,
                ToWorld = toWorld,
                DispatchedAt = now,
                ArriveAt = PodMailRules.ArrivalTime(now, transitSeconds),
            };
            foreach (int id in itemIds ?? Enumerable.Empty<int>())
                if (!shipment.ItemIds.Contains(id))
                    shipment.ItemIds.Add(id);
            _shipments.Add(shipment);
            return shipment;
        }

        public MailShipment? Find(int id) => _shipments.FirstOrDefault(s => s.Id == id);

        public bool Remove(int id) => _shipments.RemoveAll(s => s.Id == id) > 0;

        public IEnumerable<MailShipment> From(int world) => _shipments.Where(s => s.FromWorld == world);

        public IEnumerable<MailShipment> To(int world) => _shipments.Where(s => s.ToWorld == world);

        /// <summary>Shipments due at <paramref name="now"/>, earliest first (ties by id).</summary>
        public List<MailShipment> Due(float now) =>
            _shipments.Where(s => PodMailRules.HasArrived(s.ArriveAt, now)).OrderBy(s => s.ArriveAt).ThenBy(s => s.Id).ToList();

        /// <summary>
        /// Test hook: brings shipments <paramref name="seconds"/> closer (never before <paramref name="now"/>); seconds &lt;= 0
        /// or infinite = due now. <paramref name="id"/> null = every shipment. Returns how many changed.
        /// </summary>
        public int FastForward(int? id, float seconds, float now)
        {
            int changed = 0;
            foreach (var s in _shipments)
            {
                if (id.HasValue && s.Id != id.Value)
                    continue;
                float target = seconds <= 0f || float.IsInfinity(seconds) || float.IsNaN(seconds) ? now : Math.Max(now, s.ArriveAt - seconds);
                if (target < s.ArriveAt)
                {
                    s.ArriveAt = target;
                    changed++;
                }
            }
            return changed;
        }

        public MailSaveData Capture()
        {
            var data = new MailSaveData { Version = MailSaveData.CurrentVersion, NextId = NextId };
            foreach (var s in _shipments)
            {
                data.Ids.Add(s.Id);
                data.FromWorlds.Add(s.FromWorld);
                data.ToWorlds.Add(s.ToWorld);
                data.DispatchedAt.Add(s.DispatchedAt);
                data.ArriveAt.Add(s.ArriveAt);
                data.ItemCounts.Add(s.ItemIds.Count);
                data.ItemIds.AddRange(s.ItemIds);
            }
            return data;
        }

        /// <summary>
        /// Replaces the shipments with saved ones. Version 0 (old save, new game) = none. Drops entries that cannot be
        /// right (lists of different lengths, item counts that do not add up, duplicate ids or items, bad worlds) and
        /// returns why; the next id stays above every kept id.
        /// </summary>
        public List<string> Restore(MailSaveData? data)
        {
            var warnings = new List<string>();
            _shipments.Clear();
            NextId = 1;
            if (data == null || !data.HasData)
                return warnings;
            if (data.Version > MailSaveData.CurrentVersion)
                warnings.Add($"mail data version {data.Version} is newer than {MailSaveData.CurrentVersion}; reading what is known");

            var ids = data.Ids ?? new List<int>();
            int n = ids.Count;
            if (Len(data.FromWorlds) != n || Len(data.ToWorlds) != n || Len(data.DispatchedAt) != n || Len(data.ArriveAt) != n || Len(data.ItemCounts) != n)
            {
                warnings.Add("shipment lists differ in length; using the common part");
                n = new[] { n, Len(data.FromWorlds), Len(data.ToWorlds), Len(data.DispatchedAt), Len(data.ArriveAt), Len(data.ItemCounts) }.Min();
            }
            var items = data.ItemIds ?? new List<int>();
            var seenItems = new HashSet<int>();
            int offset = 0;
            int maxId = 0;
            for (int i = 0; i < n; i++)
            {
                int count = data.ItemCounts![i];
                if (count < 0 || offset + count > items.Count)
                {
                    warnings.Add($"shipment {ids[i]} lists {count} items past the end of the item list; dropped with the rest");
                    break;
                }
                var slice = items.GetRange(offset, count);
                offset += count;
                int id = ids[i];
                int from = data.FromWorlds![i], to = data.ToWorlds![i];
                if (id <= 0 || _shipments.Any(s => s.Id == id))
                {
                    warnings.Add($"shipment id {id} invalid or repeated; dropped");
                    continue;
                }
                if (from < 0 || to < 0 || from == to)
                {
                    warnings.Add($"shipment {id} w{from}->w{to} has no valid route; dropped (its items return to the sending pod)");
                    continue;
                }
                if (_shipments.Count >= MaxShipments)
                {
                    warnings.Add($"more than {MaxShipments} shipments; {id} dropped (its items return to the sending pod)");
                    continue;
                }
                var shipment = new MailShipment
                {
                    Id = id,
                    FromWorld = from,
                    ToWorld = to,
                    DispatchedAt = Finite(data.DispatchedAt![i]),
                    ArriveAt = Finite(data.ArriveAt![i]),
                };
                foreach (int item in slice)
                {
                    if (seenItems.Add(item))
                        shipment.ItemIds.Add(item);
                    else
                        warnings.Add($"item {item} listed twice; kept in the first shipment only");
                }
                _shipments.Add(shipment);
                maxId = Math.Max(maxId, id);
            }
            if (offset < items.Count && warnings.Count == 0)
                warnings.Add($"{items.Count - offset} item ids belong to no shipment");
            NextId = Math.Max(Math.Max(1, data.NextId), maxId + 1);
            return warnings;
        }

        /// <summary>
        /// After a load: keeps each shipment's items that are really in its sending pod's transit storage, drops the rest
        /// (and shipments left empty), and lists transit items that belong to no shipment so the host can return them.
        /// </summary>
        public MailReconcile Reconcile(IReadOnlyDictionary<int, List<int>> transitItemsByWorld)
        {
            var result = new MailReconcile();
            var claimed = new HashSet<int>();
            foreach (var s in _shipments.ToList())
            {
                transitItemsByWorld.TryGetValue(s.FromWorld, out var present);
                int before = s.ItemIds.Count;
                s.ItemIds = s.ItemIds.Where(id => present != null && present.Contains(id) && claimed.Add(id)).ToList();
                if (s.ItemIds.Count < before)
                    result.Warnings.Add($"shipment {s.Id} w{s.FromWorld}->w{s.ToWorld}: {before - s.ItemIds.Count} of {before} items are not in the transit storage");
                if (s.ItemIds.Count == 0)
                {
                    _shipments.Remove(s);
                    result.RemovedShipments.Add(s.Id);
                }
            }
            foreach (var pair in transitItemsByWorld)
            {
                var orphans = pair.Value.Where(id => !claimed.Contains(id)).Distinct().ToList();
                if (orphans.Count == 0)
                    continue;
                result.Orphans[pair.Key] = orphans;
                result.Warnings.Add($"{orphans.Count} items in the transit storage of w{pair.Key} belong to no shipment; returned to that pod");
            }
            return result;
        }

        public string Describe(float now)
        {
            if (_shipments.Count == 0)
                return "none";
            return string.Join("; ", _shipments.Select(s => string.Format(CultureInfo.InvariantCulture, "#{0} w{1}->w{2} {3} items {4:0.#} kg in {5:0}s",
                s.Id, s.FromWorld, s.ToWorld, s.ItemIds.Count, s.Mass, PodMailRules.Remaining(s.ArriveAt, now))));
        }

        private static int Len<T>(List<T>? list) => list?.Count ?? 0;

        private static float Finite(float value) => float.IsNaN(value) || float.IsInfinity(value) ? 0f : value;
    }
}
