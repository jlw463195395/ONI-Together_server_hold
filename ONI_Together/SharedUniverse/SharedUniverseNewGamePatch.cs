using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// The game's own new-game screens list every shared-universe variant (cluster category "Spaced Out", only with the
	/// variant's DLC active). Picking one there works like the mod's dialog: the host's base is opened for every home
	/// (<see cref="HomeBaseSpawner"/>), the listen host claims the start world when the first player is ready, a dedicated
	/// server leaves it claimable. One difference was the timing of hosting: the Multiplayer menu's Host button without a
	/// save starts the vanilla new game with <c>ShouldHostAfterLoad</c>, and the mod then opens the server inside
	/// <c>LoadFromWorldGen</c>, before the crew is chosen and before the first save. For a shared universe that flag is
	/// taken over here and the server opens after the embark, the first save and the welcome message
	/// (<see cref="NewUniverseFlow.HostAfterVanillaEmbark"/>), as the dialog does. Other clusters are untouched.
	/// </summary>
	[HarmonyPatch(typeof(SaveLoader), nameof(SaveLoader.LoadFromWorldGen))]
	internal static class SharedUniverseNewGamePatch
	{
		[HarmonyPriority(Priority.First)]
		public static void Prefix()
		{
			try
			{
				if (!MultiplayerSession.ShouldHostAfterLoad || NewUniverseFlow.Running || !HostFlowSwitch.On)
					return;
				string cluster = SharedUniverseState.CurrentClusterId();
				if (!SharedUniverseLayout.IsSharedUniverseCluster(cluster))
					return;
				MultiplayerSession.ShouldHostAfterLoad = false;
				DebugConsole.Log($"[SharedUniverse] New game with {cluster} from the game's screens: hosting waits for the embark and the first save.");
				NewUniverseFlow.HostAfterVanillaEmbark();
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogError($"[SharedUniverse] Shared-universe new game check failed: {ex}");
			}
		}
	}

	/// <summary>
	/// Off switch of the m6 host flow: Host.Server.HostFlow=false in config.json or ONI_TOGETHER_HOST_FLOW=0 hides the
	/// "Host shared universe" button and leaves the vanilla Host path to the older behaviour (hosting inside
	/// LoadFromWorldGen). The settings rows in the additional host settings stay.
	/// </summary>
	internal static class HostFlowSwitch
	{
		public const string Env = "ONI_TOGETHER_HOST_FLOW";

		public static bool On
		{
			get
			{
				string env = System.Environment.GetEnvironmentVariable(Env);
				if (!string.IsNullOrEmpty(env))
				{
					string v = env.Trim().ToLowerInvariant();
					if (v == "0" || v == "false" || v == "off") return false;
					if (v == "1" || v == "true" || v == "on") return true;
				}
				return Configuration.Instance?.Host?.Server?.HostFlow ?? true;
			}
		}
	}
}
