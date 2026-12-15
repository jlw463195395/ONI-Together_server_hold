using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using Shared.Sync;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	public enum BuildingVisualStateKind : byte
	{
		MercuryLightCharge = 0,
		SapTreeStoredSap = 1,
		UnderwaterVentDrillProgress = 2,
		DataMinerEfficiency = 3,
		TravelTubeEntranceCharge = 4,
		LimitValveAmount = 5,
	}

	/// <summary>
	/// Host -> Client sync of non-storage building meters and DLC5 progress visuals:
	/// MercuryLight warmup/lux, SapTree stored sap, UnderwaterVentDrill drill progress, DataMiner efficiency meter,
	/// and TravelTubeEntrance stored charge / launch readiness.
	/// </summary>
	public class BuildingVisualStatePacket : IPacket
	{
		public int NetId;
		public int Cell;
		public byte Kind;
		public float Value;
		public bool Flag;

		private static readonly FieldInfo SapTreeStoredSapField = AccessTools.Field(typeof(SapTree), "storedSap");
		private static readonly FieldInfo DataMinerMeterField = AccessTools.Field(typeof(DataMiner), "meter");
		private static readonly FieldInfo UnderwaterVentDrillProgressBarField = AccessTools.Field(typeof(UnderwaterVentDrill.Instance), "progressBar");
		private static readonly FieldInfo TubeEntranceAvailableJoulesField = AccessTools.Field(typeof(TravelTubeEntrance), "availableJoules");
		private static readonly FieldInfo TubeEntranceMeterField = AccessTools.Field(typeof(TravelTubeEntrance), "meter");
		private static readonly FieldInfo TubeEntranceWaxMeterField = AccessTools.Field(typeof(TravelTubeEntrance), "waxMeter");
		private static readonly FieldInfo TubeEntranceEnergyConsumerField = AccessTools.Field(typeof(TravelTubeEntrance), "energyConsumer");
		private static readonly MethodInfo TubeEntranceUpdateChargeMethod = AccessTools.Method(typeof(TravelTubeEntrance), "UpdateCharge");
		private static readonly MethodInfo TubeEntranceUpdateWaxChargeMethod = AccessTools.Method(typeof(TravelTubeEntrance), "UpdateWaxCharge");
		private static readonly MethodInfo TubeEntranceUpdateConnectionStatusMethod = AccessTools.Method(typeof(TravelTubeEntrance), "UpdateConnectionStatus");

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Cell);
			writer.Write(Kind);
			writer.Write(Value);
			writer.Write(Flag);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			Kind = reader.ReadByte();
			Value = reader.ReadSingle();
			Flag = reader.ReadBoolean();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient)
				return;

			var kind = (BuildingVisualStateKind)Kind;
			GameObject go = ResolveTarget(NetId, Cell, kind);
			if (go == null || go.IsNullOrDestroyed())
				return;

			try
			{
				switch (kind)
				{
					case BuildingVisualStateKind.MercuryLightCharge:
					{
						var smi = go.GetSMI<MercuryLight.Instance>();
						if (smi != null)
							smi.SetChargeLevel(BuildingVisualDeltaPolicy.Clamp01(Value));
						break;
					}
					case BuildingVisualStateKind.SapTreeStoredSap:
					{
						var smi = go.GetSMI<SapTree.StatesInstance>();
						if (smi != null && smi.sm != null && SapTreeStoredSapField?.GetValue(smi.sm) is StateMachine<SapTree, SapTree.StatesInstance, IStateMachineTarget, SapTree.Def>.FloatParameter param)
							param.Set(Mathf.Max(0f, Value), smi, false);
						break;
					}
					case BuildingVisualStateKind.UnderwaterVentDrillProgress:
					{
						var smi = go.GetSMI<UnderwaterVentDrill.Instance>();
						if (smi != null && smi.sm != null)
						{
							float clamped = BuildingVisualDeltaPolicy.Clamp01(Value);
							smi.sm.DrillProgress.Set(clamped, smi, false);
							smi.UpdateDiamondMeter();
							if (Flag)
							{
								// UnderwaterVentDrill.Instance.CreateProgressBar allocates unconditionally without
								// checking if progressBar already exists; guard to prevent leaking ProgressBar GameObjects.
								var existingBar = UnderwaterVentDrillProgressBarField?.GetValue(smi) as ProgressBar;
								if (existingBar == null)
									smi.CreateProgressBar();
							}
							else
							{
								smi.ClearProgressBar();
							}
						}
						break;
					}
					case BuildingVisualStateKind.DataMinerEfficiency:
					{
						if (go.TryGetComponent<DataMiner>(out var dm) && dm != null)
						{
							float clamped = BuildingVisualDeltaPolicy.Clamp01(Value);
							BuildingMeterVisualSyncManager.RecordClientDataMinerMeter(dm, clamped);
							if (DataMinerMeterField?.GetValue(dm) is MeterController meter && meter != null)
								meter.SetPositionPercent(clamped);
						}
						break;
					}
					case BuildingVisualStateKind.TravelTubeEntranceCharge:
					{
						if (go.TryGetComponent<TravelTubeEntrance>(out var entrance) && entrance != null)
						{
							float ratio = BuildingVisualDeltaPolicy.Clamp01(Value);
							float cap = entrance.TotalCapacity > 0f ? entrance.TotalCapacity : 40000f;
							// Flag is the host's HasLaunchPower (joules > one launch). ratio * cap can land on the other side
							// of that threshold by a float rounding step, and the entrance's state machine (ready / notready)
							// follows the local HasLaunchPower: keep the joules on the host's side of it.
							float joules = UtilitySyncPolicy.TubeEntranceJoulesFor(ratio, cap, entrance.UsageJoules, Flag);
							TubeEntranceAvailableJoulesField?.SetValue(entrance, joules);
							if (entrance.smi != null && TubeEntranceMeterField?.GetValue(entrance) != null)
								TubeEntranceUpdateChargeMethod?.Invoke(entrance, null);
							if (TubeEntranceEnergyConsumerField?.GetValue(entrance) is EnergyConsumerSelfSustaining consumer && consumer != null)
								consumer.SetSustained(Flag || entrance.HasLaunchPower);
							TubeEntranceUpdateConnectionStatusMethod?.Invoke(entrance, null);
							if (TubeEntranceWaxMeterField?.GetValue(entrance) != null)
								TubeEntranceUpdateWaxChargeMethod?.Invoke(entrance, null);
						}
						break;
					}
					case BuildingVisualStateKind.LimitValveAmount:
					{
						if (go.TryGetComponent<LimitValve>(out var valve) && valve != null && valve.limitMeter != null)
							valve.Amount = Mathf.Max(0f, Value);
						break;
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[BuildingVisualStatePacket] Apply kind={Kind} NetId={NetId} failed: {ex.Message}");
			}
		}

		private static GameObject ResolveTarget(int netId, int cell, BuildingVisualStateKind kind)
		{
			if (netId != 0 && NetworkIdentityRegistry.TryGetGameObject(netId, out var go) && go != null)
				return go;
			if (!Grid.IsValidCell(cell))
				return null;
			if (kind == BuildingVisualStateKind.LimitValveAmount)
			{
				return Grid.Objects[cell, (int)ObjectLayer.SolidConduitConnection]
					?? Grid.Objects[cell, (int)ObjectLayer.LiquidConduitConnection]
					?? Grid.Objects[cell, (int)ObjectLayer.GasConduitConnection]
					?? Grid.Objects[cell, (int)ObjectLayer.Building];
			}
			return Grid.Objects[cell, (int)ObjectLayer.Building] ?? Grid.Objects[cell, (int)ObjectLayer.AttachableBuilding];
		}
	}

	/// <summary>
	/// Handles two complementary responsibilities:
	/// 1. Host periodic + join snapshot sync for non-storage visual states (MercuryLight, SapTree, UnderwaterVentDrill, DataMiner)
	///    and passive critter MilkProductionMonitor amounts.
	/// 2. Zero-bandwidth client-side meter refresh for storage-backed buildings whenever StorageReconciler / StorageItemPacket
	///    updates storage contents (LiquidCooledRefinery, OilRefinery, WaterCooler, MilkFeeder, StorageTile, LeadSuitLocker,
	///    SuitLocker, MaskStation, OilWellCap, UnderwaterVentDrill).
	/// </summary>
	public class BuildingMeterVisualSyncManager : KMonoBehaviour
	{
		public static BuildingMeterVisualSyncManager Instance { get; private set; }

		private const float VISUAL_SYNC_INTERVAL = 0.5f;
		private const float MILK_SYNC_INTERVAL = 2.0f;

		private static readonly MethodInfo LiquidCooledRefineryOnStorageChange = AccessTools.Method(typeof(LiquidCooledRefinery), "OnStorageChange", new[] { typeof(object) });
		private static readonly MethodInfo OilRefineryOnStorageChanged = AccessTools.Method(typeof(OilRefinery), "OnStorageChanged", new[] { typeof(object) });
		private static readonly MethodInfo SuitLockerRefreshMeter = AccessTools.Method(typeof(SuitLocker), "RefreshMeter");
		private static readonly MethodInfo JetSuitLockerRefreshMeter = AccessTools.Method(typeof(JetSuitLocker), "RefreshMeter");
		private static readonly MethodInfo LeadSuitLockerRefreshMeter = AccessTools.Method(typeof(LeadSuitLocker), "RefreshMeter");
		private static readonly MethodInfo MaskStationRefreshMeters = AccessTools.Method(typeof(MaskStation), "RefreshMeters");
		private static readonly FieldInfo SapTreeStoredSapField = AccessTools.Field(typeof(SapTree), "storedSap");
		private static readonly FieldInfo DataMinerMeterField = AccessTools.Field(typeof(DataMiner), "meter");
		private static readonly FieldInfo TubeEntranceWaxMeterField = AccessTools.Field(typeof(TravelTubeEntrance), "waxMeter");
		private static readonly MethodInfo TubeEntranceUpdateWaxChargeMethod = AccessTools.Method(typeof(TravelTubeEntrance), "UpdateWaxCharge");
		private static readonly Dictionary<int, float> ClientDataMinerMeters = new Dictionary<int, float>();

		private struct TrackedVisual
		{
			public GameObject Go;
			public BuildingVisualStateKind Kind;
			public bool HasSent;
			public float LastValue;
			public bool LastFlag;
		}

		// Keyed by GameObject.GetInstanceID() so post-spawn OverrideNetId cannot orphan tracked visuals.
		private readonly Dictionary<int, TrackedVisual> _tracked = new Dictionary<int, TrackedVisual>();
		private readonly List<MilkProductionMonitor.Instance> _trackedMilkCritters = new List<MilkProductionMonitor.Instance>();
		private readonly HashSet<MilkProductionMonitor.Instance> _trackedMilkSet = new HashSet<MilkProductionMonitor.Instance>();
		private readonly Dictionary<int, float> _lastMilkSent = new Dictionary<int, float>();
		private readonly List<int> _deadIds = new List<int>();
		private readonly List<int> _keyScratch = new List<int>();
		private float _visualTimer;
		private float _milkTimer;

		public override void OnSpawn()
		{
			base.OnSpawn();
			Instance = this;
		}

		public override void OnCleanUp()
		{
			base.OnCleanUp();
			if (Instance == this)
				Instance = null;
		}

		public static void ResetOnLevelLoad()
		{
			ClientDataMinerMeters.Clear();
			var inst = Instance;
			if (inst == null) return;
			inst._tracked.Clear();
			inst._trackedMilkCritters.Clear();
			inst._trackedMilkSet.Clear();
			inst._lastMilkSent.Clear();
			inst._deadIds.Clear();
			inst._keyScratch.Clear();
			inst._visualTimer = 0f;
			inst._milkTimer = 0f;
		}

		internal static void RecordClientDataMinerMeter(DataMiner dm, float value)
		{
			if (dm == null)
				return;
			ClientDataMinerMeters[dm.GetInstanceID()] = value;
		}

		internal static void ApplyClientDataMinerMeter(DataMiner dm)
		{
			if (dm == null || !MultiplayerSession.IsClient)
				return;
			if (!ClientDataMinerMeters.TryGetValue(dm.GetInstanceID(), out float synced))
				return;
			if (DataMinerMeterField?.GetValue(dm) is MeterController meter && meter != null)
				meter.SetPositionPercent(synced);
		}

		private static bool TryGetLiveMilkGameObject(MilkProductionMonitor.Instance smi, out GameObject go)
		{
			go = null;
			if (smi == null || smi.IsNullOrStopped() || !smi.IsRunning())
				return false;
			if (smi.master is UnityEngine.Object masterObj && masterObj == null)
				return false;
			try
			{
				go = smi.gameObject;
			}
			catch
			{
				go = null;
				return false;
			}
			return go != null && !go.IsNullOrDestroyed();
		}

		public static void RegisterMilkCritter(MilkProductionMonitor.Instance smi)
		{
			if (MultiplayerSession.IsClient)
				return;
			var inst = Instance;
			if (inst == null || !TryGetLiveMilkGameObject(smi, out _))
				return;
			if (inst._trackedMilkSet.Add(smi))
				inst._trackedMilkCritters.Add(smi);
		}

		public static void Register(GameObject go, BuildingVisualStateKind kind)
		{
			if (MultiplayerSession.IsClient)
				return;
			var inst = Instance;
			if (inst == null || go == null || go.IsNullOrDestroyed())
				return;

			var nid = go.AddOrGet<NetworkIdentity>();
			if (nid != null && nid.NetId == 0)
				nid.RegisterIdentity();

			int instanceId = go.GetInstanceID();
			if (inst._tracked.ContainsKey(instanceId))
				return;

			inst._tracked[instanceId] = new TrackedVisual
			{
				Go = go,
				Kind = kind,
			};
		}

		private static int ResolveNetId(GameObject go)
		{
			if (go == null || go.IsNullOrDestroyed())
				return 0;
			var nid = go.GetExistingNetIdentity() ?? go.AddOrGet<NetworkIdentity>();
			if (nid != null && nid.NetId == 0)
				nid.RegisterIdentity();
			return nid != null ? nid.NetId : 0;
		}

		/// <summary>
		/// Refreshes storage-backed building meters on clients immediately after StorageReconciler or
		/// StorageItemPacket modifies storage contents (even when block_events or mass-in-place updates were used).
		/// </summary>
		public static void RefreshStorageBackedMeters(GameObject go)
		{
			if (!MultiplayerSession.IsClient || go == null || go.IsNullOrDestroyed())
				return;

			try
			{
				if (go.TryGetComponent<LiquidCooledRefinery>(out var lcr) && lcr != null)
					LiquidCooledRefineryOnStorageChange?.Invoke(lcr, new object[] { null });

				if (go.TryGetComponent<OilRefinery>(out var oilRef) && oilRef != null)
					OilRefineryOnStorageChanged?.Invoke(oilRef, new object[] { null });

				if (go.TryGetComponent<WaterCooler>(out var wc) && wc != null && wc.smi != null)
					wc.smi.StartMeter();

				var milkFeeder = go.GetSMI<MilkFeeder.Instance>();
				if (milkFeeder != null)
				{
					milkFeeder.UpdateStorageMeter();
					milkFeeder.RefreshLiquidColor();
				}

				var storageTile = go.GetSMI<StorageTile.Instance>();
				if (storageTile != null)
					storageTile.UpdateContentSymbol();

				if (go.TryGetComponent<JetSuitLocker>(out var jetLocker) && jetLocker != null)
					JetSuitLockerRefreshMeter?.Invoke(jetLocker, null);

				if (go.TryGetComponent<LeadSuitLocker>(out var leadLocker) && leadLocker != null)
					LeadSuitLockerRefreshMeter?.Invoke(leadLocker, null);

				if (go.TryGetComponent<SuitLocker>(out var suitLocker) && suitLocker != null)
					SuitLockerRefreshMeter?.Invoke(suitLocker, null);

				if (go.TryGetComponent<MaskStation>(out var maskStation) && maskStation != null)
					MaskStationRefreshMeters?.Invoke(maskStation, null);

				if (go.TryGetComponent<OilWellCap>(out var oilCap) && oilCap != null)
					oilCap.UpdatePressurePercent();

				var drill = go.GetSMI<UnderwaterVentDrill.Instance>();
				if (drill != null)
					drill.UpdateDiamondMeter();

				if (go.TryGetComponent<TravelTubeEntrance>(out var tubeEntrance) && tubeEntrance != null && TubeEntranceWaxMeterField?.GetValue(tubeEntrance) != null)
					TubeEntranceUpdateWaxChargeMethod?.Invoke(tubeEntrance, null);

				if (go.TryGetComponent<SolidConduitOutbox>(out var solidOutbox) && solidOutbox != null && solidOutbox.meter != null)
					solidOutbox.UpdateMeter();
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[BuildingMeterVisualSync] RefreshStorageBackedMeters failed on {go.name}: {ex.Message}");
			}
		}

		private void Update()
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers)
				return;
			if (Game.Instance == null || !Game.Instance.isSpawned)
				return;

			float dt = Time.unscaledDeltaTime;
			_visualTimer += dt;
			if (_visualTimer >= VISUAL_SYNC_INTERVAL)
			{
				_visualTimer = 0f;
				TickVisuals();
			}

			_milkTimer += dt;
			if (_milkTimer >= MILK_SYNC_INTERVAL)
			{
				_milkTimer = 0f;
				TickCritterMilk();
			}
		}

		private void TickVisuals()
		{
			if (_tracked.Count == 0)
				return;

			_deadIds.Clear();
			_keyScratch.Clear();
			foreach (var k in _tracked.Keys)
				_keyScratch.Add(k);
			for (int i = 0; i < _keyScratch.Count; i++)
			{
				int instanceId = _keyScratch[i];
				var entry = _tracked[instanceId];
				if (entry.Go == null || entry.Go.IsNullOrDestroyed())
				{
					_deadIds.Add(instanceId);
					continue;
				}

				int netId = ResolveNetId(entry.Go);
				if (netId == 0)
					continue;

				if (!SampleVisual(entry, out float val, out bool flag))
					continue;

				bool changed;
				if (entry.Kind == BuildingVisualStateKind.TravelTubeEntranceCharge)
				{
					changed = UtilitySyncPolicy.ShouldSyncTubeEntranceCharge(
						entry.HasSent,
						entry.LastValue,
						entry.LastFlag,
						val,
						flag);
				}
				else
				{
					float eps = entry.Kind == BuildingVisualStateKind.SapTreeStoredSap
						? 0.5f
						: entry.Kind == BuildingVisualStateKind.LimitValveAmount
							? 0.05f
							: BuildingVisualDeltaPolicy.DefaultEpsilon;
					changed = !entry.HasSent
						|| entry.LastFlag != flag
						|| BuildingVisualDeltaPolicy.ShouldSend(entry.HasSent, entry.LastValue, val, eps);
				}

				if (!changed)
					continue;

				entry.HasSent = true;
				entry.LastValue = val;
				entry.LastFlag = flag;
				_tracked[instanceId] = entry;

				PacketSender.SendToAllClients(new BuildingVisualStatePacket
				{
					NetId = netId,
					Cell = Grid.PosToCell(entry.Go),
					Kind = (byte)entry.Kind,
					Value = val,
					Flag = flag,
				}, PacketSendMode.Reliable);
			}

			for (int i = 0; i < _deadIds.Count; i++)
				_tracked.Remove(_deadIds[i]);
			_deadIds.Clear();
		}

		private void TickCritterMilk()
		{
			for (int i = _trackedMilkCritters.Count - 1; i >= 0; i--)
			{
				var milkSmi = _trackedMilkCritters[i];
				if (!TryGetLiveMilkGameObject(milkSmi, out var go))
				{
					if (milkSmi != null)
						_trackedMilkSet.Remove(milkSmi);
					_trackedMilkCritters.RemoveAt(i);
					continue;
				}

				if (milkSmi.milkAmountInstance == null)
					continue;

				var nid = go.GetExistingNetIdentity();
				if (nid == null || nid.NetId == 0)
					continue;

				float val = milkSmi.milkAmountInstance.value;
				bool hasPrev = _lastMilkSent.TryGetValue(nid.NetId, out float prev);
				if (hasPrev && Mathf.Abs(val - prev) < 1.0f && (val <= 0f) == (prev <= 0f))
					continue;

				_lastMilkSent[nid.NetId] = val;
				PacketSender.SendToAllClients(new CritterScaleSyncPacket
				{
					NetId = nid.NetId,
					Kind = (byte)CritterScaleKind.MilkProductionMonitor,
					Level = milkSmi.IsFull ? 1 : 0,
					Value = val,
				}, PacketSendMode.Reliable);
			}
		}

		public static void SendJoinSnapshot(ulong clientId)
		{
			var inst = Instance;
			if (inst == null || !MultiplayerSession.IsHostInSession)
				return;

			foreach (var kvp in inst._tracked)
			{
				var entry = kvp.Value;
				if (entry.Go == null || entry.Go.IsNullOrDestroyed())
					continue;
				int netId = ResolveNetId(entry.Go);
				if (netId == 0)
					continue;
				if (!SampleVisual(entry, out float val, out bool flag))
					continue;

				PacketSender.SendToPlayer(clientId, new BuildingVisualStatePacket
				{
					NetId = netId,
					Cell = Grid.PosToCell(entry.Go),
					Kind = (byte)entry.Kind,
					Value = val,
					Flag = flag,
				}, PacketSendMode.Reliable);
			}

			for (int i = inst._trackedMilkCritters.Count - 1; i >= 0; i--)
			{
				var milkSmi = inst._trackedMilkCritters[i];
				if (!TryGetLiveMilkGameObject(milkSmi, out var go))
				{
					if (milkSmi != null)
						inst._trackedMilkSet.Remove(milkSmi);
					inst._trackedMilkCritters.RemoveAt(i);
					continue;
				}
				if (milkSmi.milkAmountInstance == null)
					continue;
				var nid = go.GetExistingNetIdentity();
				if (nid == null || nid.NetId == 0)
					continue;

				PacketSender.SendToPlayer(clientId, new CritterScaleSyncPacket
				{
					NetId = nid.NetId,
					Kind = (byte)CritterScaleKind.MilkProductionMonitor,
					Level = milkSmi.IsFull ? 1 : 0,
					Value = milkSmi.milkAmountInstance.value,
				}, PacketSendMode.Reliable);
			}
		}

		private static bool SampleVisual(in TrackedVisual entry, out float value, out bool flag)
		{
			value = 0f;
			flag = false;

			switch (entry.Kind)
			{
				case BuildingVisualStateKind.MercuryLightCharge:
				{
					var smi = entry.Go.GetSMI<MercuryLight.Instance>();
					if (smi == null) return false;
					value = BuildingVisualDeltaPolicy.Clamp01(smi.ChargeLevel);
					flag = smi.HasEnoughFuel;
					return true;
				}
				case BuildingVisualStateKind.SapTreeStoredSap:
				{
					var smi = entry.Go.GetSMI<SapTree.StatesInstance>();
					if (smi == null || smi.sm == null) return false;
					if (SapTreeStoredSapField?.GetValue(smi.sm) is StateMachine<SapTree, SapTree.StatesInstance, IStateMachineTarget, SapTree.Def>.FloatParameter param)
					{
						value = Mathf.Max(0f, param.Get(smi));
						return true;
					}
					return false;
				}
				case BuildingVisualStateKind.UnderwaterVentDrillProgress:
				{
					var smi = entry.Go.GetSMI<UnderwaterVentDrill.Instance>();
					if (smi == null || smi.sm == null) return false;
					value = BuildingVisualDeltaPolicy.Clamp01(smi.DrillProgress);
					flag = smi.IsInsideState(smi.sm.operational.working);
					return true;
				}
				case BuildingVisualStateKind.DataMinerEfficiency:
				{
					if (!entry.Go.TryGetComponent<DataMiner>(out var dm) || dm == null) return false;
					value = BuildingVisualDeltaPolicy.Clamp01(dm.TemperatureScaleFactor);
					return true;
				}
				case BuildingVisualStateKind.TravelTubeEntranceCharge:
				{
					if (!entry.Go.TryGetComponent<TravelTubeEntrance>(out var entrance) || entrance == null) return false;
					float cap = entrance.TotalCapacity > 0f ? entrance.TotalCapacity : 40000f;
					value = BuildingVisualDeltaPolicy.Clamp01(entrance.AvailableJoules / cap);
					flag = entrance.HasLaunchPower;
					return true;
				}
				case BuildingVisualStateKind.LimitValveAmount:
				{
					if (!entry.Go.TryGetComponent<LimitValve>(out var valve) || valve == null) return false;
					value = Mathf.Max(0f, valve.Amount);
					flag = valve.RemainingCapacity <= 0f;
					return true;
				}
				default:
					return false;
			}
		}
	}

	internal static class BuildingMeterVisualPatches
	{
		[HarmonyPatch(typeof(MercuryLight.Instance), nameof(MercuryLight.Instance.StartSM))]
		public static class MercuryLight_StartSM_RegisterPatch
		{
			private static void Postfix(MercuryLight.Instance __instance)
			{
				if (__instance != null && __instance.gameObject != null)
					BuildingMeterVisualSyncManager.Register(__instance.gameObject, BuildingVisualStateKind.MercuryLightCharge);
			}
		}

		[HarmonyPatch(typeof(MercuryLight.Instance), nameof(MercuryLight.Instance.ChargeUpdate), new[] { typeof(float) })]
		public static class MercuryLight_ChargeUpdate_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(MercuryLight.Instance), nameof(MercuryLight.Instance.DepleteUpdate), new[] { typeof(float) })]
		public static class MercuryLight_DepleteUpdate_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(UnderwaterVentDrill.Instance), nameof(UnderwaterVentDrill.Instance.StartSM))]
		public static class UnderwaterVentDrill_StartSM_RegisterPatch
		{
			private static void Postfix(UnderwaterVentDrill.Instance __instance)
			{
				if (__instance != null && __instance.gameObject != null)
					BuildingMeterVisualSyncManager.Register(__instance.gameObject, BuildingVisualStateKind.UnderwaterVentDrillProgress);
			}
		}

		[HarmonyPatch(typeof(DataMiner), "OnSpawn")]
		public static class DataMiner_OnSpawn_RegisterPatch
		{
			private static void Postfix(DataMiner __instance)
			{
				if (__instance != null && __instance.gameObject != null)
					BuildingMeterVisualSyncManager.Register(__instance.gameObject, BuildingVisualStateKind.DataMinerEfficiency);
			}
		}

		// DataMiner.Sim1000ms resets meter.SetPositionPercent(TemperatureScaleFactor) every second locally;
		// re-apply the host-synced efficiency value on clients without blocking ComplexFabricator.Sim1000ms.
		[HarmonyPatch(typeof(DataMiner), nameof(DataMiner.Sim1000ms), new[] { typeof(float) })]
		public static class DataMiner_Sim1000ms_ClientMeterPatch
		{
			private static void Postfix(DataMiner __instance)
			{
				if (MultiplayerSession.IsClient && __instance != null)
					BuildingMeterVisualSyncManager.ApplyClientDataMinerMeter(__instance);
			}
		}

		[HarmonyPatch(typeof(WiltCondition), "OnSpawn")]
		public static class SapTree_OnSpawn_RegisterPatch
		{
			private static void Postfix(WiltCondition __instance)
			{
				if (__instance == null || __instance.gameObject == null)
					return;
				if (__instance.gameObject.GetDef<SapTree.Def>() != null)
					BuildingMeterVisualSyncManager.Register(__instance.gameObject, BuildingVisualStateKind.SapTreeStoredSap);
			}
		}

		[HarmonyPatch(typeof(MilkProductionMonitor.Instance), nameof(MilkProductionMonitor.Instance.StartSM))]
		public static class MilkProductionMonitor_StartSM_RegisterPatch
		{
			private static void Postfix(MilkProductionMonitor.Instance __instance)
			{
				if (__instance != null)
					BuildingMeterVisualSyncManager.RegisterMilkCritter(__instance);
			}
		}

		private static readonly FieldInfo TubeEntranceTravelTubeField = AccessTools.Field(typeof(TravelTubeEntrance), "travelTube");
		private static readonly MethodInfo TubeEntranceTubeChangedMethod = AccessTools.Method(typeof(TravelTubeEntrance), "TubeChanged", new[] { typeof(object) });
		private static readonly MethodInfo TubeEntranceTubeConnectionsChangedMethod = AccessTools.Method(typeof(TravelTubeEntrance), "TubeConnectionsChanged", new[] { typeof(UtilityConnections) });
		private static readonly FieldInfo GraphVisConnectionsField = AccessTools.Field(typeof(KAnimGraphTileVisualizer), "_connections");

		[HarmonyPatch(typeof(TravelTubeEntrance), "OnSpawn")]
		public static class TravelTubeEntrance_OnSpawn_SyncAndHealPatch
		{
			private static void Postfix(TravelTubeEntrance __instance)
			{
				if (__instance == null || __instance.gameObject == null)
					return;

				BuildingMeterVisualSyncManager.Register(__instance.gameObject, BuildingVisualStateKind.TravelTubeEntranceCharge);

				// An exception here would surface inside TravelTubeEntrance.OnSpawn, which the game reports as a crash.
				try
				{
					HealAndBind(__instance);
				}
				catch (Exception ex)
				{
					DebugConsole.LogWarning($"[TravelTubeEntrance] Binding / healing the tube above the entrance failed: {ex}");
				}
			}

			private static void HealAndBind(TravelTubeEntrance __instance)
			{
				int entranceCell = Grid.PosToCell(__instance.gameObject);
				if (!Grid.IsValidCell(entranceCell))
					return;
				int cellAbove1 = Grid.CellAbove(entranceCell);
				int cellAbove2 = Grid.IsValidCell(cellAbove1) ? Grid.CellAbove(cellAbove1) : Grid.InvalidCell;
				if (!Grid.IsValidCell(cellAbove1) || !Grid.IsValidCell(cellAbove2))
					return;

				var tubeSys = Game.Instance?.travelTubeSystem;
				if (tubeSys != null)
				{
					bool belowHasTube = Grid.Objects[cellAbove1, (int)ObjectLayer.TravelTubeTile] != null
						|| Grid.Objects[cellAbove1, (int)ObjectLayer.ReplacementTravelTube] != null;
					var physAbove2 = tubeSys.GetConnections(cellAbove2, is_physical_building: true);
					var visAbove2 = tubeSys.GetConnections(cellAbove2, is_physical_building: false);
					var visAbove1 = tubeSys.GetConnections(cellAbove1, is_physical_building: false);

					if (UtilitySyncPolicy.ShouldClearPoisonedTubeDownEdge(
						(int)physAbove2,
						(int)visAbove2,
						(int)visAbove1,
						belowHasTube,
						(int)UtilityConnections.Down,
						(int)UtilityConnections.Up))
					{
						tubeSys.ClearCell(cellAbove1, is_physical_building: false);
						var cleanPhys = physAbove2 & ~UtilityConnections.Down;
						var cleanVis = visAbove2 & ~UtilityConnections.Down;
						if (cleanPhys != physAbove2)
							tubeSys.SetConnections(cleanPhys, cellAbove2, is_physical_building: true);
						if (cleanVis != visAbove2)
							tubeSys.SetConnections(cleanVis, cellAbove2, is_physical_building: false);

						var tubeObj = Grid.Objects[cellAbove2, (int)ObjectLayer.TravelTubeTile];
						if (tubeObj != null && tubeObj.TryGetComponent<KAnimGraphTileVisualizer>(out var vis) && vis != null)
						{
							if ((vis.Connections & UtilityConnections.Down) != 0)
								vis.Connections &= ~UtilityConnections.Down;
							vis.Refresh();
						}
						TileVisualizer.RefreshCell(cellAbove2, ObjectLayer.TravelTubeTile, ObjectLayer.ReplacementTravelTube);
						DebugConsole.Log($"[TravelTubeEntrance] Healed poisoned Down connection on cell {cellAbove2} above entrance cell {entranceCell} (phys {physAbove2}->{cleanPhys}, vis {visAbove2}->{cleanVis}).");
					}
				}

				// Vanilla TravelTubeEntrance.OnSpawn only listens for FUTURE tube changes via GameScenePartitioner;
				// if a TravelTube already exists at (x, y+2) when the entrance spawns (build-order or save load),
				// bind it immediately so TubeConnectionsChanged stays subscribed.
				var existingBoundTube = TubeEntranceTravelTubeField?.GetValue(__instance) as TravelTube;
				if (existingBoundTube == null)
				{
					GameObject existingTubeGo = Grid.Objects[cellAbove2, (int)ObjectLayer.TravelTubeTile];
					if (existingTubeGo != null && existingTubeGo.GetComponent<TravelTube>() != null)
					{
						TubeEntranceTubeChangedMethod?.Invoke(__instance, new object[] { existingTubeGo });
						if (tubeSys != null)
							TubeEntranceTubeConnectionsChangedMethod?.Invoke(__instance, new object[] { tubeSys.GetConnections(cellAbove2, is_physical_building: true) });
					}
				}
			}
		}

		// Reverse spawn-order companion to TravelTubeEntrance_OnSpawn_SyncAndHealPatch: if a TravelTube
		// spawns AFTER the TravelTubeEntrance below it during save load, strip any serialized poisoned Down
		// bit before KAnimGraphTileVisualizer.OnSpawn writes it into travelTubeSystem.
		[HarmonyPatch(typeof(KAnimGraphTileVisualizer), "OnSpawn")]
		public static class KAnimGraphTileVisualizer_OnSpawn_HealTubeAboveEntrancePatch
		{
			private static int _failures;

			private static void Prefix(KAnimGraphTileVisualizer __instance)
			{
				// Runs for every wire, pipe and tube segment that spawns (tens of thousands on a load): the reference
				// test and one field read are all the others pay (no UnityEngine.Object == null, which goes native).
				if (__instance is null || __instance.connectionSource != KAnimGraphTileVisualizer.ConnectionSource.Tube)
					return;
				if ((__instance.Connections & UtilityConnections.Down) == 0)
					return;
				// An exception here would surface inside KAnimGraphTileVisualizer.OnSpawn, which the game reports as a crash.
				try
				{
					StripDownAboveEntrance(__instance);
				}
				catch (Exception ex)
				{
					if (_failures++ < 5)
						DebugConsole.LogWarning($"[TravelTube] Checking a tube above an entrance failed: {ex.Message}");
				}
			}

			private static void StripDownAboveEntrance(KAnimGraphTileVisualizer __instance)
			{
				int cell = Grid.PosToCell(__instance.gameObject);
				if (!Grid.IsValidCell(cell))
					return;
				int cellBelow = Grid.CellBelow(cell);
				if (!Grid.IsValidCell(cellBelow))
					return;
				if (Grid.Objects[cellBelow, (int)ObjectLayer.TravelTubeTile] != null
					|| Grid.Objects[cellBelow, (int)ObjectLayer.ReplacementTravelTube] != null)
					return;
				GameObject belowBuilding = Grid.Objects[cellBelow, (int)ObjectLayer.Building];
				if (belowBuilding != null && belowBuilding.GetComponent<TravelTubeEntrance>() != null)
				{
					var cleaned = __instance.Connections & ~UtilityConnections.Down;
					GraphVisConnectionsField?.SetValue(__instance, cleaned);
					DebugConsole.Log($"[TravelTube] Stripped poisoned serialized Down connection on tube cell {cell} above TravelTubeEntrance before OnSpawn.");
				}
			}
		}

		[HarmonyPatch(typeof(TravelTubeEntrance), nameof(TravelTubeEntrance.Sim200ms), new[] { typeof(float) })]
		public static class TravelTubeEntrance_Sim200ms_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(TravelTubeEntrance), nameof(TravelTubeEntrance.ConsumeCharge), new[] { typeof(GameObject) })]
		public static class TravelTubeEntrance_ConsumeCharge_ClientGuard
		{
			private static bool Prefix() => !MultiplayerSession.IsClient;
		}

		[HarmonyPatch(typeof(LimitValve), "OnSpawn")]
		public static class LimitValve_OnSpawn_RegisterPatch
		{
			private static void Postfix(LimitValve __instance)
			{
				if (__instance != null && __instance.gameObject != null)
					BuildingMeterVisualSyncManager.Register(__instance.gameObject, BuildingVisualStateKind.LimitValveAmount);
			}
		}
	}
}
