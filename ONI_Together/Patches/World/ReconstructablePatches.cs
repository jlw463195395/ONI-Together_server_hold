using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Tools.Build;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Packets.World.Handlers;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Protocol 30 P1-1: Synchronizes <see cref="Reconstructable"/> ("Change Material" button in DetailsScreenMaterialPanel).
	/// Without this, a client clicking Change Material sent a plain QueueDeconstruction packet so the host permanently
	/// demolished the building without rebuilding it, while host-triggered TryCommenceReconstruct placed a replacement
	/// construction site via BuildingDef.TryPlace bypassing BuildToolPatch.
	/// </summary>
	internal static class ReconstructablePatches
	{
		internal static bool SuppressDeconstructBroadcast;

		[HarmonyPatch(typeof(Reconstructable), nameof(Reconstructable.RequestReconstruct), new[] { typeof(Tag) })]
		internal static class Reconstructable_RequestReconstruct_Patch
		{
			static void Prefix(out bool __state)
			{
				__state = SuppressDeconstructBroadcast;
				SuppressDeconstructBroadcast = true;
			}

			static void Postfix(Reconstructable __instance, Tag newElement)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.InActiveSession || BuildingConfigPacket.IsApplyingPacket || __instance == null)
					return;

				var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
				if (identity.NetId == 0)
					identity.RegisterIdentity();
				if (identity.NetId == 0)
					return;

				var packet = new BuildingConfigPacket
				{
					NetId = identity.NetId,
					Cell = Grid.PosToCell(__instance.gameObject),
					ConfigHash = Shared.Helpers.DeterministicHash.Hash32(AuthoritativeStateHandler.ReconstructRequestKey),
					ConfigType = BuildingConfigType.String,
					Value = __instance.ReconstructRequested ? 1f : 0f,
					StringValue = newElement.IsValid ? newElement.Name : string.Empty
				};

				if (MultiplayerSession.IsHost)
					PacketSender.SendToAllClients(packet);
				else
					PacketSender.SendToHost(packet);
			}

			static void Finalizer(bool __state)
			{
				SuppressDeconstructBroadcast = __state;
			}
		}

		[HarmonyPatch(typeof(Reconstructable), nameof(Reconstructable.CancelReconstructOrder))]
		internal static class Reconstructable_CancelReconstructOrder_Patch
		{
			static void Prefix(out bool __state)
			{
				__state = SuppressDeconstructBroadcast;
				SuppressDeconstructBroadcast = true;
			}

			static void Postfix(Reconstructable __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.InActiveSession || BuildingConfigPacket.IsApplyingPacket || __instance == null)
					return;

				var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
				if (identity.NetId == 0)
					identity.RegisterIdentity();
				if (identity.NetId == 0)
					return;

				var packet = new BuildingConfigPacket
				{
					NetId = identity.NetId,
					Cell = Grid.PosToCell(__instance.gameObject),
					ConfigHash = Shared.Helpers.DeterministicHash.Hash32(AuthoritativeStateHandler.ReconstructCancelKey),
					ConfigType = BuildingConfigType.Boolean,
					Value = 0f
				};

				if (MultiplayerSession.IsHost)
					PacketSender.SendToAllClients(packet);
				else
					PacketSender.SendToHost(packet);
			}

			static void Finalizer(bool __state)
			{
				SuppressDeconstructBroadcast = __state;
			}
		}

		/// <summary>
		/// <c>Reconstructable.TryCommenceReconstruct</c> schedules a next-frame closure that calls
		/// <c>BuildingDef.TryPlace</c> directly (bypassing <c>BuildToolPatch</c>). Block local placement on
		/// clients and broadcast a <see cref="BuildPacket"/> from the host once the replacement site is placed.
		/// </summary>
		[HarmonyPatch]
		internal static class Reconstructable_TryCommenceReconstructClosure_Patch
		{
			private static FieldInfo _thisField;
			private static FieldInfo _positionField;
			private static FieldInfo _orientationField;
			private static FieldInfo _facadeField;

			static IEnumerable<MethodBase> TargetMethods()
			{
				foreach (var nested in typeof(Reconstructable).GetNestedTypes(BindingFlags.NonPublic))
				{
					var m = AccessTools.Method(nested, "<TryCommenceReconstruct>b__0", new[] { typeof(object) });
					if (m != null)
					{
						_thisField = AccessTools.Field(nested, "<>4__this");
						_positionField = AccessTools.Field(nested, "position");
						_orientationField = AccessTools.Field(nested, "orientation");
						_facadeField = AccessTools.Field(nested, "facadeID");
						yield return m;
					}
				}
			}

			static bool Prefix()
			{
				return !MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient;
			}

			static void Postfix(object __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || __instance == null || _thisField == null)
					return;

				var reconstructable = _thisField.GetValue(__instance) as Reconstructable;
				if (reconstructable == null || reconstructable.building == null || reconstructable.building.Def == null)
					return;

				var def = reconstructable.building.Def;
				var pos = _positionField != null ? (Vector3)_positionField.GetValue(__instance) : reconstructable.transform.position;
				var orientation = _orientationField != null ? (Orientation)_orientationField.GetValue(__instance) : Orientation.Neutral;
				var facadeId = _facadeField != null ? _facadeField.GetValue(__instance) as string : "DEFAULT_FACADE";

				int cell = Grid.PosToCell(pos);
				if (!Grid.IsValidCell(cell))
					return;

				var elements = reconstructable.selectedElementsTags;
				if (elements == null || elements.Length == 0)
					return;

				var packet = new BuildPacket(def.PrefabID, cell, orientation, elements, def.ObjectLayer, instantBuild: false, facadeID: facadeId);
				PacketSender.SendToAllClients(packet);
				DebugConsole.Log($"[ReconstructablePatches] Host broadcast replacement BuildPacket for {def.PrefabID} at cell {cell}");
			}
		}
	}
}
