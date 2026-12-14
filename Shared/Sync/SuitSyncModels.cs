using System;

namespace Shared.Sync
{
	/// <summary>Where the host keeps a suit (atmo/jet/lead suit, oxygen mask).</summary>
	public enum SuitLocationKind : byte
	{
		/// <summary>Not reported (a wearer that is not a live duplicant, a holder without a NetId).</summary>
		Unknown = 0,
		/// <summary>Worn by the duplicant <see cref="SuitLocation.OwnerNetId"/>.</summary>
		Worn = 1,
		/// <summary>Inside storage <see cref="SuitLocation.StorageIndex"/> of the holder <see cref="SuitLocation.OwnerNetId"/>.</summary>
		Stored = 2,
		/// <summary>Lying in the world (the chunk reconciliation places it).</summary>
		Loose = 3,
		/// <summary>Carried by the duplicant <see cref="SuitLocation.OwnerNetId"/> (clients show a carry visual instead).</summary>
		Carried = 4,
	}

	public struct SuitLocation : IEquatable<SuitLocation>
	{
		public SuitLocationKind Kind;
		public int OwnerNetId;
		public byte StorageIndex;

		public SuitLocation(SuitLocationKind kind, int ownerNetId, byte storageIndex)
		{
			Kind = kind;
			OwnerNetId = kind == SuitLocationKind.Loose || kind == SuitLocationKind.Unknown ? 0 : ownerNetId;
			StorageIndex = kind == SuitLocationKind.Stored ? storageIndex : (byte)0;
		}

		public static SuitLocation Worn(int wearerNetId) => new SuitLocation(SuitLocationKind.Worn, wearerNetId, 0);
		public static SuitLocation Stored(int holderNetId, byte index) => new SuitLocation(SuitLocationKind.Stored, holderNetId, index);
		public static SuitLocation Carried(int dupeNetId) => new SuitLocation(SuitLocationKind.Carried, dupeNetId, 0);
		public static readonly SuitLocation Loose = new SuitLocation(SuitLocationKind.Loose, 0, 0);
		public static readonly SuitLocation Unknown = default;

		public bool Equals(SuitLocation other) => Kind == other.Kind && OwnerNetId == other.OwnerNetId && StorageIndex == other.StorageIndex;
		public override bool Equals(object obj) => obj is SuitLocation other && Equals(other);
		public override int GetHashCode() => ((int)Kind * 397) ^ OwnerNetId ^ (StorageIndex << 24);
		public override string ToString() => Kind == SuitLocationKind.Stored ? $"{Kind}({OwnerNetId}:{StorageIndex})" : OwnerNetId != 0 ? $"{Kind}({OwnerNetId})" : Kind.ToString();
	}

	/// <summary>Steps a client takes so its copy of a suit sits where the host's does, in this order.</summary>
	[Flags]
	public enum SuitFixSteps : byte
	{
		None = 0,
		/// <summary>The client has no object under the host's NetId: make one from the prefab.</summary>
		Create = 1 << 0,
		/// <summary>Take it off the duplicant wearing it here (as an unassignment the host already made).</summary>
		Unequip = 1 << 1,
		/// <summary>Take it out of the storage holding it here.</summary>
		LeaveStorage = 1 << 2,
		/// <summary>Put it into the host's holder storage.</summary>
		Store = 1 << 3,
		/// <summary>Put it on the host's wearer (taking off whatever suit that duplicant wears here).</summary>
		Equip = 1 << 4,
	}

	public static class SuitLocationPlanner
	{
		/// <summary>
		/// Client: the steps from <paramref name="local"/> to the host's <paramref name="host"/> location.
		/// Unknown and carried host states are in flight or not mirrored, so nothing moves; a suit the host has
		/// lying in the world is created by the chunk reconciliation, not here. A local suit inside a duplicant's
		/// storage is a carry visual's leftover and is left to the carry packets.
		/// </summary>
		public static SuitFixSteps Plan(SuitLocation host, bool localExists, SuitLocation local)
		{
			if (host.Kind == SuitLocationKind.Unknown || host.Kind == SuitLocationKind.Carried)
				return SuitFixSteps.None;
			if (host.Kind != SuitLocationKind.Loose && host.OwnerNetId == 0)
				return SuitFixSteps.None;

			if (!localExists)
			{
				switch (host.Kind)
				{
					case SuitLocationKind.Worn: return SuitFixSteps.Create | SuitFixSteps.Equip;
					case SuitLocationKind.Stored: return SuitFixSteps.Create | SuitFixSteps.Store;
					default: return SuitFixSteps.None;
				}
			}

			if (local.Kind == SuitLocationKind.Carried || local.Kind == SuitLocationKind.Unknown)
				return SuitFixSteps.None;
			if (local.Equals(host))
				return SuitFixSteps.None;

			var steps = SuitFixSteps.None;
			if (local.Kind == SuitLocationKind.Worn)
				steps |= SuitFixSteps.Unequip;
			if (local.Kind == SuitLocationKind.Stored)
				steps |= SuitFixSteps.LeaveStorage;

			switch (host.Kind)
			{
				case SuitLocationKind.Worn:
					steps |= SuitFixSteps.Equip;
					break;
				case SuitLocationKind.Stored:
					steps |= SuitFixSteps.Store;
					break;
			}
			return steps;
		}

		public static bool Has(this SuitFixSteps steps, SuitFixSteps step) => (steps & step) == step;
	}

	/// <summary>Host cadence of the suit state: on every change, and again at a slow interval so drift heals.</summary>
	public static class SuitStateCadence
	{
		public const float RefreshSeconds = 10f;
		public const float TimeEquippedEpsilonCycles = 0.001f;

		public static bool ShouldSend(bool hasSent, in SuitTankSnapshot prev, in SuitTankSnapshot next, float lastSentAt, float now)
		{
			if (!hasSent)
				return true;
			if (!prev.Location.Equals(next.Location) || prev.FacadeHash != next.FacadeHash)
				return true;
			if (Math.Abs(prev.TimeEquipped - next.TimeEquipped) >= TimeEquippedEpsilonCycles)
				return true;
			if (SuitTankDeltaPolicy.ShouldSend(prev, next))
				return true;
			return now - lastSentAt >= RefreshSeconds;
		}

		/// <summary>Suits carried by a duplicant are not on the client (it shows a carry visual): their values wait for the store.</summary>
		public static bool Sends(SuitLocationKind kind) => kind != SuitLocationKind.Carried;
	}
}
