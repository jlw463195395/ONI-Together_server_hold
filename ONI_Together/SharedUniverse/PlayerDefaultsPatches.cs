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
		private static DisinfectThresholdDiagram _activeDisinfectDiagram;

		[System.ThreadStatic]
		private static int _deliverDepth;

		[System.ThreadStatic]
		private static int _cascadeDepth;

		// Main-thread context published right before ChoreProvider.CollectChores dispatches
		// MultithreadedCollectChoreContext worker threads, so worker threads never call Unity APIs.
		private static volatile ChoreConsumerState _activeCollectConsumer;
		private static volatile int _activeCollectWorldId = -1;

		static PlayerDefaultsPatches()
		{
			PlayerDefaultsState.OnChanged += () =>
			{
				if (_activeDisinfectDiagram != null && _activeDisinfectDiagram.gameObject.activeInHierarchy)
					SyncDisinfectDiagramFromState(_activeDisinfectDiagram);
			};
		}

		[HarmonyPatch(typeof(MinionStartingStats), nameof(MinionStartingStats.Deliver))]
		internal static class MinionStartingStats_Deliver_ScopePatch
		{
			public static void Prefix() => _deliverDepth++;
			public static void Finalizer()
			{
				if (_deliverDepth > 0)
					_deliverDepth--;
			}
		}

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
				if (string.IsNullOrEmpty(PlayerDefaultsState.CurrentScopedOwner) && !TableOwnerUi.CanEditOwner(owner))
					return false;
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
				if (string.IsNullOrEmpty(PlayerDefaultsState.CurrentScopedOwner) && !TableOwnerUi.CanEditOwner(owner))
					return false;
				state.ResetPersonalPriorities(owner);
				return false;
			}
		}

		[HarmonyPatch(typeof(Immigration), nameof(Immigration.ApplyDefaultPersonalPriorities))]
		internal static class Immigration_ApplyDefaultPersonalPriorities_Patch
		{
			public struct ApplyScopeState
			{
				public bool Pushed;
				public string PreviousOwner;
				public string EffectiveOwner;
			}

			public static void Prefix(GameObject minion, out ApplyScopeState __state)
			{
				__state = default;
				if (!PlayerDefaultsState.Active || minion == null)
					return;
				string existing = PlayerDefaultsState.CurrentScopedOwner;
				if (!string.IsNullOrEmpty(existing))
				{
					__state.EffectiveOwner = existing;
					return;
				}
				string owner = PerPlayerOwnership.OwnerOf(minion);
				if (string.IsNullOrEmpty(owner))
					owner = PerPlayerOwnership.StartWorldOwner();
				if (!string.IsNullOrEmpty(owner))
				{
					__state.Pushed = true;
					__state.PreviousOwner = PlayerDefaultsState.BeginApplyForOwner(owner);
					__state.EffectiveOwner = owner;
				}
			}

			public static void Postfix(GameObject minion, ApplyScopeState __state)
			{
				// Only initialize new-minion default consumables during MinionStartingStats.Deliver;
				// JobsTableScreen Reset also calls ApplyDefaultPersonalPriorities and must NOT wipe food permissions!
				if (_deliverDepth <= 0 || minion == null)
					return;
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer)
					return;

				// MinionStartingStats.Deliver positioned the minion before calling ApplyDefaultPersonalPriorities,
				// whereas ConsumableConsumer.OnPrefabInit ran at (0,0,0) and copied the host's global forbidden list.
				// Both host and client clear the inherited global list first; only host fills the world owner's
				// forbidden consumables and replicates them so clients never inherit the host's list on a newly claimed world.
				if (minion.TryGetComponent<ConsumableConsumer>(out var consumer) && consumer != null)
				{
					consumer.forbiddenTagSet.Clear();
					if (!state.IsAuthority || string.IsNullOrEmpty(__state.EffectiveOwner))
						return;
					if (state.Model.TryGet(__state.EffectiveOwner, out var entry) && entry.ForbiddenConsumables.Count > 0)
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

			public static void Finalizer(ApplyScopeState __state)
			{
				if (__state.Pushed)
					PlayerDefaultsState.EndApplyForOwner(__state.PreviousOwner);
			}
		}

		// POI / auto-pilot spawners call Immigration.ApplyDefaultPersonalPriorities BEFORE positioning
		// the newly spawned minion away from (0,0,0); scope the spawner's own world owner and mark
		// _deliverDepth around them so newly created minions also inherit per-player forbidden consumables.
		[HarmonyPatch(typeof(CryoTank), nameof(CryoTank.DropContents))]
		internal static class CryoTank_DropContents_OwnerScope_Patch
		{
			public static void Prefix(CryoTank __instance, out (bool PushedOwner, string Prev, bool PushedDeliver) __state)
			{
				__state = default;
				_deliverDepth++;
				__state.PushedDeliver = true;
				if (!PlayerDefaultsState.Active || __instance == null)
					return;
				string owner = PerPlayerOwnership.OwnerOf(__instance.gameObject);
				if (!string.IsNullOrEmpty(owner))
				{
					__state.PushedOwner = true;
					__state.Prev = PlayerDefaultsState.BeginApplyForOwner(owner);
				}
			}

			public static void Finalizer((bool PushedOwner, string Prev, bool PushedDeliver) __state)
			{
				if (__state.PushedOwner)
					PlayerDefaultsState.EndApplyForOwner(__state.Prev);
				if (__state.PushedDeliver && _deliverDepth > 0)
					_deliverDepth--;
			}
		}

		[HarmonyPatch(typeof(AutoRocketUtility), nameof(AutoRocketUtility.AddPilot))]
		internal static class AutoRocketUtility_AddPilot_OwnerScope_Patch
		{
			public static void Prefix(RocketControlStation station, out (bool PushedOwner, string Prev, bool PushedDeliver) __state)
			{
				__state = default;
				_deliverDepth++;
				__state.PushedDeliver = true;
				if (!PlayerDefaultsState.Active || station == null)
					return;
				string owner = PerPlayerOwnership.OwnerOf(station.gameObject);
				if (!string.IsNullOrEmpty(owner))
				{
					__state.PushedOwner = true;
					__state.Prev = PlayerDefaultsState.BeginApplyForOwner(owner);
				}
			}

			public static void Finalizer((bool PushedOwner, string Prev, bool PushedDeliver) __state)
			{
				if (__state.PushedOwner)
					PlayerDefaultsState.EndApplyForOwner(__state.Prev);
				if (__state.PushedDeliver && _deliverDepth > 0)
					_deliverDepth--;
			}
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
				if (row == null)
					return true;
				var col = __instance.GetWidgetColumn(widget_go) as ConsumableInfoTableColumn;
				if (col?.consumable_info == null)
					return true;

				if (row.rowType == TableRow.RowType.Default)
				{
					string owner = TableOwnerUi.ViewedOwnerOrLocal();
					if (string.IsNullOrEmpty(owner))
						return true;
					__result = state.IsConsumableForbidden(owner, col.consumable_info.ConsumableId)
						? TableScreen.ResultValues.False
						: TableScreen.ResultValues.True;
					return false;
				}

				if (row.rowType == TableRow.RowType.Header)
				{
					bool allFalse = true;
					bool allTrue = true;
					bool anyPartial = false;
					bool anyMixed = false;
					foreach (var item in col.widgets_by_row)
					{
						var r = item.Key;
						var w = item.Value;
						if (r == null || w == null || w == widget_go)
							continue;
						if ((r.rowType == TableRow.RowType.Minion || r.rowType == TableRow.RowType.StoredMinon) && !r.gameObject.activeSelf)
							continue;
						switch (col.get_value_action(r.GetIdentity(), w))
						{
							case TableScreen.ResultValues.False:
								allTrue = false;
								if (!allFalse) anyMixed = true;
								break;
							case TableScreen.ResultValues.Partial:
								anyPartial = true;
								anyMixed = true;
								break;
							case TableScreen.ResultValues.True:
								allFalse = false;
								if (!allTrue) anyMixed = true;
								break;
							case TableScreen.ResultValues.ConditionalGroup:
								allFalse = false;
								allTrue = false;
								anyMixed = true;
								break;
						}
						if (anyMixed)
							break;
					}
					if (anyMixed || anyPartial)
						__result = TableScreen.ResultValues.Partial;
					else if (allTrue)
						__result = TableScreen.ResultValues.True;
					else
						__result = TableScreen.ResultValues.False;
					return false;
				}

				return true;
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
				if (!TableOwnerUi.CanEditOwner(owner))
					return false;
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
				if (row == null)
					return true;
				if (row.rowType != TableRow.RowType.Default)
				{
					// Mid-coroutine view switch guard: never cascade-edit another player's home duplicants.
					if ((row.rowType == TableRow.RowType.Minion || row.rowType == TableRow.RowType.StoredMinon)
						&& _cascadeDepth > 0 && !TableOwnerUi.CanEditMinion(row.GetIdentity()))
						return false;
					return true;
				}
				var col = __instance.GetWidgetColumn(widget_go) as ConsumableInfoTableColumn;
				if (col?.consumable_info == null)
					return true;
				string owner = TableOwnerUi.ViewedOwnerOrLocal();
				if (string.IsNullOrEmpty(owner))
					return true;
				if (!TableOwnerUi.CanEditOwner(owner))
					return false;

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

		[HarmonyPatch(typeof(ChoreProvider), nameof(ChoreProvider.CollectChores))]
		internal static class ChoreProvider_CollectChores_SnapshotPatch
		{
			public static void Prefix(ChoreConsumerState consumer_state, out (ChoreConsumerState PrevConsumer, int PrevWorld) __state)
			{
				__state = (_activeCollectConsumer, _activeCollectWorldId);
				PlayerDefaultsState.Instance?.EnsureSnapshotReadyOnMainThread();
				_activeCollectConsumer = consumer_state;
				_activeCollectWorldId = consumer_state?.gameObject != null ? consumer_state.gameObject.GetMyWorldId() : -1;
			}

			public static void Finalizer((ChoreConsumerState PrevConsumer, int PrevWorld) __state)
			{
				_activeCollectConsumer = __state.PrevConsumer;
				_activeCollectWorldId = __state.PrevWorld;
			}
		}

		// GlobalChoreProvider.CollectChores calls base.CollectChores first (whose Finalizer would clear
		// _activeCollectWorldId) and then runs GlobalJobManager.Run for all FetchChores. Wrapping the
		// derived override keeps the volatile consumer/world context live across all FetchChore workers.
		[HarmonyPatch(typeof(GlobalChoreProvider), nameof(GlobalChoreProvider.CollectChores))]
		internal static class GlobalChoreProvider_CollectChores_SnapshotPatch
		{
			public static void Prefix(ChoreConsumerState consumer_state, out (ChoreConsumerState PrevConsumer, int PrevWorld) __state)
			{
				__state = (_activeCollectConsumer, _activeCollectWorldId);
				PlayerDefaultsState.Instance?.EnsureSnapshotReadyOnMainThread();
				_activeCollectConsumer = consumer_state;
				_activeCollectWorldId = consumer_state?.gameObject != null ? consumer_state.gameObject.GetMyWorldId() : -1;
			}

			public static void Finalizer((ChoreConsumerState PrevConsumer, int PrevWorld) __state)
			{
				_activeCollectConsumer = __state.PrevConsumer;
				_activeCollectWorldId = __state.PrevWorld;
			}
		}

		[HarmonyPatch(typeof(Chore.Precondition.Context), nameof(Chore.Precondition.Context.SetPriority))]
		internal static class ChoreContext_SetPriority_Patch
		{
			public static void Postfix(ref Chore.Precondition.Context __instance, Chore chore)
			{
				if (chore == null)
					return;
				// Lock-free read of immutable snapshot published on the main thread; safe on GlobalJobManager/FastJobs workers.
				var snap = PlayerDefaultsState.GetThreadSafeAdvancedSnapshot();
				if (!snap.IsPerPlayer)
					return;
				bool adv;
				if (snap.IsUniform)
				{
					adv = snap.UniformValue;
				}
				else
				{
					var perWorld = snap.PerWorld;
					if (perWorld == null)
						return;
					int worldId = -1;
					var consumerState = __instance.consumerState;
					if (consumerState != null && ReferenceEquals(consumerState, _activeCollectConsumer))
					{
						worldId = _activeCollectWorldId;
					}
					else if (consumerState != null)
					{
						var state = PlayerDefaultsState.Instance;
						if (state != null && state.IsMainThread && consumerState.gameObject != null)
							worldId = consumerState.gameObject.GetMyWorldId();
					}
					if (worldId < 0 || worldId >= perWorld.Length)
						return;
					adv = perWorld[worldId];
				}
				__instance.priority = adv ? chore.choreType.explicitPriority : chore.choreType.priority;
			}
		}

		[HarmonyPatch(typeof(ClearableManager), nameof(ClearableManager.CollectChores))]
		internal static class ClearableManager_CollectChores_Patch
		{
			public struct SavedAdv
			{
				public bool Swapped;
				public bool OldAdv;
			}

			public static void Prefix(ChoreConsumerState consumer_state, out SavedAdv __state)
			{
				__state = default;
				var state = PlayerDefaultsState.Instance;
				var game = Game.Instance;
				if (state == null || !state.IsPerPlayer || game == null || consumer_state?.gameObject == null)
					return;
				bool adv;
				if (!state.TryGetUniformAdvanced(out adv))
					adv = state.GetAdvancedPrioritiesForWorld(consumer_state.gameObject.GetMyWorldId());
				if (adv == game.advancedPersonalPriorities)
					return;
				__state = new SavedAdv { Swapped = true, OldAdv = game.advancedPersonalPriorities };
				game.advancedPersonalPriorities = adv;
			}

			public static void Finalizer(SavedAdv __state)
			{
				if (__state.Swapped && Game.Instance != null)
					Game.Instance.advancedPersonalPriorities = __state.OldAdv;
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
				if (!TableOwnerUi.CanEditOwner(owner))
					return false;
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
				if (!TableOwnerUi.CanEditOwner(owner))
					return false;

				bool adv = state.GetAdvancedPersonalPriorities(owner);
				if (adv)
				{
					state.ResetPersonalPriorities(owner);
					string prevScope = PlayerDefaultsState.BeginApplyForOwner(owner);
					try
					{
						foreach (var minion in global::Components.LiveMinionIdentities.Items)
						{
							if (minion == null || !TableOwnerUi.CanEditMinion(minion.gameObject))
								continue;
							Immigration.Instance?.ApplyDefaultPersonalPriorities(minion.gameObject);
						}
					}
					finally
					{
						PlayerDefaultsState.EndApplyForOwner(prevScope);
					}
				}
				else
				{
					foreach (var minion in global::Components.LiveMinionIdentities.Items)
					{
						if (minion == null || !TableOwnerUi.CanEditMinion(minion.gameObject))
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

				string viewedOwner = TableOwnerUi.ViewedOwnerOrLocal();
				bool canEditDefault = TableOwnerUi.CanEditOwner(viewedOwner);

				foreach (TableRow row in __instance.rows)
				{
					if (row == null)
						continue;
					if (row.rowType == TableRow.RowType.Default)
					{
						if (!canEditDefault)
							continue;
					}
					else if (row.rowType == TableRow.RowType.Minion || row.rowType == TableRow.RowType.StoredMinon)
					{
						if (!row.gameObject.activeSelf || !TableOwnerUi.CanEditMinion(row.GetIdentity()))
							continue;
					}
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
				if (state == null || !state.IsPerPlayer || __instance == null)
					return;
				var sg = SaveGame.Instance;
				if (sg == null)
					return;
				bool enabled;
				int minGerms;
				if (!state.TryGetUniformAutoDisinfect(out enabled, out minGerms))
					state.GetAutoDisinfectForWorld(__instance.gameObject.GetMyWorldId(), out enabled, out minGerms);
				if (enabled == sg.enableAutoDisinfect && minGerms == sg.minGermCountForDisinfect)
					return;
				__state = new SavedAutoDisinfect
				{
					Swapped = true,
					OldEnabled = sg.enableAutoDisinfect,
					OldMinGerms = sg.minGermCountForDisinfect,
				};
				sg.enableAutoDisinfect = enabled;
				sg.minGermCountForDisinfect = minGerms;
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
			public static void Postfix(DisinfectThresholdDiagram __instance)
			{
				_activeDisinfectDiagram = __instance;
				if (__instance?.toolTip != null)
				{
					var originalTooltip = __instance.toolTip.OnToolTip;
					__instance.toolTip.OnToolTip = () =>
					{
						var state = PlayerDefaultsState.Instance;
						if (state == null || !state.IsPerPlayer)
							return originalTooltip != null ? originalTooltip() : string.Empty;
						string owner = ActiveWorldAutoDisinfectOwner();
						if (string.IsNullOrEmpty(owner))
							return originalTooltip != null ? originalTooltip() : string.Empty;
						state.GetAutoDisinfect(owner, out bool enabled, out int minGerms);
						__instance.toolTip.ClearMultiStringTooltip();
						if (enabled)
						{
							__instance.toolTip.AddMultiStringTooltip(
								global::STRINGS.UI.OVERLAYS.DISEASE.DISINFECT_THRESHOLD_DIAGRAM.TOOLTIP.ToString()
									.Replace("{NumberOfGerms}", minGerms.ToString()),
								null);
						}
						else
						{
							__instance.toolTip.AddMultiStringTooltip(
								global::STRINGS.UI.OVERLAYS.DISEASE.DISINFECT_THRESHOLD_DIAGRAM.TOOLTIP_DISABLED.ToString(),
								null);
						}
						return string.Empty;
					};
				}
				SyncDisinfectDiagramFromState(__instance);
			}
		}

		[HarmonyPatch(typeof(DisinfectThresholdDiagram), "ReceiveValueFromSlider")]
		internal static class DisinfectThresholdDiagram_ReceiveValueFromSlider_Patch
		{
			public static bool Prefix(DisinfectThresholdDiagram __instance, float new_value)
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer)
					return true;
				if (_updatingDisinfectUi)
					return false;
				string owner = ActiveWorldAutoDisinfectOwner();
				if (string.IsNullOrEmpty(owner))
					return true;
				if (!TableOwnerUi.CanEditOwner(owner))
				{
					SyncDisinfectDiagramFromState(__instance);
					return false;
				}
				int previewGerms = Mathf.RoundToInt(new_value) * 1000;
				__instance?.inputField?.SetDisplayValue(previewGerms.ToString());
				return false;
			}
		}

		[HarmonyPatch(typeof(DisinfectThresholdDiagram), "OnReleaseHandle")]
		internal static class DisinfectThresholdDiagram_OnReleaseHandle_Patch
		{
			public static bool Prefix(DisinfectThresholdDiagram __instance)
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer || __instance?.slider == null)
					return true;
				if (_updatingDisinfectUi)
					return false;
				string owner = ActiveWorldAutoDisinfectOwner();
				if (string.IsNullOrEmpty(owner))
					return true;
				if (!TableOwnerUi.CanEditOwner(owner))
				{
					SyncDisinfectDiagramFromState(__instance);
					return false;
				}
				int newGerms = Mathf.RoundToInt(__instance.slider.value) * 1000;
				__instance.inputField?.SetDisplayValue(newGerms.ToString());
				state.GetAutoDisinfect(owner, out bool enabled, out _);
				state.SetAutoDisinfect(owner, enabled, newGerms);
				return false;
			}
		}

		[HarmonyPatch(typeof(DisinfectThresholdDiagram), "ReceiveValueFromInput")]
		internal static class DisinfectThresholdDiagram_ReceiveValueFromInput_Patch
		{
			public static bool Prefix(DisinfectThresholdDiagram __instance, float new_value)
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer)
					return true;
				if (_updatingDisinfectUi)
					return false;
				string owner = ActiveWorldAutoDisinfectOwner();
				if (string.IsNullOrEmpty(owner))
					return true;
				if (!TableOwnerUi.CanEditOwner(owner))
				{
					SyncDisinfectDiagramFromState(__instance);
					return false;
				}
				_updatingDisinfectUi = true;
				try
				{
					if (__instance?.slider != null)
						__instance.slider.value = new_value / 1000f;
				}
				finally
				{
					_updatingDisinfectUi = false;
				}
				state.GetAutoDisinfect(owner, out bool enabled, out _);
				state.SetAutoDisinfect(owner, enabled, (int)new_value);
				return false;
			}
		}

		[HarmonyPatch(typeof(DisinfectThresholdDiagram), "OnClickToggle")]
		internal static class DisinfectThresholdDiagram_OnClickToggle_Patch
		{
			public static bool Prefix(DisinfectThresholdDiagram __instance, bool new_value)
			{
				var state = PlayerDefaultsState.Instance;
				if (state == null || !state.IsPerPlayer)
					return true;
				if (_updatingDisinfectUi)
					return false;
				string owner = ActiveWorldAutoDisinfectOwner();
				if (string.IsNullOrEmpty(owner))
					return true;
				if (!TableOwnerUi.CanEditOwner(owner))
				{
					SyncDisinfectDiagramFromState(__instance);
					return false;
				}
				if (__instance?.disabledImage != null)
					__instance.disabledImage.gameObject.SetActive(!new_value);
				state.GetAutoDisinfect(owner, out _, out int minGerms);
				state.SetAutoDisinfect(owner, new_value, minGerms);
				return false;
			}
		}

		[HarmonyPatch(typeof(ClusterManager), nameof(ClusterManager.SetActiveWorld))]
		internal static class ClusterManager_SetActiveWorld_DisinfectUi_Patch
		{
			public static void Postfix()
			{
				if (!PlayerDefaultsState.Active)
					return;
				if (_activeDisinfectDiagram != null && _activeDisinfectDiagram.gameObject.activeInHierarchy)
					SyncDisinfectDiagramFromState(_activeDisinfectDiagram);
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

				bool isDedicatedHost = SharedUniverseSettings.IsDedicatedServer && MultiplayerSession.IsHost;
				bool isOtherHome = PerPlayerOwnership.IsOtherPlayersHome(__instance.gameObject.GetMyWorldId());

				// In multiplayer sessions (including Dedicated Server), never allow a LogicAlarm to pause the
				// entire shared simulation for everyone; also suppress camera zoom for other players' homes / headless host.
				bool suppressPause = __instance.pauseOnNotify;
				bool suppressZoom = __instance.zoomOnNotify && (isOtherHome || isDedicatedHost);
				if (!suppressPause && !suppressZoom)
					return;

				__state = new SavedAlarmFlags
				{
					Suppressed = true,
					OldPause = __instance.pauseOnNotify,
					OldZoom = __instance.zoomOnNotify,
				};
				if (suppressPause)
					__instance.pauseOnNotify = false;
				if (suppressZoom)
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
					if (r == null || !r.gameObject.activeSelf)
						continue;
					if (r.rowType == TableRow.RowType.Default)
					{
						if (!TableOwnerUi.CanEditOwner(TableOwnerUi.ViewedOwnerOrLocal()))
							continue;
					}
					else if ((r.rowType == TableRow.RowType.Minion || r.rowType == TableRow.RowType.StoredMinon)
						&& !TableOwnerUi.CanEditMinion(r.GetIdentity()))
					{
						continue;
					}
					filtered.Add(r);
				}
				rows = filtered;
			}

			public static void Postfix(ref System.Collections.IEnumerator __result)
			{
				if (__result == null || !TableOwnerUi.IsPerPlayerActive)
					return;
				var inner = __result;
				__result = WrapCascade(inner);
			}

			private static System.Collections.IEnumerator WrapCascade(System.Collections.IEnumerator inner)
			{
				while (true)
				{
					bool hasNext;
					_cascadeDepth++;
					try
					{
						hasNext = inner.MoveNext();
					}
					finally
					{
						if (_cascadeDepth > 0)
							_cascadeDepth--;
					}
					if (!hasNext)
						yield break;
					yield return inner.Current;
				}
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
