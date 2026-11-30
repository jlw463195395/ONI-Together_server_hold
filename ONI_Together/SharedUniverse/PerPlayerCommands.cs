using System.Collections.Generic;
using System.Globalization;
using ONI_Together.Networking;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// TestHarness commands for M6 (TestHarness only dispatches). WHO = me | unowned | world:N (the owner of world N) | a key.
	///  research [NAME]                 one line: mode, routing, every owner's target/active/queue/percent; NAME also writes research_NAME.json
	///  research set WHO TECH           sets WHO's target (host: directly; client: PlayerResearchRequestPacket); TECH "-" clears
	///  research clear WHO              clears WHO's target
	///  research points WHO TYPE N      HOST test hook: N points of TYPE for WHO's queue, as a station of WHO would add them
	///  research route WORLD            whose queue a station on WORLD feeds
	///  research avail [N]              up to N (10) techs that are not researched but whose prerequisites are
	///  schedules [NAME]                one line per schedule: owner, duplicants (world/owner), visible in this player's view
	///  schedules view me|all|next|WHO  the schedule screen's view (what the view button does)
	///  schedules own INDEX WHO|none    sets a schedule's owner here and on the other peers
	///  schedules migrate               HOST: runs the old-save migration again (idempotent for owned schedules)
	///  schedules screen                the screen's view label and the entries it shows
	/// </summary>
	internal static class PerPlayerCommands
	{
		public const string UnownedWord = "unowned";

		public static string Research(string[] a, System.Func<string, object, string> writeJson)
		{
			var state = PlayerResearchState.Instance;
			if (state == null || global::Research.Instance == null)
				return "no game";
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : string.Empty;
			switch (sub)
			{
				case "set":
					if (a.Length < 4) return "usage: research set WHO TECH";
					return SetResearch(state, a[2], a[3] == "-" ? string.Empty : a[3]);
				case "clear":
					if (a.Length < 3) return "usage: research clear WHO";
					return SetResearch(state, a[2], string.Empty);
				case "points":
					return Points(state, a);
				case "route":
					if (a.Length < 3 || !int.TryParse(a[2], out int world)) return "usage: research route WORLD";
					return $"route w{world} -> {PlayerResearchState.Describe(state.RouteOwner(world))} (default {PlayerResearchState.Describe(state.DefaultOwner())})";
				case "avail":
					return "avail " + string.Join(",", Available(a.Length > 2 && int.TryParse(a[2], out int n) ? n : 10));
			}
			string line = state.Describe();
			if (a.Length > 1)
				line = writeJson("research_" + a[1], ResearchSnapshot(state)) + " " + line;
			return line;
		}

		public static string Schedules(string[] a, System.Func<string, object, string> writeJson)
		{
			var state = PlayerScheduleState.Instance;
			if (state == null || ScheduleManager.Instance == null)
				return "no game";
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : string.Empty;
			switch (sub)
			{
				case "view":
					if (a.Length < 3) return "usage: schedules view me|all|next|WHO";
					string v = a[2].ToLowerInvariant();
					if (v == "next") ScheduleUi.NextView();
					else if (v == "all") ScheduleUi.SetView(ScheduleRules.ViewAll);
					else if (v == "me") ScheduleUi.SetView(null);
					else if (TryWho(a[2], out string who) && who.Length > 0) ScheduleUi.SetView(who);
					else return $"bad view '{a[2]}'";
					return $"view={Who(ScheduleUi.CurrentView)} label='{ScheduleUi.ViewLabel()}'";
				case "own":
					if (a.Length < 4 || !int.TryParse(a[2], out int index)) return "usage: schedules own INDEX WHO|none";
					string owner = null;
					if (a[3].ToLowerInvariant() != "none" && (!TryWho(a[3], out owner) || owner.Length == 0))
						return $"bad owner '{a[3]}'";
					return state.SetOwner(index, owner);
				case "migrate":
					return MultiplayerSession.IsClient ? "not the host" : state.RunMigration();
				case "screen":
					return DescribeScreen();
			}
			string line = $"view={Who(ScheduleUi.CurrentView)} local={Who(PerPlayerOwnership.LocalKey)} {state.Describe()}";
			if (a.Length > 1)
				line = writeJson("schedules_" + a[1], ScheduleSnapshot(state)) + " " + line;
			return line;
		}

		// ---- research ---------------------------------------------------------------------------------

		private static string SetResearch(PlayerResearchState state, string whoText, string tech)
		{
			if (!TryWho(whoText, out string who))
				return $"bad player '{whoText}'";
			if (!state.IsPerPlayer)
				return "global research mode";
			if (state.IsAuthority)
				return $"{PlayerResearchState.Describe(who)} -> '{tech}': {state.SetTargetFor(who, tech)}";
			PacketSender.SendToHost(new PlayerResearchRequestPacket
			{
				SenderId = MultiplayerSession.LocalUserID,
				ForKey = who.Length == 0 ? UnownedWord : who,
				TechId = tech,
			});
			return $"sent request {PlayerResearchState.Describe(who)} -> '{tech}'";
		}

		private static string Points(PlayerResearchState state, string[] a)
		{
			if (a.Length < 5 || !float.TryParse(a[4], NumberStyles.Float, CultureInfo.InvariantCulture, out float n) || n <= 0f)
				return "usage: research points WHO TYPE N";
			if (!state.IsAuthority)
				return "not the host";
			if (!state.IsPerPlayer)
				return "global research mode";
			if (!TryWho(a[2], out string who))
				return $"bad player '{a[2]}'";
			var before = state.ActiveInstanceOf(who);
			if (before == null)
				return $"{PlayerResearchState.Describe(who)} researches nothing";
			string tech = before.tech.Id;
			int whole = (int)n;
			for (int i = 0; i < whole; i++)
				state.AddPoints(who, a[3], 1f);
			if (n > whole)
				state.AddPoints(who, a[3], n - whole);
			var after = state.ActiveInstanceOf(who);
			return $"{PlayerResearchState.Describe(who)} {tech} +{n.ToString("0.#", CultureInfo.InvariantCulture)} {a[3]}: complete={Db.Get().Techs.TryGet(tech)?.IsComplete() ?? false} now={after?.tech?.Id ?? "-"} {PlayerResearchState.Percent(after).ToString("0.#", CultureInfo.InvariantCulture)}%";
		}

		private static List<string> Available(int max)
		{
			var list = new List<string>();
			foreach (var tech in Db.Get().Techs.resources)
			{
				if (list.Count >= max)
					break;
				if (tech.IsComplete())
					continue;
				bool ready = true;
				foreach (var pre in tech.requiredTech)
					ready &= pre.IsComplete();
				if (!ready)
					continue;
				var costs = new List<string>();
				foreach (var c in tech.costsByResearchTypeID)
					if (c.Value > 0f)
						costs.Add(c.Key + "=" + c.Value.ToString("0", CultureInfo.InvariantCulture));
				list.Add($"{tech.Id}[{string.Join("+", costs)}]");
			}
			return list;
		}

		private static Dictionary<string, object> ResearchSnapshot(PlayerResearchState state)
		{
			var owners = new List<object>();
			foreach (var e in state.Model.Entries())
			{
				var ti = state.ActiveInstanceOf(e.Key);
				owners.Add(new Dictionary<string, object>
				{
					["owner"] = e.Key,
					["name"] = PerPlayerOwnership.NameOf(e.Key),
					["target"] = e.Value,
					["active"] = ti?.tech?.Id ?? string.Empty,
					["percent"] = PlayerResearchState.Percent(ti),
					["queue"] = state.Model.Queue(e.Key, state.Tree),
				});
			}
			var worlds = new List<object>();
			if (ClusterManager.Instance != null)
				foreach (var world in ClusterManager.Instance.WorldContainers)
					if (world != null && !world.IsModuleInterior)
						worlds.Add(new Dictionary<string, object> { ["world"] = world.id, ["owner"] = PerPlayerOwnership.OwnerOfWorld(world.id) ?? string.Empty, ["route"] = state.RouteOwner(world.id) });
			var vanilla = global::Research.Instance;
			return new Dictionary<string, object>
			{
				["host"] = MultiplayerSession.IsHost,
				["mode"] = state.Model.Mode.ToString(),
				["authority"] = state.IsAuthority,
				["local"] = PerPlayerOwnership.LocalKey,
				["display"] = state.DisplayOwner(),
				["default"] = state.DefaultOwner(),
				["migrated"] = state.Migrated,
				["migratedTo"] = state.MigratedTo,
				["migratedTech"] = state.MigratedTech,
				["routed"] = state.RoutedCalls,
				["dropped"] = state.DroppedCalls,
				["vanillaTarget"] = vanilla.GetTargetResearch()?.tech?.Id ?? string.Empty,
				["vanillaActive"] = vanilla.GetActiveResearch()?.tech?.Id ?? string.Empty,
				["owners"] = owners,
				["worlds"] = worlds,
				["screenText"] = state.IsPerPlayer ? ResearchUi.BuildText(state) : string.Empty,
			};
		}

		// ---- schedules --------------------------------------------------------------------------------

		private static Dictionary<string, object> ScheduleSnapshot(PlayerScheduleState state)
		{
			var schedules = new List<object>();
			var list = ScheduleManager.Instance.schedules;
			for (int i = 0; i < list.Count; i++)
			{
				var s = list[i];
				var dupes = new List<object>();
				foreach (var r in s.GetAssigned())
				{
					var d = r?.Get();
					if (d == null)
						continue;
					int world = d.gameObject.GetMyWorldId();
					bool bionic = d.TryGetComponent<MinionIdentity>(out var mi) && mi.model == GameTags.Minions.Models.Bionic;
					dupes.Add(new Dictionary<string, object> { ["name"] = d.GetProperName(), ["world"] = world, ["owner"] = PerPlayerOwnership.OwnerOfWorld(world) ?? string.Empty, ["bionic"] = bionic });
				}
				schedules.Add(new Dictionary<string, object>
				{
					["index"] = i,
					["name"] = s.name,
					["owner"] = state.OwnerOf(s) ?? string.Empty,
					["visible"] = ScheduleUi.IsVisible(s),
					["dupes"] = dupes,
				});
			}
			var homes = new List<object>();
			foreach (string owner in PerPlayerOwnership.HomeOwners())
				homes.Add(new Dictionary<string, object> { ["owner"] = owner, ["name"] = PerPlayerOwnership.NameOf(owner), ["home"] = state.HomeScheduleOf(owner)?.name ?? string.Empty });
			return new Dictionary<string, object>
			{
				["host"] = MultiplayerSession.IsHost,
				["mode"] = state.Mode.ToString(),
				["authority"] = state.IsAuthority,
				["local"] = PerPlayerOwnership.LocalKey,
				["view"] = ScheduleUi.CurrentView,
				["viewLabel"] = ScheduleUi.ViewLabel(),
				["migrated"] = state.Migrated,
				["migratedSplits"] = state.MigratedSplits,
				["mismatched"] = state.MismatchedEntries,
				["schedules"] = schedules,
				["owners"] = homes,
			};
		}

		private static string DescribeScreen()
		{
			var screen = ScheduleScreen.Instance;
			if (screen == null || screen.scheduleEntries == null)
				return "screen=none (open it once with the Schedule button)";
			var shown = new List<string>();
			foreach (var entry in screen.scheduleEntries)
				if (entry != null && entry.gameObject.activeSelf)
					shown.Add(entry.schedule?.name ?? "?");
			return $"screen label='{ScheduleUi.ViewLabel()}' shown={shown.Count}/{screen.scheduleEntries.Count} [{string.Join("; ", shown)}]";
		}

		// ---- players ----------------------------------------------------------------------------------

		/// <summary>me | unowned | world:N | a player key -> owner key ("" = unowned).</summary>
		private static bool TryWho(string text, out string who)
		{
			who = string.Empty;
			if (string.IsNullOrEmpty(text))
				return false;
			string lower = text.ToLowerInvariant();
			if (lower == "me")
			{
				who = PerPlayerOwnership.LocalKey;
				return who.Length > 0;
			}
			if (lower == UnownedWord)
				return true;
			if (lower.StartsWith("world:") && int.TryParse(lower.Substring(6), out int world))
			{
				if (ClusterManager.Instance == null || ClusterManager.Instance.GetWorld(world) == null)
					return false;
				who = PerPlayerOwnership.OwnerOfWorld(world) ?? string.Empty;
				return true;
			}
			return PlayerResearchModel.TryOwner(text, out who) && who.Length > 0;
		}

		private static string Who(string key) => key == ScheduleRules.ViewAll ? "all" : PlayerResearchState.Describe(key);
	}
}
