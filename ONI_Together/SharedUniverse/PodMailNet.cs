using System.Collections.Generic;
using System.Globalization;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Packets.World.Handlers;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>Printing-pod mail, host -> clients: the whole mail state (<see cref="PodMailSnapshot"/>), sent on change.</summary>
	public class PodMailStatePacket : IPacket
	{
		public PodMailSnapshot Snapshot = new PodMailSnapshot();

		public void Serialize(BinaryWriter writer) => (Snapshot ?? new PodMailSnapshot()).Write(writer);

		public void Deserialize(BinaryReader reader)
		{
			try
			{
				Snapshot = PodMailSnapshot.Read(reader);
			}
			catch (System.Exception ex)
			{
				Snapshot = null;
				DebugConsole.LogWarning($"[PodMail] Dropped a malformed mail state: {ex.Message}");
			}
		}

		public void OnDispatched()
		{
			if (Snapshot == null || MultiplayerSession.IsHost)
				return;
			PodMailState.Instance?.ApplyHost(Snapshot);
		}
	}

	/// <summary>
	/// Printing-pod mail, host -> clients, sent right before the host drops a shipment (same reliable channel as the drop
	/// announcements): a client forgets any pending removal of those items. The host's store packet of an item a duplicant
	/// delivered to the outbox may have queued one (the client never had the carried item), and it would otherwise delete
	/// the arriving item again if the shipment arrives within that entry's minute.
	/// </summary>
	public class PodMailArrivalPacket : IPacket
	{
		public const int MaxIds = 4096;

		public int ShipmentId;
		public int From;
		public int To;
		public float Mass;
		public List<int> NetIds = new List<int>();

		public void Serialize(BinaryWriter writer)
		{
			writer.Write(ShipmentId);
			writer.Write(From);
			writer.Write(To);
			writer.Write(Mass);
			int n = System.Math.Min(NetIds?.Count ?? 0, MaxIds);
			writer.Write(n);
			for (int i = 0; i < n; i++)
				writer.Write(NetIds[i]);
		}

		public void Deserialize(BinaryReader reader)
		{
			ShipmentId = reader.ReadInt32();
			From = reader.ReadInt32();
			To = reader.ReadInt32();
			Mass = reader.ReadSingle();
			int n = reader.ReadInt32();
			if (n < 0 || n > MaxIds)
				throw new InvalidDataException($"pod mail arrival lists {n} items");
			NetIds = new List<int>(n);
			for (int i = 0; i < n; i++)
				NetIds.Add(reader.ReadInt32());
		}

		public void OnDispatched()
		{
			if (MultiplayerSession.IsHost)
				return;
			int cleared = 0;
			foreach (int id in NetIds)
			{
				if (StorageItemPacket.TryConsumePending(id))
					cleared++;
				if (GroundItemPickedUpPacket.TryConsumePending(id))
					cleared++;
			}
			DebugConsole.Log(string.Format(CultureInfo.InvariantCulture, "[PodMail] Shipment #{0} w{1} -> w{2} arrives: {3} items, {4:0.###} kg (cleared {5} pending removals).",
				ShipmentId, From, To, NetIds.Count, Mass, cleared));
			PodMailNotify.Arrived(From, To, Mass);
		}
	}

	/// <summary>
	/// Side-screen settings of a pod's mail as BuildingConfigPackets, so a client's change is an acknowledged command
	/// (SettingCommandHandler) like any other setting. Clients apply destination and auto-send to their mirror; only the
	/// host sends.
	/// </summary>
	internal sealed class PodMailConfigHandler : IBuildingConfigHandler
	{
		public static readonly int DestinationHash = Shared.Helpers.DeterministicHash.Hash32("PodMailDestination");
		public static readonly int AutoSendHash = Shared.Helpers.DeterministicHash.Hash32("PodMailAutoSend");
		public static readonly int SendNowHash = Shared.Helpers.DeterministicHash.Hash32("PodMailSendNow");

		private static readonly int[] Hashes = { DestinationHash, AutoSendHash, SendNowHash };

		public int[] SupportedConfigHashes => Hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			var box = go != null ? go.GetComponent<PodMailbox>() : null;
			if (box == null)
				return false;
			int hash = packet.ConfigHash;
			var state = PodMailState.Instance;
			if (hash == DestinationHash)
			{
				box.SetDestinationLocal(Mathf.RoundToInt(packet.Value));
				state?.MarkDirty();
				DebugConsole.Log($"[PodMail] w{box.WorldId} destination -> w{box.Destination} (remote)");
				return true;
			}
			if (hash == AutoSendHash)
			{
				box.SetAutoSendLocal(packet.Value > 0.5f);
				state?.MarkDirty();
				DebugConsole.Log($"[PodMail] w{box.WorldId} auto-send -> {box.AutoSend} (remote)");
				return true;
			}
			if (hash == SendNowHash)
			{
				if (state != null && state.IsAuthority)
					PodMailService.Send(box, false, out _);
				return true;
			}
			return false;
		}

		/// <summary>The host's value of a mail setting in SettingCommandHandler's read-back form; null when not a mail setting.</summary>
		public static float? ReadBack(GameObject go, int hash)
		{
			var box = go != null ? go.GetComponent<PodMailbox>() : null;
			if (box == null)
				return null;
			if (hash == DestinationHash)
				return box.Destination;
			if (hash == AutoSendHash)
				return box.AutoSend ? 1f : 0f;
			return null;
		}
	}

	/// <summary>What the pod screen and the TestHarness do: host applies, a client predicts and asks the host.</summary>
	internal static class PodMailActions
	{
		public static string SetDestination(PodMailbox box, int world)
		{
			if (box == null)
				return "no pod";
			box.SetDestinationLocal(world);
			return Apply(box, PodMailConfigHandler.DestinationHash, world, $"w{box.WorldId} destination -> w{box.Destination}");
		}

		public static string SetAutoSend(PodMailbox box, bool on)
		{
			if (box == null)
				return "no pod";
			box.SetAutoSendLocal(on);
			return Apply(box, PodMailConfigHandler.AutoSendHash, on ? 1f : 0f, $"w{box.WorldId} auto-send -> {on}");
		}

		public static string SendNow(PodMailbox box)
		{
			if (box == null)
				return "no pod";
			var state = PodMailState.Instance;
			if (state == null || !state.IsResolved)
				return "mail not ready";
			if (state.IsAuthority)
			{
				var refusal = PodMailService.Send(box, false, out var shipment);
				return refusal == PodMailRefusal.None ? $"sent shipment #{shipment.Id} w{shipment.FromWorld} -> w{shipment.ToWorld} items={shipment.ItemIds.Count} mass={shipment.Mass.ToString("0.###", CultureInfo.InvariantCulture)}" : $"refused {refusal}";
			}
			SendSetting(box, PodMailConfigHandler.SendNowHash, 0f);
			return $"sent request: send w{box.WorldId}";
		}

		private static string Apply(PodMailbox box, int hash, float value, string what)
		{
			var state = PodMailState.Instance;
			if (state == null || !state.IsResolved)
				return "mail not ready";
			if (state.IsAuthority)
			{
				state.MarkDirty();
				DebugConsole.Log($"[PodMail] {what}");
				return what;
			}
			box.LocalChangeTime = Time.unscaledTime;
			SendSetting(box, hash, value);
			return "sent request: " + what;
		}

		private static void SendSetting(PodMailbox box, int hash, float value)
		{
			var identity = box.GetComponent<NetworkIdentity>();
			PacketSender.SendToHost(new BuildingConfigPacket
			{
				NetId = identity != null ? identity.NetId : 0,
				Cell = Grid.PosToCell(box.gameObject),
				ConfigHash = hash,
				Value = value,
				ConfigType = BuildingConfigType.Float,
			});
		}
	}

	/// <summary>A small "mail arrived" pop-up at the receiving pod for its owner (and anyone looking at that world).</summary>
	internal static class PodMailNotify
	{
		public static void Arrived(int from, int to, float mass)
		{
			try
			{
				var box = PodMailbox.ForWorld(to);
				if (box == null || PopFXManager.Instance == null || from == to)
					return;
				bool mine = PerPlayerOwnership.OwnerOfWorld(to) == PerPlayerOwnership.LocalKey;
				bool viewing = ClusterManager.Instance != null && ClusterManager.Instance.activeWorldId == to;
				if (!mine && !viewing)
					return;
				string sender = PerPlayerOwnership.OwnerOfWorld(from) is string key ? PerPlayerOwnership.NameOf(key) : PodMailState.WorldName(from);
				PopFXManager.Instance.SpawnFX(PopFXManager.Instance.sprite_Plus,
					string.Format(STRINGS.UI.POD_MAIL.ARRIVED_POPUP, sender, GameUtil.GetFormattedMass(mass)), box.transform, Vector3.zero, 4f);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[PodMail] Arrival pop-up failed: {ex.Message}");
			}
		}
	}
}
