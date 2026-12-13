using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Server settings of the shared universe (config.json <c>Host.Server</c>, with environment overrides for tests and server
	/// launches). The host dialog and the settings screens read and write them through <see cref="Saved"/> / <see cref="Store"/>
	/// and show <see cref="Effective"/>; the environment keeps winning (<see cref="ServerModeSettings"/>).
	/// </summary>
	internal static class SharedUniverseSettings
	{
		public const string StoryTraitsEnv = ServerModeSettings.StoryTraitsEnv;

		/// <summary>
		/// The host does not play: it claims no home, and the start world (with the duplicants created at worldgen) is
		/// claimable like any home. <c>ONI_TOGETHER_SERVER=1</c>, <c>ONI_TOGETHER_DEDICATED=1</c>, Moono dedicated
		/// engine, or <c>Host.Server.DedicatedServer</c>.
		/// </summary>
		public static bool IsDedicatedServer =>
			ONI_Together.ServerMode.MultiplayerPauseHold.ServerOverride
			|| ONI_Together.ServerMode.MoonoDedicatedBridge.IsDedicatedEngine
			|| string.Equals(System.Environment.GetEnvironmentVariable("ONI_TOGETHER_DEDICATED"), "1", System.StringComparison.Ordinal)
			|| (Configuration.Instance?.Host?.Server?.DedicatedServer ?? false);

		/// <summary>Raw story-trait setting for a new universe (see <see cref="StoryTraitSelection"/>).</summary>
		public static string StoryTraits
		{
			get
			{
				string env = ServerModeSettings.StoryTraitsOverride(System.Environment.GetEnvironmentVariable(StoryTraitsEnv));
				if (env != null)
					return env;
				return Configuration.Instance?.Host?.Server?.SharedUniverseStoryTraits ?? StoryTraitSelection.NoneText;
			}
		}

		public const string PerWorldImmigrationEnv = ServerModeSettings.PerWorldImmigrationEnv;

		/// <summary>
		/// Per-world printing pods in a shared universe (default), or vanilla's one timer for every pod. Applied when a save
		/// loads on a host or offline game (clients follow the host's save). <c>Host.Server.PerWorldImmigration</c>, or
		/// <c>ONI_TOGETHER_PER_WORLD_IMMIGRATION</c> = 1/true/per-world or 0/false/shared.
		/// </summary>
		public static bool PerWorldImmigration
		{
			get
			{
				bool? env = ServerModeSettings.ParsePerWorld(System.Environment.GetEnvironmentVariable(PerWorldImmigrationEnv));
				return env ?? (Configuration.Instance?.Host?.Server?.PerWorldImmigration ?? true);
			}
		}

		public const string PerPlayerResearchEnv = "ONI_TOGETHER_PER_PLAYER_RESEARCH";

		/// <summary>
		/// M6: every player picks their own research target in a shared universe (default); false = vanilla's one global
		/// queue. Applied when a save loads on a host or offline game. <c>Host.Server.PerPlayerResearch</c>, or
		/// <c>ONI_TOGETHER_PER_PLAYER_RESEARCH</c> = 1/true/per-player or 0/false/global.
		/// </summary>
		public static bool PerPlayerResearch => ReadSwitch(PerPlayerResearchEnv, "per-player", "global", Configuration.Instance?.Host?.Server?.PerPlayerResearch ?? true);

		public const string PerPlayerSchedulesEnv = "ONI_TOGETHER_PER_PLAYER_SCHEDULES";

		/// <summary>
		/// M6: schedules have owners and the schedule screen shows the viewed player's (default); false = vanilla, everybody
		/// sees every schedule. <c>Host.Server.PerPlayerSchedules</c>, or <c>ONI_TOGETHER_PER_PLAYER_SCHEDULES</c> =
		/// 1/true/per-player or 0/false/shared.
		/// </summary>
		public static bool PerPlayerSchedules => ReadSwitch(PerPlayerSchedulesEnv, "per-player", "shared", Configuration.Instance?.Host?.Server?.PerPlayerSchedules ?? true);

		public const string PerWorldPauseEnv = "ONI_TOGETHER_PER_WORLD_PAUSE";

		/// <summary>
		/// Per-planet independent pause, offline auto-freeze, and independent timeline in a shared universe (default on).
		/// <c>Host.Server.PerWorldPause</c>, or <c>ONI_TOGETHER_PER_WORLD_PAUSE</c> = 1/true/on or 0/false/off.
		/// </summary>
		public static bool PerWorldPause => ReadSwitch(PerWorldPauseEnv, "on", "off", Configuration.Instance?.Host?.Server?.PerWorldPause ?? true);

		public const string PodMailEnv = "ONI_TOGETHER_POD_MAIL";

		/// <summary>
		/// Printing-pod mail between claimed homes in a shared universe (default on); off removes it completely (no outbox,
		/// no screens; a save loaded with it off delivers what was in transit and empties the outboxes next to their pods).
		/// Read when a save loads on the host. <c>Host.Server.PodMail</c>, or <c>ONI_TOGETHER_POD_MAIL</c> = 1/true/on or 0/false/off.
		/// </summary>
		public static bool PodMail => ReadSwitch(PodMailEnv, "on", "off", Configuration.Instance?.Host?.Server?.PodMail ?? true);

		public const string PodMailTransitEnv = "ONI_TOGETHER_POD_MAIL_TRANSIT";

		/// <summary>
		/// How long a shipment travels, in cycles (default half a cycle, 0 = instant, at most 10). Fixed per shipment when it
		/// leaves. <c>Host.Server.PodMailTransitCycles</c>, or <c>ONI_TOGETHER_POD_MAIL_TRANSIT</c> (cycles, invariant number).
		/// </summary>
		public static float PodMailTransitCycles
		{
			get
			{
				string env = System.Environment.GetEnvironmentVariable(PodMailTransitEnv)?.Trim();
				if (!string.IsNullOrEmpty(env) && float.TryParse(env, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out float cycles))
					return PodMailRules.ClampTransitCycles(cycles);
				return PodMailRules.ClampTransitCycles(Configuration.Instance?.Host?.Server?.PodMailTransitCycles ?? PodMailRules.DefaultTransitCycles);
			}
		}

		private static bool ReadSwitch(string variable, string onWord, string offWord, bool fallback)
		{
			string env = System.Environment.GetEnvironmentVariable(variable)?.Trim().ToLowerInvariant();
			if (env == "1" || env == "true" || env == onWord)
				return true;
			if (env == "0" || env == "false" || env == offWord)
				return false;
			return fallback;
		}

		public static string Describe() => $"dedicated={IsDedicatedServer} stories={StoryTraits} immigration={(PerWorldImmigration ? "per-world" : "shared")} research={(PerPlayerResearch ? "per-player" : "global")} schedules={(PerPlayerSchedules ? "per-player" : "shared")} mail={(PodMail ? "on" : "off")} mailTransit={PodMailTransitCycles.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)}";

		/// <summary>The saved values (config.json), without environment overrides.</summary>
		public static ServerModeValues Saved()
		{
			var server = Configuration.Instance?.Host?.Server ?? new ServerSettings();
			return new ServerModeValues
			{
				DedicatedServer = server.DedicatedServer,
				PauseWhileEmpty = server.PauseWhileEmpty,
				ResumeWhenAllReady = server.ResumeWhenAllReady,
				PerWorldImmigration = server.PerWorldImmigration,
				PerPlayerResearch = server.PerPlayerResearch,
				PerPlayerSchedules = server.PerPlayerSchedules,
				PodMail = server.PodMail,
				PodMailTransitCycles = PodMailRules.ClampTransitCycles(server.PodMailTransitCycles),
				StoryTraits = string.IsNullOrWhiteSpace(server.SharedUniverseStoryTraits) ? StoryTraitSelection.NoneText : server.SharedUniverseStoryTraits,
				CommandPipeline = server.CommandPipeline,
				Homes = server.SharedUniverseHomes,
				Scale = server.SharedUniverseScale,
				StartStyle = server.SharedUniverseStartStyle,
			};
		}

		/// <summary>What this process runs with, and which values an environment variable decides.</summary>
		public static ServerModeValues Effective(out ServerModeOverride overridden)
		{
			return ServerModeSettings.Effective(Saved(), System.Environment.GetEnvironmentVariable, out overridden);
		}

		/// <summary>Writes the values to config.json (the same file the mod's options and Host screen use).</summary>
		public static void Store(ServerModeValues values)
		{
			var config = Configuration.Instance;
			if (config == null || values == null)
				return;
			var server = config.Host.Server;
			server.DedicatedServer = values.DedicatedServer;
			server.PauseWhileEmpty = values.PauseWhileEmpty;
			server.ResumeWhenAllReady = values.ResumeWhenAllReady;
			server.PerWorldImmigration = values.PerWorldImmigration;
			server.PerPlayerResearch = values.PerPlayerResearch;
			server.PerPlayerSchedules = values.PerPlayerSchedules;
			server.PodMail = values.PodMail;
			server.PodMailTransitCycles = PodMailRules.ClampTransitCycles(values.PodMailTransitCycles);
			server.SharedUniverseStoryTraits = values.StoryTraits;
			server.CommandPipeline = values.CommandPipeline;
			server.SharedUniverseScale = values.Scale;
			server.SharedUniverseStartStyle = values.StartStyle;
			if (SharedUniverseLayout.IsSupportedHomeCount(values.Homes))
				server.SharedUniverseHomes = values.Homes;
			config.Save();
		}
	}
}
