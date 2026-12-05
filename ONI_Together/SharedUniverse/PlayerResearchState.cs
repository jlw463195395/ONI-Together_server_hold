using System.Collections.Generic;
using System.Globalization;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.Architecture;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// M6 per-player research, saved on the SaveGame object next to <see cref="SharedUniverseState"/>. The pure model
	/// (<see cref="PlayerResearchModel"/>) keeps one target tech per player; progress stays in vanilla's per-tech
	/// <c>TechInstance</c>, so players who queue the same tech finish it together and unlocks stay shared.
	/// <list type="bullet">
	/// <item>Points: <see cref="PlayerResearchPatches"/> runs every research station's code inside <see cref="ResearchScope"/>
	/// (vanilla's active research swapped for the station world's owner's), and routes <c>AddResearchPoints</c> here.</item>
	/// <item>Vanilla's own queue mirrors the local player's target (host of a listen server, every client; a dedicated
	/// server mirrors the default owner), so the research screen shows your queue and vanilla saves it.</item>
	/// <item>The host owns the state and sends it with progress (<see cref="PlayerResearchStatePacket"/>); clients ask with
	/// <see cref="PlayerResearchRequestPacket"/> and copy what the host sends.</item>
	/// </list>
	/// Mode: <see cref="SharedUniverseSettings.PerPlayerResearch"/> in a shared universe, fixed when the save is first used;
	/// switching a save to per-player hands vanilla's queue to the start world's owner.
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public class PlayerResearchState : KMonoBehaviour
	{
		public static PlayerResearchState Instance { get; private set; }

		[Serialize] private int dataVersion;
		[Serialize] private int mode;
		[Serialize] private List<string> ownerKeys = new List<string>();
		[Serialize] private List<string> targetTechIds = new List<string>();

		private static readonly List<TechInstance> EmptyQueue = new List<TechInstance>();

		private ResearchSaveData _saved;
		private bool _resolved;
		private bool _inMirror;
		private bool _mirrorPending;
		private bool _broadcastPending;
		private bool _flushing;
		private bool _uiDirty;
		private int _defaultOwnerFrame = -1;
		private string _defaultOwnerCached = ResearchRouting.Unowned;
		private string _hostDefaultOwner = ResearchRouting.Unowned;
		private int _snapshotVersion;
		private int _lastAppliedVersion;
		private string _pendingLocalOwner;
		private string _pendingLocalTarget;
		private float _pendingLocalUntil;
		private readonly Dictionary<string, string> _hostNames = new Dictionary<string, string>(System.StringComparer.Ordinal);
		private readonly Dictionary<string, TechInstance> _activeCache = new Dictionary<string, TechInstance>(System.StringComparer.Ordinal);

		public PlayerResearchModel Model { get; } = new PlayerResearchModel();
		public GameTechTree Tree { get; } = new GameTechTree();
		public bool IsResolved => _resolved;
		public bool IsAuthority { get; private set; }
		public bool Migrated { get; private set; }
		public string MigratedTo { get; private set; } = string.Empty;
		public string MigratedTech { get; private set; } = string.Empty;
		public int RoutedCalls { get; private set; }
		public int DroppedCalls { get; private set; }
		public string LastRoutedOwner { get; private set; } = string.Empty;

		/// <summary>True while this class itself sets vanilla's queue (its SetActiveResearch postfix must not read it back).</summary>
		public static bool ApplyingMirror => Instance != null && Instance._inMirror;

		/// <summary>Resolved in per-player mode (resolves on first use; false until the game has spawned).</summary>
		public bool IsPerPlayer => (_resolved || TryResolve()) && Model.Mode == ResearchMode.PerPlayer;

		public static bool Active => Instance != null && Instance.IsPerPlayer;

		public override void OnPrefabInit()
		{
			base.OnPrefabInit();
			Instance = this;
		}

		public override void OnCleanUp()
		{
			if (Instance == this)
				Instance = null;
			ResearchScope.Reset();
			base.OnCleanUp();
		}

		public override void OnForcedCleanUp()
		{
			if (Instance == this)
				Instance = null;
			ResearchScope.Reset();
			base.OnForcedCleanUp();
		}

		[System.Runtime.Serialization.OnDeserialized]
		private void OnDeserialized()
		{
			_saved = new ResearchSaveData { Version = dataVersion, Mode = mode, OwnerKeys = ownerKeys, TargetTechIds = targetTechIds };
		}

		[System.Runtime.Serialization.OnSerializing]
		private void OnSerializing()
		{
			if (!_resolved && !TryResolve())
				return;
			var data = Model.Capture();
			dataVersion = data.Version;
			mode = data.Mode;
			ownerKeys = data.OwnerKeys;
			targetTechIds = data.TargetTechIds;
		}

		private bool TryResolve()
		{
			if (_resolved)
				return true;
			var research = Research.Instance;
			var universe = SharedUniverseState.Instance;
			if (research == null || !research.isSpawned || Game.Instance == null || universe == null || ClusterManager.Instance == null)
				return false;
			IsAuthority = !WorldImmigrationState.IsClientRoleNow();
			var configured = ResearchRules.ConfiguredMode(universe.IsSharedUniverse, SharedUniverseSettings.PerPlayerResearch);
			var plan = ResearchRules.PlanLoad(IsAuthority, _saved, configured);
			foreach (string warning in Model.Restore(_saved))
				DebugConsole.LogWarning($"[PerPlayer] Research save data: {warning}");
			Model.Mode = plan.Mode;
			_resolved = true;
			if (IsAuthority && plan.Migrate)
			{
				string target = research.GetTargetResearch()?.tech?.Id;
				string owner = ResearchRouting.MigrationOwner(SharedUniverseSettings.IsDedicatedServer, PerPlayerOwnership.StartWorldOwner(), PerPlayerOwnership.LocalKey);
				if (!string.IsNullOrEmpty(target))
					Model.SetTarget(owner, target);
				Migrated = true;
				MigratedTo = owner;
				MigratedTech = target ?? string.Empty;
			}
			if (Model.Mode == ResearchMode.PerPlayer)
			{
				Model.PruneCompleted(Tree);
				_mirrorPending = true;
			}
			DebugConsole.Log($"[PerPlayer] Research: {Model.Mode} ({(IsAuthority ? "host" : "client")}{(Migrated ? $", vanilla's queue '{MigratedTech}' went to {Describe(MigratedTo)}" : string.Empty)}) {Model.Describe(Tree)}");
			return true;
		}

		// ---- ownership ------------------------------------------------------------------------------

		/// <summary>Receiver of points from unclaimed worlds (host: listen host or first claimer; client: what the host said).</summary>
		public string DefaultOwner()
		{
			if (!IsAuthority)
				return _hostDefaultOwner;
			// Stations ask several times per frame; the registry and claims change far less often.
			if (_defaultOwnerFrame != UnityEngine.Time.frameCount)
			{
				_defaultOwnerFrame = UnityEngine.Time.frameCount;
				_defaultOwnerCached = ResearchRouting.DefaultOwner(SharedUniverseSettings.IsDedicatedServer, PerPlayerOwnership.LocalKey, PerPlayerOwnership.HomeOwnersInFirstSeenOrder());
			}
			return _defaultOwnerCached;
		}

		/// <summary>The queue vanilla shows here: the local player's, except on a dedicated server (the default owner's).</summary>
		public string DisplayOwner()
		{
			if (IsAuthority && SharedUniverseSettings.IsDedicatedServer)
				return DefaultOwner();
			return PerPlayerOwnership.LocalKey;
		}

		public string RouteOwner(int worldId)
		{
			string owner = ResearchRouting.RouteOwner(worldId, PerPlayerOwnership.OwnerOfWorld, null);
			return owner.Length > 0 ? owner : DefaultOwner();
		}

		public bool TryGetHostName(string key, out string name) => _hostNames.TryGetValue(key ?? string.Empty, out name);

		public static string Describe(string owner) => string.IsNullOrEmpty(owner) ? "unowned" : PlayerKey.Abbreviate(owner);

		/// <summary>The owner's current tech as vanilla's object (cached until the next change), or null.</summary>
		public TechInstance ActiveInstanceOf(string owner)
		{
			owner ??= ResearchRouting.Unowned;
			if (_activeCache.TryGetValue(owner, out var cached))
				return cached;
			TechInstance active = null;
			string id = Model.Active(owner, Tree);
			var tech = id != null ? Db.Get().Techs.TryGet(id) : null;
			if (tech != null && Research.Instance != null)
				active = Research.Instance.GetOrAdd(tech);
			_activeCache[owner] = active;
			return active;
		}

		private void Invalidate()
		{
			_activeCache.Clear();
			_defaultOwnerFrame = -1;
			_uiDirty = true;
		}

		// ---- host operations ------------------------------------------------------------------------

		/// <summary>HOST/offline: research points from a station of <paramref name="owner"/> (vanilla AddResearchPoints + CheckBuyResearch).</summary>
		public void AddPoints(string owner, string typeId, float points)
		{
			var research = Research.Instance;
			var ti = ActiveInstanceOf(owner);
			if (research == null || ti == null)
			{
				DroppedCalls++;
				return;
			}
			RoutedCalls++;
			LastRoutedOwner = owner ?? string.Empty;
			ti.progressInventory.AddResearchPoints(typeId, points);
			if (ti.tech.CanAfford(ti.progressInventory))
			{
				foreach (var cost in ti.tech.costsByResearchTypeID)
					ti.progressInventory.RemoveResearchPoints(cost.Key, cost.Value);
				ti.Purchased(); // -> PlayerResearchPatches: OnTechCompleted; ResearchCompletePatch tells the clients
				Game.Instance?.Trigger((int)GameHashes.ResearchComplete, ti.tech);
				ResearchScope.RefreshTop();
			}
			using (ResearchScope.Outer())
				research.NotifyResearchCenters(GameHashes.ResearchPointsChanged, null);
			_uiDirty = true;
			Flush();
		}

		/// <summary>HOST/offline: sets (or clears with an empty tech) an owner's target. Returns what happened.</summary>
		public string SetTargetFor(string owner, string techId)
		{
			if (!IsPerPlayer)
				return "global research mode";
			if (!IsAuthority)
				return "not the host";
			if (!string.IsNullOrEmpty(techId))
			{
				var tech = Db.Get().Techs.TryGet(techId);
				if (tech == null)
					return $"unknown tech '{techId}'";
				if (tech.IsComplete())
					return $"{techId} is already researched";
			}
			bool changed = Model.SetTarget(owner, techId);
			Invalidate();
			if (changed)
			{
				NotifyResearchCenters();
				DebugConsole.Log($"[PerPlayer] Research target of {Describe(owner)}: {(string.IsNullOrEmpty(techId) ? "cleared" : techId)}");
			}
			_broadcastPending = true;
			_mirrorPending = true;
			Flush();
			return changed ? "set" : "unchanged";
		}

		/// <summary>The local research screen changed vanilla's queue (vanilla SetActiveResearch postfix).</summary>
		public void OnLocalSelection(string target)
		{
			string owner = DisplayOwner();
			if (Model.TargetOf(owner) == (string.IsNullOrEmpty(target) ? null : target))
				return;
			if (IsAuthority)
			{
				SetTargetFor(owner, target);
				return;
			}
			string normalizedTarget = string.IsNullOrEmpty(target) ? null : target;
			Model.SetTarget(owner, normalizedTarget); // optimistic until host replies
			_pendingLocalOwner = owner;
			_pendingLocalTarget = normalizedTarget;
			_pendingLocalUntil = UnityEngine.Time.unscaledTime + 2.5f;
			Invalidate();
			NotifyResearchCenters();
			if (MultiplayerSession.InActiveSession)
				PacketSender.SendToHost(new PlayerResearchRequestPacket { SenderId = MultiplayerSession.LocalUserID, ForKey = owner, TechId = target ?? string.Empty });
			ResearchUi.Refresh();
		}

		/// <summary>A tech was purchased here (host: by <see cref="AddPoints"/>; client: from the host's packets).</summary>
		public void OnTechCompleted(Tech tech)
		{
			Invalidate();
			var done = Model.PruneCompleted(Tree);
			if (done.Count > 0)
				DebugConsole.Log($"[PerPlayer] Research {tech?.Id} finished the queue of {string.Join(", ", done.ConvertAll(Describe))}.");
			_mirrorPending = true;
			if (IsAuthority)
				_broadcastPending = true;
			Flush();
		}

		/// <summary>HOST, after a committed claim: the start world's claimer takes the unowned queue; routing may have changed.</summary>
		public static void OnHomeClaimed(int worldId, string key, ClaimOutcome outcome)
		{
			var state = Instance;
			if (!ClaimOutcomes.IsAccepted(outcome) || state == null || !state.IsPerPlayer || !state.IsAuthority)
				return;
			if (worldId == PerPlayerOwnership.StartWorldId() && state.Model.InheritUnowned(key))
				DebugConsole.Log($"[PerPlayer] {Describe(key)} took the start world and its research queue ({state.Model.TargetOf(key)}).");
			state.Invalidate();
			state.NotifyResearchCenters();
			state._broadcastPending = true;
			state._mirrorPending = true;
			state.Flush();
		}

		/// <summary>HOST: a client became ready; it gets the whole state.</summary>
		public static void OnClientReady(ulong connectionId)
		{
			var state = Instance;
			if (state == null || !state.IsPerPlayer || !MultiplayerSession.IsHostInSession)
				return;
			PacketSender.SendToPlayer(connectionId, new PlayerResearchStatePacket { Snapshot = state.BuildSnapshot() });
		}

		/// <summary>HOST: every owner's target and the points of every tech being researched.</summary>
		public PlayerResearchSnapshot BuildSnapshot()
		{
			var s = new PlayerResearchSnapshot { Version = ++_snapshotVersion, Mode = Model.Mode, DefaultOwner = DefaultOwner() };
			var techs = new HashSet<string>();
			foreach (var e in Model.Entries())
			{
				s.Entries.Add(new PlayerResearchSnapshot.Entry { OwnerKey = e.Key, OwnerName = PerPlayerOwnership.NameOf(e.Key), TargetTechId = e.Value });
				var ti = ActiveInstanceOf(e.Key);
				if (ti == null || !techs.Add(ti.tech.Id))
					continue;
				foreach (var cost in ti.tech.costsByResearchTypeID)
				{
					ti.progressInventory.PointsByTypeID.TryGetValue(cost.Key, out float points);
					s.Points.Add(new PlayerResearchSnapshot.Progress { TechId = ti.tech.Id, TypeId = cost.Key, Points = points });
				}
			}
			return s;
		}

		/// <summary>HOST: sends the state now (reliable after changes; unreliable for the periodic progress).</summary>
		public void Broadcast(bool reliable)
		{
			_broadcastPending = false;
			if (!MultiplayerSession.IsHostInSession)
				return;
			PacketSender.SendToAllClients(new PlayerResearchStatePacket { Snapshot = BuildSnapshot() }, reliable ? PacketSendMode.Reliable : PacketSendMode.Unreliable);
		}

		// ---- client ---------------------------------------------------------------------------------

		/// <summary>CLIENT: copies the host's state and progress, then mirrors the local player's target.</summary>
		public void ApplyHost(PlayerResearchSnapshot s)
		{
			if (s == null)
				return;
			if (s.Version > 0 && s.Version < _lastAppliedVersion)
				return;
			if (s.Version > 0)
				_lastAppliedVersion = s.Version;

			TryResolve();
			_resolved = true;
			_hostDefaultOwner = s.DefaultOwner ?? ResearchRouting.Unowned;
			_hostNames.Clear();
			foreach (var e in s.Entries)
				if (e.OwnerName.Length > 0)
					_hostNames[e.OwnerKey] = e.OwnerName;
			string before = Model.Mode + Model.Describe(null);
			Model.Mode = s.Mode;
			Model.ReplaceAll(s.Targets());

			// Guard an in-flight local target click against an earlier unreliable periodic snapshot arriving before host's reliable reply.
			if (!string.IsNullOrEmpty(_pendingLocalOwner))
			{
				string hostTarget = Model.TargetOf(_pendingLocalOwner);
				if (hostTarget == _pendingLocalTarget || UnityEngine.Time.unscaledTime >= _pendingLocalUntil)
				{
					_pendingLocalOwner = null;
					_pendingLocalTarget = null;
					_pendingLocalUntil = 0f;
				}
				else
				{
					Model.SetTarget(_pendingLocalOwner, _pendingLocalTarget);
				}
			}
			Invalidate();
			var research = Research.Instance;
			if (research != null)
			{
				foreach (var p in s.Points)
				{
					var tech = Db.Get().Techs.TryGet(p.TechId);
					if (tech == null || tech.IsComplete())
						continue;
					research.GetOrAdd(tech).progressInventory.PointsByTypeID[p.TypeId] = p.Points;
				}
			}
			if (before != Model.Mode + Model.Describe(null))
				NotifyResearchCenters();
			_mirrorPending = Model.Mode == ResearchMode.PerPlayer;
			Flush();
			ResearchUi.RefreshProgress();
			ResearchUi.Refresh();
		}

		// ---- vanilla queue mirror -------------------------------------------------------------------

		/// <summary>Runs the deferred mirror and broadcast once no station scope is open.</summary>
		public void Flush()
		{
			if (_inMirror || _flushing || ResearchScope.Depth > 0 || !(_mirrorPending || _broadcastPending || _uiDirty))
				return;
			_flushing = true;
			try
			{
				if (_mirrorPending)
				{
					_mirrorPending = false;
					Mirror();
				}
				if (_broadcastPending && IsAuthority)
					Broadcast(true);
				if (_uiDirty && ResearchUi.Refresh(throttled: true))
					_uiDirty = false;
			}
			finally
			{
				_flushing = false;
			}
		}

		/// <summary>Makes vanilla's queue the display owner's (same order as the model, so screen and stations agree).</summary>
		private void Mirror()
		{
			var research = Research.Instance;
			if (research == null || Model.Mode != ResearchMode.PerPlayer)
				return;
			string target = Model.TargetOf(DisplayOwner());
			var queue = ResearchQueues.Build(target, Tree);
			string have = research.GetTargetResearch()?.tech?.Id;
			string haveActive = research.GetActiveResearch()?.tech?.Id;
			string wantTarget = queue.Count > 0 ? target : null;
			string wantActive = queue.Count > 0 ? queue[0] : null;
			if (have == wantTarget && haveActive == wantActive && research.queuedTech.Count == queue.Count)
				return;
			_inMirror = true;
			try
			{
				ResearchUi.DeselectQueue();
				var tech = wantTarget != null ? Db.Get().Techs.TryGet(wantTarget) : null;
				research.SetActiveResearch(tech, true);
				if (tech != null && queue.Count > 0)
				{
					research.queuedTech.Clear();
					foreach (string id in queue)
					{
						var t = Db.Get().Techs.TryGet(id);
						if (t != null)
							research.queuedTech.Add(research.GetOrAdd(t));
					}
					research.activeResearch = research.queuedTech.Count > 0 ? research.queuedTech[0] : null;
				}
			}
			finally
			{
				_inMirror = false;
			}
		}

		/// <summary>Every station re-reads its owner's research (vanilla sends ActiveResearchChanged to each).</summary>
		public void NotifyResearchCenters()
		{
			var centers = new List<IResearchCenter>(global::Components.ResearchCenters.Items);
			using (ResearchScope.Outer())
			{
				foreach (var center in centers)
					if (center is KMonoBehaviour kmb && kmb != null)
						kmb.Trigger((int)GameHashes.ActiveResearchChanged, EmptyQueue);
			}
		}

		// ---- harness --------------------------------------------------------------------------------

		public string Describe()
		{
			if (Research.Instance == null)
				return "no game";
			if (!IsPerPlayer)
				return $"mode={Model.Mode} resolved={_resolved} vanilla={Research.Instance.GetTargetResearch()?.tech?.Id ?? "-"}/{Research.Instance.GetActiveResearch()?.tech?.Id ?? "-"}";
			var parts = new List<string>();
			foreach (var e in Model.Entries())
			{
				var ti = ActiveInstanceOf(e.Key);
				parts.Add($"{Describe(e.Key)}({PerPlayerOwnership.NameOf(e.Key)}) -> {e.Value} active={ti?.tech?.Id ?? "-"} {Percent(ti).ToString("0.#", CultureInfo.InvariantCulture)}% queue={string.Join(",", Model.Queue(e.Key, Tree))}");
			}
			return $"mode={Model.Mode} role={(IsAuthority ? "host" : "client")} local={Describe(PerPlayerOwnership.LocalKey)} display={Describe(DisplayOwner())} default={Describe(DefaultOwner())}"
				+ $" migrated={Migrated}{(Migrated ? $"({MigratedTech}->{Describe(MigratedTo)})" : string.Empty)} routed={RoutedCalls} dropped={DroppedCalls} last={Describe(LastRoutedOwner)}"
				+ $" vanilla={Research.Instance.GetTargetResearch()?.tech?.Id ?? "-"}/{Research.Instance.GetActiveResearch()?.tech?.Id ?? "-"} owners=[{string.Join("; ", parts)}]";
		}

		/// <summary>Percent of a tech's total cost already paid (0-100).</summary>
		public static float Percent(TechInstance ti)
		{
			if (ti?.tech == null)
				return 0f;
			float cost = 0f, have = 0f;
			foreach (var c in ti.tech.costsByResearchTypeID)
			{
				cost += c.Value;
				ti.progressInventory.PointsByTypeID.TryGetValue(c.Key, out float p);
				have += System.Math.Min(p, c.Value);
			}
			return cost > 0f ? 100f * have / cost : 0f;
		}
	}

	/// <summary>The game's tech tree for <see cref="ResearchQueues"/> (prerequisite ids cached per tech).</summary>
	public sealed class GameTechTree : ITechTree
	{
		private static readonly string[] None = new string[0];
		private readonly Dictionary<string, string[]> _prerequisites = new Dictionary<string, string[]>(System.StringComparer.Ordinal);

		private static Tech Get(string id) => string.IsNullOrEmpty(id) ? null : Db.Get().Techs.TryGet(id);

		public bool Exists(string techId) => Get(techId) != null;

		public int Tier(string techId) => Get(techId)?.tier ?? 0;

		public IReadOnlyList<string> Prerequisites(string techId)
		{
			if (_prerequisites.TryGetValue(techId, out var cached))
				return cached;
			var tech = Get(techId);
			if (tech == null || tech.requiredTech == null)
				return None;
			var ids = new string[tech.requiredTech.Count];
			for (int i = 0; i < ids.Length; i++)
				ids[i] = tech.requiredTech[i]?.Id ?? string.Empty;
			_prerequisites[techId] = ids;
			return ids;
		}

		public bool IsComplete(string techId) => Get(techId)?.IsComplete() ?? false;
	}
}
