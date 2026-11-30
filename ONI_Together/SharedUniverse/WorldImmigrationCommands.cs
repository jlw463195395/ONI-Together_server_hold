using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Social;
using ONI_Together.Patches.GamePatches;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// TestHarness "immigration" command (kept here so TestHarness only dispatches):
	///  immigration [NAME]            one line per-world state; NAME also writes immigration_NAME.json
	///  immigration time WORLD SECS   HOST/offline test hook: that world's remaining time (vanilla mode: the global timer)
	///  immigration open WORLD        the pod side screen's "view printables" button (refused while it is disabled)
	///  immigration cards             the printables screen's cards, in screen order
	///  immigration pick I            selects card I and presses the screen's proceed button
	///  immigration reject            Reject All (the host also confirms the dialog)
	///  immigration close             the screen's close button
	///  immigration view WORLD        makes WORLD the active (viewed) world
	///  immigration package WORLD ID [QTY]  HOST test hook: delivers care package ID x QTY at WORLD's pod, as a print does
	/// The JSON lists per world the pod's main status item ("NewDuplicantsAvailable", ":quiet" for the copy without the
	/// notification), its "printables available" notifications and whether the pod notifies this player.
	/// </summary>
	internal static class WorldImmigrationCommands
	{
		public static string Run(string[] a, System.Func<string, object, string> writeJson)
		{
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : string.Empty;
			switch (sub)
			{
				case "time": return SetTime(a);
				case "open": return Open(a);
				case "cards": return "cards " + DescribeCards();
				case "pick": return Pick(a);
				case "reject": return Reject();
				case "close": return Close();
				case "view": return View(a);
				case "package": return Package(a);
			}
			string line = Describe();
			if (a.Length > 1)
				line = writeJson("immigration_" + a[1], Snapshot()) + " " + line;
			return line;
		}

		private static string Describe()
		{
			var state = WorldImmigrationState.Instance;
			if (state == null || Immigration.Instance == null)
				return "no game";
			bool perWorld = state.IsPerWorld;
			if (!state.IsResolved)
				return "not resolved yet (no printing pod spawned)";
			var parts = new List<string>();
			if (perWorld)
			{
				foreach (var world in state.Model.Worlds)
				{
					string run = !state.IsAuthority ? string.Empty : (state.IsRunning(world.WorldId) ? " run" : (state.Participates(world.WorldId) ? " stopped" : " halted"));
					var pod = GameUtil.GetTelepad(world.WorldId);
					parts.Add($"{world}{run} locked={ImmigrantScreenPatch.GetOptions(world.WorldId)?.Count ?? 0} status={PodStatus(pod)} notes={PrintablesNotifications(pod)}");
				}
			}
			var global = Immigration.Instance;
			return $"mode={state.Model.Mode} role={(state.IsAuthority ? "host" : "client")} start=w{state.StartWorldId} migrated={state.MigratedStartWorld} schedule=[{state.Schedule.Describe()}]"
				+ $" global=t{global.timeBeforeSpawn.ToString("0.#", CultureInfo.InvariantCulture)}/avail={global.bImmigrantAvailable}/idx={global.spawnIdx}"
				+ $" screen={DescribeScreen()} worlds=[{string.Join("; ", parts)}]";
		}

		private static Dictionary<string, object> Snapshot()
		{
			var state = WorldImmigrationState.Instance;
			var data = new Dictionary<string, object>
			{
				["host"] = MultiplayerSession.IsHost,
				["inSession"] = MultiplayerSession.InActiveSession,
				["activeWorld"] = ClusterManager.Instance != null ? ClusterManager.Instance.activeWorldId : -1,
			};
			if (state == null || Immigration.Instance == null)
				return data;
			bool perWorld = state.IsPerWorld;
			data["resolved"] = state.IsResolved;
			data["mode"] = state.Model.Mode.ToString();
			data["perWorld"] = perWorld;
			data["authority"] = state.IsAuthority;
			data["start"] = state.StartWorldId;
			data["migrated"] = state.MigratedStartWorld;
			data["localHome"] = WorldImmigration.LocalHomeWorld();
			data["loadedGlobal"] = new Dictionary<string, object>
			{
				["time"] = state.LoadedGlobalTime,
				["available"] = state.LoadedGlobalAvailable,
				["spawnIdx"] = state.LoadedGlobalSpawnIdx,
			};
			var saved = state.SavedData;
			data["saved"] = saved == null ? null : new Dictionary<string, object>
			{
				["version"] = saved.Version,
				["mode"] = saved.Mode,
				["worldIds"] = saved.WorldIds,
				["timeRemaining"] = saved.TimeRemaining,
				["spawnIdx"] = saved.SpawnIdx,
				["availableWorldIds"] = saved.AvailableWorldIds,
			};
			data["initial"] = state.Schedule.InitialInterval;
			var schedule = new List<float>();
			for (int i = 0; i < state.Schedule.Count; i++)
				schedule.Add(state.Schedule.IntervalFor(i));
			data["schedule"] = schedule;
			var global = Immigration.Instance;
			data["global"] = new Dictionary<string, object>
			{
				["time"] = global.timeBeforeSpawn,
				["available"] = global.bImmigrantAvailable,
				["spawnIdx"] = global.spawnIdx,
			};

			var worlds = new List<object>();
			var claims = SharedUniverseState.Instance?.Model.Claims;
			foreach (var world in state.Model.Worlds)
			{
				int id = world.WorldId;
				var pad = GameUtil.GetTelepad(id);
				var operational = pad != null ? pad.GetComponent<Operational>() : null;
				string owner = claims != null && claims.TryGetOwner(id, out string key) ? key : string.Empty;
				var locked = ImmigrantScreenPatch.GetOptions(id);
				worlds.Add(new Dictionary<string, object>
				{
					["world"] = id,
					["time"] = world.TimeRemaining,
					["available"] = world.Available,
					["spawnIdx"] = world.SpawnIdx,
					["wait"] = state.Model.TotalWaitTime(id, state.Schedule),
					["takesPart"] = state.Participates(id),
					["running"] = state.IsRunning(id),
					["pod"] = pad != null,
					["operational"] = operational != null && operational.IsOperational,
					["owner"] = owner,
					["locked"] = locked?.Count ?? 0,
					["lockedIds"] = locked != null ? locked.Select(Label).ToList() : new List<string>(),
					["status"] = PodStatus(pad),
					["notified"] = PrintablesNotifications(pad),
					["notifies"] = WorldImmigration.NotifiesLocalPlayer(id),
				});
			}
			data["worlds"] = worlds;

			var screen = ImmigrantScreen.instance;
			data["screen"] = new Dictionary<string, object>
			{
				["open"] = screen != null && screen.gameObject.activeInHierarchy,
				["world"] = ImmigrantScreenPatch.ScreenWorld(screen),
				["populated"] = ImmigrantScreenPatch.ScreenPopulatedByPatch,
				["cards"] = CardLabels(screen),
			};
			return data;
		}

		private static string SetTime(string[] a)
		{
			if (a.Length < 4
			    || !int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int world)
			    || !float.TryParse(a[3], NumberStyles.Float, CultureInfo.InvariantCulture, out float seconds))
				return "usage: immigration time <worldId> <seconds>";
			var state = WorldImmigrationState.Instance;
			if (state == null || Immigration.Instance == null)
				return "no game";
			if (MultiplayerSession.IsClient)
				return "host only (clients copy the host's timers)";
			if (!state.IsPerWorld)
			{
				Immigration.Instance.timeBeforeSpawn = System.Math.Max(0f, seconds);
				return $"shared immigration: global timer t={Immigration.Instance.timeBeforeSpawn.ToString("0.#", CultureInfo.InvariantCulture)}";
			}
			if (!state.SetTime(world, seconds))
				return $"w{world} has no printing pod timer";
			string run = state.Participates(world) ? (GameUtil.GetTelepad(world) != null ? "takes part" : "no pod") : "halted (unclaimed)";
			return $"{state.Model.Find(world)} {run}";
		}

		private static string Open(string[] a)
		{
			if (a.Length < 3 || !int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int world))
				return "usage: immigration open <worldId>";
			var pad = GameUtil.GetTelepad(world);
			var telepad = pad != null ? pad.GetComponent<Telepad>() : null;
			if (telepad == null)
				return $"w{world} has no printing pod";
			if (ImmigrantScreen.instance == null)
				return "no printables screen";
			// TelepadSideScreen: the button is interactable only while this pod's printables are available.
			if (!WorldImmigration.IsAvailable(world))
				return $"button disabled (no printables at w{world})";
			ImmigrantScreen.InitializeImmigrantScreen(telepad);
			return $"opened w{world} screen={DescribeScreen()}";
		}

		private static string Pick(string[] a)
		{
			if (a.Length < 3 || !int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int index))
				return "usage: immigration pick <card index>";
			var screen = ImmigrantScreen.instance;
			if (screen == null || !screen.gameObject.activeInHierarchy)
				return "screen closed";
			var cards = OrderedCards(screen);
			if (index < 0 || index >= cards.Count)
				return $"no card {index} ({cards.Count} cards)";
			string label = CardLabel(cards[index]);
			if (cards[index] is CharacterContainer character)
				character.SelectDeliverable();
			else if (cards[index] is CarePackageContainer package)
				package.SelectDeliverable();
			else
				return $"card {index} is not selectable";
			int world = ImmigrantScreenPatch.ScreenWorld(screen);
			if (screen.proceedButton == null || !screen.proceedButton.isInteractable)
				return $"selected {label}; proceed disabled";
			screen.proceedButton.SignalClick(KKeyCode.Mouse0);
			return $"picked {index} {label} at w{world}";
		}

		private static string Package(string[] a)
		{
			if (a.Length < 4 || !int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int world))
				return "usage: immigration package <worldId> <prefab or element id> [quantity]";
			float quantity = 1f;
			if (a.Length > 4 && !float.TryParse(a[4], NumberStyles.Float, CultureInfo.InvariantCulture, out quantity))
				return "bad quantity " + a[4];
			if (MultiplayerSession.IsClient)
				return "host only (the host prints)";
			var pad = GameUtil.GetTelepad(world);
			if (pad == null)
				return $"w{world} has no printing pod";
			if (Assets.GetPrefab(a[3]) == null && ElementLoader.FindElementByName(a[3]) == null)
				return $"unknown care package content {a[3]}";
			// Telepad.OnAcceptDelivery: the delivery lands on the pod's cell (CarePackageDeliverPatch tells the clients).
			var position = Grid.CellToPosCBC(Grid.PosToCell(pad), Grid.SceneLayer.Move);
			var go = new CarePackageInfo(a[3], quantity, null, string.Empty).Deliver(position);
			int netId = go != null && go.TryGetComponent<NetworkIdentity>(out var identity) ? identity.NetId : 0;
			return $"delivered {a[3]} x{quantity.ToString("0.#", CultureInfo.InvariantCulture)} at w{world} package={netId}";
		}

		private static string Reject()
		{
			var screen = ImmigrantScreen.instance;
			if (screen == null || !screen.gameObject.activeInHierarchy)
				return "screen closed";
			int world = ImmigrantScreenPatch.ScreenWorld(screen);
			screen.rejectButton.SignalClick(KKeyCode.Mouse0);
			// Clients send the rejection at once; the host's button opens vanilla's confirmation dialog.
			if (screen.rejectConfirmationScreen != null && screen.rejectConfirmationScreen.activeSelf)
				screen.confirmRejectionBtn.SignalClick(KKeyCode.Mouse0);
			return $"rejected w{world} screen={DescribeScreen()}";
		}

		private static string Close()
		{
			var screen = ImmigrantScreen.instance;
			if (screen == null || !screen.gameObject.activeInHierarchy)
				return "screen closed";
			screen.closeButton.SignalClick(KKeyCode.Mouse0);
			return $"closed screen={DescribeScreen()}";
		}

		private static string View(string[] a)
		{
			if (a.Length < 3 || !int.TryParse(a[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out int world))
				return "usage: immigration view <worldId>";
			var cluster = ClusterManager.Instance;
			if (cluster == null)
				return "no game";
			if (cluster.GetWorld(world) == null)
				return $"no world {world}";
			cluster.SetActiveWorld(world);
			return $"viewing w{cluster.activeWorldId}";
		}

		/// <summary>The pod's main status item id; ":quiet" marks the printables item's copy without the notification.</summary>
		private static string PodStatus(UnityEngine.GameObject pod)
		{
			var selectable = pod != null ? pod.GetComponent<KSelectable>() : null;
			if (selectable == null || selectable.GetStatusItemGroup() == null)
				return "none";
			var item = selectable.GetStatusItem(Db.Get().StatusItemCategories.Main).item;
			if (item == null)
				return "none";
			return WorldImmigration.IsQuiet(item) ? item.Id + ":quiet" : item.Id;
		}

		/// <summary>"Printables available" notifications raised by this pod (shown or still pending).</summary>
		private static int PrintablesNotifications(UnityEngine.GameObject pod)
		{
			var manager = NotificationManager.Instance;
			if (pod == null || manager == null)
				return 0;
			string id = Db.Get().BuildingStatusItems.NewDuplicantsAvailable.Id;
			int count = 0;
			foreach (var list in new[] { manager.notifications, manager.pendingNotifications })
			{
				foreach (var n in list)
				{
					if (n != null && n.Notifier != null && n.Notifier.gameObject == pod && n.tooltipData is StatusItem item && item.Id == id)
						count++;
				}
			}
			return count;
		}

		private static string DescribeScreen()
		{
			var screen = ImmigrantScreen.instance;
			if (screen == null)
				return "none";
			bool open = screen.gameObject.activeInHierarchy;
			int world = ImmigrantScreenPatch.ScreenWorld(screen);
			return $"{(open ? "open" : "closed")}/w{world}/cards={screen.containers?.Count ?? 0}";
		}

		private static string DescribeCards() => string.Join(", ", CardLabels(ImmigrantScreen.instance));

		private static List<ITelepadDeliverableContainer> OrderedCards(ImmigrantScreen screen)
		{
			if (screen == null || screen.containers == null)
				return new List<ITelepadDeliverableContainer>();
			return screen.containers
				.Where(c => c != null && c.GetGameObject() != null)
				.OrderBy(c => c.GetGameObject().transform.GetSiblingIndex())
				.ToList();
		}

		private static List<string> CardLabels(ImmigrantScreen screen) => OrderedCards(screen).Select(CardLabel).ToList();

		private static string CardLabel(ITelepadDeliverableContainer card)
		{
			if (card is CharacterContainer character)
				return character.Stats != null ? Label(ImmigrantOptionEntry.FromGameDeliverable(character.Stats)) : "pending";
			if (card is CarePackageContainer package)
				return package.Info != null ? Label(ImmigrantOptionEntry.FromGameDeliverable(package.Info)) : "pending";
			return "unknown";
		}

		private static string Label(ImmigrantOptionEntry entry)
		{
			if (entry.IsDuplicant)
				return $"{entry.Name} ({entry.PersonalityId})";
			if (entry.EntryType == 1)
				return $"{entry.CarePackageId} x{entry.Quantity.ToString("0.#", CultureInfo.InvariantCulture)}";
			return "invalid";
		}
	}
}
