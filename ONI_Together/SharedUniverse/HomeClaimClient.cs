using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Social;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// CLIENT side of the claim flow around the pure <see cref="ClaimClientState"/>: universe info and results from the
	/// host, claim requests (crew rolled here, as the vanilla picker would, or "random" for the host to roll), timeouts,
	/// and the test switch ONI_TOGETHER_AUTO_CLAIM ("first" | world id, optional ",random"; TestHarness runs only).
	/// </summary>
	internal static class HomeClaimClient
	{
		public const string AutoClaimEnv = "ONI_TOGETHER_AUTO_CLAIM";
		public const int MaxAutoAttempts = 3;

		private static ClaimClientState _state;
		private static int _autoAttempts;
		private static bool _hintShown;
		private static int _pickerRequestId;
		private static readonly AutoClaimSpec? Auto = ReadAutoClaim();

		public static void ResetOnLevelLoad()
		{
			_state = null;
			_autoAttempts = 0;
			_hintShown = false;
			_pickerRequestId = 0;
		}

		private static double Now => Time.realtimeSinceStartup;

		internal static ClaimClientState State => _state ??= new ClaimClientState(LocalPlayerKey.Get());

		/// <summary>The test switch ONI_TOGETHER_AUTO_CLAIM is set (the picker then never opens by itself).</summary>
		internal static bool AutoClaimConfigured => Auto.HasValue;

		public static void OnInfo(UniverseInfo info)
		{
			State.OnInfo(info);
			PerPlayerOwnership.NotifyOwnershipChanged();
			DebugConsole.Log($"[SharedUniverse] Universe info from the host: {State.Describe()}");
			if (State.Phase == ClaimClientPhase.Choosing && !_hintShown)
			{
				_hintShown = true;
				OxySyncChat.AddSystemMessage(string.Format(STRINGS.UI.SHARED_UNIVERSE.CHAT.HOMES_FREE, info.GetOffered().Count));
			}
			TryAutoClaim();
			HomePickerScreen.OnClaimStateChanged(answeredMine: false, outcome: null, worldId: -1);
		}

		public static void OnResult(ClaimResultData result)
		{
			bool mine = State.OnResult(result);
			PerPlayerOwnership.NotifyOwnershipChanged();
			bool accepted = ClaimOutcomes.IsAccepted(result.Outcome);
			if (accepted && result.Outcome != ClaimOutcome.AlreadyYours)
			{
				StartingCrewSpawner.MarkDiscovered(result.WorldId);
				OxySyncChat.AddSystemMessage(HomeClaimService.DescribeForChat(result));
			}
			else if (mine && !accepted)
			{
				OxySyncChat.AddSystemMessage(string.Format(STRINGS.UI.SHARED_UNIVERSE.CHAT.REFUSED, HomePickerText.Outcome(result.Outcome, result.Message)));
			}
			DebugConsole.Log($"[SharedUniverse] Claim result {result.Describe()} (mine={mine}); {State.Describe()}");
			bool fromPicker = mine && _pickerRequestId != 0 && result.RequestId == _pickerRequestId;
			if (mine)
				_pickerRequestId = 0;
			if (mine && !accepted)
				TryAutoClaim();
			HomePickerScreen.OnClaimStateChanged(mine, result.Outcome, result.WorldId, fromPicker);
		}

		/// <summary>
		/// Sends a claim for <paramref name="worldId"/> (<see cref="AutoClaimSpec.First"/> = lowest fresh home).
		/// <paramref name="force"/> skips the local checks so the host's refusal can be tested (TestHarness "claim ... force").
		/// </summary>
		public static string RequestClaim(int worldId, bool randomCrew, bool force = false) => RequestClaim(worldId, randomCrew, null, false, force);

		/// <param name="chosen">Starting duplicants from the picker's cards; null rolls them here (unless <paramref name="randomCrew"/>).</param>
		/// <param name="fromPicker">The home picker sent it: a refusal brings the picker back.</param>
		/// <param name="force">Skip the local checks (TestHarness "claim ... force").</param>
		public static string RequestClaim(int worldId, bool randomCrew, List<MinionStartingStats> chosen, bool fromPicker, bool force = false)
		{
			if (!MultiplayerSession.IsClient)
				return "not connected as a client";
			if (worldId == AutoClaimSpec.First)
			{
				worldId = AutoClaimSpec.ChooseFirstFresh(State.Info);
				if (worldId < 0)
					return "not sent: no fresh home offered (" + State.Describe() + ")";
			}
			if (!State.TryBeginRequest(worldId, Now, out int requestId, out string error, force))
				return "not sent: " + error;
			_pickerRequestId = fromPicker ? requestId : 0;

			var crew = new List<ImmigrantOptionEntry>();
			var names = new List<string>();
			if (!randomCrew)
			{
				foreach (var stats in chosen ?? StartingCrewSpawner.RollCrew(HomeClaimRules.MaxStartingCrew, worldId))
				{
					if (stats == null)
						continue;
					crew.Add(ImmigrantOptionEntry.FromGameDeliverable(stats));
					names.Add(stats.Name);
				}
			}
			PacketSender.SendToHost(new HomeClaimRequestPacket
			{
				SenderId = MultiplayerSession.LocalUserID,
				PlayerKey = LocalPlayerKey.Get(),
				RequestId = requestId,
				WorldId = worldId,
				RandomCrew = randomCrew,
				Crew = crew,
			});
			SharedUniverseRunner.Ensure(); // request timeout
			return $"sent request #{requestId} for w{worldId} crew={(randomCrew ? "random" : string.Join(",", names))}";
		}

		public static void Tick()
		{
			if (_state == null || !_state.Tick(Now))
				return;
			DebugConsole.LogWarning($"[SharedUniverse] {_state.LastMessage}");
			_pickerRequestId = 0;
			TryAutoClaim();
			HomePickerScreen.OnClaimStateChanged(answeredMine: false, outcome: null, worldId: -1);
		}

		public static void Reset()
		{
			_state = null;
			_autoAttempts = 0;
			_hintShown = false;
			_pickerRequestId = 0;
			HomePickerScreen.Reset();
			ScheduleUi.Reset();
			TableOwnerUi.Reset();
			PerPlayerOwnership.NotifyOwnershipChanged();
		}

		public static string Describe()
		{
			string auto = Auto.HasValue ? $"{Auto.Value} attempts={_autoAttempts}" : "off";
			return (_state != null ? _state.Describe() : "phase=WaitingForInfo") + $" localKey={PlayerKey.Abbreviate(LocalPlayerKey.Get())} auto={auto}";
		}

		public static Dictionary<string, object> Snapshot()
		{
			var data = _state?.Info != null ? HomeClaimService.ToJson(_state.Info) : new Dictionary<string, object>();
			data["host"] = false;
			data["localKey"] = LocalPlayerKey.Get();
			data["phase"] = (_state != null ? _state.Phase : ClaimClientPhase.WaitingForInfo).ToString();
			data["home"] = _state != null ? _state.HomeWorldId : -1;
			data["last"] = _state?.LastOutcome?.ToString() ?? string.Empty;
			data["lastMessage"] = _state?.LastMessage ?? string.Empty;
			return data;
		}

		private static void TryAutoClaim()
		{
			if (!Auto.HasValue || _state == null || _state.Phase != ClaimClientPhase.Choosing || _autoAttempts >= MaxAutoAttempts)
				return;
			int target = Auto.Value.ChooseTarget(_state.Info);
			if (target < 0)
			{
				DebugConsole.LogWarning($"[SharedUniverse] Auto claim {Auto.Value}: nothing fits ({_state.Describe()})");
				return;
			}
			_autoAttempts++;
			string sent = RequestClaim(target, Auto.Value.RandomCrew);
			DebugConsole.Log($"[SharedUniverse] Auto claim {Auto.Value} attempt {_autoAttempts}: {sent}");
		}

		private static AutoClaimSpec? ReadAutoClaim()
		{
			if (!TestHarness.Enabled)
				return null;
			string text = System.Environment.GetEnvironmentVariable(AutoClaimEnv);
			if (string.IsNullOrWhiteSpace(text))
				return null;
			if (AutoClaimSpec.TryParse(text, out var spec))
				return spec;
			DebugConsole.LogWarning($"[SharedUniverse] Ignoring {AutoClaimEnv}='{text}' (expected first|<world id>[,random]).");
			return null;
		}
	}
}
