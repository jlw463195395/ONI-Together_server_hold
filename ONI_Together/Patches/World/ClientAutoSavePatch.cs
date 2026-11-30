using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// A client in a session does not write ONI's end-of-cycle autosave: the host owns the colony and saves it, and the
	/// client's copy is replaced by the host's save on every join. The autosave (save + timelapse screenshot) froze the
	/// client for 1.2-6.2 s once per cycle on 188 (integration verify, netsync: 49-50 clock resets of the position
	/// buffers per window, position age p99 286-314 ms instead of 46-60 ms) and piled up "Cycle N.sav (k).sav" files.
	/// Switch: <see cref="Enabled"/> (env ONI_TOGETHER_CLIENT_AUTOSAVE=1 restores ONI's behaviour).
	/// </summary>
	[HarmonyPatch(typeof(GameClock), "DoAutoSave")]
	internal static class ClientAutoSavePatch
	{
		internal static readonly bool Enabled = System.Environment.GetEnvironmentVariable("ONI_TOGETHER_CLIENT_AUTOSAVE") != "1";

		internal static int Skipped;

		private static bool Prefix(int day)
		{
			if (!Enabled || !MultiplayerSession.IsClient) return true;
			Skipped++;
			DebugConsole.Log($"[ClientAutoSave] cycle {day + 1}: the host saves the colony; this client skips ONI's autosave ({Skipped} skipped)");
			return false;
		}
	}
}
