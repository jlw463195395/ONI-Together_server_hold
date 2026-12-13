namespace Shared.Sync
{
	public readonly struct OperationalSnapshot
	{
		public readonly bool IsOperational;
		public readonly bool IsFunctional;
		public readonly bool IsActive;
		public readonly bool IsPowered;

		public OperationalSnapshot(bool isOperational, bool isFunctional, bool isActive, bool isPowered)
		{
			IsOperational = isOperational;
			IsFunctional = isFunctional;
			IsActive = isActive;
			IsPowered = isPowered;
		}
	}

	public readonly struct OperationalDiff
	{
		public readonly bool FunctionalChanged;
		public readonly bool OperationalChanged;
		public readonly bool ActiveChanged;
		public readonly bool GlobalChanged;

		public OperationalDiff(bool functionalChanged, bool operationalChanged, bool activeChanged)
		{
			FunctionalChanged = functionalChanged;
			OperationalChanged = operationalChanged;
			ActiveChanged = activeChanged;
			GlobalChanged = operationalChanged || activeChanged;
		}
	}

	/// <summary>
	/// Pure transition &amp; gating rules for client-side <c>Operational</c> state replay.
	/// </summary>
	public static class OperationalStateModel
	{
		/// <summary>
		/// Clients must fall back to local save/spawn backing fields until the first authoritative
		/// host <c>OperationalStatePacket</c> arrives; once received, host state is authoritative.
		/// </summary>
		public static bool ShouldUseSyncedState(bool isClient, bool isSpawned, bool hasReceivedState)
		{
			return isClient && isSpawned && hasReceivedState;
		}

		/// <summary>
		/// Only buildings with an <c>EnergyConsumer</c> (or existing <c>PoweredFlag</c>) should have
		/// <c>EnergyConsumer.PoweredFlag</c> written into <c>Operational.Flags</c>, avoiding false
		/// unpowered flags on non-electrical buildings.
		/// </summary>
		public static bool ShouldWritePoweredFlag(bool hasEnergyConsumerOrFlag) => hasEnergyConsumerOrFlag;

		/// <summary>
		/// Computes which ONI <c>Operational</c> GameHashes events must fire when applying a host packet.
		/// On first receipt (when <paramref name="hadReceivedState"/> is false), compares against the local
		/// component's current state and forces convergence if anything differs (or if operational/active/functional
		/// differs from baseline).
		/// </summary>
		public static OperationalDiff ComputeDiff(bool hadReceivedState, OperationalSnapshot previous, OperationalSnapshot incoming)
		{
			if (!hadReceivedState)
			{
				return new OperationalDiff(
					functionalChanged: previous.IsFunctional != incoming.IsFunctional,
					operationalChanged: previous.IsOperational != incoming.IsOperational,
					activeChanged: previous.IsActive != incoming.IsActive);
			}

			return new OperationalDiff(
				functionalChanged: previous.IsFunctional != incoming.IsFunctional,
				operationalChanged: previous.IsOperational != incoming.IsOperational,
				activeChanged: previous.IsActive != incoming.IsActive);
		}
	}
}
