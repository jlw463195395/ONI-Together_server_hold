using System;
using System.Collections.Generic;
using System.Text;

namespace Shared.SharedUniverse
{
    public enum StoryTraitMode : byte
    {
        /// <summary>No story traits: a seed always gives the same universe (the default).</summary>
        None,
        /// <summary>Five stories as the new-game screen picks them (always with Hijacked Headquarters), chosen from the seed.</summary>
        Random,
        All,
        /// <summary>The listed story ids.</summary>
        List,
    }

    public sealed class StoryTraitSpec
    {
        public StoryTraitMode Mode;
        public List<string> Ids = new List<string>();

        public override string ToString()
        {
            switch (Mode)
            {
                case StoryTraitMode.None: return StoryTraitSelection.NoneText;
                case StoryTraitMode.Random: return StoryTraitSelection.RandomText;
                case StoryTraitMode.All: return StoryTraitSelection.AllText;
                default: return string.Join(",", Ids);
            }
        }
    }

    /// <summary>
    /// Server setting for the story traits of a new shared universe (pure): "none" (default), "random", "all" or story ids
    /// separated by commas (e.g. "MegaBrainTank,FossilHunt"). The game's destination screen picks five at random with
    /// <c>StoryContentPanel.SelectRandomStories(5, 5, useBias: true)</c> and always keeps <c>Stories.HijackedHeadquarters</c>;
    /// "random" does the same from the worldgen seed, so a seed and the setting still reproduce the universe.
    /// </summary>
    public static class StoryTraitSelection
    {
        public const string NoneText = "none";
        public const string RandomText = "random";
        public const string AllText = "all";
        public const int RandomCount = 5;
        /// <summary>Id of <c>Db.Get().Stories.HijackedHeadquarters</c>, which the game's random pick always includes.</summary>
        public const string AlwaysIncludedId = "HijackHeadquarters";
        public const int MaxIds = 32;
        public const int MaxIdLength = 64;

        public static bool TryParse(string? text, out StoryTraitSpec spec, out string error)
        {
            spec = new StoryTraitSpec();
            error = string.Empty;
            string value = (text ?? string.Empty).Trim();
            if (value.Length == 0 || Is(value, NoneText) || Is(value, "off") || Is(value, "false"))
                return true;
            if (Is(value, RandomText))
            {
                spec.Mode = StoryTraitMode.Random;
                return true;
            }
            if (Is(value, AllText))
            {
                spec.Mode = StoryTraitMode.All;
                return true;
            }

            spec.Mode = StoryTraitMode.List;
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string part in value.Split(','))
            {
                string id = part.Trim();
                if (id.Length == 0 || id.Length > MaxIdLength || !IsIdentifier(id))
                {
                    error = $"'{id}' is not a story id (expected none, random, all or ids like MegaBrainTank,FossilHunt)";
                    spec = new StoryTraitSpec();
                    return false;
                }
                if (seen.Add(id))
                    spec.Ids.Add(id);
            }
            if (spec.Ids.Count > MaxIds)
            {
                error = $"{spec.Ids.Count} story ids (max {MaxIds})";
                spec = new StoryTraitSpec();
                return false;
            }
            return true;
        }

        /// <summary>
        /// The story ids to guarantee, out of <paramref name="available"/> (the game's ids, in Db order). Listed ids keep their
        /// order and the game's spelling; ids the game does not know go to <paramref name="unknown"/>.
        /// </summary>
        public static List<string> Choose(StoryTraitSpec spec, IReadOnlyList<string> available, int seed, out List<string> unknown)
        {
            unknown = new List<string>();
            var chosen = new List<string>();
            if (spec == null || available == null)
                return chosen;
            switch (spec.Mode)
            {
                case StoryTraitMode.All:
                    chosen.AddRange(available);
                    break;
                case StoryTraitMode.List:
                    foreach (string id in spec.Ids)
                    {
                        string? match = Find(available, id);
                        if (match == null)
                            unknown.Add(id);
                        else if (!chosen.Contains(match))
                            chosen.Add(match);
                    }
                    break;
                case StoryTraitMode.Random:
                    chosen = PickRandom(available, seed);
                    break;
            }
            return chosen;
        }

        private static List<string> PickRandom(IReadOnlyList<string> available, int seed)
        {
            var pool = new List<string>(available);
            // Fisher-Yates with a fixed generator, so the pick is the same on Mono and .NET.
            uint state = (uint)seed ^ 0x9E3779B9u;
            for (int i = pool.Count - 1; i > 0; i--)
            {
                state = Next(state);
                int j = (int)(state % (uint)(i + 1));
                string tmp = pool[i];
                pool[i] = pool[j];
                pool[j] = tmp;
            }
            var picked = pool.GetRange(0, Math.Min(RandomCount, pool.Count));
            string? always = Find(available, AlwaysIncludedId);
            if (always != null && !picked.Contains(always))
            {
                if (picked.Count >= RandomCount)
                    picked.RemoveAt(0);
                picked.Add(always);
            }
            return picked;
        }

        private static uint Next(uint x)
        {
            // xorshift32; never stays at 0 because the seed is mixed with a non-zero constant first.
            if (x == 0)
                x = 0x6D2B79F5u;
            x ^= x << 13;
            x ^= x >> 17;
            x ^= x << 5;
            return x;
        }

        private static string? Find(IReadOnlyList<string> available, string id)
        {
            foreach (string a in available)
                if (string.Equals(a, id, StringComparison.OrdinalIgnoreCase))
                    return a;
            return null;
        }

        private static bool Is(string value, string word) => string.Equals(value, word, StringComparison.OrdinalIgnoreCase);

        private static bool IsIdentifier(string id)
        {
            foreach (char c in id)
                if (!(char.IsLetterOrDigit(c) || c == '_' || c == '.' || c == '-'))
                    return false;
            return true;
        }

        public static string Describe(IEnumerable<string> ids)
        {
            var sb = new StringBuilder();
            foreach (string id in ids)
            {
                if (sb.Length > 0) sb.Append(',');
                sb.Append(id);
            }
            return sb.Length > 0 ? sb.ToString() : NoneText;
        }
    }
}
