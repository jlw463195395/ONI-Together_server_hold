using Shared.SharedUniverse;
using PICKER = ONI_Together.STRINGS.UI.SHARED_UNIVERSE.PICKER;

namespace ONI_Together.SharedUniverse
{
	/// <summary>Localized text for the pure picker model (STRINGS.UI.SHARED_UNIVERSE).</summary>
	internal static class HomePickerText
	{
		public static string Biome(HomeBiome biome)
		{
			switch (biome)
			{
				case HomeBiome.Terra: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.TERRA;
				case HomeBiome.Forest: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.FOREST;
				case HomeBiome.Swamp: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.SWAMP;
				case HomeBiome.Prehistoric: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.PREHISTORIC;
				case HomeBiome.Aquatic: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.AQUATIC;
				case HomeBiome.Frozen: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.FROZEN;
				case HomeBiome.MetallicSwamp: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.METALLIC_SWAMP;
				case HomeBiome.Badlands: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.BADLANDS;
				case HomeBiome.Flipped: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.FLIPPED;
				case HomeBiome.RadioactiveOcean: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.RADIOACTIVE_OCEAN;
				case HomeBiome.Shattered: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.SHATTERED;
				case HomeBiome.Arboria: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.ARBORIA;
				case HomeBiome.Aridio: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.ARIDIO;
				case HomeBiome.Oasis: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.OASIS;
				case HomeBiome.Oceania: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.OCEANIA;
				case HomeBiome.Volcanic: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.VOLCANIC;
				default: return STRINGS.UI.SHARED_UNIVERSE.BIOMES.UNKNOWN;
			}
		}

		public static string Difficulty(HomeDifficulty difficulty)
		{
			switch (difficulty)
			{
				case HomeDifficulty.Easy: return STRINGS.UI.SHARED_UNIVERSE.DIFFICULTY.EASY;
				case HomeDifficulty.Medium: return STRINGS.UI.SHARED_UNIVERSE.DIFFICULTY.MEDIUM;
				case HomeDifficulty.Hard: return STRINGS.UI.SHARED_UNIVERSE.DIFFICULTY.HARD;
				default: return STRINGS.UI.SHARED_UNIVERSE.DIFFICULTY.UNKNOWN;
			}
		}

		/// <summary>The outcome in the player's language; <paramref name="hostMessage"/> only for outcomes without a string.</summary>
		public static string Outcome(ClaimOutcome outcome, string hostMessage = null)
		{
			switch (outcome)
			{
				case ClaimOutcome.Claimed: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.CLAIMED;
				case ClaimOutcome.ClaimedExistingColony: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.CLAIMEDEXISTINGCOLONY;
				case ClaimOutcome.AlreadyYours: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.ALREADYYOURS;
				case ClaimOutcome.InvalidPlayer: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.INVALIDPLAYER;
				case ClaimOutcome.NotClaimable: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.NOTCLAIMABLE;
				case ClaimOutcome.TakenByOther: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.TAKENBYOTHER;
				case ClaimOutcome.AlreadyHasHome: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.ALREADYHASHOME;
				case ClaimOutcome.NotSharedUniverse: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.NOTSHAREDUNIVERSE;
				case ClaimOutcome.UnknownPlayer: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.UNKNOWNPLAYER;
				case ClaimOutcome.NoPrintingPod: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.NOPRINTINGPOD;
				case ClaimOutcome.InvalidCrew: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.INVALIDCREW;
				case ClaimOutcome.SpawnFailed: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.SPAWNFAILED;
				case ClaimOutcome.Expired: return STRINGS.UI.SHARED_UNIVERSE.OUTCOMES.EXPIRED;
				default: return string.IsNullOrEmpty(hostMessage) ? outcome.ToString() : hostMessage;
			}
		}

		public static string RowTitle(HomePickerRow row)
		{
			return row.IsStartWorld ? row.Name + PICKER.START_WORLD_SUFFIX : row.Name;
		}

		public static string RowBiome(HomePickerRow row)
		{
			string style = SharedUniverseLayout.IsClassicHomeWorld(row.WorldName)
				? (string)STRINGS.UI.SHARED_UNIVERSE.CLUSTER.STYLE_TAG_CLASSIC
				: (string)STRINGS.UI.SHARED_UNIVERSE.CLUSTER.STYLE_TAG_MOONLET;
			return string.Format(PICKER.BIOME_FORMAT, $"{Biome(row.Biome)} · {style}", Difficulty(row.Difficulty));
		}

		public static string RowStatus(HomePickerRow row)
		{
			if (row.Pending)
				return PICKER.STATUS_PENDING;
			switch (row.State)
			{
				case HomeRowState.Yours: return string.Format(PICKER.STATUS_YOURS, row.LiveDuplicants);
				case HomeRowState.Taken: return string.Format(PICKER.STATUS_TAKEN, row.OwnerName, row.LiveDuplicants);
				case HomeRowState.NoPod: return PICKER.STATUS_NOPOD;
				default:
					return row.Arrival == HomeArrival.TakeOverColony
						? string.Format(PICKER.STATUS_FREE_COLONY, row.LiveDuplicants)
						: PICKER.STATUS_FREE_CREW;
			}
		}

		/// <summary>What claiming the selected home does (empty when nothing can be claimed).</summary>
		public static string Detail(HomePickerView view)
		{
			if (!view.CanClaim || view.Selected == null)
				return string.Empty;
			return view.SelectedArrival == HomeArrival.TakeOverColony
				? string.Format(PICKER.DETAIL_TAKE_OVER, view.Selected.Name, view.Selected.LiveDuplicants)
				: string.Format(PICKER.DETAIL_PRINT, view.Selected.Name, HomeClaimRules.MaxStartingCrew);
		}

		/// <summary>Why nothing can be claimed, the pending request, or the last refusal.</summary>
		public static string Status(HomePickerView view)
		{
			switch (view.Block)
			{
				case HomePickerBlock.WaitingForInfo: return PICKER.BLOCK_WAITING;
				case HomePickerBlock.NotSharedUniverse: return PICKER.BLOCK_NOT_SHARED;
				case HomePickerBlock.HasHome: return string.Format(PICKER.BLOCK_HAS_HOME, NameOf(view, view.HomeWorldId));
				case HomePickerBlock.RequestPending: return string.Format(PICKER.BLOCK_PENDING, NameOf(view, view.PendingWorldId));
				case HomePickerBlock.NothingOffered: return PICKER.BLOCK_NOTHING_OFFERED;
				case HomePickerBlock.NothingSelected: return PICKER.BLOCK_NOTHING_SELECTED;
				case HomePickerBlock.NoPersistentKey: return PICKER.BLOCK_NO_KEY;
			}
			if (view.LastOutcome.HasValue && !ClaimOutcomes.IsAccepted(view.LastOutcome.Value))
				return string.Format(PICKER.LAST_REFUSED, Outcome(view.LastOutcome.Value, view.LastMessage));
			if (!view.LastOutcome.HasValue && view.LastMessage.Length > 0)
				return string.Format(PICKER.LAST_NO_ANSWER, view.LastMessage); // timed out (detail from ClaimClientState)
			return string.Empty;
		}

		private static string NameOf(HomePickerView view, int worldId)
		{
			foreach (var row in view.Rows)
				if (row.WorldId == worldId)
					return row.Name;
			return "w" + worldId;
		}
	}
}
