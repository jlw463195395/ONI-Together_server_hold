using System.Collections.Generic;
using System.Globalization;
using System.Text;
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

		/// <summary>
		/// claim WORLD|first [random] [force]: a client sends a request; the host (or an offline game) claims for itself.
		/// "force" makes a client send what its local checks would refuse, to test the host's refusal (the host's own claims
		/// never had local checks: they go straight to <see cref="HomeClaimRules"/>).
		/// </summary>
		public static string Claim(string[] a)
		{
			if (a.Length < 2)
				return "usage: claim <worldId>|first [random] [force]";
			int worldId;
			if (string.Equals(a[1], "first", System.StringComparison.OrdinalIgnoreCase))
				worldId = AutoClaimSpec.First;
			else if (!int.TryParse(a[1], NumberStyles.None, CultureInfo.InvariantCulture, out worldId))
				return $"bad world id '{a[1]}'";
			bool random = false, force = false;
			for (int i = 2; i < a.Length; i++)
			{
				if (string.Equals(a[i], "random", System.StringComparison.OrdinalIgnoreCase)) random = true;
				else if (string.Equals(a[i], "force", System.StringComparison.OrdinalIgnoreCase)) force = true;
				else return $"unknown option '{a[i]}' (random, force)";
			}
			return MultiplayerSession.IsClient
				? HomeClaimClient.RequestClaim(worldId, random, force)
				: HomeClaimService.ClaimForLocalHost(worldId, random);
		}

		/// <summary>
		/// worlds [NAME]: every world of the cluster as this instance sees it (start, discovered, printing pods, live
		/// duplicants, size), so host and client can be compared; NAME also writes worlds_NAME.json.
		/// "w3:Forest+p1d3" = world 3, discovered (+, else -), one printing pod, three duplicants; "*" marks the start world.
		/// </summary>
		public static string Worlds(string[] a, System.Func<string, object, string> writeJson)
		{
			var cluster = ClusterManager.Instance;
			if (cluster == null)
				return "no ClusterManager (not in a game)";
			var pods = new Dictionary<int, List<int>>();
			foreach (var telepad in global::Components.Telepads.Items)
			{
				if (telepad == null)
					continue;
				int world = telepad.GetMyWorldId();
				if (!pods.TryGetValue(world, out var cells))
					pods[world] = cells = new List<int>();
				cells.Add(Grid.PosToCell(telepad));
			}

			var list = new List<object>();
			var line = new StringBuilder();
			int discovered = 0, podCount = 0, dupeCount = 0;
			foreach (var world in cluster.WorldContainers)
			{
				if (world == null)
					continue;
				pods.TryGetValue(world.id, out var podCells);
				podCells ??= new List<int>();
				int dupes = global::Components.LiveMinionIdentities.GetWorldItems(world.id).Count;
				if (world.IsDiscovered) discovered++;
				podCount += podCells.Count;
				dupeCount += dupes;
				var entity = world.GetComponent<ClusterGridEntity>();
				list.Add(new Dictionary<string, object>
				{
					["world"] = world.id,
					["worldName"] = world.worldName,
					["name"] = entity != null ? entity.Name : string.Empty,
					["start"] = world.IsStartWorld,
					["discovered"] = world.IsDiscovered,
					["dupeVisited"] = world.IsDupeVisited,
					["interior"] = world.IsModuleInterior,
					["pods"] = podCells.Count,
					["podCells"] = podCells,
					["pendingPods"] = HomeBaseSpawner.CountPendingPods(world.id),
					["dupes"] = dupes,
					["offset"] = $"{world.WorldOffset.x},{world.WorldOffset.y}",
					["size"] = $"{world.WorldSize.x}x{world.WorldSize.y}",
				});
				line.Append(' ').Append('w').Append(world.id).Append(':').Append(UniverseInfo.ShortWorldName(world.worldName))
					.Append(world.IsStartWorld ? "*" : string.Empty).Append(world.IsDiscovered ? '+' : '-')
					.Append('p').Append(podCells.Count).Append('d').Append(dupes);
			}
			string summary = $"worlds={list.Count} discovered={discovered} pods={podCount} dupes={dupeCount} grid={Grid.WidthInCells}x{Grid.HeightInCells}{line}";
			if (a.Length > 1)
				summary = writeJson("worlds_" + a[1], new Dictionary<string, object>
				{
					["host"] = MultiplayerSession.IsHost,
					["grid"] = $"{Grid.WidthInCells}x{Grid.HeightInCells}",
					["worlds"] = list,
				}) + " " + summary;
			return summary;
		}

		/// <summary>
		/// picker [state NAME|open|menu|close|select W|crew|claim|later|reroll I|rename I NAME|confirm|back|esc|shot NAME]: drives the home picker
		/// through its real buttons (KButton.SignalClick, so disabled buttons stay disabled); without arguments one state line.
		/// </summary>
		public static string Picker(string[] a, System.Func<string, object, string> writeJson)
		{
			return HomePickerScreen.Command(a, writeJson);
		}

		/// <summary>
		/// stories: the story traits of the loaded game as StoryManager holds them (story, world, state; saved with the colony,
		/// so host and client can be compared) and the new-game settings that chose them (CustomGameSettings.GetCurrentStories).
		/// </summary>
		public static string Stories()
		{
			var manager = StoryManager.Instance;
			if (manager == null)
				return "no StoryManager (not in a game)";
			var stories = new List<string>();
			foreach (var entry in manager.GetStoryInstances())
				if (entry.Value != null)
					stories.Add($"{entry.Value.storyId}@w{entry.Value.worldId}:{entry.Value.CurrentState}");
			stories.Sort(System.StringComparer.Ordinal);
			var settings = CustomGameSettings.Instance != null ? CustomGameSettings.Instance.GetCurrentStories() : null;
			string chosen = settings != null ? StoryTraitSelection.Describe(settings) : "-";
			return $"stories={stories.Count} [{string.Join(";", stories)}] settings={settings?.Count ?? 0}[{chosen}]";
		}

		/// <summary>
		/// dialogs [close]: the game's confirm dialogs on screen (title, first line of the message); "close" presses each one's
		/// own OK button as a player would, e.g. the mod-update report a freshly deployed dev build brings up after loading
		/// (it sits above every other screen and takes the first Escape).
		/// </summary>
		public static string Dialogs(string[] a)
		{
			bool close = a.Length > 1 && string.Equals(a[1], "close", System.StringComparison.OrdinalIgnoreCase);
			var found = new List<string>();
			foreach (var dialog in UnityEngine.Object.FindObjectsByType<ConfirmDialogScreen>(UnityEngine.FindObjectsSortMode.None))
			{
				if (dialog == null || !dialog.gameObject.activeInHierarchy)
					continue;
				string title = dialog.titleText != null ? dialog.titleText.text : string.Empty;
				string message = dialog.popupMessage != null ? dialog.popupMessage.text : string.Empty;
				int end = message.IndexOf((char)10);
				if (end >= 0)
					message = message.Substring(0, end);
				string pressed = string.Empty;
				if (close)
				{
					var ok = dialog.confirmButton != null ? dialog.confirmButton.GetComponent<KButton>() : null;
					if (ok != null && ok.isInteractable && ok.gameObject.activeInHierarchy)
					{
						ok.SignalClick(KKeyCode.Mouse0);
						pressed = " -> OK pressed";
					}
					else
					{
						dialog.OnSelect_OK();
						pressed = " -> OnSelect_OK";
					}
				}
				found.Add($"'{title.Trim()}' {message.Trim()}{pressed}");
			}
			return $"dialogs={found.Count}" + (found.Count > 0 ? " " + string.Join(" | ", found) : string.Empty);
		}

		/// <summary>
		/// resolution [W H]: the window size, or a windowed W x H (Screen.SetResolution, applied at the end of the frame), so a
		/// scenario can check the UI at a small screen whatever resolution the game's own settings restored at boot.
		/// </summary>
		public static string Resolution(string[] a)
		{
			string now = $"screen={UnityEngine.Screen.width}x{UnityEngine.Screen.height} mode={UnityEngine.Screen.fullScreenMode}";
			if (a.Length < 3)
				return now;
			if (!int.TryParse(a[1], NumberStyles.None, CultureInfo.InvariantCulture, out int width) || !int.TryParse(a[2], NumberStyles.None, CultureInfo.InvariantCulture, out int height) || width < 640 || height < 360)
				return "usage: resolution [W H] (at least 640x360)";
			UnityEngine.Screen.SetResolution(width, height, UnityEngine.FullScreenMode.Windowed);
			return $"requested {width}x{height} windowed (was {now})";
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
