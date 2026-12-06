using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Printing-pod mail item moves (HOST only). Items are never destroyed or re-created: a shipment moves the outbox's
	/// objects into the pod's transit storage (no stack merging, so each object stays one shipment's), and on arrival drops
	/// those same objects next to the destination pod, where the mod's drop announcement shows them to every client.
	/// </summary>
	internal static class PodMailService
	{
		/// <summary>&gt;0 while mail moves items between its own storages: the mod's per-item store/remove packets stay quiet
		/// (clients mirror both storages through PodMailStatePacket instead).</summary>
		public static int MovingItems;

		public static int InstanceId(GameObject go) => go != null && go.TryGetComponent<KPrefabID>(out var id) ? id.InstanceID : 0;

		public static int NetIdOf(GameObject go) => go != null && go.TryGetComponent<NetworkIdentity>(out var identity) ? identity.NetId : 0;

		public static MailObjectKind KindOf(GameObject go)
		{
			if (go == null || go.GetComponent<Pickupable>() == null)
				return MailObjectKind.Other;
			if (go.GetComponent<MinionIdentity>() != null)
				return MailObjectKind.Duplicant;
			if (go.GetComponent<CreatureBrain>() != null
				|| go.GetComponent<Health>() != null
				|| go.HasTag(GameTags.Egg)
				|| go.GetDef<IncubationMonitor.Def>() != null)
				return MailObjectKind.Critter;
			return MailObjectKind.Item;
		}

		/// <summary>Outbox objects that may leave now: items no errand has reserved (a reserved one goes with the next shipment).</summary>
		public static List<GameObject> SendableItems(PodMailbox box)
		{
			var list = new List<GameObject>();
			if (box == null || box.Outbox == null)
				return list;
			foreach (var go in box.Outbox.items)
			{
				if (go == null || !PodMailRules.IsMailable(KindOf(go)))
					continue;
				var pickupable = go.GetComponent<Pickupable>();
				if (pickupable != null && pickupable.ReservedAmount > 0f)
					continue;
				list.Add(go);
			}
			return list;
		}

		/// <summary>HOST: sends the outbox to the pod's destination now. Automatic sends do not log refusals.</summary>
		public static PodMailRefusal Send(PodMailbox box, bool automatic, out MailShipment shipment)
		{
			shipment = null;
			var state = PodMailState.Instance;
			if (box == null || box.Outbox == null || box.Transit == null)
				return PodMailRefusal.NoPod;
			if (state == null || !state.IsResolved || !state.IsAuthority)
				return PodMailRefusal.Disabled;
			var items = SendableItems(box);
			var refusal = PodMailRules.CheckSend(state.Enabled, state.IsClaimedHome(box.WorldId), box.WorldId, box.Destination, state.HomesWithPod(), items.Count);
			if (refusal != PodMailRefusal.None)
			{
				if (!automatic)
					DebugConsole.Log($"[PodMail] w{box.WorldId} send refused: {refusal}");
				return refusal;
			}

			var ids = new List<int>();
			GameObject last = null;
			MovingItems++;
			try
			{
				foreach (var go in items)
				{
					if (!box.Outbox.items.Remove(go))
						continue;
					box.Outbox.ApplyStoredItemModifiers(go, false, false);
					// is_deserializing: no merging into another shipment's stack; the OnStore event still fires.
					box.Transit.Store(go, true, false, false, true);
					box.Transit.ApplyStoredItemModifiers(go, true, false);
					ids.Add(InstanceId(go));
					last = go;
				}
			}
			finally
			{
				MovingItems--;
			}
			if (last != null)
				box.Outbox.Trigger((int)GameHashes.OnStorageChange, last);

			float now = GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f;
			shipment = state.Model.Add(box.WorldId, box.Destination, now, state.TransitSeconds, ids);
			FillLines(shipment, box);
			state.Dispatched++;
			DebugConsole.Log(string.Format(CultureInfo.InvariantCulture, "[PodMail] {0} shipment #{1} w{2} -> w{3}: {4} items, {5:0.###} kg ({6}), arrives in {7:0} s",
				automatic ? "Auto" : "Manual", shipment.Id, shipment.FromWorld, shipment.ToWorld, shipment.ItemIds.Count, shipment.Mass, DescribeLines(shipment), state.TransitSeconds));
			state.MarkDirty();
			return PodMailRefusal.None;
		}

		/// <summary>HOST: drops a due shipment's objects next to its destination pod (or back at the sender's). True when done.</summary>
		public static bool Deliver(MailShipment shipment, string why)
		{
			var state = PodMailState.Instance;
			if (state == null || shipment == null)
				return false;
			var from = PodMailbox.ForWorld(shipment.FromWorld);
			if (from == null || from.Transit == null)
			{
				// The sending pod is gone; vanilla dropped its storages' items where it stood.
				DebugConsole.LogWarning($"[PodMail] Shipment #{shipment.Id}: the pod of w{shipment.FromWorld} is gone; its items stayed where the pod was.");
				state.Model.Remove(shipment.Id);
				state.MarkDirty();
				return true;
			}
			int world = PodMailRules.DeliveryWorld(shipment.FromWorld, shipment.ToWorld, w => PodMailbox.ForWorld(w) != null);
			var target = PodMailbox.ForWorld(world) ?? from;
			var wanted = new HashSet<int>(shipment.ItemIds);
			var items = from.Transit.items.Where(go => go != null && wanted.Contains(InstanceId(go))).ToList();
			float mass = items.Sum(go => go.TryGetComponent<PrimaryElement>(out var pe) ? pe.Mass : 0f);

			if (MultiplayerSession.IsHostInSession)
			{
				PacketSender.SendToAllClients(new PodMailArrivalPacket
				{
					ShipmentId = shipment.Id,
					From = shipment.FromWorld,
					To = target.WorldId,
					Mass = mass,
					NetIds = items.Select(NetIdOf).Where(id => id != 0).ToList(),
				});
			}
			DropAt(from.Transit, items, ArrivalPosition(target));
			state.Model.Remove(shipment.Id);
			state.Delivered++;
			DebugConsole.Log(string.Format(CultureInfo.InvariantCulture, "[PodMail] Shipment #{0} w{1} -> w{2} arrived{3} ({4}): {5} of {6} items, {7:0.###} kg at cell {8}",
				shipment.Id, shipment.FromWorld, target.WorldId, target.WorldId != shipment.ToWorld ? " back at the sender" : string.Empty, why,
				items.Count, shipment.ItemIds.Count, mass, Grid.PosToCell(target.gameObject)));
			if (items.Count < shipment.ItemIds.Count)
				DebugConsole.LogWarning($"[PodMail] Shipment #{shipment.Id}: {shipment.ItemIds.Count - items.Count} items were no longer in the transit storage.");
			state.BroadcastNow();
			PodMailNotify.Arrived(shipment.FromWorld, target.WorldId, mass);
			return true;
		}

		/// <summary>HOST: transit items no shipment owns go back out next to their pod.</summary>
		public static int ReturnOrphans(PodMailbox box, ICollection<int> instanceIds)
		{
			if (box == null || box.Transit == null || instanceIds == null || instanceIds.Count == 0)
				return 0;
			var items = box.Transit.items.Where(go => go != null && instanceIds.Contains(InstanceId(go))).ToList();
			DropAt(box.Transit, items, ArrivalPosition(box));
			return items.Count;
		}

		/// <summary>HOST, mail switched off: the outbox's items go out next to the pod (vanilla drop).</summary>
		public static int EmptyOutbox(PodMailbox box)
		{
			if (box == null || box.Outbox == null || box.Outbox.items.Count == 0)
				return 0;
			int n = box.Outbox.items.Count(go => go != null);
			box.Outbox.DropAll(false, false, default, false);
			return n;
		}

		private static void DropAt(Storage storage, List<GameObject> items, Vector3 position)
		{
			MovingItems++;
			try
			{
				foreach (var go in items)
				{
					if (go == null)
						continue;
					go.transform.SetPosition(position);
					storage.Drop(go, false);
				}
			}
			finally
			{
				MovingItems--;
			}
		}

		/// <summary>Where a care package lands: the pod's cell, half a cell up (the items fall to its floor).</summary>
		public static Vector3 ArrivalPosition(PodMailbox box)
		{
			var position = Grid.CellToPosCBC(Grid.PosToCell(box.gameObject), Grid.SceneLayer.Ore);
			position.y += 0.5f;
			return position;
		}

		public static void FillLines(MailShipment shipment, PodMailbox from)
		{
			if (shipment == null || from == null || from.Transit == null)
				return;
			var wanted = new HashSet<int>(shipment.ItemIds);
			var byTag = new Dictionary<string, MailLine>();
			float total = 0f;
			foreach (var go in from.Transit.items)
			{
				if (go == null || !wanted.Contains(InstanceId(go)) || !go.TryGetComponent<PrimaryElement>(out var pe))
					continue;
				string tag = go.PrefabID().Name;
				if (!byTag.TryGetValue(tag, out var line))
					byTag[tag] = line = new MailLine { Tag = tag };
				line.Mass += pe.Mass;
				line.Units += pe.Units;
				total += pe.Mass;
			}
			shipment.Mass = total;
			shipment.Lines = byTag.Values.OrderByDescending(l => l.Mass).Take(PodMailSnapshot.MaxLines).ToList();
		}

		public static string DescribeLines(MailShipment shipment) =>
			string.Join(", ", shipment.Lines.Select(l => string.Format(CultureInfo.InvariantCulture, "{0} {1:0.###} kg", l.Tag, l.Mass)));
	}
}
