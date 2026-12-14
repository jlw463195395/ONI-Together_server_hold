using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Packets.World.Handlers;
using Shared.Interfaces.Networking;
using Shared.Profiling;

namespace ONI_Together.Patches.World
{
	internal class BuildingStatePatches
	{
		[HarmonyPatch(typeof(BuildingHP), nameof(BuildingHP.DoDamage))]
		public static class BuildingHP_DoDamage_Patch
		{
			public static bool Prefix()
			{
				using var _ = Profiler.Scope();
				return !MultiplayerSession.IsClient || BuildingConfigPacket.IsApplyingPacket;
			}

			public static void Postfix(BuildingHP __instance)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsHostInSession || __instance == null)
					return;

				var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
				identity.RegisterIdentity();
				if (identity.NetId == 0)
					return;

				PacketSender.SendToAllClients(new BuildingConfigPacket
				{
					NetId = identity.NetId,
					Cell = Grid.PosToCell(__instance.gameObject),
					ConfigHash = Shared.Helpers.DeterministicHash.Hash32(AuthoritativeStateHandler.HitPointsKey),
					Value = __instance.HitPoints
				}, PacketSendMode.ReliableImmediate);
			}
		}

		[HarmonyPatch(typeof(BuildingHP), nameof(BuildingHP.Repair))]
		public static class BuildingHP_Repair_Patch
		{
			public static bool Prefix()
			{
				using var _ = Profiler.Scope();
				return !MultiplayerSession.IsClient || BuildingConfigPacket.IsApplyingPacket;
			}

			public static void Postfix(BuildingHP __instance)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.IsHostInSession || __instance == null)
					return;

				var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
				identity.RegisterIdentity();
				if (identity.NetId == 0)
					return;

				PacketSender.SendToAllClients(new BuildingConfigPacket
				{
					NetId = identity.NetId,
					Cell = Grid.PosToCell(__instance.gameObject),
					ConfigHash = Shared.Helpers.DeterministicHash.Hash32(AuthoritativeStateHandler.HitPointsKey),
					Value = __instance.HitPoints
				}, PacketSendMode.Reliable);
			}
		}

		[HarmonyPatch(typeof(EmptyConduitWorkable), nameof(EmptyConduitWorkable.MarkForEmptying))]
		public static class EmptyConduitWorkable_MarkForEmptying_Patch
		{
			public static void Postfix(EmptyConduitWorkable __instance)
			{
				using var _ = Profiler.Scope();
				Send(__instance, true);
			}

			internal static void Send(EmptyConduitWorkable workable, bool marked)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.InActiveSession || BuildingConfigPacket.IsApplyingPacket || workable == null)
					return;

				var identity = workable.gameObject.AddOrGet<NetworkIdentity>();
				identity.RegisterIdentity();
				if (identity.NetId == 0)
					return;

				int conduitLayer = 0;
				if (workable.TryGetComponent<Conduit>(out var conduit) && conduit != null)
				{
					conduitLayer = conduit.type == ConduitType.Gas
						? (int)ObjectLayer.GasConduit
						: (int)ObjectLayer.LiquidConduit;
				}

				PacketSender.SendToAllOtherPeers(new BuildingConfigPacket
				{
					NetId = identity.NetId,
					Cell = Grid.PosToCell(workable.gameObject),
					ConfigHash = Shared.Helpers.DeterministicHash.Hash32(AuthoritativeStateHandler.EmptyConduitKey),
					Value = marked ? 1f : 0f,
					ConfigType = BuildingConfigType.Boolean,
					SliderIndex = conduitLayer
				});
			}
		}

		private static int _cleaningUpConduitWorkable;
		private static readonly System.Reflection.FieldInfo EmptyConduitChoreField = AccessTools.Field(typeof(EmptyConduitWorkable), "chore");
		private static readonly System.Reflection.FieldInfo EmptyConduitElapsedField = AccessTools.Field(typeof(EmptyConduitWorkable), "elapsedTime");
		private static readonly System.Reflection.FieldInfo EmptySolidConduitChoreField = AccessTools.Field(typeof(EmptySolidConduitWorkable), "chore");
		private static readonly System.Reflection.FieldInfo EmptySolidConduitElapsedField = AccessTools.Field(typeof(EmptySolidConduitWorkable), "elapsedTime");

		[HarmonyPatch(typeof(EmptyConduitWorkable), "OnCleanUp")]
		public static class EmptyConduitWorkable_OnCleanUp_GuardPatch
		{
			public static void Prefix() => _cleaningUpConduitWorkable++;
			public static void Finalizer()
			{
				if (_cleaningUpConduitWorkable > 0)
					_cleaningUpConduitWorkable--;
			}
		}

		[HarmonyPatch(typeof(EmptySolidConduitWorkable), "OnCleanUp")]
		public static class EmptySolidConduitWorkable_OnCleanUp_GuardPatch
		{
			public static void Prefix() => _cleaningUpConduitWorkable++;
			public static void Finalizer()
			{
				if (_cleaningUpConduitWorkable > 0)
					_cleaningUpConduitWorkable--;
			}
		}

		[HarmonyPatch(typeof(EmptyConduitWorkable), nameof(EmptyConduitWorkable.CancelEmptying))]
		public static class EmptyConduitWorkable_CancelEmptying_Patch
		{
			public static void Prefix(EmptyConduitWorkable __instance, out bool __state)
			{
				if (__instance == null)
				{
					__state = false;
					return;
				}
				bool hasChore = EmptyConduitChoreField?.GetValue(__instance) != null;
				float elapsed = EmptyConduitElapsedField?.GetValue(__instance) is float f ? f : -1f;
				__state = Shared.Sync.UtilitySyncPolicy.ShouldCancelConduitEmptyingSync(hasChore, elapsed, _cleaningUpConduitWorkable > 0);
			}

			public static void Postfix(EmptyConduitWorkable __instance, bool __state)
			{
				using var _ = Profiler.Scope();
				if (!__state)
					return;
				EmptyConduitWorkable_MarkForEmptying_Patch.Send(__instance, false);
			}
		}

		[HarmonyPatch(typeof(EmptySolidConduitWorkable), nameof(EmptySolidConduitWorkable.MarkForEmptying))]
		public static class EmptySolidConduitWorkable_MarkForEmptying_Patch
		{
			public static void Postfix(EmptySolidConduitWorkable __instance)
			{
				using var _ = Profiler.Scope();
				Send(__instance, true);
			}

			internal static void Send(EmptySolidConduitWorkable workable, bool marked)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.InActiveSession || BuildingConfigPacket.IsApplyingPacket || workable == null)
					return;

				var identity = workable.gameObject.AddOrGet<NetworkIdentity>();
				if (identity.NetId == 0)
					identity.RegisterIdentity();
				if (identity.NetId == 0)
					return;

				PacketSender.SendToAllOtherPeers(new BuildingConfigPacket
				{
					NetId = identity.NetId,
					Cell = Grid.PosToCell(workable.gameObject),
					ConfigHash = Shared.Helpers.DeterministicHash.Hash32(AuthoritativeStateHandler.EmptySolidConduitKey),
					Value = marked ? 1f : 0f,
					ConfigType = BuildingConfigType.Boolean,
					SliderIndex = (int)ObjectLayer.SolidConduit
				});
			}
		}

		[HarmonyPatch(typeof(EmptySolidConduitWorkable), nameof(EmptySolidConduitWorkable.CancelEmptying))]
		public static class EmptySolidConduitWorkable_CancelEmptying_Patch
		{
			public static void Prefix(EmptySolidConduitWorkable __instance, out bool __state)
			{
				if (__instance == null)
				{
					__state = false;
					return;
				}
				bool hasChore = EmptySolidConduitChoreField?.GetValue(__instance) != null;
				float elapsed = EmptySolidConduitElapsedField?.GetValue(__instance) is float f ? f : -1f;
				__state = Shared.Sync.UtilitySyncPolicy.ShouldCancelConduitEmptyingSync(hasChore, elapsed, _cleaningUpConduitWorkable > 0);
			}

			public static void Postfix(EmptySolidConduitWorkable __instance, bool __state)
			{
				using var _ = Profiler.Scope();
				if (!__state)
					return;
				EmptySolidConduitWorkable_MarkForEmptying_Patch.Send(__instance, false);
			}
		}

		[HarmonyPatch(typeof(LightColorMenu), "SetColor", new[] { typeof(int) })]
		public static class LightColorMenu_SetColor_Patch
		{
			public static void Postfix(LightColorMenu __instance, int color_index)
			{
				using var _ = Profiler.Scope();

				if (!MultiplayerSession.InActiveSession || BuildingConfigPacket.IsApplyingPacket || __instance == null)
					return;

				var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
				if (identity.NetId == 0)
					identity.RegisterIdentity();
				if (identity.NetId == 0)
					return;

				PacketSender.SendToAllOtherPeers(new BuildingConfigPacket
				{
					NetId = identity.NetId,
					Cell = Grid.PosToCell(__instance.gameObject),
					ConfigHash = Shared.Helpers.DeterministicHash.Hash32(AuthoritativeStateHandler.LightColorKey),
					Value = color_index,
					ConfigType = BuildingConfigType.Float
				});
			}
		}
	}
}
