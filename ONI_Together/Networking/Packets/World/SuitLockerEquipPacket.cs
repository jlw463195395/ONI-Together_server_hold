using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using Shared.Sync;
using System.IO;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	/// <summary>
	/// A duplicant took its suit from a suit locker (SuitLocker.EquipTo) or returned it (UnequipFrom) on the host.
	/// Clients do not walk their dupes through the checkpoint, so the reactables that do this never run there.
	/// Protocol 31: the packet names the suit, and the client moves that suit (wherever its copy is, made from the
	/// prefab when it has none) instead of replaying EquipTo, which equipped whatever the client's locker held and
	/// did nothing when the locker had already lost it.
	/// </summary>
	public class SuitLockerEquipPacket : IPacket
	{
		public int LockerNetId;
		public int MinionNetId;
		public bool Equip;
		// Protocol 31
		public int SuitNetId;
		public int SuitPrefabHash;
		/// <summary>Unequip: the host put the suit into the locker (false when it wore out and became a worn suit).</summary>
		public bool Stored;

		/// <summary>
		/// Above zero while the host runs EquipTo / UnequipFrom. The storage moves and the (un)assignment
		/// inside are covered by this packet: the client replays the whole call, in the same order.
		/// </summary>
		public static int InHostCall { get; private set; }
		private static bool _assignmentWasApplying;
		private static int _warnings;

		public static void BeginHostCall()
		{
			if (InHostCall++ == 0)
			{
				_assignmentWasApplying = AssignmentPacket.IsApplying;
				AssignmentPacket.IsApplying = true; // its patches send nothing while this is set
			}
		}

		public static void EndHostCall()
		{
			if (InHostCall <= 0)
			{
				InHostCall = 0;
				return;
			}
			if (--InHostCall == 0)
				AssignmentPacket.IsApplying = _assignmentWasApplying;
		}

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(LockerNetId);
			writer.Write(MinionNetId);
			writer.Write(Equip);
			writer.Write(SuitNetId);
			writer.Write(SuitPrefabHash);
			writer.Write(Stored);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			LockerNetId = reader.ReadInt32();
			MinionNetId = reader.ReadInt32();
			Equip = reader.ReadBoolean();
			SuitNetId = reader.ReadInt32();
			SuitPrefabHash = reader.ReadInt32();
			Stored = reader.ReadBoolean();
		}

		public static void Send(SuitLocker locker, Equipment equipment, bool equip, GameObject suit)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHostInSession || locker == null || equipment == null)
				return;
			// Runs in postfixes inside the game's own equip code: never throw there.
			try { SendInner(locker, equipment, equip, suit); }
			catch (System.Exception ex) { Warn($"send failed: {ex.Message}"); }
		}

		private static void SendInner(SuitLocker locker, Equipment equipment, bool equip, GameObject suit)
		{
			var minion = equipment.GetTargetGameObject();
			var minionIdentity = minion != null ? minion.GetComponent<NetworkIdentity>() : null;
			if (minionIdentity == null || minionIdentity.NetId == 0)
				return;

			var lockerIdentity = locker.gameObject.AddOrGet<NetworkIdentity>();
			lockerIdentity.RegisterIdentity();

			bool suitAlive = suit != null && !suit.IsNullOrDestroyed();
			var suitIdentity = suitAlive ? suit.GetNetIdentity() : null;
			var pickupable = suitAlive ? suit.GetComponent<Pickupable>() : null;
			var lockerStorage = locker.GetComponent<Storage>();

			PacketSender.SendToAllClients(new SuitLockerEquipPacket
			{
				LockerNetId = lockerIdentity.NetId,
				MinionNetId = minionIdentity.NetId,
				Equip = equip,
				SuitNetId = suitIdentity != null ? suitIdentity.NetId : 0,
				SuitPrefabHash = suitAlive ? suit.PrefabID().GetHashCode() : 0,
				Stored = !equip && pickupable != null && lockerStorage != null && pickupable.storage == lockerStorage,
			});
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost || !ONI_Together.Misc.Utils.IsInGame())
				return;
			try { DispatchInner(); }
			catch (System.Exception ex) { Warn($"replay failed: {ex.Message}"); }
		}

		private void DispatchInner()
		{
			if (!NetworkIdentityRegistry.TryGetComponent<SuitLocker>(LockerNetId, out var locker) || locker == null
				|| !NetworkIdentityRegistry.TryGetComponent<MinionIdentity>(MinionNetId, out var minion) || minion == null)
			{
				Warn($"Locker {LockerNetId} or dupe {MinionNetId} not found");
				return;
			}

			var equipment = minion.GetEquipment();
			if (equipment == null)
				return;

			GameObject suit = null;
			if (SuitNetId != 0 && NetworkIdentityRegistry.Exists(SuitNetId) && NetworkIdentityRegistry.TryGetGameObject(SuitNetId, out var known))
				suit = known;

			if (Equip)
			{
				// The host's suit, or (older drift) the one this locker holds here.
				if (suit == null && SuitNetId == 0)
					suit = locker.GetStoredOutfit()?.gameObject;
				SuitStateApplier.Apply(SuitNetId, suit, SuitLocation.Worn(MinionNetId), SuitPrefabHash, string.Empty);
				return;
			}

			if (suit == null)
			{
				var worn = equipment.GetAssignable(Db.Get().AssignableSlots.Suit);
				if (worn != null && (SuitNetId == 0 || !Stored))
					suit = worn.gameObject;
			}

			if (Stored)
			{
				var lockerIdentity = locker.GetComponent<NetworkIdentity>();
				var storage = locker.GetComponent<Storage>();
				int index = storage != null ? SuitStateApplier.StorageIndexOf(storage) : -1;
				if (lockerIdentity != null && index >= 0)
					SuitStateApplier.Apply(SuitNetId, suit, SuitLocation.Stored(lockerIdentity.NetId, (byte)index), SuitPrefabHash, string.Empty);
			}
			else if (suit != null)
			{
				// Worn out: the host turned it into a worn suit, which arrives as a spawn, and destroys this one.
				suit = SuitStateApplier.Apply(SuitNetId, suit, SuitLocation.Loose, SuitPrefabHash, string.Empty);
				if (suit != null && !suit.IsNullOrDestroyed())
					Storage.MakeItemInvisible(suit, is_stored: true, is_initializing: false);
			}

			// The host's duplicant wears nothing now: a suit it still wears here is not the host's.
			SuitStateApplier.TakeOffSuit(equipment);
		}

		private static void Warn(string message)
		{
			if (++_warnings <= 10 || _warnings % 100 == 0)
				DebugConsole.LogWarning($"[SuitLockerEquipPacket] {message} (#{_warnings})");
		}
	}
}
