using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Rockets;

namespace ONI_Together.Rockets
{
	/// <summary>
	/// The player actions of a flight (launch, cancel, destination, landing pad, round trip, crew request, crew member).
	/// A client's UI call becomes a <see cref="RocketFlightOp"/> request (the call does nothing locally); the host runs the
	/// game's own method, answers the requester with Applied / Refused and sends the craft's flight state to everyone with
	/// its next poll. The host's own clicks run normally and reach clients through that same flight state.
	/// Merge note: this is one command kind of the m3/commands pipeline in waiting (RequestId = sequence, Applied/Refused =
	/// Accepted/Rejected); nothing here depends on it.
	/// </summary>
	internal static class RocketFlightOps
	{
		internal static int RequestsSent, Served, Refused, AppliedReceived, RefusalsReceived;
		internal static string LastRefusal = string.Empty;
		private static int _nextRequestId;

		/// <summary>Host: running a client's op (the redirect prefixes are client-only anyway; kept for logs and harness).</summary>
		internal static int ServingRequest;

		internal static string Describe() =>
			$"flightOps sent={RequestsSent} served={Served} flightRefused={Refused}/{RefusalsReceived} flightApplied={AppliedReceived}"
			+ (LastRefusal.Length > 0 ? $" lastRefusal='{LastRefusal}'" : string.Empty);

		/// <summary>Client: asks the host to run <paramref name="kind"/> on <paramref name="craft"/>.</summary>
		internal static void Request(FlightOpKind kind, Clustercraft craft, System.Action<RocketFlightOp> fill = null)
		{
			RocketSyncRunner.Ensure();
			var op = new RocketFlightOp
			{
				Kind = kind,
				Outcome = RocketOpOutcome.Request,
				RequesterId = MultiplayerSession.LocalUserID,
				RequestId = ++_nextRequestId,
				CraftNetId = craft != null ? RocketAssemblySync.NetIdOf(craft.gameObject) : 0,
			};
			fill?.Invoke(op);
			PacketSender.SendToHost(new RocketFlightOpPacket { Op = op });
			RequestsSent++;
			DebugConsole.Log($"[Rockets] Asked the host: {op.Describe()}");
		}

		internal static void OnPacket(RocketFlightOp op)
		{
			RocketSyncRunner.Ensure();
			if (MultiplayerSession.IsHost)
			{
				if (op.Outcome == RocketOpOutcome.Request)
					Serve(op);
				return;
			}
			if (op.RequesterId != MultiplayerSession.LocalUserID)
				return;
			if (op.Outcome == RocketOpOutcome.Applied)
				AppliedReceived++;
			else if (op.Outcome == RocketOpOutcome.Refused)
			{
				RefusalsReceived++;
				LastRefusal = op.Describe();
				DebugConsole.LogWarning($"[Rockets] The host refused: {op.Describe()}");
			}
		}

		private static void Serve(RocketFlightOp request)
		{
			string reason = RocketSyncSwitch.On ? request.Validate() : "rocket sync off";
			Clustercraft craft = null;
			if (reason == null)
			{
				craft = FindCraft(request.CraftNetId);
				if (craft == null || craft.ModuleInterface == null)
					reason = "craft not found on the host";
			}
			if (reason == null)
			{
				ServingRequest++;
				try
				{
					reason = Execute(request, craft);
				}
				catch (System.Exception ex)
				{
					reason = "host error: " + ex.Message;
					DebugConsole.LogWarning($"[Rockets] Host failed {request.Describe()}: {ex}");
				}
				finally
				{
					ServingRequest--;
				}
			}
			var answer = request.Answer(reason == null ? RocketOpOutcome.Applied : RocketOpOutcome.Refused, reason ?? string.Empty);
			if (reason == null)
			{
				Served++;
				RocketFlightSync.SendSoon(craft);
			}
			else
			{
				Refused++;
				LastRefusal = answer.Describe();
				DebugConsole.LogWarning($"[Rockets] Refused: {answer.Describe()}");
			}
			PacketSender.SendToPlayer(request.RequesterId, new RocketFlightOpPacket { Op = answer });
		}

		/// <summary>Host (or offline): the game's own method for the op; null when done, else why not.</summary>
		internal static string Execute(RocketFlightOp op, Clustercraft craft)
		{
			var modules = craft.ModuleInterface;
			var selector = modules.GetClusterDestinationSelector();
			var passenger = modules.GetPassengerModule();
			switch (op.Kind)
			{
				case FlightOpKind.Launch:
					if (craft.Status != Clustercraft.CraftStatus.Grounded)
						return $"not on the ground ({craft.Status})";
					if (selector == null || selector.IsAtDestination())
						return "no destination";
					var traveler = craft.GetComponent<ClusterTraveler>();
					if (traveler == null || traveler.CurrentPath == null || traveler.CurrentPath.Count == 0)
						return "no path to destination";
					if (op.Flag)
					{
						// The game's debug launch: Clustercraft.RequestLaunch launches at once under DebugHandler.InstantBuildMode.
						bool saved = DebugHandler.InstantBuildMode;
						DebugHandler.InstantBuildMode = true;
						try { craft.RequestLaunch(); }
						finally { DebugHandler.InstantBuildMode = saved; }
					}
					else
						modules.TriggerLaunch();
					return craft.Status != Clustercraft.CraftStatus.Grounded || craft.LaunchRequested ? null : "not ready to launch (launch conditions)";
				case FlightOpKind.CancelLaunch:
					modules.CancelLaunch();
					return null;
				case FlightOpKind.SetDestination:
				{
					if (selector == null)
						return "no destination selector";
					var hex = new AxialI(op.R, op.Q);
					if (ClusterGrid.Instance == null || !ClusterGrid.Instance.IsValidCell(hex))
						return $"no hex {op.Q},{op.R}";
					selector.SetDestination(hex);
					return null;
				}
				case FlightOpKind.SetDestinationPad:
				{
					if (selector == null)
						return "no destination selector";
					var pad = RocketFlightSync.ResolvePad(op.PadNetId, op.PadCell);
					if (pad == null)
						return "pad not found on the host";
					var padHex = pad.GetMyWorldLocation();
					// SetDestinationPad asserts the pad is at the destination: send the rocket to the pad's asteroid first.
					if (!ClusterGrid.Instance.IsInRange(padHex, selector.GetDestination()))
						selector.SetDestination(padHex);
					selector.SetDestinationPad(pad);
					return null;
				}
				case FlightOpKind.SetRepeat:
					if (selector == null)
						return "no destination selector";
					selector.Repeat = op.Flag;
					return null;
				case FlightOpKind.RequestCrew:
					if (passenger == null)
						return "no passenger module";
					passenger.RequestCrewBoard((PassengerRocketModule.RequestCrewState)op.Value);
					return null;
				case FlightOpKind.SetCrewMember:
				{
					var group = passenger != null ? passenger.GetComponent<AssignmentGroupController>() : null;
					if (group == null)
						return "no crew group";
					return RocketFlightSync.SetMember(group, op.Value, op.Flag) ? null : $"duplicant {op.Value} not found on the host";
				}
				default:
					return $"unknown op {op.Kind}";
			}
		}

		internal static Clustercraft FindCraft(int netId)
		{
			if (netId != 0 && NetworkIdentityRegistry.TryGetGameObject(netId, out var go) && go != null)
			{
				var craft = go.GetComponent<Clustercraft>();
				if (craft != null)
					return craft;
			}
			foreach (var craft in global::Components.Clustercrafts.Items)
				if (craft != null && RocketAssemblySync.NetIdOf(craft.gameObject) == netId)
					return craft;
			return null;
		}

		/// <summary>The craft a rocket module, an interior door or anything inside a rocket interior belongs to.</summary>
		internal static Clustercraft CraftOfObject(UnityEngine.GameObject go)
		{
			if (go == null)
				return null;
			var craft = RocketAssemblySync.CraftOf(go);
			if (craft != null)
				return craft;
			var world = go.GetMyWorld();
			return world != null && world.IsModuleInterior ? world.GetComponent<Clustercraft>() : null;
		}
	}
}
