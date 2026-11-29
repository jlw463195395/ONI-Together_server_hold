using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    /// <summary>One entity worldgen left for later (a <c>WorldGenSpawner.Spawnable</c> not spawned yet), reduced to what the rules need.</summary>
    public readonly struct PendingSpawn
    {
        public PendingSpawn(string id, int x, int y, int worldId, bool waitsForDigging)
        {
            Id = id ?? string.Empty;
            X = x;
            Y = y;
            WorldId = worldId;
            WaitsForDigging = waitsForDigging;
        }

        public string Id { get; }
        public int X { get; }
        public int Y { get; }
        public int WorldId { get; }
        /// <summary>An item or burrowing critter inside solid ground: vanilla spawns it only once that cell is dug out.</summary>
        public bool WaitsForDigging { get; }
    }

    /// <summary>
    /// Which pending worldgen entities make up a home's starting base (pure). Worldgen stamps every home's base template,
    /// but WorldGenSpawner only spawns an entity once its cell is revealed and its world discovered, and
    /// <c>WorldGenSpawner.DoReveal</c> reveals only the start world's base. The host therefore spawns the same circle
    /// around every other home's printing pod before anyone joins, so pods and bases are part of the save every client loads.
    /// </summary>
    public static class HomeBaseRules
    {
        /// <summary>Prefab id of the starting printing pod in every home's base template.</summary>
        public const string PrintingPodId = "Headquarters";

        /// <summary><c>WorldGenSpawner.DoReveal</c>: <c>GridVisibility.Reveal(baseStartPos, 18, 16.5f)</c>.</summary>
        public const int BaseRadius = 18;
        public const float BaseInnerRadius = 16.5f;

        /// <summary>Cells GridVisibility.Reveal makes spawnable: distance below the radius (visibility drops to 0 at it).</summary>
        public static bool InBaseCircle(int dx, int dy) => dx * dx + dy * dy < BaseRadius * BaseRadius;

        /// <summary>
        /// Indices (ascending) of the entities in the base circle of every printing pod still pending on <paramref name="worldId"/>;
        /// entities that wait for digging stay pending, as <c>WorldGenSpawner.Spawnable.TrySpawn</c> leaves them.
        /// Empty when the world has no pending pod (the start world's base, or a home opened before).
        /// </summary>
        public static List<int> SelectBase(IReadOnlyList<PendingSpawn> pending, int worldId)
        {
            var pods = new List<PendingSpawn>();
            foreach (var p in pending)
                if (p.WorldId == worldId && p.Id == PrintingPodId)
                    pods.Add(p);

            var selected = new List<int>();
            if (pods.Count == 0)
                return selected;
            for (int i = 0; i < pending.Count; i++)
            {
                var p = pending[i];
                if (p.WorldId != worldId || p.WaitsForDigging)
                    continue;
                foreach (var pod in pods)
                {
                    if (InBaseCircle(p.X - pod.X, p.Y - pod.Y))
                    {
                        selected.Add(i);
                        break;
                    }
                }
            }
            return selected;
        }
    }
}
