using System;
using Shared.Sync;

/// <summary>
/// Unit tests for Protocol 36 solid conveyor rail synchronization rules (Shared/Sync/SolidConduitSyncRules.cs):
/// flag packing, delta detection, force-refresh empty sweep cadence, homogeneous-loop tick-edge pulses,
/// batch tick-edge placement, host transfer broadcast suppression, rail-entry zombie removal, and client visual pooling.
/// </summary>
internal static class SolidConduitSyncTests
{
	public static readonly (string Name, System.Action Run)[] All =
	{
		("solid conduit flags: pack/unpack round-trips all fields", FlagsRoundTrip),
		("solid conduit flags: invalid/blocked flow directions clamp to None", FlagsClampDirection),
		("solid conduit flags: empty cell clears IsElement and HasDisease bits", FlagsEmptyClearsItemBits),
		("solid conduit delta: identical snapshot produces no change", DeltaIdentical),
		("solid conduit delta: item presence, type, mass, temp, disease, flow, initialOccupied changes detected", DeltaDetectsAllChanges),
		("solid conduit delta: sub-threshold mass/temp noise ignored", DeltaIgnoresNoise),
		("solid conduit delta: force refresh skips untouched empty cells except on full empty sweep", ForceRefreshEmptySweepCadence),
		("solid conduit tick pulse: homogeneous moving loop emits pulse only when no packet sent yet", TickEdgePulseRules),
		("solid conduit batching: only first packet in tick carries IsTickEdge", BatchTickEdgePlacement),
		("solid conduit ownership: loose broadcast suppressed when in transfer or on rail", LooseBroadcastSuppression),
		("solid conduit ownership: tracked item entering rail directly emits one removal", RailEntryRemovalRules),
		("solid conduit client pool: rejects save-loaded or networked visuals and respects caps", ClientVisualPoolRules),
		("solid conduit client reuse: requires owned identity-less visual with matching key", ClientVisualReuseRules),
		("solid conduit key hash: element uses hash directly and prefab uses deterministic hash", ItemKeyHashRules),
	};

	private static void Expect(bool condition, string what)
	{
		if (!condition)
			throw new Exception(what);
	}

	private static void FlagsRoundTrip()
	{
		for (byte dir = 0; dir <= 4; dir++)
		{
			foreach (bool hasItem in new[] { false, true })
			foreach (bool isEl in new[] { false, true })
			foreach (bool hasDis in new[] { false, true })
			foreach (bool initOcc in new[] { false, true })
			{
				byte packed = SolidConduitCellFlags.Pack(dir, hasItem, isEl, hasDis, initOcc);
				Expect(SolidConduitCellFlags.UnpackFlowDirection(packed) == dir, $"dir {dir}");
				Expect(SolidConduitCellFlags.UnpackHasItem(packed) == hasItem, $"hasItem {hasItem}");
				Expect(SolidConduitCellFlags.UnpackIsElement(packed) == (hasItem && isEl), $"isEl {hasItem}/{isEl}");
				Expect(SolidConduitCellFlags.UnpackHasDisease(packed) == (hasItem && hasDis), $"hasDis {hasItem}/{hasDis}");
				Expect(SolidConduitCellFlags.UnpackInitialOccupied(packed) == initOcc, $"initOcc {initOcc}");
			}
		}
	}

	private static void FlagsClampDirection()
	{
		Expect(SolidConduitCellFlags.ClampFlowDirection(-1) == SolidConduitCellFlags.FlowNone, "Blocked (-1) -> None");
		Expect(SolidConduitCellFlags.ClampFlowDirection(0) == SolidConduitCellFlags.FlowNone, "None -> None");
		Expect(SolidConduitCellFlags.ClampFlowDirection(5) == SolidConduitCellFlags.FlowNone, "Num (5) -> None");
		Expect(SolidConduitCellFlags.ClampFlowDirection(99) == SolidConduitCellFlags.FlowNone, "out of range -> None");
		Expect(SolidConduitCellFlags.ClampFlowDirection(3) == SolidConduitCellFlags.FlowUp, "Up preserved");
	}

	private static void FlagsEmptyClearsItemBits()
	{
		byte packed = SolidConduitCellFlags.Pack(SolidConduitCellFlags.FlowRight, hasItem: false, isElement: true, hasDisease: true, initialOccupied: true);
		Expect(!SolidConduitCellFlags.UnpackHasItem(packed), "empty");
		Expect(!SolidConduitCellFlags.UnpackIsElement(packed), "isElement cleared");
		Expect(!SolidConduitCellFlags.UnpackHasDisease(packed), "hasDisease cleared");
		Expect(SolidConduitCellFlags.UnpackFlowDirection(packed) == SolidConduitCellFlags.FlowRight, "flow kept for Consumer-emptied destination");
		Expect(SolidConduitCellFlags.UnpackInitialOccupied(packed), "initialOccupied kept");
	}

	private static SolidConduitSlotSnapshot MakeRock(float units = 20f, float temp = 1073.15f, byte dir = SolidConduitCellFlags.FlowRight) =>
		new SolidConduitSlotSnapshot
		{
			HasItem = true,
			IsElement = true,
			ItemKeyHash = -999111,
			Units = units,
			Temperature = temp,
			DiseaseIdx = byte.MaxValue,
			DiseaseCount = 0,
			FlowDirection = dir,
			InitialOccupied = true,
		};

	private static void DeltaIdentical()
	{
		var a = MakeRock();
		var b = MakeRock();
		Expect(!SolidConduitSyncRules.HasChanged(in a, in b), "identical rock should not trigger delta");

		var emptyA = new SolidConduitSlotSnapshot { DiseaseIdx = byte.MaxValue };
		var emptyB = new SolidConduitSlotSnapshot { DiseaseIdx = byte.MaxValue };
		Expect(!SolidConduitSyncRules.HasChanged(in emptyA, in emptyB), "identical empty should not trigger delta");
	}

	private static void DeltaDetectsAllChanges()
	{
		var baseSnap = MakeRock();

		var empty = new SolidConduitSlotSnapshot { DiseaseIdx = byte.MaxValue };
		Expect(SolidConduitSyncRules.HasChanged(in baseSnap, in empty), "occupied -> empty");
		Expect(SolidConduitSyncRules.HasChanged(in empty, in baseSnap), "empty -> occupied");

		var diffKind = baseSnap;
		diffKind.IsElement = false;
		Expect(SolidConduitSyncRules.HasChanged(in baseSnap, in diffKind), "element vs prefab");

		var diffKey = baseSnap;
		diffKey.ItemKeyHash += 1;
		Expect(SolidConduitSyncRules.HasChanged(in baseSnap, in diffKey), "item hash change");

		var diffUnits = baseSnap;
		diffUnits.Units = 19.95f;
		Expect(SolidConduitSyncRules.HasChanged(in baseSnap, in diffUnits), "units delta > 0.01");

		var diffTemp = baseSnap;
		diffTemp.Temperature = 1072.0f;
		Expect(SolidConduitSyncRules.HasChanged(in baseSnap, in diffTemp), "temp delta > 0.5 K");

		var diffDisease = baseSnap;
		diffDisease.DiseaseIdx = 1;
		diffDisease.DiseaseCount = 500;
		Expect(SolidConduitSyncRules.HasChanged(in baseSnap, in diffDisease), "disease change");

		var diffFlow = baseSnap;
		diffFlow.FlowDirection = SolidConduitCellFlags.FlowNone;
		Expect(SolidConduitSyncRules.HasChanged(in baseSnap, in diffFlow), "flow stopped (e.g. world paused)");

		var diffInitial = baseSnap;
		diffInitial.InitialOccupied = false;
		Expect(SolidConduitSyncRules.HasChanged(in baseSnap, in diffInitial), "initialOccupied change");
	}

	private static void DeltaIgnoresNoise()
	{
		var a = MakeRock(units: 20f, temp: 1073.15f);
		var b = MakeRock(units: 19.995f, temp: 1073.50f);
		Expect(!SolidConduitSyncRules.HasChanged(in a, in b), "tiny mass/temp drift below thresholds ignored");
	}

	private static void ForceRefreshEmptySweepCadence()
	{
		var empty = new SolidConduitSlotSnapshot { DiseaseIdx = byte.MaxValue };
		var rock = MakeRock();

		Expect(!SolidConduitSyncRules.ShouldEmitSlot(in empty, in empty, forceRefresh: false, includeEmptyOnForce: false), "normal empty skipped");
		Expect(!SolidConduitSyncRules.ShouldEmitSlot(in empty, in empty, forceRefresh: true, includeEmptyOnForce: false), "ordinary force skips unchanged empty");
		Expect(SolidConduitSyncRules.ShouldEmitSlot(in empty, in empty, forceRefresh: true, includeEmptyOnForce: true), "3rd force sweeps empty to clear ghosts");
		Expect(SolidConduitSyncRules.ShouldEmitSlot(in rock, in rock, forceRefresh: true, includeEmptyOnForce: false), "ordinary force always re-asserts occupied cells");
		Expect(SolidConduitSyncRules.ShouldEmitSlot(in rock, in empty, forceRefresh: false, includeEmptyOnForce: false), "occupied -> empty always emitted immediately");
	}

	private static void TickEdgePulseRules()
	{
		Expect(SolidConduitSyncRules.ShouldSendTickEdgePulse(isTickEdge: true, anyVisibleMoving: true, anyPacketAlreadySentForTick: false), "needs pulse on homogeneous moving loop");
		Expect(!SolidConduitSyncRules.ShouldSendTickEdgePulse(isTickEdge: true, anyVisibleMoving: true, anyPacketAlreadySentForTick: true), "no duplicate pulse when delta packet already carried tick edge");
		Expect(!SolidConduitSyncRules.ShouldSendTickEdgePulse(isTickEdge: true, anyVisibleMoving: false, anyPacketAlreadySentForTick: false), "stationary rails need no pulse");
		Expect(!SolidConduitSyncRules.ShouldSendTickEdgePulse(isTickEdge: false, anyVisibleMoving: true, anyPacketAlreadySentForTick: false), "fallback update is never a tick edge");
	}

	private static void BatchTickEdgePlacement()
	{
		Expect(SolidConduitSyncRules.PacketGetsTickEdge(isTickEdge: true, packetIndexInTickForClient: 0), "first packet carries tick edge");
		Expect(!SolidConduitSyncRules.PacketGetsTickEdge(isTickEdge: true, packetIndexInTickForClient: 1), "second packet in same tick does not reset lastUpdateTime again");
		Expect(!SolidConduitSyncRules.PacketGetsTickEdge(isTickEdge: false, packetIndexInTickForClient: 0), "fallback packet never sets IsTickEdge");
	}

	private static void LooseBroadcastSuppression()
	{
		Expect(!SolidConduitSyncRules.ShouldSuppressLooseBroadcast(transferDepth: 0, isOnSolidConduit: false), "normal loose ground drop allowed");
		Expect(SolidConduitSyncRules.ShouldSuppressLooseBroadcast(transferDepth: 1, isOnSolidConduit: false), "dispenser/bridge Take suppressed");
		Expect(SolidConduitSyncRules.ShouldSuppressLooseBroadcast(transferDepth: 0, isOnSolidConduit: true), "on-rail item suppressed");
		Expect(SolidConduitSyncRules.ShouldSuppressLooseBroadcast(transferDepth: 2, isOnSolidConduit: true), "nested transfer suppressed");
	}

	private static void RailEntryRemovalRules()
	{
		Expect(SolidConduitSyncRules.ShouldDestroyOldTrackedItemOnRailEntry(netId: 42, announcedToClients: true, removalBroadcastSent: false), "previously announced <=20kg item entering rail destroys client copy");
		Expect(!SolidConduitSyncRules.ShouldDestroyOldTrackedItemOnRailEntry(netId: 0, announcedToClients: true, removalBroadcastSent: false), "unregistered NetId ignored");
		Expect(!SolidConduitSyncRules.ShouldDestroyOldTrackedItemOnRailEntry(netId: 42, announcedToClients: false, removalBroadcastSent: false), "unannounced split ignored");
		Expect(!SolidConduitSyncRules.ShouldDestroyOldTrackedItemOnRailEntry(netId: 42, announcedToClients: true, removalBroadcastSent: true), "already removed item does not double-send");
	}

	private static void ClientVisualPoolRules()
	{
		Expect(SolidConduitSyncRules.CanPoolClientRailVisual(true, false, 0, 0), "clean client-owned visual is poolable");
		Expect(!SolidConduitSyncRules.CanPoolClientRailVisual(false, false, 0, 0), "save-deserialized rail item must never enter pool");
		Expect(!SolidConduitSyncRules.CanPoolClientRailVisual(true, true, 0, 0), "item carrying NetworkIdentity must never enter pool");
		Expect(!SolidConduitSyncRules.CanPoolClientRailVisual(true, false, SolidConduitSyncRules.MaxPooledTotal, 0), "respects total pool cap");
		Expect(!SolidConduitSyncRules.CanPoolClientRailVisual(true, false, 10, SolidConduitSyncRules.MaxPooledPerKey), "respects per-key pool cap");
	}

	private static void ClientVisualReuseRules()
	{
		Expect(SolidConduitSyncRules.CanReuseVisualInPlace(true, false, true, 123, true, 123), "owned same-key element reuses in place");
		Expect(!SolidConduitSyncRules.CanReuseVisualInPlace(false, false, true, 123, true, 123), "save-loaded visual replaced with clean owned visual");
		Expect(!SolidConduitSyncRules.CanReuseVisualInPlace(true, true, true, 123, true, 123), "networked item never reused in place");
		Expect(!SolidConduitSyncRules.CanReuseVisualInPlace(true, false, true, 123, false, 123), "element vs prefab mismatch");
		Expect(!SolidConduitSyncRules.CanReuseVisualInPlace(true, false, true, 123, true, 456), "different element hash");
	}

	private static void ItemKeyHashRules()
	{
		Expect(SolidConduitSyncRules.ComputeItemKeyHash(true, -12345, "ignored") == -12345, "element keeps SimHashes int");
		int eggHash1 = SolidConduitSyncRules.ComputeItemKeyHash(false, 0, "DreckoPlasticEgg");
		int eggHash2 = SolidConduitSyncRules.ComputeItemKeyHash(false, 999, "DreckoPlasticEgg");
		int rockHash = SolidConduitSyncRules.ComputeItemKeyHash(false, 0, "SpicyTofu");
		Expect(eggHash1 != 0 && eggHash1 == eggHash2, "prefab key hash deterministic");
		Expect(eggHash1 != rockHash, "distinct prefabs produce distinct key hashes");
		Expect(SolidConduitSyncRules.ComputeItemKeyHash(false, 0, "") == 0, "empty prefab returns 0");
	}
}
