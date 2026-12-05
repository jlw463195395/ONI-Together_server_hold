using System.Collections.Generic;
using HarmonyLib;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.DuplicantActions;
using ONI_Together.Patches.Duplicant;
using Shared.Profiling;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Protocol 20 Harmony patches wiring per-player colony defaults &amp; management table filtering:
	/// 1. Immigration default personal priorities (per owner on print/claim &amp; in JobsTableScreen).
	/// 2. ConsumablesTableScreen default forbidden consumables (per owner on print/claim &amp; in UI).
	/// 3. Game.advancedPersonalPriorities ("Enable Proximity", per-world O(1) cache in Chore.Precondition.Context.SetPriority).
	/// 4. Auto-Disinfect toggle &amp; germ threshold (per-world O(1) cache in AutoDisinfectable.RefreshChore + DisinfectThresholdDiagram UI).
	/// 5. LogicAlarm pauseOnNotify / zoomOnNotify scoped to worlds relevant to the local player.
	/// 6. TableScreen (Jobs/Consumables/Vitals) &amp; SkillsScreen row/world-divider filtering + bulk-edit scoping.
	/// </summary>
	internal static class PlayerDefaultsPatches
	{
		private static bool _updatingDisinfectUi;

		// ---- 1. Immigration default personal priorities + new-minion default consumables ----

		[HarmonyPatch(typeof(Immigration), nameof(Immigration.GetPersonalPriority))]
		internal static class Immigration_GetPersonalPriority_Patch
		{
			public static bool Prefix(ChoreGroup group, ref int __result)
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer)
					return true;
				string owner = PlayerDefaultsState.ResolveActiveOwner();
				if (string.IsNullOrEmpty(owner))
					return true;
				__result = state.GetPersonalPriority(owner, group);
				return false;
			}
		}

		[HarmonyPatch(typeof(Immigration), nameof(Immigration.SetPersonalPriority))]
		internal static class Immigration_SetPersonalPriority_Patch
		{
			public static bool Prefix(ChoreGroup group, int value)
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer)
					return true;
				string owner = PlayerDefaultsState.ResolveActiveOwner();
				if (string.IsNullOrEmpty(owner))
					return true;
				state.SetPersonalPriority(owner, group, value);
				return false;
			}
		}

		[HarmonyPatch(typeof(Immigration), nameof(Immigration.ResetPersonalPriorities))]
		internal static class Immigration_ResetPersonalPriorities_Patch
		{
			public static bool Prefix()
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer)
					return true;
				string owner = PlayerDefaultsState.ResolveActiveOwner();
				if (string.IsNullOrEmpty(owner))
					return true;
				state.ResetPersonalPriorities(owner);
				return false;
			}
		}

		[HarmonyPatch(typeof(Immigration), nameof(Immigration.ApplyDefaultPersonalPriorities))]
		internal static class Immigration_ApplyDefaultPersonalPriorities_Patch
		{
			public static void Prefix(GameObject minion, out string __state)
			{
				__state = null;
				if (!PlayerDefaultsState.Active || minion == null)
					return;
				string owner = PerPlayerOwnership.OwnerOf(minion);
				if (string.IsNullOrEmpty(owner))
					owner = PerPlayerOwnership.StartWorldOwner();
				if (!string.IsNullOrEmpty(owner))
				{
					__state = owner;
					PlayerDefaultsState.BeginApplyForOwner(owner);
				}
			}

			public static void Postfix(GameObject minion, string __state)
			{
				if (string.IsNullOrEmpty(__state) || minion == null)
					return;
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer)
					return;

				// MinionStartingStats.Deliver positioned the minion before calling ApplyDefaultPersonalPriorities,
				// whereas ConsumableConsumer.OnPrefabInit ran at (0,0,0) and copied the host's global forbidden list.
				// Replace forbiddenTagSet here with THIS world owner's per-player forbidden consumables.
				if (minion.TryGetComponent<ConsumableConsumer>(out var consumer) && consumer != null)
				{
					consumer.forbiddenTagSet.Clear();
					if (state.Model.TryGet(__state, out var entry) && entry.ForbiddenConsumables.Count > 0)
					{
						foreach (string tagName in entry.ForbiddenConsumables)
						{
							if (!string.IsNullOrEmpty(tagName))
								consumer.forbiddenTagSet.Add(tagName.ToTag());
						}

						if (MultiplayerSession.IsHostInSession && minion.TryGetComponent<NetworkIdentity>(out var identity) && identity != null)
						{
							var forbiddenCopy = new List<string>(entry.ForbiddenConsumables);
							if (identity.NetId != 0)
							{
								for (int i = 0; i < forbiddenCopy.Count; i++)
									PacketSender.SendToAllClients(new ConsumablePermissionPacket(TableRow.RowType.Minion, forbiddenCopy[i], TableScreen.ResultValues.False, identity.NetId));
							}
							else
							{
								SendWhenRegistered.Schedule(identity, "consumable_defaults", () =>
								{
									for (int i = 0; i < forbiddenCopy.Count; i++)
										PacketSender.SendToAllClients(new ConsumablePermissionPacket(TableRow.RowType.Minion, forbiddenCopy[i], TableScreen.ResultValues.False, identity.NetId));
								});
							}
						}
					}
				}
			}

			public static void Finalizer() => PlayerDefaultsState.EndApplyForOwner();
		}

		// ---- 2. ConsumablesTableScreen Default row per-player isolation ----

		[HarmonyPatch(typeof(ConsumablesTableScreen), "get_value_consumable_info")]
		internal static class ConsumablesTableScreen_GetValue_Patch
		{
			public static bool Prefix(ConsumablesTableScreen __instance, GameObject widget_go, ref TableScreen.ResultValues __result)
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer || __instance == null || widget_go == null)
					return true;
				TableRow row = __instance.GetWidgetRow(widget_go);
				if (row == null || row.rowType != TableRow.RowType.Default)
					return true;
				var col = __instance.GetWidgetColumn(widget_go) as ConsumableInfoTableColumn;
				if (col?.consumable_info == null)
					return true;
				string owner = TableOwnerUi.ViewedOwnerOrLocal();
				if (string.IsNullOrEmpty(owner))
					return true;
				__result = state.IsConsumableForbidden(owner, col.consumable_info.ConsumableId)
					? TableScreen.ResultValues.False
					: TableScreen.ResultValues.True;
				return false;
			}
		}

		[HarmonyPatch(typeof(ConsumablesTableScreen), "on_click_consumable_info")]
		internal static class ConsumablesTableScreen_OnClick_Patch
		{
			public static bool Prefix(ConsumablesTableScreen __instance, GameObject widget_go)
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer || __instance == null || widget_go == null)
					return true;
				TableRow row = __instance.GetWidgetRow(widget_go);
				if (row == null || row.rowType != TableRow.RowType.Default)
					return true;
				var col = __instance.GetWidgetColumn(widget_go) as ConsumableInfoTableColumn;
				if (col?.consumable_info == null)
					return true;
				string owner = TableOwnerUi.ViewedOwnerOrLocal();
				if (string.IsNullOrEmpty(owner))
					return true;
				bool currentlyForbidden = state.IsConsumableForbidden(owner, col.consumable_info.ConsumableId);
				col.on_set_action(widget_go, currentlyForbidden ? TableScreen.ResultValues.True : TableScreen.ResultValues.False);
				return false;
			}
		}

		[HarmonyPatch(typeof(ConsumablesTableScreen), nameof(ConsumablesTableScreen.set_value_consumable_info))]
		internal static class ConsumablesTableScreen_SetDefaultValue_Patch
		{
			public static bool Prefix(ConsumablesTableScreen __instance, GameObject widget_go, TableScreen.ResultValues new_value)
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer || __instance == null || widget_go == null)
					return true;
				TableRow row = __instance.GetWidgetRow(widget_go);
				if (row == null || row.rowType != TableRow.RowType.Default)
					return true;
				var col = __instance.GetWidgetColumn(widget_go) as ConsumableInfoTableColumn;
				if (col?.consumable_info == null)
					return true;
				string owner = TableOwnerUi.ViewedOwnerOrLocal();
				if (string.IsNullOrEmpty(owner))
					return true;

				bool permitted = new_value == TableScreen.ResultValues.True || new_value == TableScreen.ResultValues.ConditionalGroup;
				state.SetConsumablePermitted(owner, col.consumable_info.ConsumableId, permitted);

				col.on_load_action(row.GetIdentity(), widget_go);
				foreach (var item in col.widgets_by_row)
				{
					if (item.Key.rowType == TableRow.RowType.Header)
					{
						col.on_load_action(null, item.Value);
						break;
					}
				}
				return false;
			}
		}

		// ---- 3. Enable Proximity (Game.Instance.advancedPersonalPriorities) per-player ----

		[HarmonyPatch(typeof(Chore.Precondition.Context), nameof(Chore.Precondition.Context.SetPriority))]
		internal static class ChoreContext_SetPriority_Patch
		{
			public static void Postfix(ref Chore.Precondition.Context __instance, Chore chore)
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer || chore == null)
					return;
				var go = __instance.consumerState?.gameObject;
				if (go == null)
					return;
				bool adv = state.GetAdvancedPrioritiesForWorld(go.GetMyWorldId());
				__instance.priority = adv ? chore.choreType.explicitPriority : chore.choreType.priority;
			}
		}

		[HarmonyPatch(typeof(JobsTableScreen), "OnAdvancedModeToggleClicked")]
		internal static class JobsTableScreen_OnAdvancedModeToggleClicked_Patch
		{
			public static bool Prefix(JobsTableScreen __instance)
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer)
					return true;
				string owner = TableOwnerUi.ViewedOwnerOrLocal();
				if (string.IsNullOrEmpty(owner))
					return true;
				bool next = !state.GetAdvancedPersonalPriorities(owner);
				state.SetAdvancedPersonalPriorities(owner, next);
				if (__instance?.toggleAdvancedModeButton?.fgImage != null)
					__instance.toggleAdvancedModeButton.fgImage.gameObject.SetActive(next);
				return false;
			}
		}

		[HarmonyPatch(typeof(JobsTableScreen), "OnResetSettingsClicked")]
		internal static class JobsTableScreen_OnResetSettingsClicked_Patch
		{
			public static bool Prefix(JobsTableScreen __instance)
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer)
					return true;
				string owner = TableOwnerUi.ViewedOwnerOrLocal();
				if (string.IsNullOrEmpty(owner))
					return true;

				bool adv = state.GetAdvancedPersonalPriorities(owner);
				if (adv)
				{
					state.ResetPersonalPriorities(owner);
					foreach (var minion in global::Components.LiveMinionIdentities.Items)
					{
						if (minion == null || !TableOwnerUi.IsMinionVisible(minion.gameObject))
							continue;
						Immigration.Instance?.ApplyDefaultPersonalPriorities(minion.gameObject);
					}
				}
				else
				{
					foreach (var minion in global::Components.LiveMinionIdentities.Items)
					{
						if (minion == null || !TableOwnerUi.IsMinionVisible(minion.gameObject))
							continue;
						var consumer = minion.GetComponent<ChoreConsumer>();
						if (consumer == null)
							continue;
						foreach (var group in Db.Get().ChoreGroups.resources)
						{
							if (group.userPrioritizable)
								consumer.SetPersonalPriority(group, PlayerDefaultsEntry.DefaultPriorityValue);
						}
					}
				}
				__instance?.MarkRowsDirty();
				return false;
			}
		}

		[HarmonyPatch(typeof(JobsTableScreen), "ChangeColumnPriority")]
		internal static class JobsTableScreen_ChangeColumnPriority_Patch
		{
			public static bool Prefix(JobsTableScreen __instance, object widget_go_obj, int new_priority)
			{
				if (!TableOwnerUi.IsPerPlayerActive || __instance == null)
					return true;
				GameObject widget_go = widget_go_obj as GameObject;
				if (widget_go == null)
					return false;
				var col = __instance.GetWidgetColumn(widget_go) as PrioritizationGroupTableColumn;
				if (col == null)
					return true;
				var choreGroup = col.userData as ChoreGroup;
				if (choreGroup == null)
					return true;

				foreach (TableRow row in __instance.rows)
				{
					if (row == null)
						continue;
					if ((row.rowType == TableRow.RowType.Minion || row.rowType == TableRow.RowType.StoredMinon) && !row.gameObject.activeSelf)
						continue;
					IPersonalPriorityManager mgr = __instance.GetPriorityManager(row);
					if (mgr != null)
					{
						mgr.SetPersonalPriority(choreGroup, new_priority);
						GameObject widget = row.GetWidget(col);
						__instance.UpdateWidget(widget, choreGroup, mgr);
					}
				}
				return false;
			}
		}

		// ---- 4. Auto-Disinfect per-world/per-owner ----

		[HarmonyPatch(typeof(AutoDisinfectable), nameof(AutoDisinfectable.RefreshChore))]
		internal static class AutoDisinfectable_RefreshChore_Patch
		{
			public struct SavedAutoDisinfect
			{
				public bool Swapped;
				public bool OldEnabled;
				public int OldMinGerms;
			}

			public static void Prefix(AutoDisinfectable __instance, out SavedAutoDisinfect __state)
			{
				__state = default;
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer || __instance == null || SaveGame.Instance == null)
					return;
				state.GetAutoDisinfectForWorld(__instance.gameObject.GetMyWorldId(), out bool enabled, out int minGerms);
				__state = new SavedAutoDisinfect
				{
					Swapped = true,
					OldEnabled = SaveGame.Instance.enableAutoDisinfect,
					OldMinGerms = SaveGame.Instance.minGermCountForDisinfect,
				};
				SaveGame.Instance.enableAutoDisinfect = enabled;
				SaveGame.Instance.minGermCountForDisinfect = minGerms;
			}

			public static void Finalizer(SavedAutoDisinfect __state)
			{
				if (__state.Swapped && SaveGame.Instance != null)
				{
					SaveGame.Instance.enableAutoDisinfect = __state.OldEnabled;
					SaveGame.Instance.minGermCountForDisinfect = __state.OldMinGerms;
				}
			}
		}

		private static string ActiveWorldAutoDisinfectOwner()
		{
			int worldId = ClusterManager.Instance != null ? ClusterManager.Instance.activeWorldId : -1;
			return PlayerDefaultsState.ResolvePolicyOwnerForWorld(worldId);
		}

		internal static void SyncDisinfectDiagramFromState(DisinfectThresholdDiagram diagram)
		{
			var state = PlayerDefaultsState.Instance;
			if (diagram == null || state == null || !state.IsPerPlayer || _updatingDisinfectUi)
				return;
			string owner = ActiveWorldAutoDisinfectOwner();
			if (string.IsNullOrEmpty(owner))
				return;
			state.GetAutoDisinfect(owner, out bool enabled, out int minGerms);
			_updatingDisinfectUi = true;
			try
			{
				if (SaveGame.Instance != null)
				{
					SaveGame.Instance.enableAutoDisinfect = enabled;
					SaveGame.Instance.minGermCountForDisinfect = minGerms;
				}
				if (diagram.inputField != null)
				{
					diagram.inputField.currentValue = minGerms;
					diagram.inputField.SetDisplayValue(minGerms.ToString());
				}
				if (diagram.slider != null)
					diagram.slider.value = minGerms / 1000;
				if (diagram.toggle != null)
					diagram.toggle.isOn = enabled;
				if (diagram.disabledImage != null)
					diagram.disabledImage.gameObject.SetActive(!enabled);
			}
			finally
			{
				_updatingDisinfectUi = false;
			}
		}

		[HarmonyPatch(typeof(DisinfectThresholdDiagram), "Start")]
		internal static class DisinfectThresholdDiagram_Start_Patch
		{
			public static void Postfix(DisinfectThresholdDiagram __instance) => SyncDisinfectDiagramFromState(__instance);
		}

		[HarmonyPatch(typeof(DisinfectThresholdDiagram), "OnReleaseHandle")]
		internal static class DisinfectThresholdDiagram_OnReleaseHandle_Patch
		{
			public static void Postfix(DisinfectThresholdDiagram __instance)
			{
				var state = PlayerDefaultsState.Instance;
				if (_updatingDisinfectUi || state == null || !state.IsPerPlayer || SaveGame.Instance == null)
					return;
				string owner = ActiveWorldAutoDisinfectOwner();
				if (string.IsNullOrEmpty(owner)) return;
				state.GetAutoDisinfect(owner, out bool enabled, out _);
				state.SetAutoDisinfect(owner, enabled, SaveGame.Instance.minGermCountForDisinfect);
			}
		}

		[HarmonyPatch(typeof(DisinfectThresholdDiagram), "ReceiveValueFromInput")]
		internal static class DisinfectThresholdDiagram_ReceiveValueFromInput_Patch
		{
			public static void Postfix(float new_value)
			{
				var state = PlayerDefaultsState.Instance;
				if (_updatingDisinfectUi || state == null || !state.IsPerPlayer)
					return;
				string owner = ActiveWorldAutoDisinfectOwner();
				if (string.IsNullOrEmpty(owner)) return;
				state.GetAutoDisinfect(owner, out bool enabled, out _);
				state.SetAutoDisinfect(owner, enabled, (int)new_value);
			}
		}

		[HarmonyPatch(typeof(DisinfectThresholdDiagram), "OnClickToggle")]
		internal static class DisinfectThresholdDiagram_OnClickToggle_Patch
		{
			public static void Postfix(bool new_value)
			{
				var state = PlayerDefaultsState.Instance;
				if (_updatingDisinfectUi || state == null || !state.IsPerPlayer)
					return;
				string owner = ActiveWorldAutoDisinfectOwner();
				if (string.IsNullOrEmpty(owner)) return;
				state.GetAutoDisinfect(owner, out _, out int minGerms);
				state.SetAutoDisinfect(owner, new_value, minGerms);
			}
		}

		[HarmonyPatch(typeof(ClusterManager), nameof(ClusterManager.SetActiveWorld))]
		internal static class ClusterManager_SetActiveWorld_DisinfectUi_Patch
		{
			public static void Postfix()
			{
				if (!PlayerDefaultsState.Active)
					return;
				var diagram = Object.FindFirstObjectByType<DisinfectThresholdDiagram>();
				if (diagram != null && diagram.gameObject.activeInHierarchy)
					SyncDisinfectDiagramFromState(diagram);
			}
		}

		// ---- 5. LogicAlarm (Automated Notifier) per-player pause/zoom isolation ----

		[HarmonyPatch(typeof(LogicAlarm), nameof(LogicAlarm.OnLogicValueChanged))]
		internal static class LogicAlarm_OnLogicValueChanged_Isolation_Patch
		{
			public struct SavedAlarmFlags
			{
				public bool Suppressed;
				public bool OldPause;
				public bool OldZoom;
			}

			public static void Prefix(LogicAlarm __instance, out SavedAlarmFlags __state)
			{
				__state = default;
				if (!MultiplayerSession.InActiveSession || __instance == null)
					return;
				if (!PerPlayerOwnership.IsOtherPlayersHome(__instance.gameObject.GetMyWorldId()))
					return;
				__state = new SavedAlarmFlags
				{
					Suppressed = true,
					OldPause = __instance.pauseOnNotify,
					OldZoom = __instance.zoomOnNotify,
				};
				__instance.pauseOnNotify = false;
				__instance.zoomOnNotify = false;
			}

			public static void Finalizer(LogicAlarm __instance, SavedAlarmFlags __state)
			{
				if (__state.Suppressed && __instance != null)
				{
					__instance.pauseOnNotify = __state.OldPause;
					__instance.zoomOnNotify = __state.OldZoom;
				}
			}
		}

		// ---- 6. Management TableScreen (Priorities/Consumables/Vitals) & SkillsScreen filtering ----

		[HarmonyPatch(typeof(TableScreen), "RefreshRows")]
		internal static class TableScreen_RefreshRows_Patch
		{
			public static void Postfix(TableScreen __instance)
			{
				using var _ = Profiler.Scope();
				TableOwnerUi.ApplyToTableScreen(__instance);
			}
		}

		[HarmonyPatch(typeof(TableScreen), nameof(TableScreen.SortRows))]
		internal static class TableScreen_SortRows_Patch
		{
			public static void Postfix(TableScreen __instance)
			{
				using var _ = Profiler.Scope();
				TableOwnerUi.ApplyToTableScreen(__instance);
			}
		}

		[HarmonyPatch(typeof(TableScreen), "OnShow")]
		internal static class TableScreen_OnShow_Patch
		{
			public static void Postfix(TableScreen __instance, bool show)
			{
				if (show)
					TableOwnerUi.ApplyToTableScreen(__instance);
			}
		}

		[HarmonyPatch(typeof(TableScreen), "CascadeSetColumnCheckBoxes")]
		internal static class TableScreen_CascadeSetColumnCheckBoxes_Patch
		{
			public static void Prefix(TableScreen __instance, ref List<TableRow> rows)
			{
				if (!TableOwnerUi.IsPerPlayerActive || rows == null || !TableOwnerUi.IsManagedTableScreen(__instance))
					return;
				var filtered = new List<TableRow>(rows.Count);
				for (int i = 0; i < rows.Count; i++)
				{
					var r = rows[i];
					if (r != null && r.gameObject.activeSelf)
						filtered.Add(r);
				}
				rows = filtered;
			}
		}

		[HarmonyPatch(typeof(SkillsScreen), "BuildMinions")]
		internal static class SkillsScreen_BuildMinions_Patch
		{
			public static void Postfix(SkillsScreen __instance)
			{
				using var _ = Profiler.Scope();
				TableOwnerUi.ApplyToSkillsScreen(__instance);
			}
		}

		[HarmonyPatch(typeof(SkillsScreen), "SortRows")]
		internal static class SkillsScreen_SortRows_Patch
		{
			public static void Postfix(SkillsScreen __instance)
			{
				using var _ = Profiler.Scope();
				TableOwnerUi.ApplyToSkillsScreen(__instance);
			}
		}

		[HarmonyPatch(typeof(SkillsScreen), "OnShow")]
		internal static class SkillsScreen_OnShow_Patch
		{
			public static void Postfix(SkillsScreen __instance, bool show)
			{
				if (show)
					TableOwnerUi.ApplyToSkillsScreen(__instance);
			}
		}
	}
}
