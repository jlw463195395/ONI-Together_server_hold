using System.Collections.Generic;

namespace Shared.SharedUniverse
{
    /// <summary>What claiming a home does with duplicants (the picker's view of <see cref="HomeClaimRules.Evaluate"/>).</summary>
    public enum HomeArrival : byte
    {
        /// <summary>This player cannot claim it now (owned, no printing pod).</summary>
        None,
        /// <summary>Never founded, or founded and emptied: a starting crew is printed at its pod (the player may pick it).</summary>
        PrintCrew,
        /// <summary>Founded and inhabited (the start world's worldgen crew, or survivors): the claimer takes them over; nothing is printed.</summary>
        TakeOverColony,
    }

    public enum HomeRowState : byte
    {
        Free,
        Yours,
        Taken,
        NoPod,
    }

    /// <summary>Why the picker's claim buttons are off.</summary>
    public enum HomePickerBlock : byte
    {
        None,
        WaitingForInfo,
        NotSharedUniverse,
        HasHome,
        RequestPending,
        NothingOffered,
        NothingSelected,
        NoPersistentKey,
    }

    /// <summary>One home as the picker lists it.</summary>
    public sealed class HomePickerRow
    {
        public int WorldId = -1;
        /// <summary>Host's display name, or the short worldgen name when the host sent none.</summary>
        public string Name = string.Empty;
        public string WorldName = string.Empty;
        public HomeBiome Biome;
        public HomeDifficulty Difficulty;
        public bool IsStartWorld;
        public HomeRowState State;
        public string OwnerName = string.Empty;
        public int LiveDuplicants;
        public HomeArrival Arrival;
        public bool Selected;
        /// <summary>This client's request for it is on its way.</summary>
        public bool Pending;

        public bool Selectable => State == HomeRowState.Free;
    }

    /// <summary>Everything the picker shows, computed from the claim state (pure, no game types).</summary>
    public sealed class HomePickerView
    {
        public ClaimClientPhase Phase;
        public List<HomePickerRow> Rows = new List<HomePickerRow>();
        public int SelectedWorldId = -1;
        public HomePickerRow? Selected;
        public HomeArrival SelectedArrival;
        public HomePickerBlock Block;
        /// <summary>"Make it my home" (take over) or "Claim with a random crew" (print).</summary>
        public bool CanClaim;
        /// <summary>"Choose crew…": ONI's starting-duplicant cards, only for homes that print a crew.</summary>
        public bool CanChooseCrew;
        public int FreeCount;
        public int HomeWorldId = -1;
        public int PendingWorldId = -1;
        public ClaimOutcome? LastOutcome;
        public string LastMessage = string.Empty;
    }

    /// <summary>Rows, selection and button states of the home picker (pure).</summary>
    public static class HomePicker
    {
        public static HomePickerView Build(ClaimClientState state, int selectedWorldId)
        {
            return Build(state.Phase, state.Info, state.LocalKey, selectedWorldId, state.PendingWorldId, state.HomeWorldId, state.LastOutcome, state.LastMessage);
        }

        public static HomePickerView Build(ClaimClientPhase phase, UniverseInfo? info, string? localKey, int selectedWorldId,
            int pendingWorldId = -1, int homeWorldId = -1, ClaimOutcome? lastOutcome = null, string? lastMessage = null)
        {
            PlayerKey.TryNormalize(localKey, out string? key);
            var view = new HomePickerView
            {
                Phase = phase,
                PendingWorldId = phase == ClaimClientPhase.Requested ? pendingWorldId : -1,
                HomeWorldId = phase == ClaimClientPhase.HasHome ? homeWorldId : -1,
                LastOutcome = lastOutcome,
                LastMessage = lastMessage ?? string.Empty,
            };

            if (info != null && info.IsSharedUniverse)
            {
                foreach (var home in info.Homes)
                {
                    var row = Row(home, key);
                    row.Pending = row.WorldId == view.PendingWorldId;
                    if (row.Selectable)
                        view.FreeCount++;
                    view.Rows.Add(row);
                }
            }

            int selected = FindSelectable(view.Rows, selectedWorldId) != null ? selectedWorldId : DefaultSelection(view.Rows);
            if (view.PendingWorldId >= 0)
                selected = view.PendingWorldId;
            if (view.HomeWorldId >= 0)
                selected = view.HomeWorldId; // the player's own home is highlighted; nothing else can be claimed
            view.Selected = FindRow(view.Rows, selected);
            view.SelectedWorldId = view.Selected != null ? selected : -1;
            if (view.Selected != null)
                view.Selected.Selected = true;
            view.SelectedArrival = view.Selected?.Arrival ?? HomeArrival.None;

            view.Block = BlockFor(phase, key, view);
            view.CanClaim = view.Block == HomePickerBlock.None && view.SelectedArrival != HomeArrival.None;
            view.CanChooseCrew = view.CanClaim && view.SelectedArrival == HomeArrival.PrintCrew;
            return view;
        }

        public static HomePickerRow Row(HomeWorldInfo home, string? normalizedLocalKey)
        {
            var profile = SharedUniverseLayout.FindHomeProfile(home.WorldName);
            var row = new HomePickerRow
            {
                WorldId = home.WorldId,
                Name = home.DisplayName.Length > 0 ? home.DisplayName : UniverseInfo.ShortWorldName(home.WorldName),
                WorldName = home.WorldName,
                Biome = profile.Biome,
                Difficulty = profile.Difficulty,
                IsStartWorld = home.IsStartWorld,
                OwnerName = home.OwnerName,
                LiveDuplicants = home.LiveDuplicants,
            };
            if (home.IsClaimed)
                row.State = normalizedLocalKey != null && home.OwnerKey == normalizedLocalKey ? HomeRowState.Yours : HomeRowState.Taken;
            else
                row.State = home.HasPrintingPod ? HomeRowState.Free : HomeRowState.NoPod;
            row.Arrival = row.State == HomeRowState.Free ? StartWorldRules.ArrivalFor(home) : HomeArrival.None;
            return row;
        }

        /// <summary>
        /// The lowest free home: on a dedicated server that is usually the start world with its worldgen crew; on a listen
        /// server the host owns the start world, so it is the first fresh home. -1 when nothing is free.
        /// </summary>
        public static int DefaultSelection(IReadOnlyList<HomePickerRow> rows)
        {
            int best = -1;
            foreach (var row in rows)
                if (row.Selectable && (best < 0 || row.WorldId < best))
                    best = row.WorldId;
            return best;
        }

        /// <summary>Opens by itself once per session, when the player has no home yet and something is free (not with the auto-claim test switch).</summary>
        public static bool ShouldAutoOpen(ClaimClientPhase phase, bool autoClaimConfigured, bool alreadyAutoOpened)
        {
            return phase == ClaimClientPhase.Choosing && !autoClaimConfigured && !alreadyAutoOpened;
        }

        /// <summary>A refusal of a request the picker sent brings the picker back with the reason.</summary>
        public static bool ShouldReopenAfterResult(bool answeredMine, ClaimOutcome outcome, bool sentFromPicker)
        {
            return answeredMine && sentFromPicker && !ClaimOutcomes.IsAccepted(outcome);
        }

        private static HomePickerBlock BlockFor(ClaimClientPhase phase, string? key, HomePickerView view)
        {
            switch (phase)
            {
                case ClaimClientPhase.WaitingForInfo: return HomePickerBlock.WaitingForInfo;
                case ClaimClientPhase.NotSharedUniverse: return HomePickerBlock.NotSharedUniverse;
                case ClaimClientPhase.HasHome: return HomePickerBlock.HasHome;
                case ClaimClientPhase.Requested: return HomePickerBlock.RequestPending;
            }
            if (key == null || !PlayerKey.IsPersistent(key))
                return HomePickerBlock.NoPersistentKey;
            if (phase == ClaimClientPhase.NothingOffered || view.FreeCount == 0)
                return HomePickerBlock.NothingOffered;
            return view.Selected == null ? HomePickerBlock.NothingSelected : HomePickerBlock.None;
        }

        private static HomePickerRow? FindSelectable(List<HomePickerRow> rows, int worldId)
        {
            var row = FindRow(rows, worldId);
            return row != null && row.Selectable ? row : null;
        }

        private static HomePickerRow? FindRow(List<HomePickerRow> rows, int worldId)
        {
            if (worldId < 0)
                return null;
            foreach (var row in rows)
                if (row.WorldId == worldId)
                    return row;
            return null;
        }
    }

    /// <summary>
    /// Owner decisions of 2026-11-30 for the start world (pure): a listen-server host (who also plays) owns the start world
    /// automatically; on a dedicated server it is claimable like any home and its first claimer takes over the duplicants
    /// created at worldgen (no extra printing, see <see cref="HomeClaimRules.Evaluate"/>).
    /// </summary>
    public static class StartWorldRules
    {
        public static HomeArrival ArrivalFor(HomeWorldInfo home)
        {
            if (home == null || !home.IsOffered)
                return HomeArrival.None;
            return home.HasColony ? HomeArrival.TakeOverColony : HomeArrival.PrintCrew;
        }

        public static HomeWorldInfo? FindStartWorld(UniverseInfo? info)
        {
            if (info == null)
                return null;
            foreach (var home in info.Homes)
                if (home.IsStartWorld)
                    return home;
            return null;
        }

        /// <summary>
        /// The world a listen-server host claims for itself: the start world, if the universe is shared, the host is not a
        /// dedicated server, its key can own a home, it has none yet and the start world is free. -1 otherwise.
        /// </summary>
        public static int HostClaimTarget(bool dedicatedServer, UniverseInfo? info, string? hostKey)
        {
            if (dedicatedServer || info == null || !info.IsSharedUniverse)
                return -1;
            if (!PlayerKey.TryNormalize(hostKey, out string? key) || !PlayerKey.IsPersistent(key))
                return -1;
            if (info.FindHomeOf(key) != null)
                return -1;
            var start = FindStartWorld(info);
            return start != null && start.IsOffered ? start.WorldId : -1;
        }
    }
}
