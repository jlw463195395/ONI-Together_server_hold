using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World.Buildings;
using ONI_Together.Scripts.Buildings;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shared.Profiling;
using Shared.Sync;

namespace ONI_Together.Patches.World.Buildings
{
	internal class Operational_Patch
	{
		///Server sends state updates to clients
		///

		[HarmonyPatch(typeof(Operational), nameof(Operational.IsOperational), MethodType.Setter)]
		public class Operational_IsOperational_Setter_Patch
		{
			public static void Prefix(Operational __instance, out bool __state)
			{
				__state = __instance != null && __instance.IsOperational;
			}

			public static void Postfix(Operational __instance, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost)
					return;
				if (__instance.IsNullOrDestroyed() || __instance.IsOperational == __state)
					return;
				var ni = __instance.GetExistingNetIdentity();
				if (ni == null || ni.NetId == 0)
					return;
				PacketSender.SendToAllClients(new OperationalStatePacket(__instance));
			}
		}
		[HarmonyPatch(typeof(Operational), nameof(Operational.IsActive), MethodType.Setter)]
		public class Operational_IsOperational_IsActive_Patch
		{
			public static void Prefix(Operational __instance, out bool __state)
			{
				__state = __instance != null && __instance.IsActive;
			}

			public static void Postfix(Operational __instance, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost)
					return;
				if (__instance.IsNullOrDestroyed() || __instance.IsActive == __state)
					return;
				var ni = __instance.GetExistingNetIdentity();
				if (ni == null || ni.NetId == 0)
					return;
				PacketSender.SendToAllClients(new OperationalStatePacket(__instance));
			}
		}
		[HarmonyPatch(typeof(Operational), nameof(Operational.IsFunctional), MethodType.Setter)]
		public class Operational_IsOperational_IsFunctional_Patch
		{
			public static void Prefix(Operational __instance, out bool __state)
			{
				__state = __instance != null && __instance.IsFunctional;
			}

			public static void Postfix(Operational __instance, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost)
					return;
				if (__instance.IsNullOrDestroyed() || __instance.IsFunctional == __state)
					return;
				var ni = __instance.GetExistingNetIdentity();
				if (ni == null || ni.NetId == 0)
					return;
				PacketSender.SendToAllClients(new OperationalStatePacket(__instance));
			}
		}

		[HarmonyPatch(typeof(Operational), nameof(Operational.SetFlag))]
		public class Operational_SetFlag_Powered_Patch
		{
			public static void Prefix(Operational __instance, Operational.Flag flag, out bool __state)
			{
				__state = flag == EnergyConsumer.PoweredFlag && __instance != null && __instance.GetFlag(EnergyConsumer.PoweredFlag);
			}

			public static void Postfix(Operational __instance, Operational.Flag flag, bool value, bool __state)
			{
				using var _ = Profiler.Scope();

				if (flag != EnergyConsumer.PoweredFlag)
					return;
				if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost)
					return;
				if (__instance.IsNullOrDestroyed() || value == __state)
					return;
				var ni = __instance.GetExistingNetIdentity();
				if (ni == null || ni.NetId == 0)
					return;
				PacketSender.SendToAllClients(new OperationalStatePacket(__instance));
			}
		}



		/// <summary>
		/// Clients suppress local UpdateOperational / UpdateFunctional / SetActive recomputation so local
		/// EnergyConsumer / RequireInputs flags cannot trigger 5Hz OperationalChanged event storms against
		/// host-authoritative state. All client operational transitions flow solely through OperationalStatePacket.
		/// </summary>
		[HarmonyPatch(typeof(Operational), nameof(Operational.UpdateOperational))]
		public class Operational_UpdateOperational_ClientSuppress_Patch
		{
			public static bool Prefix(Operational __instance)
			{
				if (__instance == null || !__instance.isSpawned)
					return true;
				if (MultiplayerSession.IsClient && MultiplayerSession.InActiveSession && !OperationalStatePacket.IsApplyingPacket)
					return false;
				return true;
			}
		}

		[HarmonyPatch(typeof(Operational), nameof(Operational.UpdateFunctional))]
		public class Operational_UpdateFunctional_ClientSuppress_Patch
		{
			public static bool Prefix(Operational __instance)
			{
				if (__instance == null || !__instance.isSpawned)
					return true;
				if (MultiplayerSession.IsClient && MultiplayerSession.InActiveSession && !OperationalStatePacket.IsApplyingPacket)
					return false;
				return true;
			}
		}

		[HarmonyPatch(typeof(Operational), nameof(Operational.SetActive))]
		public class Operational_SetActive_ClientSuppress_Patch
		{
			public static bool Prefix(Operational __instance)
			{
				if (__instance == null || !__instance.isSpawned)
					return true;
				if (MultiplayerSession.IsClient && MultiplayerSession.InActiveSession && !OperationalStatePacket.IsApplyingPacket)
					return false;
				return true;
			}
		}

		/// <summary>
		/// Clients receive their states from the server
		/// </summary>
		///

        [HarmonyPatch(typeof(Operational), nameof(Operational.IsOperational), MethodType.Getter)]
        public class Operational_IsOperational_Patch
        {
            public static bool Prefix(Operational __instance, ref bool __result)
            {
	            using var _ = Profiler.Scope();

                if (__instance.IsNullOrDestroyed())
                {
                    __result = false;
                    return false;
                }

                if (!MultiplayerSession.IsClient || !__instance.isSpawned)
                    return true;

                if (ClientReceiver_Operational.TryGet(__instance, out var wrap)
                    && OperationalStateModel.ShouldUseSyncedState(true, true, wrap.HasReceivedState))
                {
                    __result = wrap.IsOperational;
					return false;
                }
                return true;
            }
        }


        [HarmonyPatch(typeof(Operational), nameof(Operational.IsActive), MethodType.Getter)]
		public class Operational_IsActive_Patch
        {
			public static bool Prefix(Operational __instance, ref bool __result)
			{
				using var _ = Profiler.Scope();

                if (__instance.IsNullOrDestroyed())
                {
                    __result = false;
                    return false;
                }

				if (!MultiplayerSession.IsClient || !__instance.isSpawned)
					return true;

				if (ClientReceiver_Operational.TryGet(__instance, out var wrap)
					&& OperationalStateModel.ShouldUseSyncedState(true, true, wrap.HasReceivedState))
				{
					__result = wrap.IsActive;
					return false;
				}
				return true;
			}
		}
        [HarmonyPatch(typeof(Operational), nameof(Operational.IsFunctional), MethodType.Getter)]
		public class Operational_IsFunctional_Patch
		{
			public static bool Prefix(Operational __instance, ref bool __result)
			{
				using var _ = Profiler.Scope();

                if (__instance.IsNullOrDestroyed())
                {
                    __result = false;
                    return false;
                }

				if (!MultiplayerSession.IsClient || !__instance.isSpawned)
					return true;

				if (ClientReceiver_Operational.TryGet(__instance, out var wrap)
					&& OperationalStateModel.ShouldUseSyncedState(true, true, wrap.HasReceivedState))
				{
					__result = wrap.IsFunctional;
					return false;
				}
				return true;
			}
		}
	}
}
