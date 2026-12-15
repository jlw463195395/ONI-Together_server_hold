using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Social;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// HOST side of the claim flow: universe info for clients that became ready, claim requests from clients and from the
	/// listen-server host itself, validation (<see cref="HomeClaimRules"/>), crew printing (<see cref="StartingCrewSpawner"/>),
	/// the claim in <see cref="SharedUniverseState"/> (saved with the colony) and the broadcast result.
	/// Requests wait in <see cref="PendingClaimQueue{T}"/> while a player is joining: a client still loading would miss the
	/// crew's spawn packets and keep a save without them.
	/// </summary>
	internal static class HomeClaimService
	{
		internal sealed class PendingClaim
		{
			public ulong ConnectionId;
			public bool FromLocalHost;
			/// <summary>Key bound to the connection at the handshake (null if unknown).</summary>
			public string Key;
			/// <summary>Key the sender reported, used to address the answer when <see cref="Key"/> is null.</summary>
			public string ReportedKey;
			public string Name;
			public int RequestId;
			public int WorldId;
			public bool RandomCrew;
			public bool WellFormed = true;
			public List<ImmigrantOptionEntry> Crew;
		}

		public const int QueueCapacity = 16;
		public const double MaxQueuedSeconds = 300;

		private static readonly PendingClaimQueue<PendingClaim> _queue = new PendingClaimQueue<PendingClaim>(QueueCapacity);
		private static int _hostRequestId;

		public static int PendingCount => _queue.Count;

		private static double Now => Shared.Time.MonotonicClock.Seconds;

		public static bool IsSharedUniverse
		{
			get
			{
				var state = SharedUniverseState.Instance;
				return state != null && state.IsSharedUniverse;
			}
		}

		/// <summary>The current universe as clients see it (empty info when no save or not a shared universe).</summary>
		public static UniverseInfo BuildInfo()
		{
			var state = SharedUniverseState.Instance;
			if (state == null)
				return new UniverseInfo();
			state.EnsureClaimableWorldsResolved();
			var claims = state.Model.Claims;
			var facts = new List<HomeWorldFacts>();
			foreach (int id in claims.GetClaimableWorlds())
			{
				var f = GetFacts(id);
				if (f.HasValue)
					facts.Add(f.Value);
			}
			return UniverseInfo.Build(state.IsSharedUniverse, claims, state.Model.Players, facts);
		}

		internal static HomeWorldFacts? GetFacts(int worldId)
		{
			try
			{
				var cluster = ClusterManager.Instance;
				WorldContainer world = cluster != null ? cluster.GetWorld(worldId) : null;
				if (world == null)
					return null;
				var entity = world.GetComponent<ClusterGridEntity>();
				string display = entity != null ? entity.Name : world.worldName;
				bool pod = GameUtil.GetTelepad(worldId) != null;
				int live = global::Components.LiveMinionIdentities.GetWorldItems(worldId).Count;
				var state = SharedUniverseState.Instance;
				bool founded = state != null && state.Model.IsFounded(worldId);
				return new HomeWorldFacts(worldId, world.worldName, display, world.IsStartWorld, pod, live, world.IsDiscovered, founded);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[SharedUniverse] Could not read world {worldId}: {ex.Message}");
				return null;
			}
		}

		/// <summary>HOST: a client reported Ready (ClientReadyStatusPacket); it is in the game and can take the info.</summary>
		public static void OnClientReady(ulong connectionId)
		{
			if (!MultiplayerSession.IsHost || !IsSharedUniverse)
				return;
			EnsureListenHostHome("player ready");
			var info = BuildInfo();
			PacketSender.SendToPlayer(connectionId, new SharedUniverseInfoPacket { Info = info });
			DebugConsole.Log($"[SharedUniverse] Sent universe info to {connectionId}: {info.Describe()}");
			WorldImmigrationState.OnClientReady();
			PlayerResearchState.OnClientReady(connectionId);
			PlayerScheduleState.OnClientReady(connectionId);
			PlayerDefaultsState.OnClientReady(connectionId);
			PodMailState.OnClientReady(connectionId);
			WorldTimelineState.OnClientReady(connectionId);
			ProcessQueue();
		}

		/// <summary>HOST: a client's claim request.</summary>
		public static void OnRequest(HomeClaimRequestPacket packet)
		{
			if (!MultiplayerSession.IsHost)
				return;
			PlayerIdentityService.TryGetPlayerKey(packet.SenderId, out string key);
			string name = PlayerRegistry.DefaultDisplayName;
			if (key != null && PlayerIdentityService.Registry.TryGetPlayer(key, out var player))
				name = player.DisplayName;
			if (key != null && PlayerKey.TryNormalize(packet.PlayerKey, out string reported) && reported != key)
				DebugConsole.LogWarning($"[SharedUniverse] Connection {packet.SenderId} claims as {PlayerKey.Abbreviate(reported)} but is bound to {PlayerKey.Abbreviate(key)}; using the bound key.");

			var claim = new PendingClaim
			{
				ConnectionId = packet.SenderId,
				Key = key,
				ReportedKey = packet.PlayerKey,
				Name = name,
				RequestId = packet.RequestId,
				WorldId = packet.WorldId,
				RandomCrew = packet.RandomCrew,
				WellFormed = packet.WellFormed,
				Crew = packet.Crew,
			};
			DebugConsole.Log($"[SharedUniverse] Claim request #{claim.RequestId} from {packet.SenderId} ({PlayerKey.Abbreviate(key ?? packet.PlayerKey)}): w{claim.WorldId} crew={(claim.RandomCrew ? "random" : (claim.Crew?.Count ?? 0).ToString())}");
			Submit(claim, out _);
		}

		/// <summary>
		/// HOST, listen server (owner decision 2026-11-30): the host also plays, so it owns the start world with the crew that
		/// embarked at worldgen. No-op on a dedicated server, on clients, outside a shared universe, when the host already has a
		/// home or the start world is taken. Returns what happened, or null when nothing was claimed.
		/// </summary>
		public static string EnsureListenHostHome(string why)
		{
			if (MultiplayerSession.IsClient || SharedUniverseSettings.IsDedicatedServer || !IsSharedUniverse)
				return null;
			string hostKey = LocalPlayerKey.Get();
			int target = StartWorldRules.HostClaimTarget(false, BuildInfo(), hostKey);
			if (target < 0 || (PlayerKey.TryNormalize(hostKey, out string normalized) && _queue.Contains(normalized)))
				return null;
			string line = ClaimForLocalHost(target, randomCrew: true, chosen: null, out var result);
			DebugConsole.Log($"[SharedUniverse] Listen-server host claims the start world w{target} ({why}): {line}");
			return result != null ? $"w{target} {result.Outcome}" : line;
		}

		/// <summary>HOST (or offline): the local player claims <paramref name="worldId"/> (<see cref="AutoClaimSpec.First"/> = lowest fresh home).</summary>
		public static string ClaimForLocalHost(int worldId, bool randomCrew) => ClaimForLocalHost(worldId, randomCrew, null, out _);

		/// <param name="chosen">Starting duplicants picked in the home picker; null rolls them (unless <paramref name="randomCrew"/>).</param>
		/// <param name="result">The answer, or null when the request is held while a player joins.</param>
		public static string ClaimForLocalHost(int worldId, bool randomCrew, List<MinionStartingStats> chosen, out ClaimResultData result)
		{
			result = null;
			if (MultiplayerSession.IsClient)
				return "not the host";
			if (worldId == AutoClaimSpec.First)
			{
				worldId = AutoClaimSpec.ChooseFirstFresh(BuildInfo());
				if (worldId < 0)
					return "no fresh home offered";
			}

			List<ImmigrantOptionEntry> crew = null;
			if (!randomCrew)
			{
				crew = new List<ImmigrantOptionEntry>();
				foreach (var stats in chosen ?? StartingCrewSpawner.RollCrew(HomeClaimRules.MaxStartingCrew, worldId))
					if (stats != null)
						crew.Add(ImmigrantOptionEntry.FromGameDeliverable(stats));
			}
			string key = LocalPlayerKey.Get();
			var claim = new PendingClaim
			{
				FromLocalHost = true,
				ConnectionId = MultiplayerSession.HostUserID,
				Key = key,
				ReportedKey = key,
				Name = Utils.GetLocalPlayerName(),
				RequestId = ++_hostRequestId,
				WorldId = worldId,
				RandomCrew = randomCrew,
				Crew = crew,
			};
			result = Submit(claim, out bool queued);
			return queued ? $"queued #{claim.RequestId} for w{worldId} (a player is still joining)" : result.Describe();
		}

		/// <summary>1 Hz from <see cref="SharedUniverseRunner"/>: answers held requests once nobody is joining.</summary>
		public static void Tick()
		{
			if (_queue.Count == 0)
				return;
			if (MultiplayerSession.IsClient)
			{
				_queue.Clear();
				return;
			}
			foreach (var expired in _queue.TakeExpired(Now, MaxQueuedSeconds))
				Answer(expired, ClaimOutcome.Expired, ClaimOutcomes.Describe(ClaimOutcome.Expired));
			ProcessQueue();
		}

		public static void OnConnectionClosed(ulong connectionId)
		{
			int dropped = _queue.RemoveAll(c => !c.FromLocalHost && c.ConnectionId == connectionId);
			if (dropped > 0)
				DebugConsole.Log($"[SharedUniverse] Dropped {dropped} held claim request(s) of closed connection {connectionId}.");
		}

		public static void Reset()
		{
			_queue.Clear();
		}

		public static string Describe()
		{
			return BuildInfo().Describe() + $" pending={_queue.Count}";
		}

		/// <summary>JSON-friendly view for the TestHarness <c>claims NAME</c> dump.</summary>
		public static Dictionary<string, object> Snapshot()
		{
			var data = ToJson(BuildInfo());
			data["host"] = MultiplayerSession.IsHost;
			data["localKey"] = LocalPlayerKey.Get();
			data["pending"] = _queue.Count;
			return data;
		}

		internal static Dictionary<string, object> ToJson(UniverseInfo info)
		{
			var homes = new List<object>();
			foreach (var h in info.Homes)
			{
				homes.Add(new Dictionary<string, object>
				{
					["world"] = h.WorldId,
					["worldName"] = h.WorldName,
					["name"] = h.DisplayName,
					["start"] = h.IsStartWorld,
					["pod"] = h.HasPrintingPod,
					["dupes"] = h.LiveDuplicants,
					["discovered"] = h.Discovered,
					["founded"] = h.Founded,
					["colony"] = h.HasColony,
					["owner"] = h.OwnerKey,
					["ownerName"] = h.OwnerName,
					["offered"] = h.IsOffered,
				});
			}
			return new Dictionary<string, object>
			{
				["shared"] = info.IsSharedUniverse,
				["layout"] = info.LayoutVersion,
				["claimed"] = info.ClaimedCount,
				["homes"] = homes,
			};
		}

		private static bool CanProcessNow()
		{
			if (Game.Instance == null || !Utils.IsInGame())
				return false;
			if (!MultiplayerSession.IsHostInSession)
				return true;
			if (ReadyManager.IsEveryoneReady())
				return true;
			// Do not stall active teammates' planet claims while someone else is zero-pause hot-joining.
			return ONI_Together.ServerMode.JoinReplayManager.ShouldSuppressHostWaitingOverlay();
		}

		private static void ProcessQueue()
		{
			while (_queue.Count > 0 && CanProcessNow() && _queue.TryDequeue(out _, out var claim))
				Process(claim);
		}

		/// <summary>Processes now, or holds the request while someone is joining (then returns null).</summary>
		private static ClaimResultData Submit(PendingClaim claim, out bool queued)
		{
			queued = false;
			if (CanProcessNow())
				return Process(claim);

			string queueKey = !string.IsNullOrEmpty(claim.Key) ? claim.Key : PlayerKey.ForConnection(claim.ConnectionId);
			if (_queue.Enqueue(queueKey, claim, Now, out var replaced))
			{
				queued = true;
				SharedUniverseRunner.Ensure();
				DebugConsole.Log($"[SharedUniverse] Holding claim #{claim.RequestId} for w{claim.WorldId} until every player is in the game ({_queue.Count} held).");
				if (replaced != null)
					Answer(replaced, ClaimOutcome.Expired, "replaced by a newer request");
				return null;
			}
			return Answer(claim, ClaimOutcome.Expired, "the host is holding too many claims; try again");
		}

		private static ClaimResultData Process(PendingClaim c)
		{
			var state = SharedUniverseState.Instance;
			if (state != null)
				state.EnsureClaimableWorldsResolved();
			bool shared = state != null && state.IsSharedUniverse;
			var claims = state != null ? state.Model.Claims : null;
			int crewCount = c.WellFormed ? (c.Crew?.Count ?? 0) : -1;
			var decision = HomeClaimRules.Evaluate(shared, claims, c.Key, c.WorldId, GetFacts(c.WorldId), c.RandomCrew && c.WellFormed, crewCount);

			var result = NewResult(c, decision.Outcome, decision.Key);
			if (decision.Commit)
			{
				var commit = claims.TryClaim(decision.Key, c.WorldId);
				if (commit != ClaimResult.Claimed)
				{
					result.Outcome = ClaimOutcomes.FromClaimResult(commit);
				}
				else
				{
					state.Model.Players.Remember(decision.Key, c.Name);
					PlayerDefaultsState.EnsureOwnerEntry(decision.Key);
					if (decision.SpawnCrew && SpawnOrRollBack(c, decision.Key, claims, result))
						state.Model.MarkFounded(c.WorldId);
					if (ClaimOutcomes.IsAccepted(result.Outcome))
						StartingCrewSpawner.MarkDiscovered(c.WorldId);
					WorldImmigrationState.OnHomeClaimed(c.WorldId, result.Outcome, result.CrewSpawned);
					PlayerResearchState.OnHomeClaimed(c.WorldId, decision.Key, result.Outcome);
					PlayerScheduleState.OnHomeClaimed(c.WorldId, decision.Key, result.Outcome);
					PlayerDefaultsState.OnHomeClaimed(c.WorldId, decision.Key, result.Outcome);
					PerPlayerOwnership.NotifyOwnershipChanged();
					if (WorldTimelineState.Instance != null)
						WorldTimelineService.SyncAutoGlobalPauseWhenAllWorldsFrozen(WorldTimelineState.Instance.Model);
					GameSpeedSyncer.ReevaluateDedicatedSpeed();
				}
			}
			return Finish(result);
		}

		/// <returns>True when the crew arrived (the claim stands).</returns>
		private static bool SpawnOrRollBack(PendingClaim c, string key, HomeWorldClaims claims, ClaimResultData result)
		{
			try
			{
				var report = StartingCrewSpawner.Spawn(c.WorldId, c.RandomCrew ? null : c.Crew);
				result.CrewSpawned = report.Spawned;
				result.CrewReplaced = report.Replaced;
				if (report.Spawned == 0)
					throw new System.InvalidOperationException("no duplicant arrived");
				result.Message = "crew: " + string.Join(", ", report.Names) + (report.Replaced > 0 ? $" ({report.Replaced} re-rolled)" : string.Empty);
				return true;
			}
			catch (System.Exception ex)
			{
				claims.Release(key, out _);
				result.Outcome = ClaimOutcome.SpawnFailed;
				result.Message = ex.Message;
				DebugConsole.LogError($"[SharedUniverse] Printing the crew of w{c.WorldId} failed, claim rolled back: {ex}");
				return false;
			}
		}

		private static ClaimResultData Answer(PendingClaim c, ClaimOutcome outcome, string message)
		{
			var result = NewResult(c, outcome, c.Key);
			result.Message = message;
			return Finish(result);
		}

		private static ClaimResultData NewResult(PendingClaim c, ClaimOutcome outcome, string key)
		{
			string addressed = key;
			if (string.IsNullOrEmpty(addressed))
				addressed = PlayerKey.TryNormalize(c.ReportedKey, out string reported) ? reported : string.Empty;
			return new ClaimResultData
			{
				RequestId = c.RequestId,
				PlayerKey = addressed,
				PlayerName = c.Name ?? PlayerRegistry.DefaultDisplayName,
				WorldId = c.WorldId,
				Outcome = outcome,
			};
		}

		private static ClaimResultData Finish(ClaimResultData result)
		{
			if (string.IsNullOrEmpty(result.Message))
				result.Message = ClaimOutcomes.Describe(result.Outcome);
			result.Snapshot = BuildInfo();
			if (result.CrewSpawned > 0)
				result.Snapshot.NoteArrivals(result.WorldId, result.CrewSpawned);
			string line = result.Describe();
			if (ClaimOutcomes.IsAccepted(result.Outcome))
			{
				DebugConsole.Log($"[SharedUniverse] Claim {line}");
				if (result.Outcome != ClaimOutcome.AlreadyYours)
					OxySyncChat.AddSystemMessage(DescribeForChat(result));
			}
			else
			{
				DebugConsole.LogWarning($"[SharedUniverse] Claim refused {line}");
			}
			if (MultiplayerSession.IsHostInSession)
				PacketSender.SendToAllClients(new HomeClaimResultPacket { Result = result });
			return result;
		}

		internal static string DescribeForChat(ClaimResultData result)
		{
			var home = result.Snapshot?.Find(result.WorldId);
			string world = home != null && home.DisplayName.Length > 0 ? home.DisplayName : UniverseInfo.ShortWorldName(home?.WorldName);
			return result.Outcome == ClaimOutcome.ClaimedExistingColony
				? string.Format(STRINGS.UI.SHARED_UNIVERSE.CHAT.MOVED_IN, result.PlayerName, world)
				: string.Format(STRINGS.UI.SHARED_UNIVERSE.CHAT.CLAIMED, result.PlayerName, world, result.CrewSpawned);
		}
	}
}
