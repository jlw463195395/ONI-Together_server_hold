using System.Collections.Generic;
using System.Globalization;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.States;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Per-world printing pods (plan D4), saved with the colony next to <see cref="SharedUniverseState"/> on the SaveGame object
	/// (vanilla keeps <c>Immigration</c> there too). Every claimable home with a pod gets its own copy of vanilla's timer
	/// (<see cref="WorldImmigrationModel"/>); <see cref="WorldImmigrationPatches"/> routes <c>Immigration</c> reads and
	/// <c>EndImmigration</c> to the world of the pod whose code runs (or the active world for global UI).
	/// The mode is fixed when the loaded save is first used: a host or offline game applies its setting
	/// (<see cref="SharedUniverseSettings.PerWorldImmigration"/>, shared universe only; the start world inherits vanilla's
	/// global timer on the switch), a client takes what the host saved. Only the host ticks and ends timers; clients get
	/// every pod's time, availability and print count through <see cref="PrintingPodSyncer"/>.
	/// While per-world runs, the start world's timer is mirrored into vanilla's global fields, so a save opened without
	/// the mod, or with the setting off, continues from the start world. Saves loaded without the mod skip this component.
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public class WorldImmigrationState : KMonoBehaviour
	{
		public static WorldImmigrationState Instance { get; private set; }

		/// <summary>Sim200ms ticks between scans for homes that have no timer yet (about 5 s).</summary>
		private const int TrackEveryTicks = 25;

		[Serialize] internal int dataVersion;
		[Serialize] internal int mode;
		[Serialize] internal List<int> worldIds = new List<int>();
		[Serialize] internal List<float> timeRemaining = new List<float>();
		[Serialize] internal List<int> spawnIdx = new List<int>();
		[Serialize] internal List<int> availableWorldIds = new List<int>();

		private ImmigrationSaveData _saved;
		private bool _resolved;
		private bool _mirrored;
		private float _mirroredTime;
		private int _trackCountdown;
		private readonly HashSet<int> _running = new HashSet<int>();
		private readonly List<int> _becameAvailable = new List<int>();
		private System.Func<int, bool> _isRunning;

		public WorldImmigrationModel Model { get; } = new WorldImmigrationModel();
		public ImmigrationSchedule Schedule { get; private set; } = new ImmigrationSchedule(null, null);
		public bool IsResolved => _resolved;
		/// <summary>Host or offline game: ticks and ends the timers. False on a client (it copies the host's values).</summary>
		public bool IsAuthority { get; private set; }
		public int StartWorldId { get; private set; } = -1;
		/// <summary>The start world inherited vanilla's global timer when this save was resolved.</summary>
		public bool MigratedStartWorld { get; private set; }
		/// <summary>Vanilla's global timer as the save loaded it, before any migration or mirror (harness, logs).</summary>
		public float LoadedGlobalTime { get; private set; }
		public bool LoadedGlobalAvailable { get; private set; }
		public int LoadedGlobalSpawnIdx { get; private set; }
		/// <summary>This component's data as the save loaded it (null: new game, or a save written before per-world pods).</summary>
		public ImmigrationSaveData SavedData => _saved;

		/// <summary>True once resolved in per-world mode (resolves on first use; false while the game is not ready yet).</summary>
		public bool IsPerWorld => (_resolved || TryResolve()) && Model.Mode == ImmigrationMode.PerWorld;

		public override void OnPrefabInit()
		{
			base.OnPrefabInit();
			Instance = this;
			_isRunning = id => _running.Contains(id);
			// Options locked for the previous save's pods must not show up on this save's pods.
			ONI_Together.Patches.GamePatches.ImmigrantScreenPatch.ResetForNewSave();
		}

		public override void OnCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnCleanUp();
		}

		// A scene change (quit, client reload) skips OnCleanUp.
		public override void OnForcedCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnForcedCleanUp();
		}

		[System.Runtime.Serialization.OnDeserialized]
		private void OnDeserialized()
		{
			if (SingleWorldRollbackService.IsSplicingSave)
				return;
			_saved = new ImmigrationSaveData
			{
				Version = dataVersion,
				Mode = mode,
				WorldIds = worldIds,
				TimeRemaining = timeRemaining,
				SpawnIdx = spawnIdx,
				AvailableWorldIds = availableWorldIds,
			};
		}

		[System.Runtime.Serialization.OnSerializing]
		private void OnSerializing()
		{
			if (SingleWorldRollbackService.IsSplicingSave)
				return;
			// Unresolved (no pod yet): the fields still hold what was loaded, or version 0 = migrate on the next load.
			if (!_resolved && !TryResolve())
				return;
			var data = Model.Capture();
			dataVersion = data.Version;
			mode = data.Mode;
			worldIds = data.WorldIds;
			timeRemaining = data.TimeRemaining;
			spawnIdx = data.SpawnIdx;
			availableWorldIds = data.AvailableWorldIds;
		}

		/// <summary>
		/// A joining client loads the host's save while disconnected: SaveHelper sets LoadingWorld and caches the server, and
		/// Game.OnSpawn reconnects from that cache (Connecting, Connected) before the session is active again.
		/// </summary>
		internal static bool IsClientRoleNow()
		{
			if (MultiplayerSession.IsHost)
				return false;
			if (MultiplayerSession.InActiveSession)
				return true;
			var state = GameClient.State;
			return GameClient.HasCachedConnection() || state == ClientState.LoadingWorld || state == ClientState.Connecting
				|| state == ClientState.Connected || state == ClientState.InGame;
		}

		private bool TryResolve()
		{
			if (_resolved)
				return true;
			var immigration = Immigration.Instance;
			var cluster = ClusterManager.Instance;
			if (immigration == null || cluster == null || Game.Instance == null || global::Components.Telepads.Count == 0)
				return false;
			var start = cluster.GetStartWorld();
			if (start == null)
				return false;

			Schedule = new ImmigrationSchedule(immigration.spawnInterval, immigration.spawnTable);
			StartWorldId = start.id;
			LoadedGlobalTime = immigration.timeBeforeSpawn;
			LoadedGlobalAvailable = immigration.bImmigrantAvailable;
			LoadedGlobalSpawnIdx = immigration.spawnIdx;
			IsAuthority = !IsClientRoleNow();
			var universe = SharedUniverseState.Instance;
			bool shared = universe != null && universe.IsSharedUniverse;
			var configured = ImmigrationRules.ConfiguredMode(shared, SharedUniverseSettings.PerWorldImmigration);
			var plan = ImmigrationRules.PlanLoad(IsAuthority, _saved, configured);
			foreach (string warning in Model.Restore(_saved))
				DebugConsole.LogWarning($"[SharedUniverse] Printing pod data: {warning}");
			Model.Mode = plan.Mode;
			_resolved = true;

			if (IsAuthority && plan.Mode == ImmigrationMode.PerWorld)
			{
				if (plan.MigrateStartWorld || !Model.IsTracked(StartWorldId))
				{
					Model.Set(StartWorldId, immigration.timeBeforeSpawn, immigration.bImmigrantAvailable, immigration.spawnIdx);
					MigratedStartWorld = true;
				}
				// This may run while the save is still spawning (a pod's meter): only use homes already known.
				TrackHomes(resolveHomes: false);
				Mirror();
			}
			DebugConsole.Log($"[SharedUniverse] Printing pods: {plan.Mode} ({(IsAuthority ? "host" : "client")}{(MigratedStartWorld ? ", start world took the global timer" : string.Empty)}) start=w{StartWorldId} schedule=[{Schedule.Describe()}] loadedGlobal=t{LoadedGlobalTime.ToString("0.#", CultureInfo.InvariantCulture)}/avail={LoadedGlobalAvailable}/idx={LoadedGlobalSpawnIdx} {DescribeWorlds()}");
			return true;
		}

		/// <summary>HOST/offline, per-world: vanilla Sim200ms for every home.</summary>
		public void HostTick(float dt)
		{
			AdoptVanillaTimeWrite();
			if (--_trackCountdown <= 0)
			{
				_trackCountdown = TrackEveryTicks;
				TrackHomes(resolveHomes: true);
			}
			RefreshRunning();
			_becameAvailable.Clear();
			Model.Tick(dt, _isRunning, _becameAvailable);
			foreach (int world in _becameAvailable)
				DebugConsole.Log($"[SharedUniverse] Printables available at the printing pod of w{world}.");
			Mirror();
		}

		/// <summary>EndImmigration for the world of the running pod (or the active world). Clients never end locally.</summary>
		public int EndCurrentWorld()
		{
			int world = WorldImmigration.CurrentWorld(this);
			if (!IsAuthority)
				return Schedule.PrintsFor(Model.Find(world)?.SpawnIdx ?? 0);
			if (WorldImmigration.ScopeWorld < 0)
				DebugConsole.LogWarning($"[SharedUniverse] EndImmigration outside a printing pod; ending w{world} (active or start world).");
			bool tracked = Model.End(world, Schedule, out int prints);
			var state = Model.Find(world);
			DebugConsole.Log(tracked
				? $"[SharedUniverse] Printing pod of w{world} printed or rejected; next printables in {state.TimeRemaining.ToString("0", CultureInfo.InvariantCulture)} s (print #{state.SpawnIdx})."
				: $"[SharedUniverse] EndImmigration for w{world}, which has no printing pod timer.");
			if (world == StartWorldId)
				Mirror();
			return prints;
		}

		/// <summary>
		/// HOST, after a committed claim (HomeClaimService.Process, one line): a newly printed starting crew restarts the home's
		/// timer at vanilla's first interval; a refused or rolled-back claim changes nothing.
		/// </summary>
		public static void OnHomeClaimed(int worldId, ClaimOutcome outcome, int crewSpawned)
		{
			var state = Instance;
			if (!ClaimOutcomes.IsAccepted(outcome) || state == null || !state.IsPerWorld || !state.IsAuthority)
				return;
			if (ImmigrationRules.RestartsOnClaim(outcome, crewSpawned))
			{
				state.Model.Restart(worldId, state.Schedule);
				DebugConsole.Log($"[SharedUniverse] Printing pod timer of w{worldId} restarts at {state.Schedule.InitialInterval.ToString("0", CultureInfo.InvariantCulture)} s (new starting crew).");
			}
			else if (state.Model.Track(worldId, state.Schedule))
			{
				DebugConsole.Log($"[SharedUniverse] Printing pod timer for w{worldId} starts at the claim.");
			}
		}

		/// <summary>HOST/offline: a pod spawned (load or new game); its home gets a timer even before the game runs.</summary>
		public static void OnPodSpawned(Telepad pad)
		{
			var state = Instance;
			var universe = SharedUniverseState.Instance;
			if (pad == null || state == null || universe == null || !state.IsPerWorld || !state.IsAuthority)
				return;
			int world = pad.GetMyWorldId();
			if (universe.Model.ClaimableResolved && universe.Model.Claims.IsClaimable(world) && state.Model.Track(world, state.Schedule))
				DebugConsole.Log($"[SharedUniverse] Printing pod timer for w{world} at {state.Schedule.InitialInterval.ToString("0", CultureInfo.InvariantCulture)} s ({(state.Participates(world) ? "running" : "halted until claimed")}).");
		}

		/// <summary>
		/// HOST: a client reported Ready. Pod values are sent only when they change, and a client drops them while it loads,
		/// so resend every pod's state (a few bytes per home) to make sure the newcomer has the current printables.
		/// </summary>
		public static void OnClientReady()
		{
			var state = Instance;
			if (state == null || !state.IsPerWorld || !MultiplayerSession.IsHostInSession)
				return;
			foreach (var pod in PrintingPodSyncer.All)
				if (pod != null)
					pod.MarkAllDirty();
		}

		/// <summary>HOST test command: sets a world's remaining time (it still runs only while claimed and its pod works).</summary>
		public bool SetTime(int worldId, float seconds)
		{
			if (!Model.SetTimeRemaining(worldId, seconds))
				return false;
			if (worldId == StartWorldId)
				Mirror();
			return true;
		}

		public bool Participates(int worldId)
		{
			return ImmigrationRules.Participates(worldId, SharedUniverseState.Instance?.Model.Claims, StartWorldId, SharedUniverseSettings.IsDedicatedServer);
		}

		public bool IsRunning(int worldId) => _running.Contains(worldId);

		/// <summary>CLIENT: copies one of the host's pod values in (tracking the world on first sight).</summary>
		public void ApplyHost(int worldId, float? time, bool? available, int? printIndex)
		{
			if (worldId < 0)
				return;
			Model.Track(worldId, Schedule);
			if (time.HasValue)
				Model.SetTimeRemaining(worldId, time.Value);
			if (available.HasValue)
				Model.SetAvailable(worldId, available.Value);
			if (printIndex.HasValue)
				Model.SetSpawnIdx(worldId, printIndex.Value);
		}

		public string DescribeWorlds()
		{
			var parts = new List<string>();
			foreach (var world in Model.Worlds)
				parts.Add($"{world}{(IsAuthority && Model.Mode == ImmigrationMode.PerWorld ? (Participates(world.WorldId) ? " takes part" : " halted") : string.Empty)}");
			return "[" + string.Join("; ", parts) + "]";
		}

		/// <param name="resolveHomes">Let SharedUniverseState scan the cluster for its homes first (only once the game runs).</param>
		private void TrackHomes(bool resolveHomes)
		{
			var universe = SharedUniverseState.Instance;
			if (universe == null)
				return;
			if (resolveHomes)
				universe.EnsureClaimableWorldsResolved();
			if (!universe.Model.ClaimableResolved)
				return;
			foreach (int id in ImmigrationRules.TrackedHomes(universe.Model.Claims.GetClaimableWorlds(), HasPod))
				if (Model.Track(id, Schedule))
					DebugConsole.Log($"[SharedUniverse] Printing pod timer for w{id} at {Schedule.InitialInterval.ToString("0", CultureInfo.InvariantCulture)} s ({(Participates(id) ? "running" : "halted until claimed")}).");
		}

		private static bool HasPod(int worldId) => GameUtil.GetTelepad(worldId) != null;

		private void RefreshRunning()
		{
			_running.Clear();
			var claims = SharedUniverseState.Instance?.Model.Claims;
			bool dedicated = SharedUniverseSettings.IsDedicatedServer;
			foreach (Telepad pad in global::Components.Telepads.Items)
			{
				if (pad == null)
					continue;
				int world = pad.GetMyWorldId();
				if (!Model.IsTracked(world))
					continue;
				if (WorldTimelineService.IsWorldPaused(world))
					continue;
				// Vanilla IsHalted: only a pod with an operational Operational component keeps immigration going.
				var operational = pad.GetComponent<Operational>();
				bool works = operational != null && operational.IsOperational;
				if (ImmigrationRules.IsRunning(ImmigrationRules.Participates(world, claims, StartWorldId, dedicated), works))
					_running.Add(world);
			}
		}

		private void Mirror()
		{
			var immigration = Immigration.Instance;
			var start = Model.Find(StartWorldId);
			if (immigration == null || start == null)
				return;
			immigration.timeBeforeSpawn = start.TimeRemaining;
			immigration.bImmigrantAvailable = start.Available;
			immigration.spawnIdx = start.SpawnIdx;
			_mirroredTime = start.TimeRemaining;
			_mirrored = true;
		}

		/// <summary>Vanilla's printing pod dev tool writes the global field ("Activate now"): apply it to the active world.</summary>
		private void AdoptVanillaTimeWrite()
		{
			var immigration = Immigration.Instance;
			if (!_mirrored || immigration == null || immigration.timeBeforeSpawn == _mirroredTime)
				return;
			int world = WorldImmigration.CurrentWorld(this);
			float seconds = immigration.timeBeforeSpawn;
			_mirrored = false;
			if (Model.SetTimeRemaining(world, seconds))
				DebugConsole.Log($"[SharedUniverse] Printing pod timer of w{world} set to {seconds.ToString("0.#", CultureInfo.InvariantCulture)} s through vanilla's global timer.");
		}
	}
}
