using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Patches.ToolPatches.CopySettings;
using Shared.Profiling;
using Shared.Sync;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Patches.World.SideScreen
{
	/// <summary>
	/// Tracks active ReceptacleSideScreen instances (IncubatorSideScreen, PlanterSideScreen, ItemPedestal)
	/// so network updates refresh them in-place without calling Select(null); Select(selectable)
	/// (which previously tore down/rebuilt toggles and caused severe egg-picker flickering).
	/// </summary>
	internal static class ReceptacleSideScreenSync
	{
		private static readonly HashSet<ReceptacleSideScreen> ActiveScreens = new HashSet<ReceptacleSideScreen>();
		private static readonly List<ReceptacleSideScreen> DeadScratch = new List<ReceptacleSideScreen>(2);

		internal static readonly FieldInfo TargetReceptacleField =
			AccessTools.Field(typeof(ReceptacleSideScreen), "targetReceptacle");
		internal static readonly FieldInfo RequestSelectedEntityBtnField =
			AccessTools.Field(typeof(ReceptacleSideScreen), "requestSelectedEntityBtn");
		internal static readonly FieldInfo RequestStringCancelDepositField =
			AccessTools.Field(typeof(ReceptacleSideScreen), "requestStringCancelDeposit");
		internal static readonly FieldInfo SubtitleLabelField =
			AccessTools.Field(typeof(ReceptacleSideScreen), "subtitleLabel");
		internal static readonly FieldInfo SubtitleStringAwaitingDeliveryField =
			AccessTools.Field(typeof(ReceptacleSideScreen), "subtitleStringAwaitingDelivery");
		internal static readonly MethodInfo UpdateStateMethod =
			AccessTools.Method(typeof(ReceptacleSideScreen), "UpdateState", new[] { typeof(object) });
		internal static readonly MethodInfo UpdateAvailableAmountsMethod =
			AccessTools.Method(typeof(ReceptacleSideScreen), "UpdateAvailableAmounts", new[] { typeof(object) });
		internal static readonly MethodInfo RefreshToggleStatesMethod =
			AccessTools.Method(typeof(ReceptacleSideScreen), "RefreshToggleStates");
		internal static readonly MethodInfo ClearSelectionMethod =
			AccessTools.Method(typeof(ReceptacleSideScreen), "ClearSelection");
		internal static readonly MethodInfo ToggleObjectPickerMethod =
			AccessTools.Method(typeof(ReceptacleSideScreen), "ToggleObjectPicker", new[] { typeof(bool) });
		internal static readonly MethodInfo ConfigureActiveEntityMethod =
			AccessTools.Method(typeof(ReceptacleSideScreen), "ConfigureActiveEntity", new[] { typeof(Tag) });
		internal static readonly MethodInfo SetResultDescriptionsMethod =
			AccessTools.Method(typeof(ReceptacleSideScreen), "SetResultDescriptions", new[] { typeof(GameObject) });
		internal static readonly MethodInfo CheckReceptacleOccupiedMethod =
			AccessTools.Method(typeof(ReceptacleSideScreen), "CheckReceptacleOccupied");
		internal static readonly MethodInfo RequiresAvailableAmountMethod =
			AccessTools.Method(typeof(ReceptacleSideScreen), "RequiresAvailableAmountToDeposit");

		internal static readonly MethodInfo ReceptacleUpdateStatusItemMethod =
			AccessTools.Method(typeof(SingleEntityReceptacle), "UpdateStatusItem", Type.EmptyTypes);
		internal static readonly FieldInfo StatusItemAwaitingDeliveryField =
			AccessTools.Field(typeof(SingleEntityReceptacle), "statusItemAwaitingDelivery");
		internal static readonly FieldInfo StatusItemNoneAvailableField =
			AccessTools.Field(typeof(SingleEntityReceptacle), "statusItemNoneAvailable");

		private static bool _isRefreshingInPlace;

		internal static void Track(ReceptacleSideScreen screen)
		{
			if (screen != null)
				ActiveScreens.Add(screen);
		}

		internal static void Untrack(ReceptacleSideScreen screen)
		{
			if (screen != null)
				ActiveScreens.Remove(screen);
		}

		internal static void ResetOnLevelLoad()
		{
			ActiveScreens.Clear();
			DeadScratch.Clear();
			_isRefreshingInPlace = false;
		}

		/// <summary>
		/// Refreshes any open ReceptacleSideScreen targeting <paramref name="go"/> in-place.
		/// Returns true if <paramref name="go"/> is a SingleEntityReceptacle (suppressing full
		/// Select(null)/Select(selectable) teardown even when the screen isn't currently focused).
		/// </summary>
		internal static bool TryRefreshOpenSideScreen(GameObject go)
		{
			if (go == null)
				return false;

			var receptacle = go.GetComponent<SingleEntityReceptacle>();
			if (receptacle == null)
				return false;

			if (_isRefreshingInPlace)
				return true;

			_isRefreshingInPlace = true;
			try
			{
				DeadScratch.Clear();
				foreach (var screen in ActiveScreens)
				{
					if (screen == null || screen.IsNullOrDestroyed())
					{
						DeadScratch.Add(screen);
						continue;
					}
					if (!screen.gameObject.activeInHierarchy)
						continue;

					var target = TargetReceptacleField?.GetValue(screen) as SingleEntityReceptacle;
					if (target != receptacle)
						continue;

					UpdateStateMethod?.Invoke(screen, new object[] { null });
					if (screen is IncubatorSideScreen incScreen && receptacle is EggIncubator inc && incScreen.continuousToggle != null)
						incScreen.continuousToggle.ChangeState(!inc.autoReplaceEntity ? 1 : 0);
				}
				for (int i = 0; i < DeadScratch.Count; i++)
					ActiveScreens.Remove(DeadScratch[i]);
				DeadScratch.Clear();
			}
			catch (Exception ex)
			{
				DebugConsole.Log($"[ReceptacleSideScreenSync] In-place refresh failed: {ex.Message}");
			}
			finally
			{
				_isRefreshingInPlace = false;
			}

			return true;
		}
	}

	/// <summary>
	/// Patches for SingleEntityReceptacle synchronization (planters, incubators, pedestals).
	/// </summary>
	[HarmonyPatch(typeof(SingleEntityReceptacle), nameof(SingleEntityReceptacle.OnSpawn))]
	public static class SingleEntityReceptacle_OnSpawn_Patch
	{
		public static void Postfix(SingleEntityReceptacle __instance)
		{
			using var _ = Profiler.Scope();

			var receptacleIdentity = __instance.gameObject.AddOrGet<NetworkIdentity>();
			receptacleIdentity.RegisterIdentity();

			if (!MultiplayerSession.IsHost && ReceptacleOccupantPacket.IsSupportedReceptacle(__instance))
			{
				// P1-3: Mirror ClientReceiver_Operational — during save load and WAN reconnect (30-150ms RTT),
				// MultiplayerSession.IsClient is still false, so subscribe unconditionally and gate inside
				// the GameClient_OnConnectedInGame callback.
				if (MultiplayerSession.IsClient && GameClient.State == Networking.States.ClientState.InGame)
				{
					PacketSender.SendToHost(new ReceptacleOccupantPacket
					{
						Action = ReceptacleOccupantAction.RequestSnapshot,
						RequesterId = MultiplayerSession.LocalUserID,
						ReceptacleNetId = receptacleIdentity.NetId,
						Cell = Grid.PosToCell(__instance.gameObject),
					});
				}
				else
				{
					ReceptacleOccupantPacket.RequestAllWhenInGame();
				}
			}
		}
	}

	[HarmonyPatch(typeof(SingleEntityReceptacle), nameof(SingleEntityReceptacle.CreateOrder))]
	public static class SingleEntityReceptacle_CreateOrder_Patch
	{
		public static bool Prefix(SingleEntityReceptacle __instance, Tag entityTag, Tag additionalFilterTag)
		{
			if (!MultiplayerSession.InActiveSession) return true;
			if (MultiplayerSession.IsHost) return true;
			// Keep client's requestedEntityTag in sync (needed by CopyBuildingSettings / PlantablePlot.OnCopySettings
			// and side screens) while skipping local fetch chore creation on clients.
			if (__instance != null)
			{
				__instance.requestedEntityTag = entityTag;
				__instance.requestedEntityAdditionalFilterTag = additionalFilterTag;
				__instance.SetPreview(entityTag, solid: entityTag.IsValid);
				ReceptacleSideScreenSync.ReceptacleUpdateStatusItemMethod?.Invoke(__instance, null);
			}
			return false;
		}

		public static void Postfix(SingleEntityReceptacle __instance, Tag entityTag, Tag additionalFilterTag)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket || ReceptacleOccupantPacket.IsApplying || CopySettingsToolPatch.IsClientCopyInProgress) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance.IsNullOrDestroyed()) return;
			if (!MultiplayerSession.IsHost && !entityTag.IsValid) return;

			var identity = __instance.gameObject.AddOrGet<NetworkIdentity>();
			if (identity.NetId == 0)
				identity.RegisterIdentity();
			if (identity.NetId == 0)
				return;

			string packed = ReceptacleSyncRules.EncodeOrderTagNames(
				entityTag.IsValid && entityTag != GameTags.Empty ? entityTag.Name : string.Empty,
				additionalFilterTag.IsValid && additionalFilterTag != GameTags.Empty ? additionalFilterTag.Name : string.Empty);

			var packetEntity = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("ReceptacleEntityTag"),
				Value = 0,
				ConfigType = BuildingConfigType.String,
				StringValue = packed
			};

			if (MultiplayerSession.IsHost)
				PacketSender.SendToAllClients(packetEntity);
			else
				PacketSender.SendToHost(packetEntity);
		}
	}

	/// <summary>
	/// <c>SingleEntityReceptacle.OnCleanUp</c> always calls <c>CancelActiveRequest()</c>. That is the teardown of a
	/// building both sides remove on their own, not a player's cancel: sent as a setting it reached the host while the
	/// host's deconstructed farm tile was still alive (SimCellOccupier.DestroySelf waits for the sim), and the answer
	/// re-keyed the wire / pipe in the cell on the client (bug #6 of 2026-12-15). Counted, not a flag: a receptacle's
	/// cleanup can destroy an occupant that is a receptacle itself.
	/// </summary>
	[HarmonyPatch(typeof(SingleEntityReceptacle), "OnCleanUp")]
	public static class SingleEntityReceptacle_OnCleanUp_GuardPatch
	{
		internal static int Depth;

		public static void Prefix() => Depth++;

		public static void Finalizer()
		{
			if (Depth > 0)
				Depth--;
		}
	}

	[HarmonyPatch(typeof(SingleEntityReceptacle), nameof(SingleEntityReceptacle.CancelActiveRequest))]
	public static class SingleEntityReceptacle_CancelActiveRequest_Patch
	{
		public static bool Prefix(SingleEntityReceptacle __instance)
		{
			if (!MultiplayerSession.InActiveSession) return true;
			if (MultiplayerSession.IsHost) return true;
			if (__instance != null)
			{
				__instance.requestedEntityTag = Tag.Invalid;
				__instance.requestedEntityAdditionalFilterTag = Tag.Invalid;
				__instance.SetPreview(Tag.Invalid);
				ReceptacleSideScreenSync.ReceptacleUpdateStatusItemMethod?.Invoke(__instance, null);
			}
			return false; // Client: skip fetch chore cancellation, let host handle it
		}

		public static void Postfix(SingleEntityReceptacle __instance)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket || ReceptacleOccupantPacket.IsApplying || CopySettingsToolPatch.IsClientCopyInProgress) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (__instance.IsNullOrDestroyed()) return;
			// The receptacle is being destroyed (OnCleanUp): nothing to cancel on the other side, which removes its own.
			if (SingleEntityReceptacle_OnCleanUp_GuardPatch.Depth > 0) return;

			var identity = __instance.gameObject.GetComponent<NetworkIdentity>();
			if (!identity || identity.NetId == 0)
				return;

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(__instance.gameObject),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("ReceptacleCancelRequest"),
				Value = 1f,
				ConfigType = BuildingConfigType.Float
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}
	}

	/// <summary>
	/// Host: broadcasts non-plant receptacle deposits (EggIncubator, ItemPedestal, OrnamentReceptacle).
	/// PlantablePlot is handled by PlantLifecyclePatches.
	/// </summary>
	[HarmonyPatch(typeof(SingleEntityReceptacle), "OnDepositObject")]
	public static class SingleEntityReceptacle_OnDepositObject_NonPlant_Patch
	{
		public static void Postfix(SingleEntityReceptacle __instance)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHostInSession || ReceptacleOccupantPacket.IsApplying)
				return;
			if (!ReceptacleOccupantPacket.IsSupportedReceptacle(__instance))
				return;
			if (__instance.Occupant == null || __instance.Occupant.IsNullOrDestroyed())
				return;

			ReceptacleOccupantPacket.BroadcastDeposit(__instance);
		}
	}

	/// <summary>
	/// Client: clicking Remove on a non-plant SingleEntityReceptacle (ItemPedestal, OrnamentReceptacle)
	/// sends RequestRemove to the host instead of mutating locally.
	/// </summary>
	[HarmonyPatch(typeof(SingleEntityReceptacle), nameof(SingleEntityReceptacle.OrderRemoveOccupant))]
	public static class SingleEntityReceptacle_OrderRemoveOccupant_Patch
	{
		public static bool Prefix(SingleEntityReceptacle __instance)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient || ReceptacleOccupantPacket.IsApplying)
				return true;
			if (!ReceptacleOccupantPacket.IsSupportedReceptacle(__instance)
				&& __instance is not SpecialCargoBayClusterReceptacle)
				return true;

			SendClientRemoveRequest(__instance);
			return false;
		}

		internal static void SendClientRemoveRequest(SingleEntityReceptacle receptacle)
		{
			if (receptacle == null || receptacle.IsNullOrDestroyed())
				return;
			var id = receptacle.gameObject.AddOrGet<NetworkIdentity>();
			if (id.NetId == 0)
				id.RegisterIdentity();
			PacketSender.SendToHost(new ReceptacleOccupantPacket
			{
				Action = ReceptacleOccupantAction.RequestRemove,
				RequesterId = MultiplayerSession.LocalUserID,
				ReceptacleNetId = id.NetId,
				Cell = Grid.PosToCell(receptacle.gameObject),
			});
		}
	}

	/// <summary>
	/// Host: broadcasts occupant removal/clearance for non-plant receptacles (when user clicks Remove,
	/// a rancher removes a hatched baby, or occupant is destroyed).
	/// </summary>
	[HarmonyPatch(typeof(SingleEntityReceptacle), "ClearOccupant")]
	public static class SingleEntityReceptacle_ClearOccupant_Patch
	{
		public static void Postfix(SingleEntityReceptacle __instance)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHostInSession || ReceptacleOccupantPacket.IsApplying)
				return;
			if (IncubatorPatches_State.StoreBabyDepth > 0)
				return;
			if (!ReceptacleOccupantPacket.IsSupportedReceptacle(__instance))
				return;

			ReceptacleOccupantPacket.BroadcastClear(__instance);
		}
	}

	/// <summary>
	/// Client: SingleEntityReceptacle.UpdateStatusItem checks fetchChore != null (always null on client).
	/// Mirror AwaitingDelivery / NoneAvailable using requestedEntityTag when unoccupied.
	/// </summary>
	[HarmonyPatch(typeof(SingleEntityReceptacle), "UpdateStatusItem", new[] { typeof(KSelectable) })]
	public static class SingleEntityReceptacle_UpdateStatusItem_ClientPatch
	{
		public static void Postfix(SingleEntityReceptacle __instance, KSelectable selectable)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient)
				return;
			if (__instance == null || selectable == null)
				return;
			if (__instance.Occupant != null || __instance.GetActiveRequest != null)
				return;
			if (!__instance.requestedEntityTag.IsValid || __instance.requestedEntityTag == GameTags.Empty)
				return;

			bool hasAvailable = false;
			var myWorld = __instance.GetMyWorld();
			if (myWorld != null && myWorld.worldInventory != null)
			{
				if (myWorld.worldInventory.GetTotalAmount(__instance.requestedEntityTag, includeRelatedWorlds: true) > 0f)
				{
					var filter = __instance.requestedEntityAdditionalFilterTag;
					if (!filter.IsValid || filter == GameTags.Empty
						|| myWorld.worldInventory.GetTotalAmount(filter, includeRelatedWorlds: true) > 0f)
					{
						hasAvailable = true;
					}
				}
			}

			var status = hasAvailable
				? ReceptacleSideScreenSync.StatusItemAwaitingDeliveryField?.GetValue(__instance) as StatusItem
				: ReceptacleSideScreenSync.StatusItemNoneAvailableField?.GetValue(__instance) as StatusItem;
			if (status != null)
				selectable.SetStatusItem(Db.Get().StatusItemCategories.EntityReceptacle, status);
		}
	}

	[HarmonyPatch(typeof(ReceptacleSideScreen), nameof(ReceptacleSideScreen.SetTarget))]
	public static class ReceptacleSideScreen_SetTarget_TrackPatch
	{
		public static void Postfix(ReceptacleSideScreen __instance)
		{
			ReceptacleSideScreenSync.Track(__instance);
		}
	}

	[HarmonyPatch(typeof(ReceptacleSideScreen), nameof(ReceptacleSideScreen.ClearTarget))]
	public static class ReceptacleSideScreen_ClearTarget_Patch
	{
		public static void Prefix(ReceptacleSideScreen __instance, out (SingleEntityReceptacle Rec, Tag PreviewTag) __state)
		{
			__state = default;
			ReceptacleSideScreenSync.Untrack(__instance);
			if (!MultiplayerSession.InActiveSession || !MultiplayerSession.IsClient || __instance == null)
				return;
			var rec = ReceptacleSideScreenSync.TargetReceptacleField?.GetValue(__instance) as SingleEntityReceptacle;
			if (rec != null && rec.Occupant == null && rec.GetActiveRequest == null
				&& rec.requestedEntityTag.IsValid && rec.requestedEntityTag != GameTags.Empty)
			{
				__state = (rec, rec.requestedEntityTag);
			}
		}

		public static void Postfix((SingleEntityReceptacle Rec, Tag PreviewTag) __state)
		{
			// Restore client preview hologram that vanilla ClearTarget cleared because fetchChore == null.
			if (__state.Rec != null && !__state.Rec.IsNullOrDestroyed() && __state.PreviewTag.IsValid)
				__state.Rec.SetPreview(__state.PreviewTag, solid: true);
		}
	}

	/// <summary>
	/// Prevents delegate accumulation on recycled ReceptacleToggle buttons: vanilla RecycleToggle never
	/// clears toggle.onClick, so each Initialize() stacks duplicate ToggleClicked delegates.
	/// </summary>
	[HarmonyPatch(typeof(ReceptacleSideScreen), "RecycleToggle")]
	public static class ReceptacleSideScreen_RecycleToggle_Patch
	{
		public static void Prefix(GameObject toggle)
		{
			if (toggle == null)
				return;
			var rt = toggle.GetComponent<ReceptacleToggle>();
			if (rt != null && rt.toggle != null)
				rt.toggle.onClick = null;
		}
	}

	/// <summary>
	/// Fixes egg-picker flickering on IncubatorSideScreen (and any ReceptacleSideScreen where
	/// RequiresAvailableAmountToDeposit() is false): vanilla UpdateAvailableAmounts sets 0-amount
	/// toggles to Disabled (state 2/3) every 1000ms while RefreshToggleStates flips them back to
	/// Inactive/Active (state 0/1). Re-running RefreshToggleStates immediately keeps visual state stable.
	/// </summary>
	[HarmonyPatch(typeof(ReceptacleSideScreen), "UpdateAvailableAmounts")]
	public static class ReceptacleSideScreen_UpdateAvailableAmounts_AntiFlickerPatch
	{
		public static void Postfix(ReceptacleSideScreen __instance)
		{
			if (__instance == null)
				return;
			var requiresObj = ReceptacleSideScreenSync.RequiresAvailableAmountMethod?.Invoke(__instance, null);
			if (requiresObj is bool requires && !requires)
				ReceptacleSideScreenSync.RefreshToggleStatesMethod?.Invoke(__instance, null);
		}
	}

	/// <summary>
	/// Client: shows the "Awaiting Delivery + Cancel" view in ReceptacleSideScreen / IncubatorSideScreen /
	/// PlanterSideScreen when requestedEntityTag is set even though local fetchChore is null.
	/// </summary>
	[HarmonyPatch(typeof(ReceptacleSideScreen), "UpdateState")]
	public static class ReceptacleSideScreen_UpdateState_ClientOrderPatch
	{
		public static void Postfix(ReceptacleSideScreen __instance)
		{
			using var _ = Profiler.Scope();

			if (__instance == null)
				return;
			var targetReceptacle = ReceptacleSideScreenSync.TargetReceptacleField?.GetValue(__instance) as SingleEntityReceptacle;
			if (targetReceptacle == null)
				return;

			bool occupied = ReceptacleSideScreenSync.CheckReceptacleOccupiedMethod?.Invoke(__instance, null) is bool occ && occ;
			bool hasLocalChore = targetReceptacle.GetActiveRequest != null;
			bool hasRequested = targetReceptacle.requestedEntityTag.IsValid && targetReceptacle.requestedEntityTag != GameTags.Empty;

			if (!ReceptacleSyncRules.ShouldShowClientAwaitingDelivery(
				MultiplayerSession.InActiveSession && MultiplayerSession.IsClient,
				occupied,
				hasLocalChore,
				hasRequested))
			{
				return;
			}

			var btn = ReceptacleSideScreenSync.RequestSelectedEntityBtnField?.GetValue(__instance) as KButton;
			if (btn == null)
				return;

			btn.ClearOnClick();
			btn.onClick += delegate
			{
				targetReceptacle.CancelActiveRequest();
				ReceptacleSideScreenSync.ClearSelectionMethod?.Invoke(__instance, null);
				ReceptacleSideScreenSync.UpdateAvailableAmountsMethod?.Invoke(__instance, new object[] { null });
				ReceptacleSideScreenSync.UpdateStateMethod?.Invoke(__instance, new object[] { null });
			};

			string cancelKey = ReceptacleSideScreenSync.RequestStringCancelDepositField?.GetValue(__instance) as string;
			var btnLabel = btn.GetComponentInChildren<LocText>();
			if (btnLabel != null && !string.IsNullOrEmpty(cancelKey))
				btnLabel.text = Strings.Get(cancelKey).ToString();
			btn.isInteractable = true;

			ReceptacleSideScreenSync.ToggleObjectPickerMethod?.Invoke(__instance, new object[] { false });

			Tag requestedTag = targetReceptacle.requestedEntityTag;
			var prefab = requestedTag.IsValid ? Assets.TryGetPrefab(requestedTag) : null;
			if (prefab != null)
			{
				ReceptacleSideScreenSync.ConfigureActiveEntityMethod?.Invoke(__instance, new object[] { requestedTag });
				var subtitle = ReceptacleSideScreenSync.SubtitleLabelField?.GetValue(__instance) as LocText;
				string awaitingKey = ReceptacleSideScreenSync.SubtitleStringAwaitingDeliveryField?.GetValue(__instance) as string;
				if (subtitle != null && !string.IsNullOrEmpty(awaitingKey))
					subtitle.SetText(string.Format(Strings.Get(awaitingKey).ToString(), prefab.GetProperName()));
				ReceptacleSideScreenSync.SetResultDescriptionsMethod?.Invoke(__instance, new object[] { prefab });
			}
		}
	}
}
