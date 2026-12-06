using System.Collections.Generic;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Social;
using Shared.SharedUniverse;
using PER_PLAYER = ONI_Together.STRINGS.UI.PER_PLAYER;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// M6 per-player schedules, saved on the SaveGame object (owner key per schedule index + names to re-align). The
	/// schedule list itself stays vanilla's and is synced as before (index-based packets); this adds an owner per schedule:
	/// <list type="bullet">
	/// <item>the schedule screen shows the viewed player's schedules (<see cref="ScheduleUi"/>; a button switches player);</item>
	/// <item>a claimed home gets "&lt;player&gt;'s Schedule" and its duplicants (<see cref="OnHomeClaimed"/>); duplicants that
	/// arrive later go to the home schedule of their world's owner (<see cref="PlayerSchedulePatches"/>);</item>
	/// <item>the first per-player run of an old save gives each shared schedule to the player with most duplicants in it
	/// and copies it for every other player who has duplicants there (<see cref="ScheduleRules.PlanMigration"/>).</item>
	/// </list>
	/// Ownership is gameplay state, not a permission: everyone may still edit every schedule.
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public class PlayerScheduleState : KMonoBehaviour
	{
		public static PlayerScheduleState Instance { get; private set; }

		[Serialize] private int dataVersion;
		[Serialize] private int mode;
		[Serialize] private List<string> ownerKeys = new List<string>();
		[Serialize] private List<string> scheduleNames = new List<string>();

		private ScheduleSaveData _saved;
		private bool _resolved;
		private bool _migrationDue;
		private readonly Dictionary<Schedule, string> _owners = new Dictionary<Schedule, string>();

		public ScheduleMode Mode { get; private set; } = ScheduleMode.Shared;
		public bool IsResolved => _resolved;
		public bool IsAuthority { get; private set; }
		public bool Migrated { get; private set; }
		public int MigratedSplits { get; private set; }
		public int MismatchedEntries { get; private set; }

		public bool IsPerPlayer => (_resolved || TryResolve()) && Mode == ScheduleMode.PerPlayer;

		public static bool Active => Instance != null && Instance.IsPerPlayer;

		private static List<Schedule> Schedules => ScheduleManager.Instance != null ? ScheduleManager.Instance.schedules : null;

		public override void OnPrefabInit()
		{
			base.OnPrefabInit();
			Instance = this;
		}

		public override void OnCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnCleanUp();
		}

		public override void OnForcedCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnForcedCleanUp();
		}

		[System.Runtime.Serialization.OnDeserialized]
		private void OnDeserialized()
		{
			_saved = new ScheduleSaveData { Version = dataVersion, Mode = mode, OwnerKeys = ownerKeys, ScheduleNames = scheduleNames };
		}

		[System.Runtime.Serialization.OnSerializing]
		private void OnSerializing()
		{
			if (!_resolved && !TryResolve())
				return;
			var data = ScheduleRules.Capture(Mode, OwnersByIndex(), Names());
			dataVersion = data.Version;
			mode = data.Mode;
			ownerKeys = data.OwnerKeys;
			scheduleNames = data.ScheduleNames;
		}

		private bool TryResolve()
		{
			if (_resolved)
				return true;
			var manager = ScheduleManager.Instance;
			var universe = SharedUniverseState.Instance;
			if (manager == null || !manager.isSpawned || universe == null || Game.Instance == null)
				return false;
			IsAuthority = !WorldImmigrationState.IsClientRoleNow();
			var configured = ScheduleRules.ConfiguredMode(universe.IsSharedUniverse, SharedUniverseSettings.PerPlayerSchedules);
			bool migrate = ScheduleRules.PlanLoad(IsAuthority, _saved, configured, out var planned);
			Mode = planned;
			var owners = ScheduleRules.AlignSaved(Names(), _saved);
			var list = Schedules;
			for (int i = 0; i < owners.Count && i < list.Count; i++)
				SetOwnerLocal(list[i], owners[i], refresh: false);
			_resolved = true;
			_migrationDue = IsAuthority && migrate && Mode == ScheduleMode.PerPlayer;
			DebugConsole.Log($"[PerPlayer] Schedules: {Mode} ({(IsAuthority ? "host" : "client")}{(_migrationDue ? ", migration due" : string.Empty)}) {Describe()}");
			return true;
		}

		// ---- owners ---------------------------------------------------------------------------------

		public string OwnerOf(Schedule schedule) => schedule != null && _owners.TryGetValue(schedule, out string owner) ? owner : null;

		public void SetOwnerLocal(Schedule schedule, string owner, bool refresh = true)
		{
			if (schedule == null)
				return;
			string key = ScheduleRules.Clean(owner);
			if (key == null)
				_owners.Remove(schedule);
			else
				_owners[schedule] = key;
			if (refresh)
				ScheduleUi.Refresh();
		}

		public List<string> OwnersByIndex()
		{
			var owners = new List<string>();
			var list = Schedules;
			if (list != null)
				foreach (var s in list)
					owners.Add(OwnerOf(s));
			return owners;
		}

		private static List<string> Names()
		{
			var names = new List<string>();
			var list = Schedules;
			if (list != null)
				foreach (var s in list)
					names.Add(s?.name ?? string.Empty);
			return names;
		}

		/// <summary>The owner's home schedule (their lowest-index one), or null.</summary>
		public Schedule HomeScheduleOf(string owner)
		{
			int index = ScheduleRules.HomeSchedule(OwnersByIndex(), owner);
			var list = Schedules;
			return index >= 0 && list != null && index < list.Count ? list[index] : null;
		}

		/// <summary>HOST: returns or creates an owner-tagged 72-block Bionic schedule so bionics stay isolated per player.</summary>
		public Schedule GetOrCreateBionicSchedule(string owner)
		{
			string cleanOwner = ScheduleRules.Clean(owner);
			var list = Schedules;
			if (cleanOwner == null || list == null)
				return null;

			for (int i = 0; i < list.Count; i++)
			{
				var s = list[i];
				if (s != null && OwnerOf(s) == cleanOwner && s.isDefaultForBionics)
					return s;
			}

			// Ensure the owner has an organic 24-block home schedule at a LOWER index first so
			// HomeScheduleOf(owner) never picks this 72-block Bionic schedule for organic duplicants!
			if (HomeScheduleOf(cleanOwner) == null)
			{
				var defaultBlocks = Schedule.GetScheduleBlocksFromGroupDefaults(Db.Get().ScheduleGroups.allGroups);
				CreateSchedule(string.Format(PER_PLAYER.SCHEDULE_NAME_FORMAT, PerPlayerOwnership.NameOf(cleanOwner)), defaultBlocks, alarm: true, owner: cleanOwner);
			}

			var groups = Db.Get().ScheduleGroups;
			var blocks = new List<ScheduleBlock>(72);
			for (int day = 0; day < 3; day++)
				blocks.AddRange(Schedule.GetScheduleBlocksFromGroupDefaults(groups.allGroups));
			for (int i = 0; i < blocks.Count; i++)
				blocks[i] = new ScheduleBlock(groups.Worktime.Name, groups.Worktime.Id);
			for (int j = 1; j <= 6 && blocks.Count - j >= 0; j++)
				blocks[blocks.Count - j] = new ScheduleBlock(groups.Sleep.Name, groups.Sleep.Id);
			for (int k = 7; k <= 12 && blocks.Count - k >= 0; k++)
				blocks[blocks.Count - k] = new ScheduleBlock(groups.Recreation.Name, groups.Recreation.Id);

			string baseName = global::STRINGS.UI.SCHEDULESCREEN.SCHEDULE_NAME_DEFAULT_BIONIC.ToString();
			string name = string.Format(PER_PLAYER.SCHEDULE_COPY_FORMAT, PerPlayerOwnership.NameOf(cleanOwner), baseName);
			var created = CreateSchedule(name, blocks, alarm: true, owner: cleanOwner, isDefaultForBionics: true);
			BroadcastFull();
			return created;
		}

		/// <summary>A schedule holds a duplicant on a world <paramref name="owner"/> owns.</summary>
		public static bool HoldsDupeOf(Schedule schedule, string owner)
		{
			if (schedule == null || string.IsNullOrEmpty(owner))
				return false;
			foreach (var r in schedule.GetAssigned())
			{
				var dupe = r?.Get();
				if (dupe != null && PerPlayerOwnership.OwnerOf(dupe.gameObject) == owner)
					return true;
			}
			return false;
		}

		/// <summary>AddSchedule/DuplicateSchedule postfix (every peer): the owner of a new schedule; returns it for the packet.</summary>
		public string OnScheduleAdded(Schedule schedule)
		{
			string owner = ScheduleAddPacket.IsApplying ? ScheduleAddPacket.ApplyingOwner : (ScheduleUi.CreatingFromScreen ? ScheduleUi.OwnerForNewSchedule() : null);
			SetOwnerLocal(schedule, owner);
			return ScheduleRules.Clean(owner) ?? string.Empty;
		}

		// ---- host -----------------------------------------------------------------------------------

		/// <summary>HOST: once per frame while the game runs (ScheduleManager.Sim33ms): the old-save migration.</summary>
		public void HostTick()
		{
			if (!IsPerPlayer || !_migrationDue || !IsAuthority)
				return;
			RunMigration();
		}

		/// <summary>HOST: gives ownerless schedules owners and copies shared ones per player (see the class summary).</summary>
		public string RunMigration()
		{
			_migrationDue = false;
			var list = Schedules;
			if (list == null || !IsAuthority)
				return "no schedules or not the host";
			var schedules = new List<Schedule>(list);
			var facts = new List<ScheduleFacts>();
			var dupes = new List<List<Schedulable>>();
			foreach (var s in schedules)
			{
				var f = new ScheduleFacts { Owner = OwnerOf(s) };
				var members = new List<Schedulable>();
				foreach (var r in s.GetAssigned())
				{
					var dupe = r?.Get();
					members.Add(dupe);
					f.DupeOwners.Add(dupe != null ? PerPlayerOwnership.OwnerOf(dupe.gameObject) : null);
				}
				facts.Add(f);
				dupes.Add(members);
			}
			var plan = ScheduleRules.PlanMigration(facts);
			for (int i = 0; i < schedules.Count && i < plan.Owners.Count; i++)
				SetOwnerLocal(schedules[i], plan.Owners[i], refresh: false);
			int moved = 0;
			foreach (var split in plan.Splits)
			{
				var source = schedules[split.SourceIndex];
				string name = string.Format(PER_PLAYER.SCHEDULE_COPY_FORMAT, PerPlayerOwnership.NameOf(split.NewOwner), source.name);
				var copy = CreateSchedule(name, source.GetBlocks(), source.alarmActivated, split.NewOwner);
				foreach (int d in split.Dupes)
					if (Move(dupes[split.SourceIndex][d], copy, broadcast: true))
						moved++;
			}
			Migrated = true;
			MigratedSplits = plan.Splits.Count;
			BroadcastFull();
			ScheduleUi.Refresh();
			string line = $"migrated {schedules.Count} schedules: {plan.Splits.Count} copies, {moved} duplicants moved; {Describe()}";
			DebugConsole.Log($"[PerPlayer] Schedules {line}");
			return line;
		}

		/// <summary>
		/// HOST, after a committed claim: the claimer gets a home schedule (a copy of the one most duplicants there use, else
		/// vanilla's default timetable) and every duplicant on the home moves into it. The crew printed for the claim spawns a
		/// frame later and goes there through the OnAddDupe patch.
		/// </summary>
		public static void OnHomeClaimed(int worldId, string key, ClaimOutcome outcome)
		{
			var state = Instance;
			if (!ClaimOutcomes.IsAccepted(outcome) || state == null || !state.IsPerPlayer || !state.IsAuthority || ScheduleRules.Clean(key) == null)
				return;
			var residents = new List<Schedulable>();
			var bionicResidents = new List<Schedulable>();
			var usage = new Dictionary<Schedule, int>();
			foreach (var minion in global::Components.LiveMinionIdentities.GetWorldItems(worldId))
			{
				if (minion == null)
					continue;
				var dupe = minion.GetComponent<Schedulable>();
				if (dupe == null)
					continue;
				if (minion.model == GameTags.Minions.Models.Bionic)
				{
					bionicResidents.Add(dupe);
					continue;
				}
				residents.Add(dupe);
				var current = dupe.GetSchedule();
				if (current != null && !current.isDefaultForBionics)
					usage[current] = usage.TryGetValue(current, out int n) ? n + 1 : 1;
			}
			var home = state.HomeScheduleOf(key);
			string how = "kept";
			if (home == null)
			{
				Schedule template = null;
				foreach (var pair in usage)
					if (template == null || pair.Value > usage[template])
						template = pair.Key;
				if (template != null && state.OwnerOf(template) == null && OnlyHolds(template, residents))
				{
					// The colony's own shared schedule (the worldgen crew's "Default Schedule"): the claimer takes it over.
					state.SetOwnerLocal(template, key);
					home = template;
					how = "adopted";
				}
				else
				{
					var blocks = template != null ? template.GetBlocks() : Schedule.GetScheduleBlocksFromGroupDefaults(Db.Get().ScheduleGroups.allGroups);
					home = state.CreateSchedule(string.Format(PER_PLAYER.SCHEDULE_NAME_FORMAT, PerPlayerOwnership.NameOf(key)), blocks, template?.alarmActivated ?? true, key);
					how = "created";
				}
			}
			int moved = 0;
			foreach (var dupe in residents)
				if (state.Move(dupe, home, broadcast: true))
					moved++;
			if (bionicResidents.Count > 0)
			{
				var bionicSchedule = state.GetOrCreateBionicSchedule(key);
				if (bionicSchedule != null)
				{
					foreach (var bDupe in bionicResidents)
						if (state.Move(bDupe, bionicSchedule, broadcast: true))
							moved++;
				}
			}
			state.BroadcastFull();
			DebugConsole.Log($"[PerPlayer] Home w{worldId} of {PlayerKey.Abbreviate(key)}: schedule '{home.name}' {how}, {moved} duplicants moved in.");
		}

		/// <summary>Every duplicant assigned to the schedule is one of <paramref name="residents"/>.</summary>
		private static bool OnlyHolds(Schedule schedule, List<Schedulable> residents)
		{
			foreach (var r in schedule.GetAssigned())
			{
				var dupe = r?.Get();
				if (dupe != null && !residents.Contains(dupe))
					return false;
			}
			return true;
		}

		/// <summary>Adds a schedule with these blocks and owner here and on every other peer.</summary>
		public Schedule CreateSchedule(string name, List<ScheduleBlock> blocks, bool alarm, string owner, bool isDefaultForBionics = false)
		{
			var copy = new List<ScheduleBlock>();
			foreach (var b in blocks)
				copy.Add(new ScheduleBlock(b.name, b.GroupId));
			var schedule = new Schedule(name, copy, alarm);
			schedule.isDefaultForBionics = isDefaultForBionics;
			ScheduleManager.Instance.schedules.Add(schedule);
			SetOwnerLocal(schedule, owner, refresh: false);
			RaiseSchedulesChanged();
			if (MultiplayerSession.InActiveSession)
			{
				PacketSender.SendToAllOtherPeers(new ScheduleAddPacket
				{
					Name = name,
					Blocks = copy,
					AlarmActivated = alarm,
					Duplicated = true,
					OwnerKey = ScheduleRules.Clean(owner) ?? string.Empty,
					IsDefaultForBionics = isDefaultForBionics
				});
			}
			return schedule;
		}

		/// <summary>Moves a duplicant; <paramref name="broadcast"/> false keeps the assignment packet local (peers decide alike).</summary>
		public bool Move(Schedulable dupe, Schedule to, bool broadcast)
		{
			if (dupe == null || to == null)
				return false;
			var from = dupe.GetSchedule();
			if (from == to)
				return false;
			bool previous = ScheduleAssignmentPacket.IsApplying;
			if (!broadcast)
				ScheduleAssignmentPacket.IsApplying = true;
			try
			{
				from?.Unassign(dupe);
				to.Assign(dupe);
			}
			finally
			{
				ScheduleAssignmentPacket.IsApplying = previous;
			}
			return true;
		}

		/// <summary>Vanilla raises onSchedulesChanged only inside ScheduleManager; the screen rebuilds its entries on it.</summary>
		public static void RaiseSchedulesChanged()
		{
			var manager = ScheduleManager.Instance;
			if (manager == null)
				return;
			var field = HarmonyLib.AccessTools.Field(typeof(ScheduleManager), "onSchedulesChanged");
			if (field?.GetValue(manager) is System.Action<List<Schedule>> handler)
				handler(manager.schedules);
		}

		public ScheduleOwnershipSnapshot BuildSnapshot(bool full, int onlyIndex = -1)
		{
			var s = new ScheduleOwnershipSnapshot { Mode = Mode, Full = full };
			var list = Schedules;
			if (list == null)
				return s;
			for (int i = 0; i < list.Count; i++)
				if (full || i == onlyIndex)
					s.Entries.Add(new ScheduleOwnershipSnapshot.Entry { Index = i, OwnerKey = OwnerOf(list[i]) ?? string.Empty, Name = list[i]?.name ?? string.Empty });
			return s;
		}

		public void BroadcastFull()
		{
			if (IsAuthority && MultiplayerSession.IsHostInSession)
				PacketSender.SendToAllClients(new ScheduleOwnershipPacket { Snapshot = BuildSnapshot(true) });
		}

		/// <summary>HOST: a client became ready (after a pending migration, so it gets the final owners).</summary>
		public static void OnClientReady(ulong connectionId)
		{
			var state = Instance;
			if (state == null || !MultiplayerSession.IsHostInSession || !state.IsPerPlayer)
				return;
			if (state._migrationDue)
				state.RunMigration();
			PacketSender.SendToPlayer(connectionId, new ScheduleOwnershipPacket { Snapshot = state.BuildSnapshot(true) });
		}

		/// <summary>Any peer: sets one schedule's owner here and tells the others.</summary>
		public string SetOwner(int index, string owner)
		{
			var list = Schedules;
			if (list == null || index < 0 || index >= list.Count)
				return $"no schedule #{index}";
			SetOwnerLocal(list[index], owner);
			if (MultiplayerSession.InActiveSession)
				PacketSender.SendToAllOtherPeers(new ScheduleOwnershipPacket { Snapshot = BuildSnapshot(false, index) });
			return $"#{index} '{list[index].name}' -> {(OwnerOf(list[index]) is string o ? PlayerKey.Abbreviate(o) : "shared")}";
		}

		/// <summary>Owners from another peer (full list from the host, or one changed entry).</summary>
		public void ApplyRemote(ScheduleOwnershipSnapshot s)
		{
			TryResolve();
			if (!IsAuthority)
				Mode = s.Mode;
			var list = Schedules;
			if (list == null)
				return;
			if (s.Full && !IsAuthority)
				foreach (var schedule in list)
					_owners.Remove(schedule);
			int callMismatches = 0;
			foreach (var e in s.Entries)
			{
				if (e.Index < 0 || e.Index >= list.Count || (e.Name.Length > 0 && UniverseInfo.Clip(list[e.Index]?.name) != e.Name))
				{
					MismatchedEntries++;
					callMismatches++;
					continue;
				}
				SetOwnerLocal(list[e.Index], e.OwnerKey, refresh: false);
			}
			if (callMismatches > 0)
				DebugConsole.LogWarning($"[PerPlayer] Schedule owners: {callMismatches} entries did not match a local schedule (total={MismatchedEntries}, {s.Describe()}).");
			ScheduleUi.Refresh();
		}

		public string Describe()
		{
			var parts = new List<string>();
			var list = Schedules;
			if (list != null)
				for (int i = 0; i < list.Count; i++)
				{
					string owner = OwnerOf(list[i]);
					parts.Add($"#{i} {list[i]?.name}={(owner != null ? PlayerKey.Abbreviate(owner) : "shared")} dupes={list[i]?.GetAssigned().Count ?? 0}");
				}
			return $"mode={Mode} migrated={Migrated}({MigratedSplits}) [{string.Join("; ", parts)}]";
		}
	}
}
