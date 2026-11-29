using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Social;
using ProcGen;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Prints a claimed home's starting crew the way the game does it, on the world's own printing pod:
	/// rolls follow <c>CharacterContainer.GenerateCharacter</c> (starter personalities, standard or bionic, 20 tries, no
	/// living duplicate), aquatic homes get <c>MinionSelectScreen.EnsureSwimmingSkill</c>, arrival uses the printing pod's
	/// <c>ITelepadDeliverable.Deliver</c> at the spots <c>NewBaseScreen.SpawnMinions</c> uses, and "A New Hope" comes from
	/// <c>Telepad.AddNewBaseMinion</c> + <c>ScheduleNewBaseEvents</c>.
	/// </summary>
	internal static class StartingCrewSpawner
	{
		internal struct SpawnReport
		{
			public int Spawned;
			public int Replaced;
			public List<string> Names;
		}

		/// <summary>CharacterContainer.GenerateCharacter gives up after 20 rolls.</summary>
		private const int MaxRollAttempts = 20;
		private const string SwimmingTraitId = "GrantSkill_Swimming";

		private static readonly List<Tag> StarterModels = new List<Tag> { GameTags.Minions.Models.Standard, GameTags.Minions.Models.Bionic };

		/// <summary>Random starting duplicants valid for this universe (what the vanilla picker shows by default).</summary>
		public static List<MinionStartingStats> RollCrew(int count, int worldId)
		{
			var live = LivePersonalityIds();
			var taken = new List<string>();
			var crew = new List<MinionStartingStats>();
			var tags = WorldTags(worldId);
			for (int i = 0; i < count; i++)
			{
				var stats = RollOne(taken, live);
				if (stats == null)
					break;
				EnsureSwimming(stats, tags);
				taken.Add(stats.personality.Id);
				crew.Add(stats);
			}
			return crew;
		}

		/// <summary>
		/// HOST: prints the crew on <paramref name="worldId"/>'s printing pod. <paramref name="chosen"/> null = roll them;
		/// unknown or duplicate personalities among the chosen ones are re-rolled (counted in <see cref="SpawnReport.Replaced"/>).
		/// </summary>
		public static SpawnReport Spawn(int worldId, List<ImmigrantOptionEntry> chosen)
		{
			var cluster = ClusterManager.Instance;
			WorldContainer world = cluster != null ? cluster.GetWorld(worldId) : null;
			if (world == null)
				throw new System.InvalidOperationException($"world {worldId} does not exist");
			GameObject pad = GameUtil.GetTelepad(worldId);
			if (pad == null)
				throw new System.InvalidOperationException($"world {worldId} has no printing pod");
			var telepad = pad.GetComponent<Telepad>();

			var report = new SpawnReport { Names = new List<string>() };
			List<MinionStartingStats> crew = chosen == null
				? RollCrew(HomeClaimRules.MaxStartingCrew, worldId)
				: ResolveCrew(chosen, worldId, out report.Replaced);
			if (crew.Count == 0)
				throw new System.InvalidOperationException("no starting duplicant could be rolled");

			var tags = WorldTags(worldId);
			bool startWorld = world.IsStartWorld;
			int padCell = Grid.PosToCell(pad);
			Grid.CellToXY(padCell, out int x, out int y);
			for (int i = 0; i < crew.Count; i++)
			{
				var stats = crew[i];
				EnsureSwimming(stats, tags);
				int cell = ArrivalCell(x + i + 1, y, worldId, padCell);
				// The printing pod's own call (Telepad.OnAcceptDelivery -> ITelepadDeliverable.Deliver), without ending the
				// immigration round. MinionDeliverPatch gives the duplicant a NetId and sends TelepadEntitySpawnPacket.
				GameObject minion = stats.Deliver(Grid.CellToPosCBC(cell, Grid.SceneLayer.Move));
				if (minion == null)
					continue;
				// TelepadEntitySpawnPacket adds the printing pod's bonus skill point on clients (Telepad.startingSkillPoints = 1); match it here.
				var resume = minion.GetComponent<MinionResume>();
				if (resume != null)
					resume.ForceAddSkillPoint();

				bool bionic = stats.personality.model == GameTags.Minions.Models.Bionic;
				if (telepad != null)
				{
					// ScheduleNewBaseEvents fires the bionic battery bonus on the start world's pod only, so other homes trigger their own pod.
					telepad.AddNewBaseMinion(minion, bionic && startWorld);
					if (bionic && !startWorld)
						ScheduleBonusDelivery(telepad, i);
				}
				report.Names.Add(stats.Name);
				report.Spawned++;
			}
			if (telepad != null)
				telepad.ScheduleNewBaseEvents();
			return report;
		}

		/// <summary>
		/// The claimed home shows up in everyone's world selector, and its base circle is revealed the way the start world's is
		/// at the first load (WorldGenSpawner.DoReveal). Its entities were spawned by the host when the game loaded
		/// (<see cref="HomeBaseSpawner"/>), so the reveal spawns nothing on either side.
		/// </summary>
		public static void MarkDiscovered(int worldId)
		{
			var cluster = ClusterManager.Instance;
			WorldContainer world = cluster != null ? cluster.GetWorld(worldId) : null;
			if (world == null)
				return;
			world.SetDiscovered();
			world.SetDupeVisited();
			GameObject pad = GameUtil.GetTelepad(worldId);
			if (pad != null)
			{
				Grid.PosToXY(pad.transform.GetPosition(), out int x, out int y);
				GridVisibility.Reveal(x, y, HomeBaseRules.BaseRadius, HomeBaseRules.BaseInnerRadius);
			}
		}

		private static List<MinionStartingStats> ResolveCrew(List<ImmigrantOptionEntry> chosen, int worldId, out int replaced)
		{
			var live = LivePersonalityIds();
			var crew = new List<MinionStartingStats>();
			var candidates = new List<CrewCandidate>();
			foreach (var entry in chosen)
			{
				MinionStartingStats stats = null;
				Personality personality = entry.IsDuplicant && !string.IsNullOrEmpty(entry.PersonalityId)
					? Db.Get().Personalities.TryGet(entry.PersonalityId)
					: null;
				if (personality != null && DlcActive(personality))
				{
					try { stats = entry.ToGameDeliverable() as MinionStartingStats; }
					catch (System.Exception ex) { DebugConsole.LogWarning($"[SharedUniverse] Chosen duplicant {entry.Name}: {ex.Message}"); }
				}
				crew.Add(stats);
				candidates.Add(stats != null ? Candidate(stats.personality) : new CrewCandidate(entry.PersonalityId, false, false));
			}

			var rerolls = StartingCrewRules.FindRerolls(candidates, live);
			replaced = rerolls.Count;
			var taken = new List<string>();
			for (int i = 0; i < crew.Count; i++)
				if (crew[i] != null && !rerolls.Contains(i))
					taken.Add(crew[i].personality.Id);
			foreach (int i in rerolls)
			{
				crew[i] = RollOne(taken, live);
				if (crew[i] != null)
					taken.Add(crew[i].personality.Id);
			}
			crew.RemoveAll(s => s == null);
			return crew;
		}

		private static MinionStartingStats RollOne(ICollection<string> taken, ICollection<string> live)
		{
			MinionStartingStats fallback = null;
			for (int attempt = 0; attempt < MaxRollAttempts; attempt++)
			{
				var stats = new MinionStartingStats(StarterModels, is_starter_minion: true);
				if (stats.personality == null || !DlcActive(stats.personality))
					continue;
				if (StartingCrewRules.AcceptsRoll(Candidate(stats.personality), taken, live))
					return stats;
				fallback = stats; // vanilla keeps the last roll after 20 tries
			}
			return fallback;
		}

		private static CrewCandidate Candidate(Personality personality)
		{
			return new CrewCandidate(personality.Id, true, personality.model == GameTags.Minions.Models.Bionic);
		}

		private static bool DlcActive(Personality personality)
		{
			return string.IsNullOrEmpty(personality.requiredDlcId) || Game.IsDlcActiveForCurrentSave(personality.requiredDlcId);
		}

		private static List<string> LivePersonalityIds()
		{
			var ids = new List<string>();
			foreach (var minion in global::Components.LiveMinionIdentities.Items)
			{
				if (minion == null)
					continue;
				var personality = Db.Get().Personalities.TryGet(minion.personalityResourceId);
				if (personality != null)
					ids.Add(personality.Id);
			}
			return ids;
		}

		private static List<string> WorldTags(int worldId)
		{
			try
			{
				var cluster = ClusterManager.Instance;
				WorldContainer world = cluster != null ? cluster.GetWorld(worldId) : null;
				if (world == null || string.IsNullOrEmpty(world.worldName))
					return null;
				var data = SettingsCache.worlds?.GetWorldData(world.worldName);
				return data?.worldTags;
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[SharedUniverse] World tags of {worldId}: {ex.Message}");
				return null;
			}
		}

		/// <summary>World tags of <paramref name="worldId"/>'s worldgen settings (e.g. "Aquatic"), or null.</summary>
		internal static List<string> WorldTagsOf(int worldId) => WorldTags(worldId);

		/// <returns>True when the swimming trait was added.</returns>
		internal static bool EnsureSwimming(MinionStartingStats stats, List<string> worldTags)
		{
			if (stats?.Traits == null || stats.personality == null)
				return false;
			if (!StartingCrewRules.NeedsSwimming(worldTags, stats.personality.model == GameTags.Minions.Models.Bionic))
				return false;
			foreach (var trait in stats.Traits)
				if (trait != null && trait.Id == SwimmingTraitId)
					return false;
			var swimming = Db.Get().traits.TryGet(SwimmingTraitId);
			if (swimming == null)
				return false;
			stats.Traits.Insert(stats.Traits.Count > 0 ? 1 : 0, swimming);
			return true;
		}

		/// <summary>NewBaseScreen.SpawnMinions puts crew member i at (pad x + i + 1, pad y); fall back to the pad if that cell is unusable.</summary>
		private static int ArrivalCell(int x, int y, int worldId, int padCell)
		{
			int cell = Grid.XYToCell(x, y);
			if (Grid.IsValidCell(cell) && Grid.WorldIdx[cell] == worldId && !Grid.Solid[cell])
				return cell;
			return padCell;
		}

		private static void ScheduleBonusDelivery(Telepad telepad, int index)
		{
			if (GameScheduler.Instance == null)
				return;
			GameScheduler.Instance.Schedule("OniTogetherHomeBonusDelivery", 3f + 4.5f * index, _ =>
			{
				if (telepad != null)
					telepad.Trigger((int)GameHashes.BonusTelepadDelivery);
			});
		}
	}
}
