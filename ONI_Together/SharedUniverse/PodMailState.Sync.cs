using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	public partial class PodMailState
	{
		// ---- host -------------------------------------------------------------------------------------------------

		private void HostUpdate(float t)
		{
			if (t >= _nextActivity)
			{
				_nextActivity = t + 1f;
				RefreshActivity();
				// Pods and their transit storages are spawned by now; give the load a moment to settle anyway.
				if (!_reconciled && PodMailbox.All.Count > 0 && t - _resolvedAt >= 2f)
					Reconcile();
				if (_reconciled)
				{
					if (!Enabled)
						FlushDisabled();
					else
						AutoSend();
				}
			}
			if (_reconciled && Enabled && t >= _nextArrivals)
			{
				_nextArrivals = t + 0.25f;
				DeliverDue("due");
			}
			if (MultiplayerSession.IsHostInSession && t >= _nextBroadcast)
			{
				_nextBroadcast = t + 0.5f;
				BroadcastIfChanged();
			}
		}

		private void RefreshActivity()
		{
			foreach (var box in PodMailbox.All)
				if (box != null)
					box.SetActive(Enabled && IsClaimedHome(box.WorldId));
		}

		/// <summary>After a load: shipments keep the items really in their sender's transit storage; strays go back out.</summary>
		private void Reconcile()
		{
			_reconciled = true;
			var transit = new Dictionary<int, List<int>>();
			foreach (var box in PodMailbox.All)
			{
				if (box == null || box.Transit == null)
					continue;
				var list = box.Transit.items.Where(go => go != null).Select(PodMailService.InstanceId).ToList();
				if (transit.TryGetValue(box.WorldId, out var existing))
					existing.AddRange(list);
				else
					transit[box.WorldId] = list;
			}
			var result = Model.Reconcile(transit);
			foreach (string warning in result.Warnings)
			{
				LoadWarnings.Add(warning);
				DebugConsole.LogWarning($"[PodMail] {warning}");
			}
			foreach (var pair in result.Orphans)
				PodMailService.ReturnOrphans(PodMailbox.ForWorld(pair.Key), pair.Value);
			foreach (var shipment in Model.Shipments)
				PodMailService.FillLines(shipment, PodMailbox.ForWorld(shipment.FromWorld));
			if (Model.Count > 0 || result.Orphans.Count > 0)
				DebugConsole.Log($"[PodMail] Reconciled after load: {Model.Describe(Now)}");
			MarkDirty();
		}

		/// <summary>Mail switched off on the host: nothing may stay hidden in a storage nobody can see.</summary>
		private void FlushDisabled()
		{
			if (_flushed)
				return;
			_flushed = true;
			int shipments = 0, outboxItems = 0;
			foreach (var shipment in Model.Shipments.ToList())
				if (PodMailService.Deliver(shipment, "mail switched off"))
					shipments++;
			foreach (var box in PodMailbox.All.ToList())
				outboxItems += PodMailService.EmptyOutbox(box);
			if (shipments > 0 || outboxItems > 0)
				DebugConsole.Log($"[PodMail] Mail is off: delivered {shipments} shipments at once and dropped {outboxItems} outbox items next to their pods.");
		}

		private void AutoSend()
		{
			foreach (var box in PodMailbox.All.ToList())
				if (box != null && box.IsActive && box.AutoSend && box.Destination >= 0 && box.IsFull && !WorldTimelineService.IsWorldPaused(box.WorldId))
					PodMailService.Send(box, true, out _);
		}

		/// <summary>HOST: delivers every shipment due now whose destination world is not paused. Returns how many arrived.</summary>
		public int DeliverDue(string why)
		{
			int n = 0;
			foreach (var shipment in Model.Due(Now))
			{
				int destWorld = PodMailRules.DeliveryWorld(shipment.FromWorld, shipment.ToWorld, w => PodMailbox.ForWorld(w) != null);
				if (WorldTimelineService.IsWorldPaused(destWorld))
					continue;
				if (PodMailService.Deliver(shipment, why))
					n++;
			}
			return n;
		}

		/// <summary>HOST: sends the state at once (after an arrival, so it follows the drop announcements in order).</summary>
		public void BroadcastNow()
		{
			_dirty = true;
			if (MultiplayerSession.IsHostInSession)
				BroadcastIfChanged();
		}

		private void BroadcastIfChanged()
		{
			string signature = Signature();
			if (!_dirty && signature == _lastSignature)
				return;
			_dirty = false;
			_lastSignature = signature;
			PacketSender.SendToAllClients(new PodMailStatePacket { Snapshot = BuildSnapshot() });
			SnapshotsSent++;
		}

		/// <summary>Cheap change detector: settings, storage counts and masses (0.1 kg), shipments.</summary>
		private string Signature()
		{
			var sb = new StringBuilder();
			sb.Append(Enabled ? '1' : '0');
			foreach (var box in PodMailbox.All)
			{
				if (box == null)
					continue;
				sb.Append('|').Append(box.WorldId).Append(box.IsActive ? 'a' : 'i').Append(box.Destination).Append(box.AutoSend ? 'y' : 'n');
				AppendStorage(sb, box.Outbox);
				AppendStorage(sb, box.Transit);
			}
			foreach (var s in Model.Shipments)
				sb.Append('#').Append(s.Id).Append('@').Append(Mathf.RoundToInt(s.ArriveAt));
			return sb.ToString();
		}

		private static void AppendStorage(StringBuilder sb, Storage storage)
		{
			if (storage == null)
				return;
			sb.Append(':').Append(storage.items.Count).Append('/').Append(Mathf.RoundToInt(storage.MassStored() * 10f));
		}

		public PodMailSnapshot BuildSnapshot()
		{
			var snapshot = new PodMailSnapshot { Enabled = Enabled, TransitSeconds = TransitSeconds, HostTime = Now };
			foreach (var box in PodMailbox.All.Where(b => b != null).OrderBy(b => b.WorldId))
			{
				string owner = PerPlayerOwnership.OwnerOfWorld(box.WorldId) ?? string.Empty;
				snapshot.Pods.Add(new PodMailPodView
				{
					World = box.WorldId,
					Active = box.IsActive,
					OwnerKey = owner,
					OwnerName = owner.Length > 0 ? PerPlayerOwnership.NameOf(owner) : string.Empty,
					WorldName = WorldName(box.WorldId),
					Destination = box.Destination,
					AutoSend = box.AutoSend,
					Outbox = box.Outbox != null ? BuildingUtils.EncodeStorageToBytes(box.Outbox) : System.Array.Empty<byte>(),
					Transit = box.Transit != null ? BuildingUtils.EncodeStorageToBytes(box.Transit) : System.Array.Empty<byte>(),
				});
			}
			foreach (var s in Model.Shipments)
			{
				snapshot.Shipments.Add(new PodMailShipmentView
				{
					Id = s.Id, From = s.FromWorld, To = s.ToWorld, ArriveAt = s.ArriveAt, Mass = s.Mass, ItemCount = s.ItemIds.Count,
					Lines = s.Lines.Select(l => new MailLine { Tag = l.Tag, Mass = l.Mass, Units = l.Units }).ToList(),
				});
			}
			return snapshot;
		}

		public static string WorldName(int world)
		{
			var container = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(world) : null;
			return container != null ? container.GetProperName() : "w" + world.ToString(CultureInfo.InvariantCulture);
		}

		/// <summary>HOST: a client reported Ready; it dropped what came while it loaded, so it gets the whole state.</summary>
		public static void OnClientReady(ulong connectionId)
		{
			var state = Instance;
			if (state == null || !state._resolved || !state.IsAuthority || !MultiplayerSession.IsHostInSession)
				return;
			PacketSender.SendToPlayer(connectionId, new PodMailStatePacket { Snapshot = state.BuildSnapshot() });
			state.SnapshotsSent++;
		}

		// ---- client -----------------------------------------------------------------------------------------------

		private void ClientUpdate(float t)
		{
			if (t < _nextActivity)
				return;
			_nextActivity = t + 1f;
			var mirror = Mirror;
			foreach (var box in PodMailbox.All)
				if (box != null)
					box.SetActive(mirror != null && mirror.Enabled && (mirror.FindPod(box.WorldId)?.Active ?? false));
		}

		/// <summary>CLIENT: takes the host's snapshot: activity, settings (unless changed here a moment ago) and contents.</summary>
		public void ApplyHost(PodMailSnapshot snapshot)
		{
			if (snapshot == null || IsAuthority && _resolved)
				return;
			Mirror = snapshot;
			Enabled = snapshot.Enabled;
			TransitSeconds = snapshot.TransitSeconds;
			SnapshotsApplied++;
			foreach (var view in snapshot.Pods)
			{
				var box = PodMailbox.ForWorld(view.World);
				if (box == null)
					continue;
				box.SetActive(snapshot.Enabled && view.Active);
				if (Time.unscaledTime - box.LocalChangeTime > 1.5f)
				{
					box.SetDestinationLocal(view.Destination);
					box.SetAutoSendLocal(view.AutoSend);
				}
				// Apply Transit BEFORE Outbox: when the host dispatches a shipment, the same GameObjects move
				// from Outbox to Transit under the same NetIds. Applying Transit first moves them cleanly via
				// StorageReconciler; applying Outbox first would schedule them for destruction before Transit
				// moves them in the same frame.
				ApplyBlob(box.Transit, view.World, view.Transit, _appliedTransit);
				ApplyBlob(box.Outbox, view.World, view.Outbox, _appliedOutbox);
			}
			PodMailSideScreen.RefreshOpen();
		}

		private static void ApplyBlob(Storage storage, int world, byte[] blob, Dictionary<int, byte[]> applied)
		{
			if (storage == null || blob == null || blob.Length == 0)
				return;
			if (applied.TryGetValue(world, out var last) && last.Length == blob.Length && last.SequenceEqual(blob))
				return;
			applied[world] = blob;
			BuildingUtils.RebuildStorageFromBytes(storage, blob, "Pod mail sync");
		}
	}
}
