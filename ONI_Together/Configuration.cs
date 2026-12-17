using System;
using System.Collections.Generic;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using PeterHan.PLib.Options;
using UnityEngine;

namespace ONI_Together
{
    [Serializable]
    [ConfigFile(SharedConfigLocation: true)]
    public class Configuration : SingletonOptions<Configuration>, IOptions
    {
 
        [JsonProperty]
        public HostSettings Host { get; set; } = new HostSettings();

        [JsonProperty]
        public ClientSettings Client { get; set; } = new ClientSettings();

        [JsonProperty]
        public NetworkSettings Network { get; set; } = new NetworkSettings();

        [Option("STRINGS.UI.CONFIGURATION.TITLES.HOST_SETTINGS.MAX_MESSAGES_PER_POLL", "STRINGS.UI.CONFIGURATION.TOOLTIPS.HOST_SETTINGS.MAX_MESSAGES_PER_POLL", "STRINGS.UI.CONFIGURATION.HEADERS.A_HOST_SETTINGS")]
        [JsonIgnore]
        public int HostMaxMessagesPerPoll
        {
            get => Host.MaxMessagesPerPoll;
            set => Host.MaxMessagesPerPoll = Mathf.Clamp(value, 1, 1024);
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.HOST_SETTINGS.SAVE_FILE_TRANSFER_CHUNK", "STRINGS.UI.CONFIGURATION.TOOLTIPS.HOST_SETTINGS.SAVE_FILE_TRANSFER_CHUNK", "STRINGS.UI.CONFIGURATION.HEADERS.A_HOST_SETTINGS")]
        [JsonIgnore]
        public int SaveFileTransferChunkKB
        {
            get => Host.SaveFileTransferChunkKB;
            set => Host.SaveFileTransferChunkKB = Mathf.Clamp(value, 1, 1024);
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.HOST_SETTINGS.SERVER_SETTINGS.TIMEOUT_SECONDS", "STRINGS.UI.CONFIGURATION.TOOLTIPS.HOST_SETTINGS.SERVER_SETTINGS.TIMEOUT_SECONDS", "STRINGS.UI.CONFIGURATION.HEADERS.A_HOST_SETTINGS")]
        [JsonIgnore]
        public int HostTimeoutSeconds
        {
            get => Host.TimeoutSeconds;
            set => Host.TimeoutSeconds = Mathf.Max(value, 30);
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.HOST_SETTINGS.SERVER_SETTINGS.HARD_SYNC_CYCLE_INTERVAL", "STRINGS.UI.CONFIGURATION.TOOLTIPS.HOST_SETTINGS.SERVER_SETTINGS.HARD_SYNC_CYCLE_INTERVAL", "STRINGS.UI.CONFIGURATION.HEADERS.A_HOST_SETTINGS")]
        [JsonIgnore]
        public int HardSyncCycleInterval
        {
            get => Host.Server.GetHardSyncCycleInterval();
            set => Host.Server.SetHardSyncCycleInterval(value);
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.HOST_SETTINGS.SERVER_SETTINGS.PAUSE_SIM_ON_PLAYER_DISCONNECT", "STRINGS.UI.CONFIGURATION.TOOLTIPS.HOST_SETTINGS.SERVER_SETTINGS.PAUSE_SIM_ON_PLAYER_DISCONNECT", "STRINGS.UI.CONFIGURATION.HEADERS.A_HOST_SETTINGS")]
        [JsonIgnore]
        public bool PauseSimOnPlayerDisconnect
        {
            get => Host.Server.PauseSimOnPlayerDisconnect;
            set => Host.Server.PauseSimOnPlayerDisconnect = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.HOST_SETTINGS.SERVER_SETTINGS.SERVER_TICK_RATE", "STRINGS.UI.CONFIGURATION.TOOLTIPS.HOST_SETTINGS.SERVER_SETTINGS.SERVER_TICK_RATE", "STRINGS.UI.CONFIGURATION.HEADERS.A_HOST_SETTINGS")]
        [JsonIgnore]
        public ServerTickRate ServerTickRate
        {
            get => Host.Server.TickRate;
            set
            {
                Host.Server.TickRate = value;
                Host.Server.TickRateUserConfigured = true;
            }
        }

        // ---- server mode and shared universe (Host.Server; ONI_TOGETHER_SERVER / _STORY_TRAITS / _PER_WORLD_IMMIGRATION /
        // _COMMAND_PIPELINE still override them for this process, see Shared.SharedUniverse.ServerModeSettings) ----

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.DEDICATED_SERVER", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.DEDICATED_SERVER", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public bool ServerDedicated
        {
            get => Host.Server.DedicatedServer;
            set => Host.Server.DedicatedServer = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.PAUSE_WHILE_EMPTY", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.PAUSE_WHILE_EMPTY", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public bool ServerPauseWhileEmpty
        {
            get => Host.Server.PauseWhileEmpty;
            set => Host.Server.PauseWhileEmpty = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.RESUME_WHEN_ALL_READY", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.RESUME_WHEN_ALL_READY", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public bool ServerResumeWhenAllReady
        {
            get => Host.Server.ResumeWhenAllReady;
            set => Host.Server.ResumeWhenAllReady = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.PER_WORLD_IMMIGRATION", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.PER_WORLD_IMMIGRATION", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public bool SharedUniversePerWorldImmigration
        {
            get => Host.Server.PerWorldImmigration;
            set => Host.Server.PerWorldImmigration = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.STORY_TRAITS", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.STORY_TRAITS", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public string SharedUniverseStoryTraits
        {
            get => Host.Server.SharedUniverseStoryTraits;
            // A value the parser refuses would stop the next new universe at its first step; keep the old one instead.
            set
            {
                if (Shared.SharedUniverse.StoryTraitSelection.TryParse(value, out var spec, out _))
                    Host.Server.SharedUniverseStoryTraits = spec.ToString();
            }
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.COMMAND_PIPELINE", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.COMMAND_PIPELINE", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public bool ServerCommandPipeline
        {
            get => Host.Server.CommandPipeline;
            set => Host.Server.CommandPipeline = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.CELL_INTEREST_SYNC", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.CELL_INTEREST_SYNC", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public bool ServerCellInterestSync
        {
            get => Host.Server.CellInterestSync;
            set => Host.Server.CellInterestSync = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.DUPE_WORLD_INTEREST", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.DUPE_WORLD_INTEREST", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public bool ServerDupeWorldInterest
        {
            get => Host.Server.DupeWorldInterest;
            set => Host.Server.DupeWorldInterest = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.CELL_RESYNC", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.CELL_RESYNC", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public bool ServerCellResync
        {
            get => Host.Server.CellResync;
            set => Host.Server.CellResync = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.STORAGE_RECONCILE", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.STORAGE_RECONCILE", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public bool ServerStorageReconcile
        {
            get => Host.Server.StorageReconcile;
            set => Host.Server.StorageReconcile = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.ROCKET_SYNC", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.ROCKET_SYNC", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public bool ServerRocketSync
        {
            get => Host.Server.RocketSync;
            set => Host.Server.RocketSync = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.QUICK_SL_INTERVAL", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.QUICK_SL_INTERVAL", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public Shared.ServerMode.QuickCheckpointInterval QuickCheckpointInterval
        {
            get => Host.Server.QuickCheckpointInterval;
            set => Host.Server.QuickCheckpointInterval = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.SERVER_MODE.QUICK_SL_MAX_COUNT", "STRINGS.UI.CONFIGURATION.TOOLTIPS.SERVER_MODE.QUICK_SL_MAX_COUNT", "STRINGS.UI.CONFIGURATION.HEADERS.A_SERVER_MODE")]
        [JsonIgnore]
        public int QuickCheckpointMaxCount
        {
            get => Host.Server.QuickCheckpointMaxCount;
            set => Host.Server.QuickCheckpointMaxCount = Mathf.Clamp(value, 2, 20);
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.CLIENT_SETTINGS.MAX_MESSAGES_PER_POLL", "STRINGS.UI.CONFIGURATION.TOOLTIPS.CLIENT_SETTINGS.MAX_MESSAGES_PER_POLL", "STRINGS.UI.CONFIGURATION.HEADERS.B_CLIENT_SETTINGS")]
        [JsonIgnore]
        public int ClientMaxMessagesPerPoll
        {
            get => Client.MaxMessagesPerPoll;
            set => Client.MaxMessagesPerPoll = Mathf.Clamp(value, 1, 1024);
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.CLIENT_SETTINGS.TIMEOUT_SECONDS", "STRINGS.UI.CONFIGURATION.TOOLTIPS.CLIENT_SETTINGS.TIMEOUT_SECONDS", "STRINGS.UI.CONFIGURATION.HEADERS.B_CLIENT_SETTINGS")]
        [JsonIgnore]
        public int ClientTimeoutSeconds
        {
            get => Client.TimeoutSeconds;
            set => Client.TimeoutSeconds = Mathf.Max(value, 30);
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.LAN_SETTINGS.LAN_TRANSPORT", "STRINGS.UI.CONFIGURATION.TOOLTIPS.LAN_SETTINGS.LAN_TRANSPORT", "STRINGS.UI.CONFIGURATION.HEADERS.C_NETWORK_SETTINGS")]
        [JsonIgnore]
        public LanTransportType LanTransport
        {
            get => Host.LanSettings.Transport;
            set => Host.LanSettings.Transport = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.LAN_SETTINGS.LAN_DISPLAY_NAME", "STRINGS.UI.CONFIGURATION.TOOLTIPS.LAN_SETTINGS.LAN_DISPLAY_NAME", "STRINGS.UI.CONFIGURATION.HEADERS.C_NETWORK_SETTINGS")]
        [JsonIgnore]
        public string LanDisplayName
        {
            get => Host.LanSettings.DisplayName;
            set => Host.LanSettings.DisplayName = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.NETWORK_SETTINGS.ENABLE_PACKET_QUEUE", "STRINGS.UI.CONFIGURATION.TOOLTIPS.NETWORK_SETTINGS.ENABLE_PACKET_QUEUE", "STRINGS.UI.CONFIGURATION.HEADERS.C_NETWORK_SETTINGS")]
        [JsonIgnore]
        public bool EnablePacketQueue
        {
            get => Network.EnablePacketQueue;
            set => Network.EnablePacketQueue = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.NETWORK_SETTINGS.MAX_PACKETS_PER_SECOND", "STRINGS.UI.CONFIGURATION.TOOLTIPS.NETWORK_SETTINGS.MAX_PACKETS_PER_SECOND", "STRINGS.UI.CONFIGURATION.HEADERS.C_NETWORK_SETTINGS")]
        [JsonIgnore]
        public int MaxPacketsPerSecond
        {
            get => Network.MaxPacketsPerSecond;
            set => Network.MaxPacketsPerSecond = Mathf.Clamp(value, 500, 1000);
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.NETWORK_SETTINGS.BYPASS_PROTOCOL_CHECKS", "STRINGS.UI.CONFIGURATION.TOOLTIPS.NETWORK_SETTINGS.BYPASS_PROTOCOL_CHECKS", "STRINGS.UI.CONFIGURATION.HEADERS.C_NETWORK_SETTINGS")]
        [JsonIgnore]
        public bool BypassProtocolCompatibilityChecks
        {
            get => Network.BypassProtocolCompatibilityChecks;
            set => Network.BypassProtocolCompatibilityChecks = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.CURSOR_SETTINGS.RANDOM_COLOR", "STRINGS.UI.CONFIGURATION.TOOLTIPS.CURSOR_SETTINGS.RANDOM_COLOR", "STRINGS.UI.CONFIGURATION.HEADERS.D_CURSOR_SETTINGS")]
        [JsonIgnore]
        public bool UseRandomPlayerColor
        {
            get => Client.UseRandomPlayerColor;
            set => Client.UseRandomPlayerColor = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.CURSOR_SETTINGS.CURSOR_COLOR", "STRINGS.UI.CONFIGURATION.TOOLTIPS.CURSOR_SETTINGS.CURSOR_COLOR", "STRINGS.UI.CONFIGURATION.HEADERS.D_CURSOR_SETTINGS")]
        [JsonIgnore]
        public Color32 CursorColor
        {
            get => Client.PlayerColor.ToColor32();
            set => Client.PlayerColor.SetFromColor32(value);
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.MISC_SETTINGS.PUFT_LOADINGSCREEN", "STRINGS.UI.CONFIGURATION.TOOLTIPS.MISC_SETTINGS.PUFT_LOADINGSCREEN", "STRINGS.UI.CONFIGURATION.HEADERS.E_MISC_SETTINGS")]
        [JsonIgnore]
        public bool PuftAsLoadingIcon
        {
            get => Client.PuftAsLoadingIcon;
            set => Client.PuftAsLoadingIcon = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.MISC_SETTINGS.LOADINGSCREEN_COLOR", "STRINGS.UI.CONFIGURATION.TOOLTIPS.MISC_SETTINGS.LOADINGSCREEN_COLOR", "STRINGS.UI.CONFIGURATION.HEADERS.E_MISC_SETTINGS")]
        [JsonIgnore]
        public bool UseCustomLoadingScreenColor
        {
            get => Client.UseCustomLoadingScreenColor;
            set => Client.UseCustomLoadingScreenColor = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.MISC_SETTINGS.USE_DISCORD_RICH_PRESENCE", "STRINGS.UI.CONFIGURATION.TOOLTIPS.MISC_SETTINGS.USE_DISCORD_RICH_PRESENCE", "STRINGS.UI.CONFIGURATION.HEADERS.E_MISC_SETTINGS")]
        [JsonIgnore]
        public bool UseDiscordRichPresence
        {
            get => Client.Discord.UseDiscordRichPresence;
            set => Client.Discord.UseDiscordRichPresence = value;
        }

        [Option("STRINGS.UI.CONFIGURATION.TITLES.MISC_SETTINGS.USE_STEAM_RICH_PRESENCE", "STRINGS.UI.CONFIGURATION.TOOLTIPS.MISC_SETTINGS.USE_STEAM_RICH_PRESENCE", "STRINGS.UI.CONFIGURATION.HEADERS.E_MISC_SETTINGS")]
        [JsonIgnore]
        public bool UseSteamRichPresence
        {
            get => Client.Steam?.UseSteamRichPresence ?? true;
            set
            {
                Client.Steam ??= new SteamSettings();
                Client.Steam.UseSteamRichPresence = value;
            }
        }

        public static T GetHostProperty<T>(string propertyName)
        {
            return Instance.GetProperty<T>(Instance.Host, propertyName);
        }

        public static T GetClientProperty<T>(string propertyName)
        {
            return Instance.GetProperty<T>(Instance.Client, propertyName);
        }

        public static void SetHostProperty<T>(string propertyName, T value)
        {
            Instance.SetProperty(Instance.Host, propertyName, value);
            Instance.Save();
        }

        public static void SetClientProperty<T>(string propertyName, T value)
        {
            Instance.SetProperty(Instance.Client, propertyName, value);
            Instance.Save();
        }

        private T GetProperty<T>(object obj, string propertyName)
        {
            var prop = obj.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);

            if (prop == null)
                throw new ArgumentException($"Property '{propertyName}' not found on {obj.GetType().Name}");

            if (!typeof(T).IsAssignableFrom(prop.PropertyType))
                throw new InvalidCastException($"Property '{propertyName}' is of type {prop.PropertyType}, not {typeof(T)}");

            return (T)prop.GetValue(obj);
        }

        private void SetProperty<T>(object obj, string propertyName, T value)
        {
            var prop = obj.GetType().GetProperty(propertyName, BindingFlags.Public | BindingFlags.Instance);

            if (prop == null)
                throw new ArgumentException($"Property '{propertyName}' not found on {obj.GetType().Name}");

            if (!typeof(T).IsAssignableFrom(prop.PropertyType))
                throw new InvalidCastException($"Value of type {typeof(T)} cannot be assigned to property '{propertyName}'");

            prop.SetValue(obj, value);
        }

        public const int CurrentPausePolicyVersion = 1;

        /// <summary>
        /// One-time migration for pre-Protocol-17 config.json files that persisted the old defaults
        /// (ResumeWhenAllReady=true, PauseSimOnPlayerDisconnect=false). Future user changes in Mod Options
        /// are preserved once PausePolicyVersion reaches CurrentPausePolicyVersion.
        /// </summary>
        public void EnsureDefaultsMigrated()
        {
            Host ??= new HostSettings();
            Host.Server ??= new ServerSettings();
            if (Host.Server.PausePolicyVersion < CurrentPausePolicyVersion)
            {
                Host.Server.ResumeWhenAllReady = false;
                Host.Server.PauseSimOnPlayerDisconnect = true;
                Host.Server.PausePolicyVersion = CurrentPausePolicyVersion;
                Save();
                DebugTools.DebugConsole.Log("[Configuration] Migrated default pause policy: ResumeWhenAllReady=false, PauseSimOnPlayerDisconnect=true.");
            }
        }

        public void Save()
        {
            POptions.WriteSettings(this);
        }

        public IEnumerable<IOptionsEntry> CreateOptions()
        {
            return new List<IOptionsEntry>();
        }

        public void OnOptionsChanged()
        {
            if (Host?.Server != null && Host.Server.PausePolicyVersion < CurrentPausePolicyVersion)
                Host.Server.PausePolicyVersion = CurrentPausePolicyVersion;
            Instance = this;
        }
    }

    [Serializable]
    public class HostSettings
    {
        [JsonProperty] public int NetworkTransport { get; set; } = 0;
        [JsonProperty] public int MaxLobbySize { get; set; } = 4;
        [JsonProperty] public int MaxMessagesPerPoll { get; set; } = 256;
        [JsonProperty] public int SaveFileTransferChunkKB { get; set; } = 256;
        [JsonProperty] public int TimeoutSeconds { get; set; } = 30;
        [JsonProperty] public string CustomTransportId { get; set; } = string.Empty;
        [JsonProperty] public Dictionary<string, Dictionary<string, string>> CustomTransportSettings { get; set; } = new();

        [JsonProperty] public LanSettings LanSettings { get; set; } = new LanSettings();
        [JsonProperty] public LobbySettings Lobby { get; set; } = new LobbySettings();
        [JsonProperty] public ServerSettings Server { get; set; } = new ServerSettings();

    }

    [Serializable]
    public class ClientSettings
    {
        [JsonProperty] public int MaxMessagesPerPoll { get; set; } = 256;
        [JsonProperty] public string CustomTransportId { get; set; } = string.Empty;
        [JsonProperty] public Dictionary<string, Dictionary<string, string>> CustomTransportSettings { get; set; } = new();
        [JsonProperty] public bool UseRandomPlayerColor { get; set; } = true;
        [JsonProperty] public ColorRGB PlayerColor { get; set; } = new ColorRGB(255, 255, 255);
        [JsonProperty] public LanSettings LanSettings { get; set; } = new LanSettings();
        [JsonProperty] public bool PuftAsLoadingIcon { get; set; } = true;
        [JsonProperty] public bool UseCustomLoadingScreenColor { get; set; } = true;
        [JsonProperty] public int TimeoutSeconds { get; set; } = 30;
        [JsonProperty] public bool ChatWindowPositionSaved { get; set; } = false;
        [JsonProperty] public float ChatPositionX { get; set; } = 0;
        [JsonProperty] public float ChatPositionY { get; set; } = 250;
		[JsonProperty] public bool ChatWindowDimensionsSaved { get; set; } = false;
		[JsonProperty] public float ChatWidth { get; set; } = 400;
        [JsonProperty] public float ChatHeight { get; set; } = 230;
        [JsonProperty] public bool ChatWindowExpanded { get; set; } = true;

        [JsonProperty] public DiscordSettings Discord { get; set; } = new DiscordSettings();
        [JsonProperty] public SteamSettings Steam { get; set; } = new SteamSettings();
    }

    [Serializable]
    public class DiscordSettings
    {
        [JsonProperty] public bool UseDiscordRichPresence { get; set; } = true;
    }

    [Serializable]
    public class SteamSettings
    {
        [JsonProperty] public bool UseSteamRichPresence { get; set; } = true;
    }

    [Serializable]
    public class ServerSettings
    {
        // Legacy setting from before the interval option. Only read to migrate old configs.
        [JsonProperty("HardSyncAtCycleStart")] public bool LegacyHardSyncAtCycleStart { get; set; } = false;
        [JsonProperty] public int HardSyncCycleInterval { get; set; } = 0;
        // Tracks one-time default migrations for configs upgraded from pre-Protocol-17 installs.
        [JsonProperty] public int PausePolicyVersion { get; set; } = 0;
        [JsonProperty] public bool PauseSimOnPlayerDisconnect { get; set; } = true;
        [JsonProperty] public ServerTickRate TickRate { get; set; } = ServerTickRate.TPS_60;
        [JsonProperty] public bool TickRateUserConfigured { get; set; } = false;
        // Give back the mod's own pause (server start, join, hard sync) once every player is ready;
        // false (default) keeps the game paused so players manually unpause once everyone is ready.
        [JsonProperty] public bool ResumeWhenAllReady { get; set; } = false;
        // Quick SL automatic checkpoint cadence and rolling retention cap.
        // perf/net M7 (audit P1-1): one cycle (was half a cycle: a synchronous full save every 100-150 s real at 2x-3x).
        [JsonProperty] public Shared.ServerMode.QuickCheckpointInterval QuickCheckpointInterval { get; set; } = Shared.ServerMode.QuickCheckpointInterval.CycleFull;
        [JsonProperty] public int QuickCheckpointMaxCount { get; set; } = Shared.ServerMode.QuickCheckpointRules.DefaultMaxAuto;
        // Server use: keep the game paused while no player is connected. ONI_TOGETHER_SERVER=1 forces both on.
        [JsonProperty] public bool PauseWhileEmpty { get; set; } = false;
        // Shared universe: the host does not play (dedicated server), so it claims no home and the start world with its
        // worldgen duplicants goes to the first player who claims it. A listen-server host owns the start world.
        // ONI_TOGETHER_SERVER=1 forces it on.
        [JsonProperty] public bool DedicatedServer { get; set; } = false;
        // Story traits of a new shared universe: "none", "random" (five, as the new-game screen picks them), "all", or
        // story ids separated by commas. ONI_TOGETHER_STORY_TRAITS overrides it.
        [JsonProperty] public string SharedUniverseStoryTraits { get; set; } = "none";
        // Shared universe: every claimed home's printing pod has its own timer and printables (false: vanilla's one timer
        // for every pod). Read when a save loads. ONI_TOGETHER_PER_WORLD_IMMIGRATION=0/1 overrides it.
        [JsonProperty] public bool PerWorldImmigration { get; set; } = true;
        // Shared universe (M6): every player picks their own research target; a research station's points go to the owner
        // of its world (unclaimed worlds: the listen host, or the first claimer). Unlocked techs stay shared. False: vanilla's
        // one global queue. Read when a save loads. ONI_TOGETHER_PER_PLAYER_RESEARCH=0/1 overrides it.
        [JsonProperty] public bool PerPlayerResearch { get; set; } = true;
        // Shared universe (M6): schedules belong to players; the schedule screen shows the viewed player's schedules (a button
        // switches players) and a new home gets its own schedule. False: everybody sees every schedule.
        // ONI_TOGETHER_PER_PLAYER_SCHEDULES=0/1 overrides it.
        [JsonProperty] public bool PerPlayerSchedules { get; set; } = true;
        // Shared universe (M6): printing-pod mail between claimed homes (outbox on every home pod, destination, auto-send /
        // send now). False turns it off completely. Read when a save loads. ONI_TOGETHER_POD_MAIL=0/1 overrides it.
        [JsonProperty] public bool PodMail { get; set; } = true;
        // Shared universe (Protocol 28): per-planet independent pause/stasis, offline auto-freeze, and independent planet timelines.
        [JsonProperty] public bool PerWorldPause { get; set; } = true;
        // How long a pod-mail shipment travels, in cycles (0 = instant, at most 10). ONI_TOGETHER_POD_MAIL_TRANSIT overrides it.
        [JsonProperty] public float PodMailTransitCycles { get; set; } = 0.5f;
        // M3 command pipeline: clients send their tool actions and side-screen changes as sequenced commands the host
        // acknowledges (accepted / partial / rejected, rejected cells are reverted). False: the legacy packets.
        // ONI_TOGETHER_COMMAND_PIPELINE=0/1 overrides it.
        [JsonProperty] public bool CommandPipeline { get; set; } = true;
        // Homes of the next universe the "Host shared universe" dialog creates (2-6 legacy); remembered only.
        [JsonProperty] public int SharedUniverseHomes { get; set; } = 6;
        // Scale (Standard 16 / Large 32) and start style (Moonlet / Classic / Mixed) of new shared universes.
        [JsonProperty] public Shared.SharedUniverse.UniverseScale SharedUniverseScale { get; set; } = Shared.SharedUniverse.UniverseScale.Standard;
        [JsonProperty] public Shared.SharedUniverse.UniverseStartStyle SharedUniverseStartStyle { get; set; } = Shared.SharedUniverse.UniverseStartStyle.Moonlet;

        // M5 high-tick sync (host side; HighTickSettings clamps them; the TestHarness command "synccfg" changes them live).
        // Each switch keeps the old behaviour selectable so one build can be measured before and after.
        // Duplicant positions and vitals at full rate only to players viewing that world; the others get a full
        // snapshot at DupeOffWorldHz (vitals every 5 s). false = broadcast to everyone (before M5).
        [JsonProperty] public bool DupeWorldInterest { get; set; } = true;
        [JsonProperty] public float DupeOffWorldHz { get; set; } = 4f;
        // Per-player cell deltas by interest: viewport chunks, then the rest of the viewed world, then other worlds,
        // under a byte budget per player. false = the 1.5 s broadcast scan of the viewports (before M5).
        [JsonProperty] public bool CellInterestSync { get; set; } = true;
        [JsonProperty] public int CellViewportIntervalMs { get; set; } = 250;
        [JsonProperty] public int CellViewedWorldIntervalMs { get; set; } = 500;
        [JsonProperty] public int CellOtherWorldIntervalMs { get; set; } = 5000;
        [JsonProperty] public int CellBudgetBytesPerSecond { get; set; } = 48 * 1024;
        // Total server upload cap shared across active remote players by AdaptiveBandwidthGovernor (default 500 KiB/s ~ 4 Mbps).
        [JsonProperty] public int TotalServerUploadCapBytesPerSecond { get; set; } = Shared.Sync.AdaptiveBandwidthGovernor.DefaultServerUploadCapBytesPerSecond;
        // A temperature change alone is sent above this many kelvin (0 = never, as before M5).
        [JsonProperty] public float CellTemperatureThresholdK { get; set; } = 2f; // perf/net M5 (was 1; 1 still maps to 2)
        // Mass changes below this share of the cell's mass are noise (the 10 g floor always applies; 0 = floor only, as before M5).
        [JsonProperty] public float CellMassRelativeThreshold { get; set; } = 0.02f; // perf/net M5 (was 0.002; 0.002 still maps to 0.02)
        // M5 chunk resync (needs CellInterestSync): the host asks each player for digests of CellResyncBatchSize chunks of
        // the world it views every CellResyncIntervalMs (viewport chunks again after CellResyncRecheckMs), compares them
        // with its own and resends a chunk that mismatched CellResyncConfirmRounds times in a row (at most once per
        // CellResyncCooldownMs, doubling while it does not hold), within CellResyncBudgetShare of the player's cell budget.
        // Tolerances: liquid/solid mass share, gas mass share, mean temperature in K (gases twice that; 0 = off), and
        // whether the liquids / gases present must agree. Escalation: CellResyncEscalationPercent of a world's chunks
        // mismatched for CellResyncEscalationRounds rounds is logged; CellResyncWorldEscalation=true then resends the world.
        [JsonProperty] public bool CellResync { get; set; } = true;
        [JsonProperty] public int CellResyncIntervalMs { get; set; } = 1000;
        [JsonProperty] public int CellResyncBatchSize { get; set; } = 12;
        [JsonProperty] public int CellResyncRecheckMs { get; set; } = 5000;
        [JsonProperty] public float CellResyncMassTolerance { get; set; } = 0.05f;
        [JsonProperty] public float CellResyncGasMassTolerance { get; set; } = 0.15f;
        [JsonProperty] public float CellResyncTemperatureToleranceK { get; set; } = 3f;
        [JsonProperty] public bool CellResyncLiquidElements { get; set; } = true;
        [JsonProperty] public bool CellResyncGasElements { get; set; } = true;
        [JsonProperty] public bool CellResyncVacuum { get; set; } = true;
        [JsonProperty] public int CellResyncConfirmRounds { get; set; } = 2;
        [JsonProperty] public int CellResyncCooldownMs { get; set; } = 15000;
        [JsonProperty] public float CellResyncBudgetShare { get; set; } = 0.25f;
        [JsonProperty] public bool CellResyncWorldEscalation { get; set; } = false;
        [JsonProperty] public float CellResyncEscalationPercent { get; set; } = 25f;
        [JsonProperty] public int CellResyncEscalationRounds { get; set; } = 3;
        // 2026-11-30 integration switches (FeatureFlags; host-authoritative, pushed to clients, "synccfg" changes them live):
        // rocket assembly/flight/space sync (m4/rockets), storage reconciliation (m3/storage), the client's anim/position
        // event queue (play test 1) and the rocket-door teleport cut in NetworkTransform. Off = the behaviour before the feature.
        [JsonProperty] public bool RocketSync { get; set; } = true;
        [JsonProperty] public bool StorageReconcile { get; set; } = true;
        [JsonProperty] public bool AnimEventQueue { get; set; } = true;
        [JsonProperty] public bool TeleportCut { get; set; } = true;
        // m6/host-flow: the "Host shared universe" button and the vanilla new-game takeover (SharedUniverseNewGamePatch).
        // Off (or ONI_TOGETHER_HOST_FLOW=0) = the menus and the vanilla Host path as before; read when the menu opens.
        [JsonProperty] public bool HostFlow { get; set; } = true;

        public int GetHardSyncCycleInterval()
        {
            int value = HardSyncCycleInterval > 0
                ? HardSyncCycleInterval
                : (LegacyHardSyncAtCycleStart ? 1 : 0);

            return Mathf.Max(value, 0);
        }

        public void SetHardSyncCycleInterval(int value)
        {
            HardSyncCycleInterval = Mathf.Max(value, 0);
            LegacyHardSyncAtCycleStart = false;
        }
    }

    public enum ServerTickRate
    {
        TPS_20 = 0,
        TPS_30 = 1,
        TPS_60 = 2,
        TPS_90 = 3,
        TPS_120 = 4,
        TPS_128 = 5,
        TPS_64 = 6,
    }

    [Serializable]
    public class NetworkSettings
    {
        [JsonProperty] public bool EnablePacketQueue { get; set; } = false;
        [JsonProperty] public int MaxPacketsPerSecond { get; set; } = 500;
        [JsonProperty] public bool BypassProtocolCompatibilityChecks { get; set; } = false;
    }

    [Serializable]
    public enum LobbyVisibility
    {
        Public = 0,
        FriendsOnly = 1,
        Private = 2
    }

    public class LobbySettings
    {
        [JsonProperty] public bool IsPrivate { get; set; } = false;
        [JsonProperty] public LobbyVisibility Visibility { get; set; } = LobbyVisibility.Public;

        public LobbyVisibility EffectiveVisibility =>
            Visibility == LobbyVisibility.Public && IsPrivate
                ? LobbyVisibility.FriendsOnly
                : Visibility;
        [JsonProperty] public bool RequirePassword { get; set; } = false;
        [JsonProperty] public string PasswordHash { get; set; } = "";
        [JsonProperty] public string LobbyName { get; set; } = "";
        [JsonProperty] public string Region { get; set; } = "";
    }

    public enum LanTransportType
    {
        LiteNetLib = 1
    }

    [Serializable]
    public class LanSettings
    {
        [JsonProperty] public string Ip { get; set; } = "127.0.0.1";
        [JsonProperty] public int Port { get; set; } = 8090;
        [JsonProperty] public LanTransportType Transport { get; set; } = LanTransportType.LiteNetLib;
        [JsonProperty] public string DisplayName { get; set; } = "";

        public string GetHashedAddress()
        {
            string value = $"{Ip}:{Port}";
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            return Convert.ToBase64String(bytes);
        }
    }

    [Serializable]
    public class ColorRGB
    {
        public byte R { get; set; }
        public byte G { get; set; }
        public byte B { get; set; }

        public ColorRGB() { }

        public ColorRGB(byte r, byte g, byte b)
        {
            R = r;
            G = g;
            B = b;
        }

        public Color ToColor() => new Color(R / 255f, G / 255f, B / 255f);

        public static ColorRGB FromColor(Color color) =>
            new ColorRGB(
                (byte)(color.r * 255),
                (byte)(color.g * 255),
                (byte)(color.b * 255)
            );

        public Color32 ToColor32()
        {
            return new Color32(R, G, B, 255);
        }

        public void SetFromColor32(Color32 color)
        {
            R = color.r;
            G = color.g;
            B = color.b;
        }

        public override string ToString()
        {
            return $"({R}, {G}, {B})";
        }
    }
}
