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
	};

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
