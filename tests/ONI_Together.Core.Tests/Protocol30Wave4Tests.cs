using Shared.Rockets;
using System.Collections.Generic;

internal static class Protocol30Wave4Tests
{
	public static readonly (string Name, System.Action Run)[] All =
	{
		("escape pod batch codec round-trips entries and drops zero-id or truncated tails", EscapePodCodecRules),
		("spacecraft clock rules handle airborne launch, return completion, and boost quantization", SpacecraftClockRuleChecks),
		("payload route rules validate hexes, sanitize takeoff velocity, and check landing X snap", PayloadRouteRuleChecks),
	};

	private static void EscapePodCodecRules()
	{
		var input = new List<EscapePodEntry>
		{
			new EscapePodEntry(101, 201, -3, 4),
			new EscapePodEntry(102, 202, 7, -2),
		};
		int[] packed = EscapePodBatchCodec.Pack(input);
		if (packed.Length != 8)
			throw new System.Exception($"Expected 8 ints, got {packed.Length}");

		var unpacked = EscapePodBatchCodec.Unpack(packed);
		if (unpacked.Count != 2 || unpacked[0].MinionNetId != 101 || unpacked[0].PodNetId != 201 || unpacked[0].DestR != -3 || unpacked[0].DestQ != 4
			|| unpacked[1].MinionNetId != 102 || unpacked[1].PodNetId != 202 || unpacked[1].DestR != 7 || unpacked[1].DestQ != -2)
		{
			throw new System.Exception("EscapePodBatchCodec round-trip mismatch");
		}

		// Trailing truncated ints and zero-id entries must be ignored safely
		var dirty = EscapePodBatchCodec.Unpack(new[] { 0, 500, 1, 2, 300, 400, 5, 6, 999 });
		if (dirty.Count != 1 || dirty[0].MinionNetId != 300 || dirty[0].PodNetId != 400)
			throw new System.Exception("Dirty/truncated escape pod buffer was not filtered cleanly");
	}

	private static void SpacecraftClockRuleChecks()
	{
		if (!SpacecraftClockRules.ShouldClientLaunch(hostMissionState: 1, localMissionState: 0))
			throw new System.Exception("Grounded local craft must launch when host is Launching");
		if (!SpacecraftClockRules.ShouldClientLaunch(hostMissionState: 2, localMissionState: 0))
			throw new System.Exception("Grounded local craft must launch when host is Underway");
		if (SpacecraftClockRules.ShouldClientLaunch(hostMissionState: 1, localMissionState: 4))
			throw new System.Exception("Still-landing local craft must not re-launch prematurely");
		if (!SpacecraftClockRules.ShouldClientComplete(hostMissionState: 3, localMissionState: 2))
			throw new System.Exception("Airborne local craft must complete when host enters WaitingToLand");
		if (SpacecraftClockRules.QuantizeBoostSeconds(-1f) != 0f || SpacecraftClockRules.QuantizeBoostSeconds(float.NaN) != 0f)
			throw new System.Exception("Invalid boost seconds must clamp to 0");
		if (SpacecraftClockRules.QuantizeBoostSeconds(7f) != 12f)
			throw new System.Exception("7s boost should quantize up to 12s");
	}

	private static void PayloadRouteRuleChecks()
	{
		if (PayloadRouteRules.HasValidHex(PayloadRouteRules.NoHex, 2))
			throw new System.Exception("NoHex R must be invalid");
		if (!PayloadRouteRules.HasValidHex(-4, 5))
			throw new System.Exception("Valid axial hex must pass");
		if (PayloadRouteRules.SanitizeTakeoffVelocity(float.NaN) != 0f || PayloadRouteRules.SanitizeTakeoffVelocity(-2f) != 0f)
			throw new System.Exception("Invalid takeoff velocity must sanitize to 0");
		if (PayloadRouteRules.ShouldSnapLandX(10.0f, -1f))
			throw new System.Exception("Unset negative host land X must not snap");
		if (PayloadRouteRules.ShouldSnapLandX(10.0f, 10.005f))
			throw new System.Exception("Sub-tolerance X diff must not snap");
		if (!PayloadRouteRules.ShouldSnapLandX(10.0f, 12.5f))
			throw new System.Exception("Diverged X must snap to host land X");
		if (!PayloadRouteRules.ShouldClientStartRoute(routeTaken: false, toR: 1, toQ: -2, hostLandX: -1f, isGrounded: true))
			throw new System.Exception("Grounded client payload with active host route must launch regardless of spawn path");
		if (PayloadRouteRules.ShouldClientStartRoute(routeTaken: false, toR: 1, toQ: -2, hostLandX: 42.5f, isGrounded: true))
			throw new System.Exception("Already-landed payload with hostLandX >= 0 must not re-launch on hot-join");
		if (PayloadRouteRules.ShouldClientStartRoute(routeTaken: false, toR: PayloadRouteRules.NoHex, toQ: 0, hostLandX: -1f, isGrounded: true))
			throw new System.Exception("Payload with cleared NoHex must not launch");
		if (PayloadRouteRules.ShouldClientStartRoute(routeTaken: false, toR: 1, toQ: -2, hostLandX: -1f, isGrounded: false))
			throw new System.Exception("Non-grounded payload must not restart route");
	}
}
