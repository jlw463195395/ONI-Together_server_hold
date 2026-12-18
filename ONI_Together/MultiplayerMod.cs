using HarmonyLib;
using KMod;
using ONI_Together.Components;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Overlay;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Transport.Steamworks;
using PeterHan.PLib.AVC;
using Shared.Helpers;
using System;
using System.Collections.Generic;
using System.Reflection;
using Shared.Profiling;
using UnityEngine;
using static DistributionPlatform;
using Epic.OnlineServices;
using PeterHan.PLib.Core;
using PeterHan.PLib.Options;
using ONI_Together.Networking.OxySync.Components;
using System.Linq;
using System.Threading;

namespace ONI_Together
{
	//Template: https://github.com/O-n-y/OxygenNotIncludedModTemplate

	public class MultiplayerMod : UserMod2
	{

		public static readonly Dictionary<string, AssetBundle> LoadedBundles = new Dictionary<string, AssetBundle>();

		public static System.Action OnPostSceneLoaded;
		public static Harmony Harmony;

		public static bool UseSteamOverlay = true; // Will be false for non steam instances
		private static bool _inLogHandler = false;

        public static int MainThreadId { get; private set; }
        public static SynchronizationContext MainThread { get; private set; }

        public override void OnLoad(Harmony harmony)
		{
			using var _ = Profiler.Scope();

			Harmony = harmony;
            PUtil.InitLibrary(false);
            new POptions().RegisterOptions(this, typeof(Configuration));
            ONI_Together.ServerMode.DedicatedHeadlessPatches.Install(harmony);
            ONI_Together.ServerMode.DedicatedModalGuardPatches.Install(harmony);
            ONI_Together.ServerMode.DedicatedModGuardPatches.Install(harmony);
            base.OnLoad(harmony);

            ModAssets.LoadAssetBundles();

			try
			{
				DebugConsole.Init(); // Init console first to catch logs
				try
				{
					// After PatchAll, one method at a time: a rewrite that fails only keeps that method on the global clock.
					ONI_Together.SharedUniverse.WorldClockPatches.InstallPhaseRewrites(harmony);
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning("[WorldClock] Installing the per-planet day-phase rewrites failed: " + ex.Message);
				}
				Configuration.Instance?.EnsureDefaultsMigrated();
				PacketTracker.Init();
				DebugConsole.Log("[ONI_Together] Loaded Oxygen Not Included Together Multiplayer Mod.");

				DebugMenu.Init();
				SyncHud.Init();

				SteamLobby.Initialize();

				var go = new GameObject("Multiplayer_Modules");
				UnityEngine.Object.DontDestroyOnLoad(go);

				go.AddComponent<NetworkingComponent>();
				go.AddComponent<UIVisibilityController>();
				go.AddComponent<MainThreadExecutor>();
				go.AddComponent<CursorManager>();
				go.AddComponent<PingManager>();
				//go.AddComponent<BuildingSyncer>(); // Does thing with bridges (Wire Bridge, WireBridge)
				go.AddComponent<WorldStateSyncer>();
				go.AddComponent<ConduitFlowSyncer>();
				go.AddComponent<SolidConduitSyncer>();
				go.AddComponent<AnimSyncCoordinator>();
				go.AddComponent<AnimResyncRequester>();
				go.AddComponent<BulkPacketMonitor>();
				go.AddComponent<LogicStateSyncer>();
				go.AddComponent<ONI_Together.Networking.Packets.World.SuitTankSyncManager>();
				go.AddComponent<ONI_Together.Networking.Packets.World.BuildingMeterVisualSyncManager>();
				go.AddComponent<OxySyncManager>();
				go.AddComponent<ONI_Together.Networking.Synchronization.ResourceSyncer>();
				go.AddComponent<ONI_Together.Networking.Synchronization.SimEdgeBehaviour>();
				go.AddComponent<NetIdActivityTracker>();
				go.AddComponent<DiscordRichPresence>();
				go.AddComponent<SteamPresenceUpdater>();
				go.AddComponent<ONI_Together.ServerMode.QuickCheckpointBehaviour>();
				go.AddComponent<ONI_Together.ServerMode.DedicatedServerBehaviour>();
				TestHarness.Init(go);

				SetupListeners();

				LoadAssetBundles();

				foreach (var res in Assembly.GetExecutingAssembly().GetManifestResourceNames())
				{
					DebugConsole.Log("Embedded Resource: " + res);
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[ONI_Together] CRITICAL ERROR IN ONLOAD: {ex}");
				DebugConsole.LogException(ex);
			}


			RegisterDevTools();
			LoadNetworkRelay();

			// Diagnostic hooks for unhandled exceptions
			Application.logMessageReceived += (condition, stackTrace, type) =>
			{
				if (_inLogHandler) return;
				if (type == LogType.Exception || type == LogType.Error)
				{
					_inLogHandler = true;
					DebugConsole.LogError($"[Unity] {type}: {condition}\n{stackTrace}");
					_inLogHandler = false;
				}
			};

			AppDomain.CurrentDomain.UnhandledException += (sender, args) =>
			{
				DebugConsole.LogError($"[AppDomain] Unhandled exception: {args.ExceptionObject}");
			};
        }

        void LoadNetworkRelay()
		{
			int relay = Configuration.Instance.Host.NetworkTransport;
			NetworkConfig.UpdateTransport((NetworkConfig.NetworkTransport)relay);

			///version checker that doesnt restart the game
			var VersionChecker = new PVersionCheck();
			VersionChecker.Register(this, new SteamVersionChecker());

		}

		void LoadAssetBundles()
		{
			using var _ = Profiler.Scope();

			// Load custom asset bundles. Select shader-bearing cursor bundle by active graphics API
			// so Vulkan / OpenGLCore (e.g. oni-moono on Windows) receives platform 15/18 shader programs
			// instead of D3D11-only programs.
			string cursor_bundle = GetShaderBundleForActiveRenderer(
				"ONI_Together.Assets.bundles.playercursor_win.bundle",
				"ONI_Together.Assets.bundles.playercursor_mac.bundle",
				"ONI_Together.Assets.bundles.playercursor_lin.bundle");
			LoadAssetBundle("playercursorbundle", cursor_bundle);

            string network_indicators = GetBundleBasedOnPlatform("ONI_Together.Assets.bundles.networkindicators_win.bundle",
																 "ONI_Together.Assets.bundles.networkindicators_mac.bundle",
																 "ONI_Together.Assets.bundles.networkindicators_lin.bundle");
            LoadAssetBundle("networkindicators", network_indicators);
        }

		private void SetupListeners()
		{
			using var _ = Profiler.Scope();

			App.OnPostLoadScene += () =>
			{
				OnPostSceneLoaded?.Invoke();
			};

			ReadyManager.SetupListeners();
		}
		
		public static AssetBundle LoadAssetBundle(string bundleKey, string resourceName)
		{
			using var _ = Profiler.Scope();

			if (LoadedBundles.TryGetValue(bundleKey, out var bundle))
			{
				DebugConsole.Log($"LoadAssetBundle: Reusing cached AssetBundle '{bundleKey}'.");
				return bundle;
			}

			// load with your existing loader
			bundle = ResourceLoader.LoadEmbeddedAssetBundle(resourceName);

			if (bundle != null)
			{
				LoadedBundles[bundleKey] = bundle;
				DebugConsole.LogSuccess($"LoadAssetBundle: Successfully loaded AssetBundle '{bundleKey}' from resource '{resourceName}'.");

				foreach (var name in bundle.GetAllAssetNames())
				{
					DebugConsole.LogAssert($"[ONI_Together] Bundle Asset: {name}");
				}

				foreach (var name in bundle.GetAllScenePaths())
				{
					DebugConsole.LogAssert($"[ONI_Together] Scene: {name}");
				}

				foreach (var name in bundle.GetAllAssetNames())
				{
					DebugConsole.LogAssert($"[ONI_Together] Asset: {name}");
				}
				return bundle;
			}
			else
			{
				DebugConsole.LogError($"LoadAssetBundle: Could not load AssetBundle from resource '{resourceName}'");
				return null;
			}
		}

		public string GetShaderBundleForActiveRenderer(string d3d_bundle, string metal_bundle, string gl_vulkan_bundle)
		{
			switch (SystemInfo.graphicsDeviceType)
			{
				case UnityEngine.Rendering.GraphicsDeviceType.Vulkan:
				case UnityEngine.Rendering.GraphicsDeviceType.OpenGLCore:
					return gl_vulkan_bundle;
				case UnityEngine.Rendering.GraphicsDeviceType.Metal:
					return metal_bundle;
				case UnityEngine.Rendering.GraphicsDeviceType.Direct3D11:
				case UnityEngine.Rendering.GraphicsDeviceType.Direct3D12:
					return d3d_bundle;
				default:
					return GetBundleBasedOnPlatform(d3d_bundle, metal_bundle, gl_vulkan_bundle);
			}
		}

		public string GetBundleBasedOnPlatform(string windows_bundle, string mac_bundle, string linux_bundle)
		{
			using var _ = Profiler.Scope();

			switch (Application.platform)
			{
				case RuntimePlatform.OSXPlayer:
					return mac_bundle;
				case RuntimePlatform.LinuxPlayer:
					return linux_bundle;
				default:
					return windows_bundle;
			}
		}
		
		private static void RegisterDevTools()
		{
			using var _ = Profiler.Scope();

#if DEBUG // DevTool is not accessible on mac.
			var baseMethod = AccessTools.Method(typeof(DevToolManager), "RegisterDevTool");
			var twitchDevToolRegister = baseMethod.MakeGenericMethod(typeof(DevToolMultiplayer));
			twitchDevToolRegister.Invoke(DevToolManager.Instance, new object[] { "Mods/MultiplayerMod" });
			DevToolManager.Instance.showImGui = true;
#endif
		}

        public override void OnAllModsLoaded(Harmony harmony, IReadOnlyList<Mod> mods)
        {
	        using var _ = Profiler.Scope();

            base.OnAllModsLoaded(harmony, mods);
			///does weird force restarts; replaced with plib version checker that doesnt restart the game
			//ModUpdater.Updater.CheckForUpdate();
			PacketRegistry.RegisterDefaults();
			InitializeAllIntegrations(); // All mods should be loaded, now find and initialize any integrations

			// Bridge the OxySync surface of the ONI_Together_API assembly, if a mod using it is present.
			ONI_Together.Networking.OxySync.OxySync_API_Helper.Initialize();
#if DEBUG
            UnitTestRegistry.DiscoverTests();
#endif
			// P3-4: Respect an already-configured LAN, Dedicated, or Custom transport instead of
			// unconditionally overwriting back to STEAMWORKS after LoadNetworkRelay().
			if (ONI_Together.ServerMode.DedicatedServerConfig.IsDedicatedProcess)
			{
				NetworkConfig.UpdateTransport(NetworkConfig.NetworkTransport.LITENETLIB);
			}
			else if (!NetworkConfig.IsLanConfig() && !NetworkConfig.IsCustomConfig)
			{
				NetworkConfig.UpdateTransport(NetworkConfig.NetworkTransport.STEAMWORKS);
			}

            MainThreadId = Thread.CurrentThread.ManagedThreadId;
            MainThread = SynchronizationContext.Current;
            
            //Game.Instance.OnSpawnComplete += OnGameSpawnComplete;
        }
        
        private static void OnGameSpawnComplete()
        {
	        if (MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers)
	        {
		        GameServerHardSync.PerformHardSync(false);
	        }
        }

        public static void InitializeAllIntegrations()
        {
            ONI_Together.Integrations.BlueprintsIntegration.Initialize(Harmony);
        }
    }
}
