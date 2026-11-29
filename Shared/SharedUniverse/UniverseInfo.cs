using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace Shared.SharedUniverse
{
    /// <summary>What the host's game knows about one world (pure input for <see cref="UniverseInfo.Build"/>).</summary>
    public readonly struct HomeWorldFacts
    {
        public HomeWorldFacts(int worldId, string? worldName, string? displayName, bool isStartWorld, bool hasPrintingPod, int liveDuplicants, bool discovered, bool founded = false)
        {
            WorldId = worldId;
            WorldName = worldName ?? string.Empty;
            DisplayName = displayName ?? string.Empty;
            IsStartWorld = isStartWorld;
            HasPrintingPod = hasPrintingPod;
            LiveDuplicants = Math.Max(0, liveDuplicants);
            Discovered = discovered;
            Founded = founded || isStartWorld;
        }

        public int WorldId { get; }
        /// <summary>Worldgen path (<c>WorldContainer.worldName</c>), e.g. "expansion1::worlds/ForestMoonlet".</summary>
        public string WorldName { get; }
        public string DisplayName { get; }
        public bool IsStartWorld { get; }
        public bool HasPrintingPod { get; }
        public int LiveDuplicants { get; }
        public bool Discovered { get; }
        /// <summary>A starting crew was printed here (the start world always counts; see <see cref="UniverseState.MarkFounded"/>).</summary>
        public bool Founded { get; }
        /// <summary>Founded and still inhabited: a claim takes over this colony instead of printing a crew.</summary>
        public bool HasColony => Founded && LiveDuplicants > 0;
    }

    /// <summary>One claimable home as the host describes it to clients.</summary>
    public sealed class HomeWorldInfo
    {
        public int WorldId = -1;
        public string WorldName = string.Empty;
        public string DisplayName = string.Empty;
        /// <summary>Persistent key of the owner; empty when unclaimed.</summary>
        public string OwnerKey = string.Empty;
        public string OwnerName = string.Empty;
        public bool IsStartWorld;
        public bool HasPrintingPod;
        public int LiveDuplicants;
        public bool Discovered;
        public bool Founded;

        public bool IsClaimed => OwnerKey.Length > 0;
        /// <summary>Founded and still inhabited: a claim takes over that colony instead of printing a crew.</summary>
        public bool HasColony => Founded && LiveDuplicants > 0;
        /// <summary>Claimable right now: nobody owns it and it has a printing pod for the crew to arrive at.</summary>
        public bool IsOffered => !IsClaimed && HasPrintingPod;
    }

    /// <summary>
    /// The host's view of the shared universe's homes (pure): sent to a client once it is ready and inside every claim
    /// result, so a client never has to read the claim table from its copy of the save.
    /// </summary>
    public sealed class UniverseInfo
    {
        public const byte FormatVersion = 1;
        public const int MaxHomes = 64;
        public const int MaxTextLength = 128;

        public bool IsSharedUniverse;
        public int LayoutVersion;
        public List<HomeWorldInfo> Homes = new List<HomeWorldInfo>();

        /// <summary>One entry per claimable world (ascending id) with its owner and the game facts known for it.</summary>
        public static UniverseInfo Build(bool isSharedUniverse, HomeWorldClaims? claims, PlayerRegistry? players, IEnumerable<HomeWorldFacts>? facts)
        {
            var info = new UniverseInfo { IsSharedUniverse = isSharedUniverse, LayoutVersion = SharedUniverseLayout.LayoutVersion };
            if (!isSharedUniverse || claims == null)
                return info;

            var byId = new Dictionary<int, HomeWorldFacts>();
            if (facts != null)
                foreach (var f in facts)
                    byId[f.WorldId] = f;

            foreach (int id in claims.GetClaimableWorlds())
            {
                if (info.Homes.Count >= MaxHomes)
                    break;
                var home = new HomeWorldInfo { WorldId = id };
                if (byId.TryGetValue(id, out var f))
                {
                    home.WorldName = Clip(f.WorldName);
                    home.DisplayName = Clip(f.DisplayName);
                    home.IsStartWorld = f.IsStartWorld;
                    home.HasPrintingPod = f.HasPrintingPod;
                    home.LiveDuplicants = f.LiveDuplicants;
                    home.Discovered = f.Discovered;
                    home.Founded = f.Founded;
                }
                if (claims.TryGetOwner(id, out string? owner))
                {
                    home.OwnerKey = owner;
                    home.OwnerName = players != null && players.TryGetPlayer(owner, out var player)
                        ? Clip(player.DisplayName)
                        : PlayerRegistry.DefaultDisplayName;
                }
                info.Homes.Add(home);
            }
            return info;
        }

        public HomeWorldInfo? Find(int worldId)
        {
            foreach (var home in Homes)
                if (home.WorldId == worldId)
                    return home;
            return null;
        }

        /// <summary>
        /// A crew printed this frame is not counted by the game yet (duplicants register when they spawn, a frame later),
        /// so the snapshot inside a claim result would show the new home with 0 duplicants and no colony (188).
        /// Raises the home's count to at least <paramref name="arrived"/>; never lowers it.
        /// </summary>
        public void NoteArrivals(int worldId, int arrived)
        {
            var home = Find(worldId);
            if (home != null && arrived > home.LiveDuplicants)
                home.LiveDuplicants = arrived;
        }

        /// <summary>The home owned by <paramref name="rawKey"/>, or null.</summary>
        public HomeWorldInfo? FindHomeOf(string? rawKey)
        {
            if (!PlayerKey.TryNormalize(rawKey, out string? key))
                return null;
            foreach (var home in Homes)
                if (home.OwnerKey == key)
                    return home;
            return null;
        }

        public List<HomeWorldInfo> GetOffered()
        {
            var list = new List<HomeWorldInfo>();
            if (!IsSharedUniverse)
                return list;
            foreach (var home in Homes)
                if (home.IsOffered)
                    list.Add(home);
            return list;
        }

        public int ClaimedCount
        {
            get
            {
                int n = 0;
                foreach (var home in Homes)
                    if (home.IsClaimed)
                        n++;
                return n;
            }
        }

        public void Write(BinaryWriter writer)
        {
            writer.Write(FormatVersion);
            writer.Write(IsSharedUniverse);
            writer.Write(LayoutVersion);
            int count = Math.Min(Homes.Count, MaxHomes);
            writer.Write(count);
            for (int i = 0; i < count; i++)
            {
                var home = Homes[i];
                writer.Write(home.WorldId);
                writer.Write(Clip(home.WorldName));
                writer.Write(Clip(home.DisplayName));
                writer.Write(home.OwnerKey ?? string.Empty);
                writer.Write(Clip(home.OwnerName));
                byte flags = 0;
                if (home.IsStartWorld) flags |= 1;
                if (home.HasPrintingPod) flags |= 2;
                if (home.Discovered) flags |= 4;
                if (home.Founded) flags |= 8;
                writer.Write(flags);
                writer.Write(home.LiveDuplicants);
            }
        }

        /// <summary>Reads what <see cref="Write"/> wrote; throws <see cref="InvalidDataException"/> on a malformed block.</summary>
        public static UniverseInfo Read(BinaryReader reader)
        {
            byte version = reader.ReadByte();
            if (version != FormatVersion)
                throw new InvalidDataException($"universe info format {version}, expected {FormatVersion}");

            var info = new UniverseInfo
            {
                IsSharedUniverse = reader.ReadBoolean(),
                LayoutVersion = reader.ReadInt32(),
            };
            int count = reader.ReadInt32();
            if (count < 0 || count > MaxHomes)
                throw new InvalidDataException($"universe info lists {count} homes (max {MaxHomes})");

            for (int i = 0; i < count; i++)
            {
                var home = new HomeWorldInfo
                {
                    WorldId = reader.ReadInt32(),
                    WorldName = Clip(reader.ReadString()),
                    DisplayName = Clip(reader.ReadString()),
                };
                string owner = reader.ReadString();
                home.OwnerKey = PlayerKey.TryNormalize(owner, out string? key) ? key : string.Empty;
                home.OwnerName = Clip(reader.ReadString());
                byte flags = reader.ReadByte();
                home.IsStartWorld = (flags & 1) != 0;
                home.HasPrintingPod = (flags & 2) != 0;
                home.Discovered = (flags & 4) != 0;
                home.Founded = (flags & 8) != 0;
                home.LiveDuplicants = Math.Max(0, reader.ReadInt32());
                info.Homes.Add(home);
            }
            return info;
        }

        /// <summary>One line for logs and the TestHarness, e.g. "shared=True homes=6 claimed=1 [w1 Terra start pod dupes=3 seen owner=-; ...]".</summary>
        public string Describe()
        {
            var sb = new StringBuilder();
            sb.Append("shared=").Append(IsSharedUniverse).Append(" homes=").Append(Homes.Count)
              .Append(" claimed=").Append(ClaimedCount).Append(" offered=").Append(GetOffered().Count).Append(" [");
            for (int i = 0; i < Homes.Count; i++)
            {
                var home = Homes[i];
                if (i > 0) sb.Append("; ");
                sb.Append('w').Append(home.WorldId).Append(' ').Append(ShortWorldName(home.WorldName));
                if (home.IsStartWorld) sb.Append(" start");
                sb.Append(home.HasPrintingPod ? " pod" : " nopod");
                sb.Append(" dupes=").Append(home.LiveDuplicants);
                if (home.HasColony) sb.Append(" colony");
                sb.Append(home.Discovered ? " seen" : " unseen");
                sb.Append(" owner=");
                if (home.IsClaimed) sb.Append(PlayerKey.Abbreviate(home.OwnerKey)).Append('(').Append(home.OwnerName).Append(')');
                else sb.Append('-');
            }
            return sb.Append(']').ToString();
        }

        /// <summary>"expansion1::worlds/ForestMoonlet" -> "ForestMoonlet".</summary>
        public static string ShortWorldName(string? worldName)
        {
            if (string.IsNullOrEmpty(worldName))
                return "?";
            int slash = worldName!.LastIndexOf('/');
            return slash >= 0 && slash < worldName.Length - 1 ? worldName.Substring(slash + 1) : worldName;
        }

        /// <summary>Drops control characters and caps the length without splitting a surrogate pair.</summary>
        public static string Clip(string? text)
        {
            if (string.IsNullOrEmpty(text))
                return string.Empty;
            var sb = new StringBuilder(Math.Min(text!.Length, MaxTextLength));
            foreach (char c in text)
            {
                if (char.IsControl(c))
                    continue;
                if (sb.Length >= MaxTextLength)
                    break;
                sb.Append(c);
            }
            if (sb.Length > 0 && char.IsHighSurrogate(sb[sb.Length - 1]))
                sb.Length--;
            return sb.ToString().Trim();
        }
    }
}
