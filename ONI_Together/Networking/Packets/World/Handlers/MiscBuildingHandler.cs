using UnityEngine;
using HarmonyLib;
using ONI_Together.DebugTools;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	/// <summary>
	/// Handles miscellaneous buildings that don't fit into other categories.
	/// Includes: LogicSwitch, LogicCounter, LimitValve, ManualGenerator, BottleEmptier,
	/// Checkbox controls, and other one-off handlers.
	/// </summary>
	public class MiscBuildingHandler : IBuildingConfigHandler
	{
		private static readonly int[] _hashes = new int[]
		{
			// LogicSwitch
			Shared.Helpers.DeterministicHash.Hash32("LogicSwitchState"),
			Shared.Helpers.DeterministicHash.Hash32("LogicState"), // Alias for backwards compatibility
			// LogicCounter
			Shared.Helpers.DeterministicHash.Hash32("CounterMaxCount"),
			Shared.Helpers.DeterministicHash.Hash32("CounterAdvancedMode"),
			Shared.Helpers.DeterministicHash.Hash32("CounterResetAtMax"),
			Shared.Helpers.DeterministicHash.Hash32("CounterReset"),
			// CritterSensor
			Shared.Helpers.DeterministicHash.Hash32("CritterSensorCountCritters"),
			Shared.Helpers.DeterministicHash.Hash32("CritterSensorCountEggs"),
			Shared.Helpers.DeterministicHash.Hash32("CritterCountCritters"),
			Shared.Helpers.DeterministicHash.Hash32("CritterCountEggs"),
			// LimitValve (both old and new hash names)
			Shared.Helpers.DeterministicHash.Hash32("LimitValveLimit"),
			Shared.Helpers.DeterministicHash.Hash32("LimitValve"),
			// ManualGenerator
			Shared.Helpers.DeterministicHash.Hash32("ManualGeneratorThreshold"),
			// BottleEmptier
			Shared.Helpers.DeterministicHash.Hash32("BottleEmptierAllowManualPump"),
			// Checkbox control
			Shared.Helpers.DeterministicHash.Hash32("Checkbox"),
			// Automatable (both old and new hash names)
			Shared.Helpers.DeterministicHash.Hash32("AutomatableAutomationOnly"),
			Shared.Helpers.DeterministicHash.Hash32("AutomationOnly"),
			// DirectionControl (both names)
			Shared.Helpers.DeterministicHash.Hash32("LoopConveyorDirection"),
			Shared.Helpers.DeterministicHash.Hash32("DirectionControl"),
			// Valve rate
			Shared.Helpers.DeterministicHash.Hash32("Rate"),
			// FoodStorage
			Shared.Helpers.DeterministicHash.Hash32("FoodStorageSpicedFoodOnly"),
			// IceMachine
			Shared.Helpers.DeterministicHash.Hash32("IceMachineElement"),
			// Artable (paintings, sculptures)
			Shared.Helpers.DeterministicHash.Hash32("ArtableState"),
			Shared.Helpers.DeterministicHash.Hash32("ArtableDefault"),
			// SuitLocker
			Shared.Helpers.DeterministicHash.Hash32("SuitLockerRequestSuit"),
			Shared.Helpers.DeterministicHash.Hash32("SuitLockerNoSuit"),
			Shared.Helpers.DeterministicHash.Hash32("SuitLockerDropSuit"),
			// RemoteWorkTerminal (DLC3)
			Shared.Helpers.DeterministicHash.Hash32("RemoteWorkTerminalDock"),
			// SuitMarker (checkpoint clearance)
			Shared.Helpers.DeterministicHash.Hash32("SuitMarkerTraversal"),
			// FlatTagFilterable (meteor type selection)
			Shared.Helpers.DeterministicHash.Hash32("FlatTagFilter"),
			// Gantry extend/retract toggle
			Shared.Helpers.DeterministicHash.Hash32("GantryToggle"),
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			int hash = packet.ConfigHash;
			int logicSwitchHash = Shared.Helpers.DeterministicHash.Hash32("LogicSwitchState");
			int logicStateHash = Shared.Helpers.DeterministicHash.Hash32("LogicState");

			// LogicSwitch
			var logicSwitch = go.GetComponent<LogicSwitch>();
			//DebugConsole.Log($"[MiscBuildingHandler] Checking LogicSwitch: component={logicSwitch != null}, hash={hash}, expected={logicSwitchHash}");

			if (hash == logicSwitchHash || hash == logicStateHash)
			{
				if (logicSwitch != null)
				{
					bool targetState = packet.Value > 0.5f;
					// Switch.SetState does NOT call LogicSwitch.UpdateVisualization/UpdateLogicCircuit
					// (those are only invoked by LogicSwitch.Toggle/OnSpawn/OnCopySettings).
					// Always propagate visualization and LogicPorts signal, and clear any paused ToggleRequested.
					logicSwitch.SetState(targetState);
					if (logicSwitch.ToggleRequested)
					{
						logicSwitch.ToggleRequested = false;
						logicSwitch.GetSelectable()?.SetStatusItem(Db.Get().StatusItemCategories.Main, null);
					}
					logicSwitch.UpdateVisualization();
					logicSwitch.UpdateLogicCircuit();
					//DebugConsole.Log($"[MiscBuildingHandler] Set LogicSwitch state={targetState} on {go.name}");
					return true;
				}
				else
				{
					DebugConsole.LogWarning($"[MiscBuildingHandler] LogicSwitch component not found on {go.name}, trying IPlayerControlledToggle");
					// Try IPlayerControlledToggle interface instead
					var toggle = go.GetComponent<IPlayerControlledToggle>();
					if (toggle != null)
					{
						bool targetState = packet.Value > 0.5f;
						if (toggle.ToggledOn() != targetState)
						{
							toggle.ToggledByPlayer();
						}
						DebugConsole.Log($"[MiscBuildingHandler] Set IPlayerControlledToggle state={targetState} on {go.name}");
						return true;
					}
				}
			}

			// LogicCounter
			var counter = go.GetComponent<LogicCounter>();
			if (counter != null)
			{
				if (hash == Shared.Helpers.DeterministicHash.Hash32("CounterMaxCount"))
				{
					counter.maxCount = (int)packet.Value;
					counter.SetCounterState();
					//DebugConsole.Log($"[MiscBuildingHandler] Set counter maxCount={counter.maxCount} on {go.name}");
					return true;
				}
				if (hash == Shared.Helpers.DeterministicHash.Hash32("CounterAdvancedMode"))
				{
					counter.advancedMode = packet.Value > 0.5f;
					counter.SetCounterState();
					//DebugConsole.Log($"[MiscBuildingHandler] Set counter advancedMode={counter.advancedMode} on {go.name}");
					return true;
				}
				if (hash == Shared.Helpers.DeterministicHash.Hash32("CounterResetAtMax"))
				{
					counter.resetCountAtMax = packet.Value > 0.5f;
					counter.SetCounterState();
					//DebugConsole.Log($"[MiscBuildingHandler] Set counter resetCountAtMax={counter.resetCountAtMax} on {go.name}");
					return true;
				}
				if (hash == Shared.Helpers.DeterministicHash.Hash32("CounterReset"))
				{
					counter.ResetCounter();
					//DebugConsole.Log($"[MiscBuildingHandler] Reset counter on {go.name}");
					return true;
				}
			}

			// CritterSensor
			var critterSensor = go.GetComponent<LogicCritterCountSensor>();
			if (critterSensor != null)
			{
				if (hash == Shared.Helpers.DeterministicHash.Hash32("CritterSensorCountCritters") || hash == Shared.Helpers.DeterministicHash.Hash32("CritterCountCritters"))
				{
					critterSensor.countCritters = packet.Value > 0.5f;
					//DebugConsole.Log($"[MiscBuildingHandler] Set countCritters={critterSensor.countCritters} on {go.name}");
					return true;
				}
				if (hash == Shared.Helpers.DeterministicHash.Hash32("CritterSensorCountEggs") || hash == Shared.Helpers.DeterministicHash.Hash32("CritterCountEggs"))
				{
					critterSensor.countEggs = packet.Value > 0.5f;
					//DebugConsole.Log($"[MiscBuildingHandler] Set countEggs={critterSensor.countEggs} on {go.name}");
					return true;
				}
			}

			// LimitValve
			var limitValve = go.GetComponent<LimitValve>();
			if (limitValve != null && (hash == Shared.Helpers.DeterministicHash.Hash32("LimitValveLimit") || hash == Shared.Helpers.DeterministicHash.Hash32("LimitValve")))
			{
				limitValve.Limit = packet.Value;
				//DebugConsole.Log($"[MiscBuildingHandler] Set LimitValve Limit={packet.Value} on {go.name}");
				return true;
			}

			// ManualGenerator
			var manualGenerator = go.GetComponent<ManualGenerator>();
			if (manualGenerator != null && hash == Shared.Helpers.DeterministicHash.Hash32("ManualGeneratorThreshold"))
			{
				Traverse.Create(manualGenerator).Field("batteryRefillPercent").SetValue(packet.Value);
				//DebugConsole.Log($"[MiscBuildingHandler] Set ManualGenerator batteryRefillPercent={packet.Value} on {go.name}");
				return true;
			}

			// BottleEmptier
			var bottleEmptier = go.GetComponent<BottleEmptier>();
			if (bottleEmptier != null && hash == Shared.Helpers.DeterministicHash.Hash32("BottleEmptierAllowManualPump"))
			{
				bool allowManualPump = packet.Value > 0.5f;
				if (bottleEmptier.allowManualPumpingStationFetching != allowManualPump)
				{
					// Use the game's own change path so the existing FetchChore is
					// cancelled and recreated with the updated forbidden source tags.
					bottleEmptier.OnChangeAllowManualPumpingStationFetching();
				}
				//DebugConsole.Log($"[MiscBuildingHandler] Set BottleEmptier allowManualPump={packet.Value > 0.5f} on {go.name}");
				return true;
			}

			// ICheckboxControl (supports StateMachine.Instance such as ClusterTelescope+Instance)
			if (hash == Shared.Helpers.DeterministicHash.Hash32("Checkbox"))
			{
				var checkbox = go.GetComponent<ICheckboxControl>() ?? go.GetSMI<ICheckboxControl>();
				if (checkbox != null)
				{
					checkbox.SetCheckboxValue(packet.Value > 0.5f);
					return true;
				}
			}

			// Automatable
			var automatable = go.GetComponent<Automatable>();
			if (automatable != null && (hash == Shared.Helpers.DeterministicHash.Hash32("AutomatableAutomationOnly") || hash == Shared.Helpers.DeterministicHash.Hash32("AutomationOnly")))
			{
				automatable.SetAutomationOnly(packet.Value > 0.5f);
				//DebugConsole.Log($"[MiscBuildingHandler] Set AutomationOnly={packet.Value > 0.5f} on {go.name}");
				return true;
			}

			// DirectionControl (Loop Conveyor, Wash Basin, etc.)
			var directionControl = go.GetComponent<DirectionControl>();
			if (directionControl != null && (hash == Shared.Helpers.DeterministicHash.Hash32("LoopConveyorDirection") || hash == Shared.Helpers.DeterministicHash.Hash32("DirectionControl")))
			{
				directionControl.SetAllowedDirection((WorkableReactable.AllowedDirection)(int)packet.Value);
				//DebugConsole.Log($"[MiscBuildingHandler] Set Direction={(WorkableReactable.AllowedDirection)(int)packet.Value} on {go.name}");
				return true;
			}

			// Valve rate
			var valve = go.GetComponent<Valve>();
			if (valve != null && hash == Shared.Helpers.DeterministicHash.Hash32("Rate"))
			{
				Traverse.Create(valve).Method("ChangeFlow", packet.Value).GetValue();
				//DebugConsole.Log($"[MiscBuildingHandler] Set Valve Rate={packet.Value} on {go.name}");
				return true;
			}

			// FoodStorage (Refrigerator / RationBox spiced food toggle)
			var foodStorage = go.GetComponent<FoodStorage>();
			if (foodStorage != null && hash == Shared.Helpers.DeterministicHash.Hash32("FoodStorageSpicedFoodOnly"))
			{
				bool target = packet.Value > 0.5f;
				if (foodStorage.FilteredStorage != null)
					foodStorage.SpicedFoodOnly = target;
				else
					Traverse.Create(foodStorage).Field("onlyStoreSpicedFood").SetValue(target);
				//DebugConsole.Log($"[MiscBuildingHandler] Set SpicedFoodOnly={target} on {go.name}");
				return true;
			}

			// IceMachine element selection
			var iceMachine = go.GetComponent<IceMachine>();
			if (iceMachine != null && hash == Shared.Helpers.DeterministicHash.Hash32("IceMachineElement"))
			{
				if (packet.ConfigType == BuildingConfigType.String && !string.IsNullOrEmpty(packet.StringValue))
				{
					Tag tag = new Tag(packet.StringValue);
					iceMachine.OnOptionSelected(new FewOptionSideScreen.IFewOptionSideScreen.Option(tag, null, null));
					//DebugConsole.Log($"[MiscBuildingHandler] Set IceMachine element={tag} on {go.name}");
					return true;
				}
			}

			// Artable (paintings, sculptures) - select specific art style
			var artable = go.GetComponent<Artable>();
			if (artable != null)
			{
				if (hash == Shared.Helpers.DeterministicHash.Hash32("ArtableState"))
				{
					if (!string.IsNullOrEmpty(packet.StringValue))
					{
						artable.SetUserChosenTargetState(packet.StringValue);
						//DebugConsole.Log($"[MiscBuildingHandler] Set Artable state={packet.StringValue} on {go.name}");
						return true;
					}
				}
				if (hash == Shared.Helpers.DeterministicHash.Hash32("ArtableDefault"))
				{
					artable.SetDefault();
					//DebugConsole.Log($"[MiscBuildingHandler] Reset Artable to default on {go.name}");
					return true;
				}
			}

			// SuitLocker
			var suitLocker = go.GetComponent<SuitLocker>();
			if (suitLocker != null)
			{
				if (hash == Shared.Helpers.DeterministicHash.Hash32("SuitLockerRequestSuit"))
				{
					suitLocker.ConfigRequestSuit();
					//DebugConsole.Log($"[MiscBuildingHandler] ConfigRequestSuit on {go.name}");
					return true;
				}
				if (hash == Shared.Helpers.DeterministicHash.Hash32("SuitLockerNoSuit"))
				{
					suitLocker.ConfigNoSuit();
					//DebugConsole.Log($"[MiscBuildingHandler] ConfigNoSuit on {go.name}");
					return true;
				}
				if (hash == Shared.Helpers.DeterministicHash.Hash32("SuitLockerDropSuit"))
				{
					suitLocker.DropSuit();
					//DebugConsole.Log($"[MiscBuildingHandler] DropSuit on {go.name}");
					return true;
				}
			}

			// RemoteWorkTerminal (DLC3)
			if (hash == Shared.Helpers.DeterministicHash.Hash32("RemoteWorkTerminalDock"))
			{
				var terminal = go.GetComponent<RemoteWorkTerminal>();
				if (terminal != null)
				{
					int dockNetId = packet.SliderIndex;
					RemoteWorkerDock targetDock = null;

					if (dockNetId != -1)
					{
						if (NetworkIdentityRegistry.TryGet(dockNetId, out var dockIdentity) && dockIdentity != null)
						{
							targetDock = dockIdentity.gameObject.GetComponent<RemoteWorkerDock>();
						}
					}

					terminal.FutureDock = targetDock;
					//DebugConsole.Log($"[MiscBuildingHandler] Set RemoteWorkTerminal FutureDock={targetDock?.GetProperName() ?? "null"} on {go.name}");
					return true;
				}
			}

			// SuitMarker (checkpoint clearance - traverse only when room available)
			var suitMarker = go.GetComponent<SuitMarker>();
			if (suitMarker != null && hash == Shared.Helpers.DeterministicHash.Hash32("SuitMarkerTraversal"))
			{
				if (packet.Value > 0.5f)
				{
					// Use Traverse to call private method
					Traverse.Create(suitMarker).Method("OnEnableTraverseIfUnequipAvailable").GetValue();
					//DebugConsole.Log($"[MiscBuildingHandler] SuitMarker clearance=OnlyWhenRoomAvailable on {go.name}");
				}
				else
				{
					Traverse.Create(suitMarker).Method("OnDisableTraverseIfUnequipAvailable").GetValue();
					//DebugConsole.Log($"[MiscBuildingHandler] SuitMarker clearance=Always on {go.name}");
				}
				return true;
			}

			// FlatTagFilterable (meteor type selection, etc.)
			var flatTagFilter = go.GetComponent<FlatTagFilterable>();
			if (flatTagFilter != null)
			{
				if (hash == Shared.Helpers.DeterministicHash.Hash32("FlatTagFilter"))
				{
					Tag tag = new Tag(packet.StringValue);
					bool shouldBeSelected = packet.Value > 0.5f;
					bool isSelected = flatTagFilter.selectedTags.Contains(tag);

					// Only toggle if state doesn't match
					if (isSelected != shouldBeSelected)
					{
						flatTagFilter.ToggleTag(tag);
					}
					//DebugConsole.Log($"[MiscBuildingHandler] FlatTagFilter tag={tag.Name}, selected={shouldBeSelected} on {go.name}");
					return true;
				}
			}

			// Gantry extend/retract toggle
			var gantry = go.GetComponent<Gantry>();
			if (gantry != null && hash == Shared.Helpers.DeterministicHash.Hash32("GantryToggle"))
			{
				bool wantSwitchedOn = packet.Value > 0.5f;
				if (gantry.IsSwitchedOn != wantSwitchedOn)
				{
					gantry.Toggle();
				}
				return true;
			}

			return false;
		}
	}
}
