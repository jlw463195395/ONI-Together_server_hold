using System;
using Shared.Helpers;

namespace Shared.Sync
{
	/// <summary>
	/// Wire bitflags packed into a single byte per solid conveyor rail cell update.
	/// </summary>
	public static class SolidConduitCellFlags
	{
		public const byte FlowDirectionMask = 0x07;
		public const byte HasItem = 1 << 3;
		public const byte IsElement = 1 << 4;
		public const byte HasDisease = 1 << 5;
		public const byte InitialOccupied = 1 << 6;

		public const byte FlowNone = 0;
		public const byte FlowLeft = 1;
		public const byte FlowRight = 2;
		public const byte FlowUp = 3;
		public const byte FlowDown = 4;

		public static byte ClampFlowDirection(int rawDirection)
		{
			return rawDirection >= FlowLeft && rawDirection <= FlowDown
				? (byte)rawDirection
				: FlowNone;
		}

		public static byte Pack(byte flowDirection, bool hasItem, bool isElement, bool hasDisease, bool initialOccupied)
		{
			byte flags = ClampFlowDirection(flowDirection);
			if (hasItem) flags |= HasItem;
			if (hasItem && isElement) flags |= IsElement;
			if (hasItem && hasDisease) flags |= HasDisease;
			if (initialOccupied) flags |= InitialOccupied;
			return flags;
		}

		public static byte UnpackFlowDirection(byte flags) => ClampFlowDirection(flags & FlowDirectionMask);
		public static bool UnpackHasItem(byte flags) => (flags & HasItem) != 0;
		public static bool UnpackIsElement(byte flags) => (flags & IsElement) != 0;
		public static bool UnpackHasDisease(byte flags) => (flags & HasDisease) != 0;
		public static bool UnpackInitialOccupied(byte flags) => (flags & InitialOccupied) != 0;
	}

	/// <summary>
	/// Compact per-client shadow state for one solid conveyor rail cell.
	/// </summary>
	public struct SolidConduitSlotSnapshot
	{
		public bool HasItem;
		public bool IsElement;
		public int ItemKeyHash;      // SimHashes int for elements, DeterministicHash.Hash32(prefabName) for prefabs
		public float Units;
		public float Temperature;
		public byte DiseaseIdx;
		public int DiseaseCount;
		public byte FlowDirection;
		public bool InitialOccupied;
	}

	/// <summary>
	/// Pure delta, batching, pooling, and ownership rules for solid conveyor rail synchronization.
	/// Kept free of Unity/ONI types so every invariant is covered by ONI_Together.Core.Tests.
	/// </summary>
	public static class SolidConduitSyncRules
	{
		public const int MaxUpdatesPerPacket = 32;
		public const int MaxUpdatesPerDeserialize = 512;
		public const float UnitsChangeThreshold = 0.01f;
		public const float TemperatureChangeThreshold = 0.5f;
		public const int MaxPooledPerKey = 64;
		public const int MaxPooledTotal = 256;

		public static int ComputeItemKeyHash(bool isElement, int elementHash, string prefabName)
		{
			if (isElement)
				return elementHash;
			return string.IsNullOrEmpty(prefabName) ? 0 : DeterministicHash.Hash32(prefabName);
		}

		public static bool HasChanged(
			in SolidConduitSlotSnapshot previous,
			in SolidConduitSlotSnapshot current,
			float unitsThreshold = UnitsChangeThreshold,
			float tempThreshold = TemperatureChangeThreshold)
		{
			if (previous.HasItem != current.HasItem)
				return true;
			if (previous.FlowDirection != current.FlowDirection)
				return true;
			if (previous.InitialOccupied != current.InitialOccupied)
				return true;
			if (!current.HasItem)
				return false;

			if (previous.IsElement != current.IsElement)
				return true;
			if (previous.ItemKeyHash != current.ItemKeyHash)
				return true;
			if (Math.Abs(previous.Units - current.Units) > unitsThreshold)
				return true;
			if (Math.Abs(previous.Temperature - current.Temperature) > tempThreshold)
				return true;
			if (previous.DiseaseIdx != current.DiseaseIdx || previous.DiseaseCount != current.DiseaseCount)
				return true;

			return false;
		}

		/// <summary>
		/// Decides whether a rail cell should be emitted for a specific client on this tick.
		/// Regular ticks emit strictly on change; force ticks re-assert occupied/moving cells and
		/// every 3rd force tick sweeps empty cells as well so stale client visuals always self-heal.
		/// </summary>
		public static bool ShouldEmitSlot(
			in SolidConduitSlotSnapshot previous,
			in SolidConduitSlotSnapshot current,
			bool forceRefresh,
			bool includeEmptyOnForce)
		{
			if (!forceRefresh)
				return HasChanged(previous, current);

			if (!includeEmptyOnForce
				&& !current.HasItem
				&& !previous.HasItem
				&& current.FlowDirection == SolidConduitCellFlags.FlowNone
				&& previous.FlowDirection == SolidConduitCellFlags.FlowNone
				&& !current.InitialOccupied
				&& !previous.InitialOccupied)
			{
				return false;
			}

			return true;
		}

		/// <summary>
		/// Even when every visible rail cell on a homogeneous moving loop has the exact same item/mass/direction
		/// as the previous tick (0 cell deltas), the client still needs a 5-byte tick-edge pulse so it resets
		/// SolidConduitFlow.lastUpdateTime and keeps 60 FPS continuous sliding smooth.
		/// </summary>
		public static bool ShouldSendTickEdgePulse(bool isTickEdge, bool anyVisibleMoving, bool anyPacketAlreadySentForTick)
		{
			return isTickEdge && anyVisibleMoving && !anyPacketAlreadySentForTick;
		}

		/// <summary>
		/// Only the first packet emitted for a client in a host rail tick carries IsTickEdge = true so multi-packet
		/// batches reset lastUpdateTime exactly once.
		/// </summary>
		public static bool PacketGetsTickEdge(bool isTickEdge, int packetIndexInTickForClient)
		{
			return isTickEdge && packetIndexInTickForClient == 0;
		}

		/// <summary>
		/// Host: suppress loose-ground spawn/announcement broadcasts while an item is riding on a solid conveyor rail
		/// or being split/transferred by a solid rail dispenser, bridge, valve, filter, or consumer.
		/// </summary>
		public static bool ShouldSuppressLooseBroadcast(int transferDepth, bool isOnSolidConduit)
		{
			return transferDepth > 0 || isOnSolidConduit;
		}

		/// <summary>
		/// Host: when a previously announced item enters a solid rail directly (e.g. Mass &lt;= 20 kg leaving
		/// SolidConduitInbox without a split), tell clients to destroy their old ground/storage copy so it does not
		/// linger as an invisible floor zombie while SolidConduitSyncer mirrors its rail visual.
		/// </summary>
		public static bool ShouldDestroyOldTrackedItemOnRailEntry(int netId, bool announcedToClients, bool removalBroadcastSent)
		{
			return netId != 0 && announcedToClients && !removalBroadcastSent;
		}

		/// <summary>
		/// Client: only recycle visuals created and owned by SolidConduitSyncer that have no NetworkIdentity.
		/// Items loaded from a save file (or carrying a NetworkIdentity) must be destroyed cleanly instead.
		/// </summary>
		public static bool CanPoolClientRailVisual(bool isClientOwnedVisual, bool hasNetworkIdentity, int totalPooled, int keyPooled)
		{
			return isClientOwnedVisual
				&& !hasNetworkIdentity
				&& totalPooled < MaxPooledTotal
				&& keyPooled < MaxPooledPerKey;
		}

		/// <summary>
		/// Returns true when an incoming client rail item can reuse the existing visual in-place without
		/// removing or reallocating the Pickupable handle.
		/// </summary>
		public static bool CanReuseVisualInPlace(
			bool isClientOwnedVisual,
			bool hasNetworkIdentity,
			bool existingIsElement,
			int existingKeyHash,
			bool incomingIsElement,
			int incomingKeyHash)
		{
			return isClientOwnedVisual
				&& !hasNetworkIdentity
				&& existingIsElement == incomingIsElement
				&& existingKeyHash == incomingKeyHash;
		}
	}
}
