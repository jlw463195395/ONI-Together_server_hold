using Shared.Sync;

internal static class Protocol30Wave3Tests
{
	public static readonly (string Name, System.Action Run)[] All =
	{
		("suit tank delta suppresses small jitter and fires on threshold or empty boundary", SuitTankDeltaRules),
		("suit tank clamping sanitizes NaN, Infinity, and out-of-range values", SuitTankClamping),
		("attribute level delta fires immediately on level up and throttles minor xp ticks", AttributeLevelRules),
		("building visual delta catches boundary transitions to zero or one", BuildingVisualRules),
		("fog reveal deduper suppresses redundant smaller radii and accepts expansions", FogRevealDeduperRules),
		("logic switch filter exempts manual toggles including Gantry and ObjectDispenser", LogicSwitchFilterRules),
		("suit location: a missing worn or stored suit is created, a missing loose one is left to the chunk reconciler", SuitPlanMissing),
		("suit location: a suit stored or loose here but worn on the host is taken out and put on", SuitPlanToWorn),
		("suit location: a suit worn here but stored or loose on the host comes off first", SuitPlanFromWorn),
		("suit location: same place, unknown or carried host states and local carry leftovers change nothing", SuitPlanNoop),
		("suit location: another holder or storage index moves the suit between storages", SuitPlanOtherStorage),
		("suit location: loose and unknown carry no owner; equality covers kind, owner and index", SuitLocationValues),
		("suit state cadence: first sample, location, facade and equip time changes send; refresh after 10 s", SuitCadenceRules),
		("suit state cadence: carried suits are not sent", SuitCadenceCarried),
	};

	private static void Expect(SuitFixSteps actual, SuitFixSteps expected, string what)
	{
		if (actual != expected)
			throw new System.Exception($"{what}: expected {expected}, got {actual}");
	}

	private static void SuitPlanMissing()
	{
		Expect(SuitLocationPlanner.Plan(SuitLocation.Worn(7), false, SuitLocation.Unknown), SuitFixSteps.Create | SuitFixSteps.Equip, "missing worn");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Stored(9, 0), false, SuitLocation.Unknown), SuitFixSteps.Create | SuitFixSteps.Store, "missing stored");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Loose, false, SuitLocation.Unknown), SuitFixSteps.None, "missing loose");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Worn(0), false, SuitLocation.Unknown), SuitFixSteps.None, "worn by no one");
	}

	private static void SuitPlanToWorn()
	{
		Expect(SuitLocationPlanner.Plan(SuitLocation.Worn(7), true, SuitLocation.Stored(9, 0)), SuitFixSteps.LeaveStorage | SuitFixSteps.Equip, "locker to dupe");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Worn(7), true, SuitLocation.Loose), SuitFixSteps.Equip, "floor to dupe");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Worn(7), true, SuitLocation.Worn(8)), SuitFixSteps.Unequip | SuitFixSteps.Equip, "other dupe");
	}

	private static void SuitPlanFromWorn()
	{
		Expect(SuitLocationPlanner.Plan(SuitLocation.Stored(9, 0), true, SuitLocation.Worn(7)), SuitFixSteps.Unequip | SuitFixSteps.Store, "dupe to locker");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Loose, true, SuitLocation.Worn(7)), SuitFixSteps.Unequip, "dupe to floor");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Loose, true, SuitLocation.Stored(9, 0)), SuitFixSteps.LeaveStorage, "locker to floor");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Stored(9, 0), true, SuitLocation.Loose), SuitFixSteps.Store, "floor to locker");
	}

	private static void SuitPlanNoop()
	{
		Expect(SuitLocationPlanner.Plan(SuitLocation.Worn(7), true, SuitLocation.Worn(7)), SuitFixSteps.None, "same wearer");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Stored(9, 1), true, SuitLocation.Stored(9, 1)), SuitFixSteps.None, "same storage");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Loose, true, SuitLocation.Loose), SuitFixSteps.None, "both loose");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Unknown, true, SuitLocation.Worn(7)), SuitFixSteps.None, "host unknown");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Carried(5), true, SuitLocation.Stored(9, 0)), SuitFixSteps.None, "host carrying");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Carried(5), false, SuitLocation.Unknown), SuitFixSteps.None, "host carrying, missing here");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Worn(7), true, SuitLocation.Carried(5)), SuitFixSteps.None, "carry leftover here");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Stored(9, 0), true, SuitLocation.Unknown), SuitFixSteps.None, "local holder without NetId");
	}

	private static void SuitPlanOtherStorage()
	{
		Expect(SuitLocationPlanner.Plan(SuitLocation.Stored(9, 0), true, SuitLocation.Stored(10, 0)), SuitFixSteps.LeaveStorage | SuitFixSteps.Store, "other locker");
		Expect(SuitLocationPlanner.Plan(SuitLocation.Stored(9, 1), true, SuitLocation.Stored(9, 0)), SuitFixSteps.LeaveStorage | SuitFixSteps.Store, "other index");
	}

	private static void SuitLocationValues()
	{
		var loose = new SuitLocation(SuitLocationKind.Loose, 42, 3);
		if (loose.OwnerNetId != 0 || loose.StorageIndex != 0 || !loose.Equals(SuitLocation.Loose))
			throw new System.Exception("Loose must drop owner and index");
		var worn = new SuitLocation(SuitLocationKind.Worn, 42, 3);
		if (worn.StorageIndex != 0 || worn.OwnerNetId != 42)
			throw new System.Exception("Worn keeps its owner and has no index");
		if (SuitLocation.Stored(9, 0).Equals(SuitLocation.Stored(9, 1)) || SuitLocation.Worn(7).Equals(SuitLocation.Carried(7)))
			throw new System.Exception("Index and kind are part of equality");
		if (default(SuitLocation).Kind != SuitLocationKind.Unknown)
			throw new System.Exception("default is Unknown");
	}

	private static void SuitCadenceRules()
	{
		var a = new SuitTankSnapshot
		{
			Fields = SuitTankFields.Oxygen | SuitTankFields.Durability | SuitTankFields.Location,
			OxygenMass = 40f, Durability = 0.8f, TimeEquipped = 12.5f, Location = SuitLocation.Stored(9, 0),
		};
		if (!SuitStateCadence.ShouldSend(false, default, a, 0f, 0f))
			throw new System.Exception("First sample must send");
		if (SuitStateCadence.ShouldSend(true, a, a, 100f, 105f))
			throw new System.Exception("Unchanged state inside the refresh interval must not send");
		if (!SuitStateCadence.ShouldSend(true, a, a, 100f, 100f + SuitStateCadence.RefreshSeconds))
			throw new System.Exception("Unchanged state must refresh after the interval");
		var worn = a; worn.Location = SuitLocation.Worn(7);
		if (!SuitStateCadence.ShouldSend(true, a, worn, 100f, 100.5f))
			throw new System.Exception("Location change must send at once");
		var skin = a; skin.FacadeHash = 123;
		if (!SuitStateCadence.ShouldSend(true, a, skin, 100f, 100.5f))
			throw new System.Exception("Facade change must send at once");
		var equipTime = a; equipTime.TimeEquipped = 13f;
		if (!SuitStateCadence.ShouldSend(true, a, equipTime, 100f, 100.5f))
			throw new System.Exception("Equip time change must send at once");
		var jitter = a; jitter.OxygenMass = 40.1f;
		if (SuitStateCadence.ShouldSend(true, a, jitter, 100f, 100.5f))
			throw new System.Exception("Tank jitter below epsilon must wait");
	}

	private static void SuitCadenceCarried()
	{
		if (SuitStateCadence.Sends(SuitLocationKind.Carried))
			throw new System.Exception("Carried suits are not on clients");
		if (!SuitStateCadence.Sends(SuitLocationKind.Worn) || !SuitStateCadence.Sends(SuitLocationKind.Unknown))
			throw new System.Exception("Worn and unknown suits still send their values");
	}

	private static void SuitTankDeltaRules()
	{
		var prev = new SuitTankSnapshot
		{
			Fields = SuitTankFields.Oxygen | SuitTankFields.LeadBattery | SuitTankFields.Durability,
			OxygenMass = 50f,
			LeadBattery = 0.8f,
			Durability = 0.95f,
		};

		var minorJitter = prev;
		minorJitter.OxygenMass = 49.9f;
		minorJitter.LeadBattery = 0.795f;
		minorJitter.Durability = 0.948f;
		if (SuitTankDeltaPolicy.ShouldSend(prev, minorJitter))
			throw new System.Exception("Minor jitter below epsilon should not send");

		var significantO2 = prev;
		significantO2.OxygenMass = 49.5f;
		if (!SuitTankDeltaPolicy.ShouldSend(prev, significantO2))
			throw new System.Exception("Oxygen drop >= 0.25kg must send");

		var emptyO2 = new SuitTankSnapshot
		{
			Fields = SuitTankFields.Oxygen,
			OxygenMass = 0.05f,
		};
		var hitZero = new SuitTankSnapshot
		{
			Fields = SuitTankFields.Oxygen,
			OxygenMass = 0f,
		};
		if (!SuitTankDeltaPolicy.ShouldSend(emptyO2, hitZero))
			throw new System.Exception("Transition to 0 oxygen must send even below epsilon");

		var hitFullBattery = new SuitTankSnapshot
		{
			Fields = SuitTankFields.LeadBattery,
			LeadBattery = 0.996f,
		};
		var nowFull = new SuitTankSnapshot
		{
			Fields = SuitTankFields.LeadBattery,
			LeadBattery = 1.0f,
		};
		if (!SuitTankDeltaPolicy.ShouldSend(hitFullBattery, nowFull))
			throw new System.Exception("Transition to 1.0 battery must send even below epsilon");
	}

	private static void SuitTankClamping()
	{
		if (SuitTankDeltaPolicy.ClampNonNegative(float.NaN) != 0f)
			throw new System.Exception("NaN must clamp to 0");
		if (SuitTankDeltaPolicy.ClampNonNegative(-5f) != 0f)
			throw new System.Exception("Negative mass must clamp to 0");
		if (SuitTankDeltaPolicy.ClampUnit(float.PositiveInfinity) != 0f)
			throw new System.Exception("Infinity must clamp to 0");
		if (SuitTankDeltaPolicy.ClampUnit(1.5f) != 1f)
			throw new System.Exception("Unit values above 1 must clamp to 1");
		if (SuitTankDeltaPolicy.ClampUnit(0.42f) != 0.42f)
			throw new System.Exception("Valid unit value must pass through");
	}

	private static void AttributeLevelRules()
	{
		if (!AttributeLevelDeltaPolicy.ShouldBroadcast(false, 0, 0f, 0f, 1, 0f, 0.1f))
			throw new System.Exception("First sample must always broadcast");

		if (!AttributeLevelDeltaPolicy.ShouldBroadcast(true, 2, 10f, 5.0f, 3, 0f, 5.1f))
			throw new System.Exception("Level-up must bypass cooldown and broadcast immediately");

		if (AttributeLevelDeltaPolicy.ShouldBroadcast(true, 2, 10f, 5.0f, 2, 18f, 5.5f))
			throw new System.Exception("XP-only change inside cooldown window must wait");

		if (!AttributeLevelDeltaPolicy.ShouldQueueTrailingFlush(true, 2, 10f, 5.0f, 2, 18f, 5.5f))
			throw new System.Exception("Significant XP inside cooldown window must queue trailing flush");

		if (AttributeLevelDeltaPolicy.ShouldQueueTrailingFlush(true, 2, 10f, 5.0f, 2, 12f, 5.5f))
			throw new System.Exception("Sub-epsilon XP inside cooldown window must not queue trailing flush");

		if (AttributeLevelDeltaPolicy.ShouldQueueTrailingFlush(true, 2, 10f, 5.0f, 2, 18f, 6.2f))
			throw new System.Exception("XP after cooldown window should broadcast directly rather than queue");

		if (AttributeLevelDeltaPolicy.ShouldBroadcast(true, 2, 10f, 5.0f, 2, 12f, 7.0f))
			throw new System.Exception("Small XP delta below epsilon must not broadcast");

		if (!AttributeLevelDeltaPolicy.ShouldBroadcast(true, 2, 10f, 5.0f, 2, 16f, 6.2f))
			throw new System.Exception("Significant XP delta after cooldown must broadcast");

		if (AttributeLevelDeltaPolicy.ClampLevel(-3) != 0 || AttributeLevelDeltaPolicy.ClampExperience(float.NaN) != 0f)
			throw new System.Exception("Attribute clamping failed");
	}

	private static void BuildingVisualRules()
	{
		if (BuildingVisualDeltaPolicy.ShouldSend(true, 0.5f, 0.505f))
			throw new System.Exception("Sub-epsilon visual jitter should be suppressed");
		if (!BuildingVisualDeltaPolicy.ShouldSend(true, 0.004f, 0f))
			throw new System.Exception("Transition to 0 must broadcast");
		if (!BuildingVisualDeltaPolicy.ShouldSend(true, 0.996f, 1f))
			throw new System.Exception("Transition to 1 must broadcast");
		if (BuildingVisualDeltaPolicy.Clamp01(float.NaN) != 0f || BuildingVisualDeltaPolicy.Clamp01(2f) != 1f)
			throw new System.Exception("BuildingVisualDeltaPolicy.Clamp01 failed");
	}

	private static void FogRevealDeduperRules()
	{
		var deduper = new FogRevealDeduper();
		if (deduper.ShouldBroadcast(10, 20, -1))
			throw new System.Exception("Negative radius must be rejected");
		if (!deduper.ShouldBroadcast(10, 20, 8))
			throw new System.Exception("First reveal at cell must broadcast");
		if (deduper.ShouldBroadcast(10, 20, 8))
			throw new System.Exception("Duplicate radius must be deduplicated");
		if (deduper.ShouldBroadcast(10, 20, 5))
			throw new System.Exception("Smaller radius at same cell must be deduplicated");
		if (!deduper.ShouldBroadcast(10, 20, 12))
			throw new System.Exception("Larger radius at same cell must broadcast");
		if (!deduper.ShouldBroadcast(10, 21, 8))
			throw new System.Exception("Different cell must broadcast independently");
		if (deduper.Count != 2)
			throw new System.Exception($"Expected 2 tracked cells, got {deduper.Count}");
		deduper.Clear();
		if (!deduper.ShouldBroadcast(10, 20, 8))
			throw new System.Exception("Clear must reset deduper");
	}

	private static void LogicSwitchFilterRules()
	{
		string[] manualSwitches = { "Switch", "LogicSwitch", "CircuitSwitch", "Gantry", "ObjectDispenser" };
		foreach (var name in manualSwitches)
		{
			if (LogicSwitchFilterPolicy.IsAutoLogicSensorTypeName(name))
				throw new System.Exception($"Manual switch '{name}' must not be blocked as an automated logic sensor");
		}

		string[] autoSensors =
		{
			"LogicTemperatureSensor",
			"LogicWattageSensor",
			"TemperatureControlledSwitch",
			"PressureSwitch",
			"OperationalControlledSwitch",
			"ConduitElementSensor",
			"LogicTimerSensor",
			"LogicCounter"
		};
		foreach (var name in autoSensors)
		{
			if (!LogicSwitchFilterPolicy.IsAutoLogicSensorTypeName(name))
				throw new System.Exception($"Automated sensor '{name}' must be classified as auto logic sensor");
		}

		if (LogicSwitchFilterPolicy.IsAutoLogicSensorTypeName(null) || LogicSwitchFilterPolicy.IsAutoLogicSensorTypeName(string.Empty))
			throw new System.Exception("Null/empty type names must return false");
	}
}
