using System;
using System.Collections.Generic;
using System.Globalization;

namespace Shared.SharedUniverse
{
    /// <summary>What the host dialog refuses (one per field; the UI shows a localized line for it).</summary>
    public enum HostProblem : byte
    {
        None = 0,
        ColonyName,
        Seed,
        Homes,
        StoryTraits,
        Ip,
        Port,
        LobbySize,
    }

    /// <summary>
    /// The "Host shared universe" dialog's choices (pure): validated here, turned into the same
    /// <see cref="NewUniverseRequest"/> the TestHarness builds, and mapped onto the saved server settings.
    /// </summary>
    public sealed class HostUniverseOptions
    {
        public const int MaxIpLength = 64;

        /// <summary>Blank: ONI's random colony name (or "Shared Universe &lt;seed&gt;" when that folder exists).</summary>
        public string ColonyName = string.Empty;
        /// <summary>Blank: a random seed (<see cref="ToRequest"/>).</summary>
        public string SeedText = string.Empty;
        public int Homes = SharedUniverseLayout.DefaultHomeCount;
        /// <summary>True to resolve cluster from <see cref="Scale"/> and <see cref="StartStyle"/> (new UI); false keeps legacy <see cref="Homes"/> (2-6).</summary>
        public bool UsePreset;
        public UniverseScale Scale = UniverseScale.Standard;
        public UniverseStartStyle StartStyle = UniverseStartStyle.Moonlet;
        /// <summary>Raw story-trait setting (<see cref="StoryTraitSelection"/>): none, random, all or ids.</summary>
        public string StoryTraits = StoryTraitSelection.NoneText;
        public bool PerWorldImmigration = true;
        public bool PerPlayerResearch = true;
        public bool PerPlayerSchedules = true;
        public bool PodMail = true;
        public float PodMailTransitCycles = PodMailRules.DefaultTransitCycles;
        /// <summary>The host does not play: it claims no home, the start world goes to the first claimer.</summary>
        public bool Dedicated;
        public HostTransport Transport = HostTransport.Steam;
        public string Ip = "127.0.0.1";
        public string PortText = "8080";
        /// <summary>Blank: <see cref="SuggestedLobbySize"/>.</summary>
        public string LobbySizeText = string.Empty;

        /// <summary>The dialog's starting values: the saved server settings and the saved LAN address.</summary>
        public static HostUniverseOptions From(ServerModeValues saved, string? ip, int port, bool steamAvailable)
        {
            saved ??= new ServerModeValues();
            return new HostUniverseOptions
            {
                Homes = SharedUniverseLayout.IsSupportedHomeCount(saved.Homes) ? saved.Homes : SharedUniverseLayout.DefaultHomeCount,
                Scale = saved.Scale,
                StartStyle = saved.StartStyle,
                StoryTraits = string.IsNullOrWhiteSpace(saved.StoryTraits) ? StoryTraitSelection.NoneText : saved.StoryTraits.Trim(),
                PerWorldImmigration = saved.PerWorldImmigration,
                PerPlayerResearch = saved.PerPlayerResearch,
                PerPlayerSchedules = saved.PerPlayerSchedules,
                PodMail = saved.PodMail,
                PodMailTransitCycles = PodMailRules.ClampTransitCycles(saved.PodMailTransitCycles),
                Dedicated = saved.DedicatedServer,
                Transport = steamAvailable ? HostTransport.Steam : HostTransport.Lan,
                Ip = string.IsNullOrWhiteSpace(ip) ? "127.0.0.1" : ip!.Trim(),
                PortText = port > 0 && port <= 65535 ? port.ToString(CultureInfo.InvariantCulture) : "8080",
            };
        }

        /// <summary>First problem in field order; <paramref name="detail"/> is an English reason for logs.</summary>
        public bool TryValidate(int lobbyMin, int lobbyMax, out HostProblem problem, out string detail)
        {
            problem = HostProblem.None;
            detail = string.Empty;
            string name = (ColonyName ?? string.Empty).Trim();
            if (name.Length > 0 && !NewUniverseRequest.IsValidColonyName(name))
                return Fail(HostProblem.ColonyName, $"colony name '{name}' must be 1-{NewUniverseRequest.MaxColonyNameLength} letters, digits, spaces, '-' or '_'", out problem, out detail);
            if (!IsBlank(SeedText) && !TryParseSeed(SeedText, out _))
                return Fail(HostProblem.Seed, $"seed '{SeedText.Trim()}' is not a whole number from 0 to {int.MaxValue}", out problem, out detail);
            if (!UsePreset && !SharedUniverseLayout.IsSupportedHomeCount(Homes))
                return Fail(HostProblem.Homes, $"{Homes} homes: supported {SharedUniverseLayout.MinHomeCount}-{SharedUniverseLayout.MaxHomeCount}", out problem, out detail);
            if (!StoryTraitSelection.TryParse(StoryTraits, out _, out string storyError))
                return Fail(HostProblem.StoryTraits, $"story traits '{StoryTraits}': {storyError}", out problem, out detail);
            if (Transport == HostTransport.Lan)
            {
                string ip = (Ip ?? string.Empty).Trim();
                if (ip.Length == 0 || ip.Length > MaxIpLength || ip.IndexOf(' ') >= 0)
                    return Fail(HostProblem.Ip, $"address '{ip}' is empty, too long or has a space", out problem, out detail);
                if (!TryParsePort(PortText, out _))
                    return Fail(HostProblem.Port, $"port '{PortText}' is not in 1-65535", out problem, out detail);
            }
            if (!IsBlank(LobbySizeText))
            {
                if (!int.TryParse(LobbySizeText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int size) || size < lobbyMin || size > lobbyMax)
                    return Fail(HostProblem.LobbySize, $"max players '{LobbySizeText.Trim()}' is not in {lobbyMin}-{lobbyMax}", out problem, out detail);
            }
            return true;
        }

        public int EffectiveHomeCount => UsePreset ? SharedUniverseLayout.HomeCountFor(Scale) : Homes;

        public string EffectiveClusterId => UsePreset
            ? SharedUniverseLayout.ClusterIdFor(Scale, StartStyle)
            : SharedUniverseLayout.ClusterIdFor(Homes);

        /// <summary>The request NewUniverseFlow runs: the chosen variant, the seed (or <paramref name="randomSeed"/> when blank), interactive unless dedicated.</summary>
        public NewUniverseRequest ToRequest(int randomSeed, int lobbyMin, int lobbyMax)
        {
            if (!TryValidate(lobbyMin, lobbyMax, out _, out string detail))
                throw new InvalidOperationException(detail);
            var request = new NewUniverseRequest
            {
                Seed = TryParseSeed(SeedText, out int seed) ? seed : Math.Max(0, randomSeed),
                ClusterId = EffectiveClusterId,
                ColonyName = IsBlank(ColonyName) ? null : ColonyName.Trim(),
                Transport = Transport,
                // A host who plays picks the crew and closes the welcome message; a dedicated server's first landing is
                // the default crew (the first player to claim the start world takes it over), so that runs unattended.
                Interactive = !Dedicated,
                LobbySize = EffectiveLobbySize(lobbyMin, lobbyMax),
            };
            if (Transport == HostTransport.Lan)
            {
                request.Ip = Ip.Trim();
                TryParsePort(PortText, out request.Port);
            }
            return request;
        }

        /// <summary>
        /// The saved server settings after hosting with these choices. A dedicated server also pauses while nobody is
        /// connected (the M2 server policy, as <c>ONI_TOGETHER_SERVER=1</c> does); a host who plays does not, or the game
        /// would stay paused while they play alone.
        /// </summary>
        public ServerModeValues ApplyTo(ServerModeValues saved)
        {
            var values = (saved ?? new ServerModeValues()).Clone();
            values.DedicatedServer = Dedicated;
            values.PauseWhileEmpty = Dedicated;
            if (Dedicated)
                values.ResumeWhenAllReady = true;
            values.PerWorldImmigration = PerWorldImmigration;
            values.PerPlayerResearch = PerPlayerResearch;
            values.PerPlayerSchedules = PerPlayerSchedules;
            values.PodMail = PodMail;
            values.PodMailTransitCycles = PodMailRules.ClampTransitCycles(PodMailTransitCycles);
            values.StoryTraits = StoryTraitSelection.TryParse(StoryTraits, out var spec, out _) ? spec.ToString() : StoryTraitSelection.NoneText;
            values.Homes = Homes;
            values.Scale = Scale;
            values.StartStyle = StartStyle;
            return values;
        }

        public int EffectiveLobbySize(int lobbyMin, int lobbyMax)
        {
            if (!IsBlank(LobbySizeText) && int.TryParse(LobbySizeText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out int size))
                return Clamp(size, lobbyMin, lobbyMax);
            return SuggestedLobbySize(EffectiveHomeCount, Dedicated, lobbyMin, lobbyMax);
        }

        public static UniverseScale NextScale(UniverseScale scale) =>
            scale == UniverseScale.Standard ? UniverseScale.Large : UniverseScale.Standard;

        public static UniverseStartStyle NextStartStyle(UniverseStartStyle style)
        {
            switch (style)
            {
                case UniverseStartStyle.Moonlet: return UniverseStartStyle.Classic;
                case UniverseStartStyle.Classic: return UniverseStartStyle.Mixed;
                default: return UniverseStartStyle.Moonlet;
            }
        }

        /// <summary>Cycles mail preset: on 0.5 cycles -> on instant (0) -> on 1.0 cycle -> off -> on 0.5 cycles.</summary>
        public static void CyclePodMail(ref bool enabled, ref float transitCycles)
        {
            if (!enabled)
            {
                enabled = true;
                transitCycles = PodMailRules.DefaultTransitCycles;
                return;
            }
            if (Math.Abs(transitCycles - 0.5f) < 0.05f)
            {
                transitCycles = 0f;
            }
            else if (transitCycles < 0.05f)
            {
                transitCycles = 1f;
            }
            else
            {
                enabled = false;
                transitCycles = PodMailRules.DefaultTransitCycles;
            }
        }

        /// <summary>One player per home; a dedicated server's own seat in the Steam lobby comes on top.</summary>
        public static int SuggestedLobbySize(int homes, bool dedicated, int lobbyMin, int lobbyMax)
        {
            return Clamp(Math.Max(homes, 1) + (dedicated ? 1 : 0), lobbyMin, lobbyMax);
        }

        /// <summary>The next shipped home count (wraps), for the dialog's cycle button.</summary>
        public static int NextHomes(int homes)
        {
            var counts = SharedUniverseLayout.SupportedHomeCounts;
            for (int i = 0; i < counts.Count; i++)
                if (counts[i] > homes)
                    return counts[i];
            return counts[0];
        }

        public static StoryTraitMode StoryMode(string? text)
        {
            return StoryTraitSelection.TryParse(text, out var spec, out _) ? spec.Mode : StoryTraitMode.None;
        }

        /// <summary>Cycle none -&gt; random -&gt; all -&gt; none; an id list (set in the settings) goes to none.</summary>
        public static string NextStoryTraits(string? text)
        {
            switch (StoryMode(text))
            {
                case StoryTraitMode.None: return StoryTraitSelection.RandomText;
                case StoryTraitMode.Random: return StoryTraitSelection.AllText;
                default: return StoryTraitSelection.NoneText;
            }
        }

        public static bool TryParseSeed(string? text, out int seed)
        {
            return int.TryParse((text ?? string.Empty).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out seed) && seed >= 0;
        }

        public static bool TryParsePort(string? text, out int port)
        {
            return int.TryParse((text ?? string.Empty).Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port >= 1 && port <= 65535;
        }

        public string Describe()
        {
            string where = Transport == HostTransport.Steam ? "steam" : $"{Ip}:{PortText}";
            string layout = UsePreset ? $"scale={Scale} style={StartStyle}" : $"homes={Homes}";
            return $"colony='{ColonyName}' seed='{SeedText}' {layout} stories={StoryTraits} immigration={(PerWorldImmigration ? "per-world" : "shared")} " +
                $"research={(PerPlayerResearch ? "per-player" : "global")} schedules={(PerPlayerSchedules ? "per-player" : "shared")} mail={(PodMail ? PodMailTransitCycles.ToString("0.###", CultureInfo.InvariantCulture) : "off")} " +
                $"role={(Dedicated ? "dedicated" : "play")} transport={where} lobby='{LobbySizeText}'";
        }

        private static bool IsBlank(string? text) => string.IsNullOrWhiteSpace(text);

        private static int Clamp(int value, int min, int max) => value < min ? min : (value > max ? max : value);

        private static bool Fail(HostProblem which, string why, out HostProblem problem, out string detail)
        {
            problem = which;
            detail = why;
            return false;
        }
    }

    /// <summary>Pure copy of the server-mode fields of <c>Configuration.Host.Server</c>.</summary>
    public sealed class ServerModeValues
    {
        public bool DedicatedServer;
        public bool PauseWhileEmpty;
        public bool ResumeWhenAllReady = true;
        public bool PerWorldImmigration = true;
        public bool PerPlayerResearch = true;
        public bool PerPlayerSchedules = true;
        public bool PodMail = true;
        public float PodMailTransitCycles = PodMailRules.DefaultTransitCycles;
        public string StoryTraits = StoryTraitSelection.NoneText;
        public bool CommandPipeline = true;
        public int Homes = SharedUniverseLayout.DefaultHomeCount;
        public UniverseScale Scale = UniverseScale.Standard;
        public UniverseStartStyle StartStyle = UniverseStartStyle.Moonlet;

        public ServerModeValues Clone() => (ServerModeValues)MemberwiseClone();

        public override string ToString()
        {
            return $"dedicated={DedicatedServer} pauseEmpty={PauseWhileEmpty} resumeReady={ResumeWhenAllReady} immigration={(PerWorldImmigration ? "per-world" : "shared")} " +
                $"research={(PerPlayerResearch ? "per-player" : "global")} schedules={(PerPlayerSchedules ? "per-player" : "shared")} mail={(PodMail ? "on" : "off")} mailTransit={PodMailTransitCycles.ToString("0.###", CultureInfo.InvariantCulture)} " +
                $"stories={StoryTraits} commands={CommandPipeline} homes={Homes} scale={Scale} style={StartStyle}";
        }
    }

    /// <summary>Settings an environment variable decides for this process (tests and server launches).</summary>
    [Flags]
    public enum ServerModeOverride : byte
    {
        None = 0,
        Server = 1,
        StoryTraits = 2,
        PerWorldImmigration = 4,
        CommandPipeline = 8,
    }

    /// <summary>
    /// Environment overrides of the server settings (pure): the variables keep winning over the saved values, as they
    /// did before the settings had a screen; the screens show the effective value and say which variable set it.
    /// </summary>
    public static class ServerModeSettings
    {
        /// <summary>"1": dedicated server, pause while empty, resume when everyone is ready.</summary>
        public const string ServerEnv = "ONI_TOGETHER_SERVER";
        public const string StoryTraitsEnv = "ONI_TOGETHER_STORY_TRAITS";
        public const string PerWorldImmigrationEnv = "ONI_TOGETHER_PER_WORLD_IMMIGRATION";
        public const string CommandPipelineEnv = "ONI_TOGETHER_COMMAND_PIPELINE";

        /// <summary>TestHarness-only variables; no settings screen shows them.</summary>
        public static readonly IReadOnlyList<string> TestOnlyEnv = new[]
        {
            "ONI_TOGETHER_TEST_DIR", "ONI_TOGETHER_KLEI_ROOT", "ONI_TOGETHER_AUTO", "ONI_TOGETHER_AUTO_CLAIM",
            "ONI_TOGETHER_PLAYER_KEY", "ONI_TOGETHER_TEST_LOSS",
        };

        public static bool ServerForced(string? env) => env == "1";

        /// <summary>1/true/per-world, 0/false/shared; anything else leaves the setting.</summary>
        public static bool? ParsePerWorld(string? env)
        {
            string value = env?.Trim().ToLowerInvariant() ?? string.Empty;
            if (value == "1" || value == "true" || value == "per-world")
                return true;
            if (value == "0" || value == "false" || value == "shared")
                return false;
            return null;
        }

        /// <summary>1/true/on, 0/false/off; anything else leaves the setting.</summary>
        public static bool? ParseOnOff(string? env)
        {
            string value = env?.Trim().ToLowerInvariant() ?? string.Empty;
            if (value == "1" || value == "true" || value == "on")
                return true;
            if (value == "0" || value == "false" || value == "off")
                return false;
            return null;
        }

        public static string? StoryTraitsOverride(string? env) => string.IsNullOrWhiteSpace(env) ? null : env!.Trim();

        /// <summary>The values this process runs with, and which of them come from the environment.</summary>
        public static ServerModeValues Effective(ServerModeValues saved, Func<string, string?> env, out ServerModeOverride overridden)
        {
            var values = (saved ?? new ServerModeValues()).Clone();
            overridden = ServerModeOverride.None;
            env ??= _ => null;
            if (ServerForced(env(ServerEnv)))
            {
                values.DedicatedServer = true;
                values.PauseWhileEmpty = true;
                values.ResumeWhenAllReady = true;
                overridden |= ServerModeOverride.Server;
            }
            string? stories = StoryTraitsOverride(env(StoryTraitsEnv));
            if (stories != null)
            {
                values.StoryTraits = stories;
                overridden |= ServerModeOverride.StoryTraits;
            }
            bool? perWorld = ParsePerWorld(env(PerWorldImmigrationEnv));
            if (perWorld.HasValue)
            {
                values.PerWorldImmigration = perWorld.Value;
                overridden |= ServerModeOverride.PerWorldImmigration;
            }
            bool? pipeline = ParseOnOff(env(CommandPipelineEnv));
            if (pipeline.HasValue)
            {
                values.CommandPipeline = pipeline.Value;
                overridden |= ServerModeOverride.CommandPipeline;
            }
            return values;
        }

        /// <summary>
        /// <paramref name="next"/> with every value a variable decides put back to <paramref name="saved"/>: a dialog opened in
        /// a test or server launch shows the variable's value but must not write it into config.json for later sessions.
        /// </summary>
        public static ServerModeValues KeepOverridden(ServerModeValues next, ServerModeValues saved, ServerModeOverride overridden)
        {
            var values = (next ?? new ServerModeValues()).Clone();
            saved ??= new ServerModeValues();
            if ((overridden & ServerModeOverride.Server) != 0)
            {
                values.DedicatedServer = saved.DedicatedServer;
                values.PauseWhileEmpty = saved.PauseWhileEmpty;
                values.ResumeWhenAllReady = saved.ResumeWhenAllReady;
            }
            if ((overridden & ServerModeOverride.StoryTraits) != 0)
                values.StoryTraits = saved.StoryTraits;
            if ((overridden & ServerModeOverride.PerWorldImmigration) != 0)
                values.PerWorldImmigration = saved.PerWorldImmigration;
            if ((overridden & ServerModeOverride.CommandPipeline) != 0)
                values.CommandPipeline = saved.CommandPipeline;
            return values;
        }

        /// <summary>Variable names behind <paramref name="overridden"/>, for the screens' note.</summary>
        public static List<string> OverrideNames(ServerModeOverride overridden)
        {
            var names = new List<string>();
            if ((overridden & ServerModeOverride.Server) != 0) names.Add(ServerEnv);
            if ((overridden & ServerModeOverride.StoryTraits) != 0) names.Add(StoryTraitsEnv);
            if ((overridden & ServerModeOverride.PerWorldImmigration) != 0) names.Add(PerWorldImmigrationEnv);
            if ((overridden & ServerModeOverride.CommandPipeline) != 0) names.Add(CommandPipelineEnv);
            return names;
        }
    }
}
