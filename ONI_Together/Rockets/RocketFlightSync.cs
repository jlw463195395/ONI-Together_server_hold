using System.Collections.Generic;
using System.Linq;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Rockets;
using UnityEngine;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// Host-authoritative rocket flight. Launch conditions, the launch itself, hex travel (speed depends on pilots and the
	/// local frame rate), destination arrival, landing-pad choice, round trips and harvesting run on the host only (the
	/// client-side calls are blocked in <see cref="RocketFlightPatches"/>). The host polls every craft four times a second
	/// and sends a <see cref="CraftFlightState"/> when something but the progress changed, and the progress every 2 s in
	/// flight. Clients take the host's hex through ClusterGridEntity.Location (the game's cluster-grid bookkeeping runs),
	/// interpolate the progress inside the hex at the host's speed, and play launch and landing with the game's own state
	/// machine (CraftModuleInterface.DoLaunch / DoLand) minus the fuel burn and the world damage.
	/// </summary>
	internal static class RocketFlightSync
	{
		private const float PollSeconds = 0.25f;
		private const float RecheckSeconds = 1f;

		/// <summary>Client: applying the host's flight; the redirect / block prefixes let the game's calls through.</summary>
		internal static int HostDirected;

		internal static int StatesSent, RostersSent, StatesReceived, Unknown, MirrorLaunches, MirrorLandings, ForcedInFlight, ForcedGrounded,
			Conflicts, NoPad, LocationMoves, DestinationFixes, PadFixes, CrewFixes, CrewErrors, Blocked, Relocations, Stalls;
		internal static string LastConflict = string.Empty;

		// host
		private static readonly Dictionary<int, CraftFlightState> LastSent = new Dictionary<int, CraftFlightState>();
		private static readonly Dictionary<int, float> SentAt = new Dictionary<int, float>();
		private static readonly HashSet<int> Urgent = new HashSet<int>();
		private static float _pollAt;

		// client
		private static readonly Dictionary<int, CraftFlightState> LastHost = new Dictionary<int, CraftFlightState>();
		private static readonly Dictionary<int, float> MismatchSince = new Dictionary<int, float>();
		private static readonly Dictionary<int, Clustercraft> Crafts = new Dictionary<int, Clustercraft>();
		private static readonly HashSet<int> PendingFull = new HashSet<int>();
		private static readonly Dictionary<int, int> MissingRechecks = new Dictionary<int, int>();
		private static float _recheckAt;
		private static int _warnings;
		private const int MaxMissingRechecks = 30;

		// host: last progress / hex per craft and since when it has not moved
		private static readonly Dictionary<int, (float Potential, int Q, int R, float Since)> Motion = new Dictionary<int, (float, int, int, float)>();

		/// <summary>A client's own call of a host-only flight method: blocked.</summary>
		internal static bool ClientMustNotRun => MultiplayerSession.IsClient && HostDirected == 0 && RocketAssemblySync.HostDirected == 0 && RocketSyncSwitch.On;

		internal static string Describe() =>
			$"flight sent={StatesSent} rosters={RostersSent} received={StatesReceived} unknown={Unknown} launches={MirrorLaunches} landings={MirrorLandings} "
			+ $"forced={ForcedInFlight}/{ForcedGrounded} flightConflicts={Conflicts} noPad={NoPad} moves={LocationMoves} destFixes={DestinationFixes} padFixes={PadFixes} "
			+ $"crewFixes={CrewFixes} crewErrors={CrewErrors} blocked={Blocked} relocations={Relocations} stalls={Stalls} interpolated={LastHost.Count}" + (LastConflict.Length > 0 ? $" lastConflict='{LastConflict}'" : string.Empty);

		internal static void Reset()
		{
			LastSent.Clear();
			SentAt.Clear();
			Urgent.Clear();
			LastHost.Clear();
			MismatchSince.Clear();
			Crafts.Clear();
			PendingFull.Clear();
			MissingRechecks.Clear();
			Motion.Clear();
		}

		/// <summary>The host's last state of a craft on this client (null on the host or before any).</summary>
		internal static CraftFlightState HostStateOf(int netId) => LastHost.TryGetValue(netId, out var state) ? state : null;

		// --- host ---

		/// <summary>Host: send this craft's state with the next poll (after a served request).</summary>
		internal static void SendSoon(Clustercraft craft)
		{
			if (craft == null || !MultiplayerSession.IsHostInSession || !RocketSyncSwitch.On)
				return;
			RocketSyncRunner.Ensure();
			Urgent.Add(RocketAssemblySync.EnsureNetId(craft.gameObject));
			_pollAt = 0f;
		}

		internal static void OnClientReady(ulong connectionId)
		{
			var states = new List<CraftFlightState>();
			foreach (var craft in global::Components.Clustercrafts.Items)
				if (craft != null && RocketAssemblySync.EnsureNetId(craft.gameObject) != 0)
					states.Add(StateOf(craft));
			PacketSender.SendToPlayer(connectionId, new RocketFlightStatePacket { Roster = true, Crafts = states });
			RostersSent++;
		}

		internal static void HostTick()
		{
			float now = Time.unscaledTime;
			if (now < _pollAt)
				return;
			_pollAt = now + PollSeconds;
			List<CraftFlightState> batch = null;
			var alive = new HashSet<int>();
			foreach (var craft in global::Components.Clustercrafts.Items)
			{
				if (craft == null || craft.ModuleInterface == null)
					continue;
				int netId = RocketAssemblySync.EnsureNetId(craft.gameObject);
				if (netId == 0)
					continue;
				alive.Add(netId);
				var state = StateOf(craft);
				LastSent.TryGetValue(netId, out var last);
				if (state.Status == CraftStatusCode.InFlight && Stalled(netId, state, now))
				{
					if (last == null || last.Speed > 0f)
						Stalls++;
					state.Speed = 0f; // out of fuel, a refused hex or paused: clients stop interpolating
				}
				SentAt.TryGetValue(netId, out float at);
				bool urgent = Urgent.Contains(netId);
				// Paused or parked: nothing moves, nothing to resend.
				bool still = last != null && state.SameExceptProgress(last) && !state.SpeedDiffers(last) && System.Math.Abs(state.MovePotential - last.MovePotential) < 0.01f;
				if (!urgent && (still || !FlightSendPolicy.SendNow(state, last, now - at)))
					continue;
				(batch ??= new List<CraftFlightState>()).Add(state);
				LastSent[netId] = state;
				SentAt[netId] = now;
			}
			Urgent.Clear();
			if (LastSent.Count > alive.Count)
				foreach (int gone in LastSent.Keys.Where(k => !alive.Contains(k)).ToList())
				{
					LastSent.Remove(gone);
					SentAt.Remove(gone);
					Motion.Remove(gone);
				}
			if (batch == null)
				return;
			PacketSender.SendToAllClients(new RocketFlightStatePacket { Crafts = batch });
			StatesSent++;
		}

		/// <summary>
		/// Host: the craft has neither gained progress nor changed hex for a second. ClusterTraveler stops accumulating when
		/// the craft cannot travel (no fuel) and parks at 600 when the next hex refuses it, while Speed ignores both.
		/// </summary>
		private static bool Stalled(int netId, CraftFlightState state, float now)
		{
			if (!Motion.TryGetValue(netId, out var last) || System.Math.Abs(last.Potential - state.MovePotential) > 0.01f || last.Q != state.Q || last.R != state.R)
			{
				Motion[netId] = (state.MovePotential, state.Q, state.R, now);
				return false;
			}
			return now - last.Since > 1f;
		}

		internal static CraftFlightState StateOf(Clustercraft craft)
		{
			var modules = craft.ModuleInterface;
			var selector = modules != null ? modules.GetClusterDestinationSelector() : null;
			var traveler = craft.GetComponent<ClusterTraveler>();
			var state = new CraftFlightState
			{
				NetId = RocketAssemblySync.NetIdOf(craft.gameObject),
				Status = (byte)craft.Status,
				LaunchRequested = craft.m_launchRequested,
				Q = craft.Location.Q,
				R = craft.Location.R,
				MovePotential = traveler != null ? traveler.m_movePotential : 0f,
				AutoPilot = craft.AutoPilotMultiplier,
				PilotSkill = craft.PilotSkillMultiplier,
				ControlBuff = craft.controlStationBuffTimeRemaining,
			};
			float speed = 0f;
			try { speed = craft.Speed; }
			catch (System.Exception) { }
			state.Speed = float.IsNaN(speed) || float.IsInfinity(speed) ? 0f : speed;
			if (selector != null)
			{
				var destination = selector.GetDestination();
				state.DestQ = destination.Q;
				state.DestR = destination.R;
				state.Repeat = selector.m_repeat;
				state.Harvesting = selector.isHarvesting;
				state.PrevDestQ = selector.m_prevDestination.Q;
				state.PrevDestR = selector.m_prevDestination.R;
				var prevPad = selector.m_prevLaunchPad != null ? selector.m_prevLaunchPad.Get() : null;
				state.PrevPadNetId = RocketAssemblySync.NetIdOf(prevPad != null ? prevPad.gameObject : null);
				state.PrevPadCell = prevPad != null ? Grid.PosToCell(prevPad) : -1;
				if (selector.m_launchPad != null)
					foreach (var entry in selector.m_launchPad.OrderBy(e => e.Key))
					{
						var pad = entry.Value != null ? entry.Value.Get() : null;
						if (pad != null)
							state.Pads.Add(new PadChoice { WorldId = entry.Key, PadNetId = RocketAssemblySync.NetIdOf(pad.gameObject), PadCell = Grid.PosToCell(pad) });
					}
			}
			else
			{
				state.DestQ = state.Q;
				state.DestR = state.R;
			}
			var current = modules != null && craft.Status != Clustercraft.CraftStatus.InFlight ? modules.CurrentPad : null;
			state.PadNetId = RocketAssemblySync.NetIdOf(current != null ? current.gameObject : null);
			state.PadCell = current != null ? Grid.PosToCell(current) : -1;
			var passenger = modules != null ? modules.GetPassengerModule() : null;
			if (passenger != null)
			{
				state.CrewRequest = (byte)passenger.passengersRequested;
				state.Crew = CrewOf(passenger);
			}
			return state;
		}

		/// <summary>Duplicant NetIds in the passenger module's assignment group (ascending; empty when unreadable).</summary>
		internal static List<int> CrewOf(PassengerRocketModule passenger)
		{
			var crew = new List<int>();
			var group = passenger != null ? passenger.GetComponent<AssignmentGroupController>() : null;
			if (group == null || Game.Instance == null || Game.Instance.assignmentManager == null)
				return crew;
			if (string.IsNullOrEmpty(group.AssignmentGroupID) || !Game.Instance.assignmentManager.assignment_groups.ContainsKey(group.AssignmentGroupID))
				return crew;
			foreach (var member in group.GetMembers())
			{
				var proxy = member as MinionAssignablesProxy;
				var target = proxy != null ? proxy.GetTargetGameObject() : null;
				int netId = RocketAssemblySync.NetIdOf(target);
				if (netId != 0)
					crew.Add(netId);
			}
			crew.Sort();
			return crew;
		}

		// --- client ---

		internal static void OnStates(RocketFlightStatePacket packet)
		{
			RocketSyncRunner.Ensure();
			if (!RocketSyncSwitch.On)
				return;
			StatesReceived++;
			if (packet.Roster)
				LastHost.Clear();
			foreach (var state in packet.Crafts)
			{
				LastHost[state.NetId] = state;
				Apply(state, full: true);
			}
		}

		private static Clustercraft FindCraft(int netId)
		{
			if (Crafts.TryGetValue(netId, out var cached) && cached != null && RocketAssemblySync.NetIdOf(cached.gameObject) == netId)
				return cached;
			foreach (var craft in global::Components.Clustercrafts.Items)
			{
				if (craft != null && RocketAssemblySync.NetIdOf(craft.gameObject) == netId)
				{
					Crafts[netId] = craft;
					return craft;
				}
			}
			Crafts.Remove(netId);
			return null;
		}

		/// <summary>Client: the host's flight state onto the local craft (<paramref name="full"/>: everything, else the status only).</summary>
		private static void Apply(CraftFlightState state, bool full)
		{
			var craft = FindCraft(state.NetId);
			if (craft == null || craft.ModuleInterface == null)
			{
				if (full)
				{
					Unknown++; // the craft roster (NetIds) has not lined it up yet; the recheck applies it in full once it has
					PendingFull.Add(state.NetId);
				}
				return;
			}
			if (full)
				PendingFull.Remove(state.NetId);
			HostDirected++;
			try
			{
				var traveler = craft.GetComponent<ClusterTraveler>();
				var selector = craft.ModuleInterface.GetClusterDestinationSelector();
				if (full)
				{
					ApplyScalars(craft, selector, state);
					ApplyPads(selector, state);
				}
				var action = ApplyStatus(craft, traveler, state);
				if (action == FlightAction.Conflict)
					PendingFull.Add(state.NetId);
				if (!full)
					return;
				if (action == FlightAction.Conflict && (craft.Status == Clustercraft.CraftStatus.Grounded || craft.Status == Clustercraft.CraftStatus.Landing))
				{
					ApplyCrew(craft, state); // a parked craft the host has elsewhere stays where it is (no hex, no destination)
					return;
				}
				var location = new AxialI(state.R, state.Q);
				if (action != FlightAction.MirrorLand && craft.Location != location)
				{
					craft.Location = location; // ClusterLocationChanged: the cluster grid and the map follow
					if (traveler != null)
					{
						traveler.m_cachedPath = null; // the path is the client's own, from the new hex (display only)
						traveler.UpdateAnimationTags(); // the starmap icon's launching / moving / landing animation
					}
					LocationMoves++;
				}
				if (selector != null)
				{
					var destination = new AxialI(state.DestR, state.DestQ);
					if (selector.GetDestination() != destination)
					{
						selector.SetDestination(destination);
						DestinationFixes++;
					}
				}
				if (traveler != null)
					traveler.m_movePotential = state.MovePotential;
				ApplyCrew(craft, state);
			}
			catch (System.Exception ex)
			{
				Conflicts++;
				LastConflict = $"c{state.NetId}: {ex.GetType().Name} {ex.Message}";
				if (_warnings++ < 20)
					DebugConsole.LogWarning($"[Rockets] Applying the host's flight of c{state.NetId} failed: {ex}");
			}
			finally
			{
				HostDirected--;
			}
		}

		private static void ApplyScalars(Clustercraft craft, RocketClusterDestinationSelector selector, CraftFlightState state)
		{
			craft.AutoPilotMultiplier = state.AutoPilot;
			craft.PilotSkillMultiplier = state.PilotSkill;
			craft.controlStationBuffTimeRemaining = state.ControlBuff;
			if (craft.m_launchRequested != state.LaunchRequested)
			{
				craft.m_launchRequested = state.LaunchRequested;
				craft.ModuleInterface.TriggerEventOnCraftAndRocket(GameHashes.RocketRequestLaunch, craft);
			}
			if (selector != null)
			{
				bool repeatChanged = selector.m_repeat != state.Repeat;
				selector.m_repeat = state.Repeat;
				selector.isHarvesting = state.Harvesting;
				selector.m_prevDestination = new AxialI(state.PrevDestR, state.PrevDestQ);
				if (selector.m_prevLaunchPad == null)
					selector.m_prevLaunchPad = new Ref<LaunchPad>();
				selector.m_prevLaunchPad.Set(ResolvePad(state.PrevPadNetId, state.PrevPadCell));
				if (repeatChanged)
					NotifyDestinationChanged(selector); // the round-trip button and labels refresh on it
			}
			var passenger = craft.ModuleInterface.GetPassengerModule();
			if (passenger != null && state.CrewRequest != 255 && (byte)passenger.passengersRequested != state.CrewRequest)
				passenger.passengersRequested = (PassengerRocketModule.RequestCrewState)state.CrewRequest;
		}

		private static void ApplyPads(RocketClusterDestinationSelector selector, CraftFlightState state)
		{
			if (selector == null)
				return;
			if (selector.m_launchPad == null)
				selector.m_launchPad = new Dictionary<int, Ref<LaunchPad>>();
			var pads = selector.m_launchPad;
			bool same = pads.Count == state.Pads.Count;
			if (same)
				foreach (var choice in state.Pads)
				{
					var local = pads.TryGetValue(choice.WorldId, out var reference) && reference != null ? reference.Get() : null;
					if (local == null || (RocketAssemblySync.NetIdOf(local.gameObject) != choice.PadNetId && Grid.PosToCell(local) != choice.PadCell))
					{
						same = false;
						break;
					}
				}
			if (same)
				return;
			pads.Clear();
			foreach (var choice in state.Pads)
			{
				var pad = ResolvePad(choice.PadNetId, choice.PadCell);
				if (pad == null)
				{
					NoPad++;
					continue;
				}
				var reference = new Ref<LaunchPad>();
				reference.Set(pad);
				pads[choice.WorldId] = reference;
			}
			PadFixes++;
			NotifyDestinationChanged(selector);
		}

		private static void NotifyDestinationChanged(RocketClusterDestinationSelector selector)
		{
			var modules = selector.GetComponent<CraftModuleInterface>();
			if (modules != null)
				modules.TriggerEventOnCraftAndRocket(GameHashes.ClusterDestinationChanged, null);
		}

		private static FlightAction ApplyStatus(Clustercraft craft, ClusterTraveler traveler, CraftFlightState state)
		{
			byte local = (byte)craft.Status;
			float now = Time.unscaledTime;
			// Check Grounded -> Grounded/Landing pad relocation BEFORE the local == state.Status early return,
			// otherwise cross-pad relocations when both sides are Grounded are unreachable dead code.
			if (local == CraftStatusCode.Grounded && (state.Status == CraftStatusCode.Grounded || state.Status == CraftStatusCode.Landing))
			{
				// Same status, other pad: a launch whose first step reached the destination lands within the same frame
				// (Clustercraft.Launch -> AdvancePathOneStep -> arrival -> Land), so the host's poll never saw it fly.
				var hostPad = ResolvePad(state.PadNetId, state.PadCell);
				var localPad = craft.ModuleInterface.CurrentPad;
				if (hostPad != null && localPad != null && hostPad != localPad)
				{
					MismatchSince.Remove(state.NetId);
					return Relocate(craft, traveler, state, hostPad);
				}
			}
			if (local == state.Status)
			{
				MismatchSince.Remove(state.NetId);
				return FlightAction.None;
			}
			if (!MismatchSince.TryGetValue(state.NetId, out float since))
				MismatchSince[state.NetId] = since = now;
			var action = FlightPlanner.Plan(state.Status, local, now - since);
			switch (action)
			{
				case FlightAction.MirrorLaunch:
					if (craft.ModuleInterface.CurrentPad == null)
					{
						Conflict(state, "launch without a pad under the craft");
						return FlightAction.Conflict;
					}
					craft.m_launchRequested = false;
					craft.SetCraftStatus(Clustercraft.CraftStatus.Launching);
					craft.ModuleInterface.DoLaunch(); // pad and modules get DoLaunchRocket: the launch state machine starts
					craft.UpdateStatusItem();
					MirrorLaunches++;
					DebugConsole.Log($"[Rockets] Launch of c{state.NetId} from the host");
					break;
				case FlightAction.MirrorLand:
					var pad = ResolvePad(state.PadNetId, state.PadCell);
					if (pad == null)
					{
						NoPad++;
						return FlightAction.Conflict;
					}
					if (PadTakenByOther(pad, craft))
					{
						Conflict(state, $"host's pad {state.PadNetId}@{state.PadCell} holds another craft here");
						return FlightAction.Conflict;
					}
					LandOn(craft, traveler, pad);
					DebugConsole.Log($"[Rockets] Landing of c{state.NetId} on pad {state.PadNetId}@{state.PadCell} from the host");
					break;
				case FlightAction.ForceInFlight:
				case FlightAction.ForceGrounded:
					var launchable = LaunchableOf(craft);
					if (launchable == null)
					{
						Conflict(state, "no launch state machine");
						return FlightAction.Conflict;
					}
					if (action == FlightAction.ForceInFlight)
					{
						launchable.smi.GoTo(launchable.smi.sm.not_grounded.space);
						ForcedInFlight++;
					}
					else
					{
						launchable.smi.GoTo(launchable.smi.sm.not_grounded.land); // touchdown events, ports, passengers, then grounded
						ForcedGrounded++;
					}
					MismatchSince.Remove(state.NetId);
					DebugConsole.LogWarning($"[Rockets] c{state.NetId}: local animation stuck in {craft.Status}, finalized to the host's {CraftFlightState.StatusName(state.Status)}");
					break;
				case FlightAction.Conflict:
					Conflict(state, $"host {CraftFlightState.StatusName(state.Status)} local {CraftFlightState.StatusName(local)}");
					break;
			}
			return action;
		}

		private static void Conflict(CraftFlightState state, string what)
		{
			Conflicts++;
			string text = $"c{state.NetId}: {what}";
			if (text != LastConflict)
				DebugConsole.LogWarning($"[Rockets] Flight conflict {text}");
			LastConflict = text;
		}

		/// <summary>
		/// Client: another craft stands on the pad here (diverged, or flown locally while rocket sync was off). Landing on
		/// top of it would stack two rockets' modules in the same cells; that craft's own state moves it first.
		/// </summary>
		private static bool PadTakenByOther(LaunchPad pad, Clustercraft craft)
		{
			var occupant = RocketAssemblySync.CraftOf(pad.gameObject);
			return occupant != null && occupant != craft;
		}

		/// <summary>Client: what Clustercraft.Land does to the craft, minus its pad check and fuel burn.</summary>
		private static void LandOn(Clustercraft craft, ClusterTraveler traveler, LaunchPad pad)
		{
			craft.Location = pad.GetMyWorldLocation();
			if (traveler != null)
			{
				traveler.m_cachedPath = null;
				traveler.UpdateAnimationTags(); // recomputes the path through CurrentPath
			}
			craft.SetCraftStatus(Clustercraft.CraftStatus.Landing);
			craft.ModuleInterface.DoLand(pad); // modules to the pad, DoReturnRocket: the landing state machine starts
			craft.UpdateStatusItem();
			MirrorLandings++;
		}

		/// <summary>
		/// Client: the craft stands on another pad than on the host. It leaves its pad the way a finished launch does
		/// (ports removed, FinalizeLaunch: modules to space, InFlight) and lands on the host's pad.
		/// </summary>
		private static FlightAction Relocate(Clustercraft craft, ClusterTraveler traveler, CraftFlightState state, LaunchPad pad)
		{
			var launchable = LaunchableOf(craft);
			if (launchable == null)
			{
				Conflict(state, "on another pad, no launch state machine");
				return FlightAction.Conflict;
			}
			if (PadTakenByOther(pad, craft))
			{
				Conflict(state, $"on another pad, host's pad {state.PadNetId}@{state.PadCell} holds another craft here");
				return FlightAction.Conflict;
			}
			LaunchableRocketCluster.States.UpdateLogicPorts(launchable.smi, remove: true);
			craft.SetCraftStatus(Clustercraft.CraftStatus.InFlight);
			launchable.smi.GoTo(launchable.smi.sm.not_grounded.space);
			LandOn(craft, traveler, pad);
			Relocations++;
			DebugConsole.LogWarning($"[Rockets] c{state.NetId} stood on another pad; moved to the host's pad {state.PadNetId}@{state.PadCell}");
			return FlightAction.MirrorLand;
		}

		/// <summary>The craft's launch state machine (CraftModuleInterface.FindLaunchableRocket only answers while Grounded).</summary>
		private static LaunchableRocketCluster LaunchableOf(Clustercraft craft)
		{
			foreach (var reference in craft.ModuleInterface.ClusterModules)
			{
				var module = reference != null ? reference.Get() : null;
				var launchable = module != null ? module.GetComponent<LaunchableRocketCluster>() : null;
				if (launchable != null && launchable.smi != null)
					return launchable;
			}
			return null;
		}

		private static void ApplyCrew(Clustercraft craft, CraftFlightState state)
		{
			var passenger = craft.ModuleInterface.GetPassengerModule();
			var group = passenger != null ? passenger.GetComponent<AssignmentGroupController>() : null;
			if (group == null)
				return;
			List<int> local;
			try { local = CrewOf(passenger); }
			catch (System.Exception)
			{
				CrewErrors++;
				return;
			}
			if (local.SequenceEqual(state.Crew))
				return;
			try
			{
				foreach (int netId in state.Crew.Except(local))
					if (SetMember(group, netId, true))
						CrewFixes++;
				foreach (int netId in local.Except(state.Crew))
					if (SetMember(group, netId, false))
						CrewFixes++;
			}
			catch (System.Exception ex)
			{
				CrewErrors++;
				DebugConsole.LogWarning($"[Rockets] Crew of c{state.NetId} not applied: {ex.Message}");
			}
		}

		internal static bool SetMember(AssignmentGroupController group, int minionNetId, bool allowed)
		{
			if (!NetworkIdentityRegistry.TryGetGameObject(minionNetId, out var go) || go == null)
				return false;
			var minion = go.GetComponent<MinionIdentity>();
			var proxy = minion != null && minion.assignableProxy != null ? minion.assignableProxy.Get() : null;
			if (proxy == null || string.IsNullOrEmpty(group.AssignmentGroupID) || !Game.Instance.assignmentManager.assignment_groups.ContainsKey(group.AssignmentGroupID))
				return false;
			group.SetMember(proxy, allowed);
			return true;
		}

		/// <summary>Per frame on clients: progress inside the hex at the host's speed; every second the status re-check.</summary>
		internal static void ClientTick()
		{
			if (LastHost.Count == 0)
				return;
			float dt = Time.deltaTime;
			if (dt > 0f)
			{
				foreach (var state in LastHost.Values)
				{
					if (state.Status != CraftStatusCode.InFlight || !state.Traveling || state.Speed <= 0f)
						continue;
					var craft = FindCraft(state.NetId);
					var traveler = craft != null ? craft.GetComponent<ClusterTraveler>() : null;
					if (traveler != null && craft.Status == Clustercraft.CraftStatus.InFlight)
						traveler.m_movePotential = FlightPlanner.Advance(traveler.m_movePotential, state.Speed, dt);
				}
			}
			float now = Time.unscaledTime;
			if (now < _recheckAt)
				return;
			_recheckAt = now + RecheckSeconds;
			foreach (var state in LastHost.Values.ToList())
			{
				var craft = FindCraft(state.NetId);
				if (craft == null)
				{
					// Gone here (deleted, or never lined up): stop looking after a while.
					MissingRechecks.TryGetValue(state.NetId, out int misses);
					if (++misses > MaxMissingRechecks)
					{
						LastHost.Remove(state.NetId);
						PendingFull.Remove(state.NetId);
						MissingRechecks.Remove(state.NetId);
					}
					else
						MissingRechecks[state.NetId] = misses;
					continue;
				}
				MissingRechecks.Remove(state.NetId);
				if (PendingFull.Contains(state.NetId))
					Apply(state, full: true);
				else if ((byte)craft.Status != state.Status)
					Apply(state, full: false);
			}
		}

		internal static LaunchPad ResolvePad(int netId, int cell)
		{
			if (netId != 0 && NetworkIdentityRegistry.TryGetGameObject(netId, out var go) && go != null)
			{
				var pad = go.GetComponent<LaunchPad>();
				if (pad != null)
					return pad;
			}
			if (Grid.IsValidCell(cell))
			{
				var at = Grid.Objects[cell, (int)ObjectLayer.Building];
				var pad = at != null ? at.GetComponent<LaunchPad>() : null;
				if (pad != null)
					return pad;
			}
			return null;
		}
	}
}
