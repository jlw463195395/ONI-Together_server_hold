using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ONI_Together.Networking;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// TestHarness commands for printing-pod mail (TestHarness only dispatches). WORLD = a world id or "me" (the local
	/// player's home).
	///  mail [NAME]                   one line: switch, transit time, every pod, shipments; NAME also writes mail_NAME.json
	///  mail fill WORLD TAG AMOUNT    HOST: AMOUNT kg of element TAG (or AMOUNT units of prefab TAG) into WORLD's outbox
	///  mail dest WORLD DEST|none|next  destination (host applies; a client asks the host, as the side screen does)
	///  mail auto WORLD on|off        auto-send when full
	///  mail send WORLD               send now
	///  mail ff [ID|all] [SECONDS]    HOST: brings shipments SECONDS closer (default: due now), delivers the due ones at once
	///  mail list                     shipments in transit
	///  mail census NAME TAG[,TAG]    writes mailcensus_NAME.json: mass of each TAG per place (loose / outbox / transit /
	///                                stored / carried) and world, and the totals (no mass may appear or vanish)
	///  mail screen WORLD             selects WORLD's pod and reports what the mail side screen offers
	/// </summary>
	internal static class PodMailCommands
	{
		public static string Run(string[] a, System.Func<string, object, string> writeJson)
		{
			var state = PodMailState.Instance;
			if (state == null || Game.Instance == null)
				return "no game";
			if (!state.IsResolved)
				return "mail not resolved yet";
			string sub = a.Length > 1 ? a[1].ToLowerInvariant() : string.Empty;
			switch (sub)
			{
				case "fill":
					return Fill(state, a);
				case "dest":
				{
					if (a.Length < 4 || !TryBox(a[2], out var box)) return "usage: mail dest WORLD DEST|none|next";
					string d = a[3].ToLowerInvariant();
					int dest = d == "none" ? PodMailRules.NoDestination
						: d == "next" ? PodMailRules.NextDestination(box.Destination, state.DestinationsFor(box.WorldId))
						: int.TryParse(a[3], out int w) ? w : int.MinValue;
					if (dest == int.MinValue) return $"bad destination '{a[3]}'";
					return PodMailActions.SetDestination(box, dest) + $" (offered: {string.Join(",", state.DestinationsFor(box.WorldId))})";
				}
				case "auto":
				{
					if (a.Length < 4 || !TryBox(a[2], out var box)) return "usage: mail auto WORLD on|off";
					return PodMailActions.SetAutoSend(box, a[3].ToLowerInvariant() == "on" || a[3] == "1");
				}
				case "send":
				{
					if (a.Length < 3 || !TryBox(a[2], out var box)) return "usage: mail send WORLD";
					return PodMailActions.SendNow(box) + $" check={state.CheckSend(box)}";
				}
				case "ff":
					return FastForward(state, a);
				case "list":
					return "shipments " + string.Join(" | ", state.ShipmentViews().Select(s => string.Format(CultureInfo.InvariantCulture,
						"#{0} w{1}->w{2} items={3} mass={4:0.###} in={5:0}s [{6}]", s.Id, s.From, s.To, s.ItemCount, s.Mass,
						PodMailRules.Remaining(s.ArriveAt, state.Now), string.Join(",", s.Lines.Select(l => l.Tag + "=" + l.Mass.ToString("0.###", CultureInfo.InvariantCulture))))));
				case "census":
					if (a.Length < 4) return "usage: mail census NAME TAG[,TAG]";
					return Census(a[2], a[3].Split(','), writeJson);
				case "screen":
					return Screen(state, a);
			}
			string line = state.Describe();
			if (a.Length > 1)
				line = writeJson("mail_" + a[1], Snapshot(state)) + " " + line;
			return line;
		}

		private static bool TryBox(string text, out PodMailbox box)
		{
			box = null;
			if (text.ToLowerInvariant() == "me")
			{
				string local = PerPlayerOwnership.LocalKey;
				box = PodMailbox.All.FirstOrDefault(b => b != null && local.Length > 0 && PerPlayerOwnership.OwnerOfWorld(b.WorldId) == local);
				return box != null;
			}
			if (text.StartsWith("world:"))
				text = text.Substring(6);
			if (!int.TryParse(text, out int world))
				return false;
			box = PodMailbox.ForWorld(world);
			return box != null;
		}

		private static string Fill(PodMailState state, string[] a)
		{
			if (a.Length < 5 || !float.TryParse(a[4], NumberStyles.Float, CultureInfo.InvariantCulture, out float amount) || amount <= 0f)
				return "usage: mail fill WORLD TAG AMOUNT";
			if (!state.IsAuthority)
				return "not the host";
			if (!TryBox(a[2], out var box) || box.Outbox == null)
				return $"no pod at '{a[2]}'";
			var element = ElementLoader.FindElementByName(a[3]);
			float before = box.Outbox.MassStored();
			if (element != null && element.substance != null)
			{
				box.Outbox.AddElement(element.id, amount, element.defaultValues.temperature, byte.MaxValue, 0);
			}
			else
			{
				var prefab = Assets.TryGetPrefab(new Tag(a[3]));
				if (prefab == null)
					return $"unknown element or prefab '{a[3]}'";
				var go = Util.KInstantiate(prefab, PodMailService.ArrivalPosition(box));
				go.SetActive(true);
				if (go.TryGetComponent<PrimaryElement>(out var pe))
					pe.Units = amount;
				if (!PodMailRules.IsMailable(PodMailService.KindOf(go)))
				{
					Util.KDestroyGameObject(go);
					return $"'{a[3]}' is not mailable";
				}
				box.Outbox.Store(go, true);
			}
			state.MarkDirty();
			return string.Format(CultureInfo.InvariantCulture, "filled w{0} with {1} {2}: outbox {3:0.###} -> {4:0.###} kg ({5} items)",
				box.WorldId, amount, a[3], before, box.Outbox.MassStored(), box.Outbox.items.Count);
		}

		private static string FastForward(PodMailState state, string[] a)
		{
			if (!state.IsAuthority)
				return "not the host";
			int? id = null;
			if (a.Length > 2 && a[2].ToLowerInvariant() != "all")
			{
				if (!int.TryParse(a[2], out int parsed)) return "usage: mail ff [ID|all] [SECONDS]";
				id = parsed;
			}
			float seconds = 0f;
			if (a.Length > 3 && !float.TryParse(a[3], NumberStyles.Float, CultureInfo.InvariantCulture, out seconds))
				return "usage: mail ff [ID|all] [SECONDS]";
			int changed = state.Model.FastForward(id, seconds, state.Now);
			int arrived = state.Enabled ? state.DeliverDue("fast-forward") : 0;
			state.MarkDirty();
			return $"fast-forwarded {changed}, arrived {arrived}, left {state.Model.Count}";
		}

		private static string Screen(PodMailState state, string[] a)
		{
			if (a.Length < 3 || !TryBox(a[2], out var box))
				return "usage: mail screen WORLD";
			var selectable = box.GetComponent<KSelectable>();
			if (selectable != null && SelectTool.Instance != null)
				SelectTool.Instance.Select(selectable, true);
			return string.Format(CultureInfo.InvariantCulture, "screen w{0} active={1} check={2} dest='{3}' offered=[{4}] text='{5}'",
				box.WorldId, box.IsActive, state.CheckSend(box), box.Destination >= 0 ? state.DescribeHome(box.Destination) : "-",
				string.Join(",", state.DestinationsFor(box.WorldId).Select(w => w + "=" + state.DescribeHome(w))), PodMailSideScreen.RefusalText(state.CheckSend(box)));
		}

		private static Dictionary<string, float> Contents(Storage storage)
		{
			var result = new SortedDictionary<string, float>();
			if (storage != null)
				foreach (var go in storage.items)
					if (go != null && go.TryGetComponent<PrimaryElement>(out var pe))
					{
						string tag = go.PrefabID().Name;
						result[tag] = (result.TryGetValue(tag, out float m) ? m : 0f) + pe.Mass;
					}
			return result.ToDictionary(p => p.Key, p => (float)System.Math.Round(p.Value, 3));
		}

		private static object Snapshot(PodMailState state)
		{
			return new Dictionary<string, object>
			{
				["host"] = MultiplayerSession.IsHost,
				["authority"] = state.IsAuthority,
				["enabled"] = state.Enabled,
				["transitSeconds"] = state.TransitSeconds,
				["now"] = System.Math.Round(state.Now, 1),
				["dispatched"] = state.Dispatched,
				["delivered"] = state.Delivered,
				["snapshotsSent"] = state.SnapshotsSent,
				["snapshotsApplied"] = state.SnapshotsApplied,
				["warnings"] = state.LoadWarnings,
				["pods"] = PodMailbox.All.Where(b => b != null).OrderBy(b => b.WorldId).Select(b => new Dictionary<string, object>
				{
					["world"] = b.WorldId,
					["active"] = b.IsActive,
					["owner"] = PerPlayerOwnership.OwnerOfWorld(b.WorldId) ?? string.Empty,
					["destination"] = b.Destination,
					["autoSend"] = b.AutoSend,
					["capacity"] = b.UserMaxCapacity,
					["outboxKg"] = b.Outbox != null ? System.Math.Round(b.Outbox.MassStored(), 3) : 0,
					["outboxItems"] = b.Outbox != null ? b.Outbox.items.Count : 0,
					["transitKg"] = b.Transit != null ? System.Math.Round(b.Transit.MassStored(), 3) : 0,
					["transitItems"] = b.Transit != null ? b.Transit.items.Count : 0,
					["outbox"] = Contents(b.Outbox),
					["transit"] = Contents(b.Transit),
					["check"] = state.CheckSend(b).ToString(),
					["offered"] = state.DestinationsFor(b.WorldId),
				}).ToList(),
				["shipments"] = state.ShipmentViews().Select(s => new Dictionary<string, object>
				{
					["id"] = s.Id,
					["from"] = s.From,
					["to"] = s.To,
					["arriveAt"] = System.Math.Round(s.ArriveAt, 1),
					["remaining"] = System.Math.Round(PodMailRules.Remaining(s.ArriveAt, state.Now), 1),
					["mass"] = System.Math.Round(s.Mass, 3),
					["items"] = s.ItemCount,
					["lines"] = s.Lines.Select(l => new Dictionary<string, object> { ["tag"] = l.Tag, ["mass"] = System.Math.Round(l.Mass, 3) }).ToList(),
				}).ToList(),
			};
		}

		/// <summary>Mass of each tag per place and world, on this side. Host and client must agree, before, during and after.</summary>
		private static string Census(string name, string[] tags, System.Func<string, object, string> writeJson)
		{
			var wanted = new HashSet<string>(tags.Where(t => t.Length > 0));
			var result = new Dictionary<string, Dictionary<string, double>>();
			foreach (string tag in wanted)
				result[tag] = new Dictionary<string, double> { ["total"] = 0 };
			foreach (var p in global::Components.Pickupables.Items)
			{
				if (p == null || p.gameObject == null || !p.TryGetComponent<PrimaryElement>(out var pe))
					continue;
				string tag = p.PrefabID().Name;
				if (!result.TryGetValue(tag, out var places))
					continue;
				var storage = p.storage;
				string place;
				int world;
				if (storage == null)
				{
					place = "loose";
					world = p.gameObject.GetMyWorldId();
				}
				else
				{
					world = storage.gameObject.GetMyWorldId();
					place = storage.storageID == PodMailbox.OutboxStorageId ? "outbox"
						: storage.storageID == PodMailbox.TransitStorageId ? "transit"
						: storage.GetComponent<MinionIdentity>() != null ? "carried" : "stored";
				}
				Add(places, place + ":w" + world, pe.Mass);
				Add(places, "world:w" + world, pe.Mass);
				Add(places, "total", pe.Mass);
			}
			var rounded = result.ToDictionary(r => r.Key, r => r.Value.ToDictionary(p => p.Key, p => System.Math.Round(p.Value, 3)));
			string path = writeJson("mailcensus_" + name, new Dictionary<string, object>
			{
				["host"] = MultiplayerSession.IsHost,
				["time"] = GameClock.Instance != null ? System.Math.Round(GameClock.Instance.GetTime(), 1) : 0,
				["tags"] = rounded,
			});
			return path + " " + string.Join(" ", rounded.Select(r => r.Key + "=" + r.Value["total"].ToString("0.###", CultureInfo.InvariantCulture)));
		}

		private static void Add(Dictionary<string, double> places, string key, float mass) =>
			places[key] = (places.TryGetValue(key, out double m) ? m : 0) + mass;
	}
}
