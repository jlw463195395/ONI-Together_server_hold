using System.Globalization;
using ONI_Together.Networking;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>TestHarness commands of the claim flow (kept here so TestHarness only dispatches).</summary>
	internal static class SharedUniverseCommands
	{
		/// <summary>claims [NAME]: the host's authoritative homes, or the client's claim state; NAME also writes claims_NAME.json.</summary>
		public static string Claims(string[] a, System.Func<string, object, string> writeJson)
		{
			bool client = MultiplayerSession.IsClient;
			string line = client ? "client " + HomeClaimClient.Describe() : "host " + HomeClaimService.Describe();
			if (a.Length > 1)
			{
				object data = client ? HomeClaimClient.Snapshot() : (object)HomeClaimService.Snapshot();
				line = writeJson("claims_" + a[1], data) + " " + line;
			}
			return line;
		}

		/// <summary>claim WORLD|first [random]: a client sends a request; the host (or an offline game) claims for itself.</summary>
		public static string Claim(string[] a)
		{
			if (a.Length < 2)
				return "usage: claim <worldId>|first [random]";
			int worldId;
			if (string.Equals(a[1], "first", System.StringComparison.OrdinalIgnoreCase))
				worldId = AutoClaimSpec.First;
			else if (!int.TryParse(a[1], NumberStyles.None, CultureInfo.InvariantCulture, out worldId))
				return $"bad world id '{a[1]}'";
			bool random = a.Length > 2 && string.Equals(a[2], "random", System.StringComparison.OrdinalIgnoreCase);
			return MultiplayerSession.IsClient
				? HomeClaimClient.RequestClaim(worldId, random)
				: HomeClaimService.ClaimForLocalHost(worldId, random);
		}

		/// <summary>
		/// picker [state NAME|open|menu|close|select W|crew|claim|later|reroll I|confirm|back|shot NAME]: drives the home picker
		/// through its real buttons (KButton.SignalClick, so disabled buttons stay disabled); without arguments one state line.
		/// </summary>
		public static string Picker(string[] a, System.Func<string, object, string> writeJson)
		{
			return HomePickerScreen.Command(a, writeJson);
		}

		/// <summary>save [PATH]: SaveLoader.Save to the active save file (or PATH), so a scenario can reload the colony.</summary>
		public static string Save(string[] a)
		{
			if (SaveLoader.Instance == null)
				return "no SaveLoader (not in a game)";
			string path = a.Length > 1 ? string.Join(" ", a, 1, a.Length - 1) : SaveLoader.GetActiveSaveFilePath();
			if (string.IsNullOrEmpty(path))
				return "no active save file";
			string saved = SaveLoader.Instance.Save(path, isAutoSave: false, updateSavePointer: true);
			return $"saved {(string.IsNullOrEmpty(saved) ? path : saved)} claims={HomeClaimService.BuildInfo().ClaimedCount}";
		}
	}
}
