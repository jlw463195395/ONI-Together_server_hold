using System;
using System.Collections.Generic;
using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;

namespace ONI_Together.Networking.Synchronization
{
	/// <summary>Integration features (2026-11-30) that a play test can switch off at runtime.</summary>
	[Flags]
	public enum SyncFeature : uint
	{
		None = 0,
		/// <summary>m4/rockets: assembly ops as host requests, craft roster, launch/flight/landing, fog, POIs, crew.</summary>
		RocketSync = 1,
		/// <summary>m3/storage: storage digests and repairs, the client's block on locally created stored chunks and fabricator products.</summary>
		StorageReconcile = 2,
		/// <summary>Play test 1: anims, facing and nav type wait for the interpolated position (OxySyncEntityPositionHandler.DeferVisual).</summary>
		AnimEventQueue = 4,
		/// <summary>m4/rockets-2: a jump of more than NetworkTransform.TeleportDistance cells is a cut, not interpolated across the map.</summary>
		TeleportCut = 8,
		/// <summary>Slice 3c: logic tick bundles; clients freeze their logic senders and door latches (LogicTickBundleSync).</summary>
		LogicTickBundle = 16,
		/// <summary>Slice 4a: B0 client native mirror (ClientNativeMirror): clients' native frames with elapsed 0, the central
		/// sim write whitelist (ClientSimWriteFilter) and the 1 Hz building / item temperature and radiation streams.</summary>
		ClientNativeMirror = 32,
		All = RocketSync | StorageReconcile | AnimEventQueue | TeleportCut | LogicTickBundle | ClientNativeMirror,
	}

	/// <summary>
	/// Host-authoritative switches for the integration features. The host reads them from config.json
	/// (Host.Server.RocketSync / StorageReconcile / AnimEventQueue / TeleportCut), lets "synccfg rockets=0 storage=0
	/// animqueue=0 teleport=0" (or "features=off") change them live, and pushes them to every client when it reports
	/// Ready and whenever they change. A client uses the host's values; until they arrive, everything is on (the defaults).
	/// ONI_TOGETHER_SYNC_OFF=rockets,storage,animqueue,teleport (or "all") forces features off on this machine only.
	/// Cell resync and the M5 switches stay host-only (synccfg resync=0, synccfg legacy): clients need no switch for them.
	/// </summary>
	internal static class FeatureFlags
	{
		public const string OffEnv = "ONI_TOGETHER_SYNC_OFF";

		private static SyncFeature _fromHost = SyncFeature.All;
		private static SyncFeature? _envOff;
		private static SyncFeature _lastSent = SyncFeature.All;

		public static bool RocketSync => IsOn(SyncFeature.RocketSync);
		public static bool StorageReconcile => IsOn(SyncFeature.StorageReconcile);
		public static bool AnimEventQueue => IsOn(SyncFeature.AnimEventQueue);
		public static bool TeleportCut => IsOn(SyncFeature.TeleportCut);
		public static bool LogicTickBundle => IsOn(SyncFeature.LogicTickBundle);
		public static bool ClientNativeMirror => IsOn(SyncFeature.ClientNativeMirror);

		public static bool IsOn(SyncFeature feature) => (Current & feature) == feature;

		/// <summary>The switches in effect on this machine.</summary>
		public static SyncFeature Current
		{
			get
			{
				SyncFeature on = MultiplayerSession.IsClient ? _fromHost : HostSettings();
				return on & ~EnvOff();
			}
		}

		/// <summary>The host's own settings (config.json, changed live by synccfg).</summary>
		public static SyncFeature HostSettings()
		{
			var s = Configuration.Instance?.Host?.Server;
			SyncFeature live = SyncFeature.None; // Slice 3c / 4a: live, not saved
			if (HighTickSettings.LogicTickBundle) live |= SyncFeature.LogicTickBundle;
			if (HighTickSettings.NativeMirror) live |= SyncFeature.ClientNativeMirror;
			if (s == null) return (SyncFeature.All & ~(SyncFeature.LogicTickBundle | SyncFeature.ClientNativeMirror)) | live;
			SyncFeature on = live;
			if (s.RocketSync) on |= SyncFeature.RocketSync;
			if (s.StorageReconcile) on |= SyncFeature.StorageReconcile;
			if (s.AnimEventQueue) on |= SyncFeature.AnimEventQueue;
			if (s.TeleportCut) on |= SyncFeature.TeleportCut;
			return on;
		}

		/// <summary>Sets the host switches named in <paramref name="names"/> ("rockets", "storage", "animqueue", "teleport", "all").</summary>
		public static void SetHost(SyncFeature features, bool on)
		{
			if ((features & SyncFeature.LogicTickBundle) != 0) HighTickSettings.LogicTickBundle = on;
			if ((features & SyncFeature.ClientNativeMirror) != 0) HighTickSettings.NativeMirror = on;
			var s = Configuration.Instance?.Host?.Server;
			if (s == null)
			{
				ApplyLocal();
				BroadcastIfChanged();
				return;
			}
			if ((features & SyncFeature.RocketSync) != 0) s.RocketSync = on;
			if ((features & SyncFeature.StorageReconcile) != 0) s.StorageReconcile = on;
			if ((features & SyncFeature.AnimEventQueue) != 0) s.AnimEventQueue = on;
			if ((features & SyncFeature.TeleportCut) != 0) s.TeleportCut = on;
			ApplyLocal();
			BroadcastIfChanged();
		}

		public static SyncFeature Parse(string names)
		{
			SyncFeature result = SyncFeature.None;
			if (string.IsNullOrWhiteSpace(names)) return result;
			foreach (string raw in names.Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries))
			{
				switch (raw.Trim().ToLowerInvariant())
				{
					case "all": result |= SyncFeature.All; break;
					case "rockets": case "rocket": case "rocketsync": result |= SyncFeature.RocketSync; break;
					case "storage": case "storagereconcile": result |= SyncFeature.StorageReconcile; break;
					case "animqueue": case "anim": case "animeventqueue": result |= SyncFeature.AnimEventQueue; break;
					case "teleport": case "teleportcut": result |= SyncFeature.TeleportCut; break;
					case "logictickbundle": case "logicbundle": result |= SyncFeature.LogicTickBundle; break;
					case "nativemirror": case "clientnativemirror": result |= SyncFeature.ClientNativeMirror; break;
				}
			}
			return result;
		}

		private static SyncFeature EnvOff()
		{
			if (_envOff == null)
			{
				try { _envOff = Parse(Environment.GetEnvironmentVariable(OffEnv)); }
				catch { _envOff = SyncFeature.None; }
				if (_envOff != SyncFeature.None)
					DebugConsole.LogWarning($"[FeatureFlags] {OffEnv} forces off on this machine: {_envOff}");
			}
			return _envOff.Value;
		}

		/// <summary>Pushes the current values into the components that cache a switch (Shared code cannot read this class).</summary>
		public static void ApplyLocal()
		{
			Shared.OxySync.NetworkTransform.TeleportCutEnabled = TeleportCut;
			LogicTickBundleSync.SetEnabled(LogicTickBundle);
			Synchronization.ClientNativeMirror.SetEnabled(ClientNativeMirror);
		}

		/// <summary>Host: tell one client the switches (it reported Ready).</summary>
		public static void OnClientReady(ulong connectionId)
		{
			if (!MultiplayerSession.IsHost) return;
			ApplyLocal();
			PacketSender.SendToPlayer(connectionId, new SyncFeatureFlagsPacket { Flags = (uint)HostEffective() });
		}

		/// <summary>Host: after a change, tell every client.</summary>
		public static void BroadcastIfChanged()
		{
			if (!MultiplayerSession.IsHostInSession) return;
			SyncFeature now = HostEffective();
			if (now == _lastSent) return;
			_lastSent = now;
			PacketSender.SendToAllClients(new SyncFeatureFlagsPacket { Flags = (uint)now });
			DebugConsole.Log($"[FeatureFlags] host switches now {Describe()}");
		}

		private static SyncFeature HostEffective() => HostSettings() & ~EnvOff();

		/// <summary>Client: the host's switches arrived.</summary>
		public static void OnHostFlags(SyncFeature flags)
		{
			SyncFeature before = _fromHost;
			_fromHost = flags & SyncFeature.All;
			ApplyLocal();
			if (before != _fromHost)
				DebugConsole.Log($"[FeatureFlags] host switches: {Describe()}");
		}

		/// <summary>Client: back to the defaults when the session ends.</summary>
		public static void ResetFromHost()
		{
			_fromHost = SyncFeature.All;
			ApplyLocal();
		}

		public static string Describe()
		{
			SyncFeature c = Current;
			string Flag(SyncFeature f) => (c & f) != 0 ? "1" : "0";
			return $"rockets={Flag(SyncFeature.RocketSync)} storage={Flag(SyncFeature.StorageReconcile)} animqueue={Flag(SyncFeature.AnimEventQueue)} teleport={Flag(SyncFeature.TeleportCut)} logictickbundle={Flag(SyncFeature.LogicTickBundle)} nativemirror={Flag(SyncFeature.ClientNativeMirror)}"
				+ (EnvOff() != SyncFeature.None ? $" envOff={EnvOff()}" : "") + (MultiplayerSession.IsClient ? " (from host)" : "");
		}

		public static Dictionary<string, object> DescribeJson() => new Dictionary<string, object>
		{
			["rockets"] = RocketSync,
			["storage"] = StorageReconcile,
			["animQueue"] = AnimEventQueue,
			["teleportCut"] = TeleportCut,
			["logicTickBundle"] = LogicTickBundle,
			["nativeMirror"] = ClientNativeMirror,
			["envOff"] = EnvOff().ToString(),
			["fromHost"] = MultiplayerSession.IsClient,
		};
	}

	/// <summary>Host -> client (on Ready and whenever a switch changes): the integration feature switches (SyncFeature bits).</summary>
	public class SyncFeatureFlagsPacket : IPacket
	{
		public uint Flags;

		public void Serialize(BinaryWriter writer) => writer.Write(Flags);

		public void Deserialize(BinaryReader reader) => Flags = reader.ReadUInt32();

		public void OnDispatched()
		{
			if (MultiplayerSession.IsHost || !MultiplayerSession.InActiveSession) return;
			FeatureFlags.OnHostFlags((SyncFeature)Flags);
		}
	}
}
