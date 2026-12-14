using HarmonyLib;
using ONI_Together.Commands;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Tools;
using ONI_Together.Networking.Packets.Tools.Build;
using ONI_Together.Networking.Packets.Tools.Dig;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using Shared.Sync;

namespace ONI_Together.Patches.World
{
	[HarmonyPatch(typeof(Prioritizable), "SetMasterPriority")]
	public static class PrioritizablePatch
	{
		public static void Postfix(Prioritizable __instance, PrioritySetting priority)
		{
			using var _ = Profiler.Scope();

			if (PrioritizeStatePacket.IsApplying) return;
			if (DragToolPacket.ProcessingIncoming) return;
			if (DiggablePacket.ProcessingIncoming) return;
			if (UtilityBuildPacket.ProcessingIncoming) return;
			if (CommandGuards.Applying || CommandGuards.InLocalTool) return;
			if (PlantLifecycleSyncer.IsApplyingState) return;
			// A construction site stamping its priority on its dig markers: every side derives that from the site's
			// own (replicated) priority. Announcing it sent a packet per marker per PlaceDiggables call for markers
			// the other side did not have (2,033 host / 1,577 client lookup failures on 2026-12-15).
			if (!PriorityRelayPolicy.ShouldAnnounce(applyingRemote: false, derivedFromConstructionSite: ConstructableDerivedPriority.Active)) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (MultiplayerSession.IsClient && GameClient.State != ONI_Together.Networking.States.ClientState.InGame) return;
			if (__instance == null || __instance.gameObject == null) return;

			if (!__instance.isSpawned) return;

			try
			{
				// Find or register NetId
				var identity = __instance.gameObject.GetNetIdentity();
				int netId = identity != null ? identity.NetId : 0;
				int cell = Grid.PosToCell(__instance.gameObject);

				var packet = new PrioritizeStatePacket();
				packet.Priorities.Add(new PrioritizeStatePacket.PriorityData
				{
					NetId = netId,
					Cell = cell,
					PriorityClass = (int)priority.priority_class,
					PriorityValue = priority.priority_value
				});

				if (MultiplayerSession.IsHost)
					PacketSender.SendToAllClients(packet);
				else
					PacketSender.SendToHost(packet);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[PrioritizablePatch] {ex.Message}");
			}
		}
	}

	/// <summary>
	/// True while a Constructable hands its own priority down to the dig markers in its footprint
	/// (Constructable.PlaceDiggables on spawn, on every solid/dig change and when its materials arrive;
	/// Constructable.OnPriorityChanged when its priority changes). Both run on host and clients alike.
	/// </summary>
	internal static class ConstructableDerivedPriority
	{
		private static int _depth;

		internal static bool Active => _depth > 0;

		private static void Enter(out bool entered)
		{
			entered = true;
			_depth++;
		}

		private static void Exit(bool entered)
		{
			if (entered && _depth > 0)
				_depth--;
		}

		[HarmonyPatch(typeof(Constructable), "PlaceDiggables")]
		internal static class Constructable_PlaceDiggables_ScopePatch
		{
			public static void Prefix(out bool __state) => Enter(out __state);

			public static System.Exception Finalizer(System.Exception __exception, bool __state)
			{
				Exit(__state);
				return __exception;
			}
		}

		[HarmonyPatch(typeof(Constructable), "OnPriorityChanged")]
		internal static class Constructable_OnPriorityChanged_ScopePatch
		{
			public static void Prefix(out bool __state) => Enter(out __state);

			public static System.Exception Finalizer(System.Exception __exception, bool __state)
			{
				Exit(__state);
				return __exception;
			}
		}
	}
}
