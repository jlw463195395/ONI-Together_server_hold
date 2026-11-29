using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>Server settings of the shared universe (config.json <c>Host.Server</c>, with environment overrides for tests and server launches).</summary>
	internal static class SharedUniverseSettings
	{
		public const string StoryTraitsEnv = "ONI_TOGETHER_STORY_TRAITS";

		/// <summary>
		/// The host does not play: it claims no home, and the start world (with the duplicants created at worldgen) is
		/// claimable like any home. <c>ONI_TOGETHER_SERVER=1</c> or <c>Host.Server.DedicatedServer</c>.
		/// </summary>
		public static bool IsDedicatedServer => ONI_Together.ServerMode.MultiplayerPauseHold.ServerOverride || (Configuration.Instance?.Host?.Server?.DedicatedServer ?? false);

		/// <summary>Raw story-trait setting for a new universe (see <see cref="StoryTraitSelection"/>).</summary>
		public static string StoryTraits
		{
			get
			{
				string env = System.Environment.GetEnvironmentVariable(StoryTraitsEnv);
				if (!string.IsNullOrWhiteSpace(env))
					return env.Trim();
				return Configuration.Instance?.Host?.Server?.SharedUniverseStoryTraits ?? StoryTraitSelection.NoneText;
			}
		}

		public static string Describe() => $"dedicated={IsDedicatedServer} stories={StoryTraits}";
	}
}
