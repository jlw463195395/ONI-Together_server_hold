using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.Packets.Bionics
{
	public enum BionicOfflineSubstate : byte
	{
		Online = 0,
		WaitingDelivery = 1,
		WaitingInstall = 2,
		Reboot = 3,
	}

	public enum BionicUpgradeSlotOp : byte
	{
		Install = 0,
		Uninstall = 1,
		Lock = 2,
		Unlock = 3,
		FullSnapshot = 4,
	}

	/// <summary>
	/// Host -> Client sync of BionicBatteryMonitor online/offline state and charged/depleted counts.
	/// </summary>
	public class BionicBatterySyncPacket : IPacket
	{
		public static bool IsApplying { get; private set; }

		public int NetId;
		public bool IsOnline;
		public int ChargedCount;
		public int DepletedCount;
		public byte OfflineSubstate;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(IsOnline);
			writer.Write(ChargedCount);
			writer.Write(DepletedCount);
			writer.Write(OfflineSubstate);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			IsOnline = reader.ReadBoolean();
			ChargedCount = reader.ReadInt32();
			DepletedCount = reader.ReadInt32();
			OfflineSubstate = reader.ReadByte();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient)
				return;

			if (!NetworkIdentityRegistry.TryGetGameObject(NetId, out var go) || go == null)
				return;

			var smi = go.GetSMI<BionicBatteryMonitor.Instance>();
			if (smi == null || smi.sm == null)
				return;

			IsApplying = true;
			try
			{
				smi.SetOnlineState(IsOnline);
				smi.sm.ChargedElectrobankCount.Set(ChargedCount, smi, false);
				smi.sm.DepletedElectrobankCount.Set(DepletedCount, smi, false);

				var substate = (BionicOfflineSubstate)OfflineSubstate;
				switch (substate)
				{
					case BionicOfflineSubstate.Online:
						if (!smi.IsInsideState(smi.sm.online))
							smi.GoTo(smi.sm.online.idle);
						break;
					case BionicOfflineSubstate.WaitingDelivery:
						if (!smi.IsInsideState(smi.sm.offline.waitingForBatteryDelivery))
							smi.GoTo(smi.sm.offline.waitingForBatteryDelivery);
						break;
					case BionicOfflineSubstate.WaitingInstall:
						if (!smi.IsInsideState(smi.sm.offline.waitingForBatteryInstallation))
							smi.GoTo(smi.sm.offline.waitingForBatteryInstallation.waiting);
						break;
					case BionicOfflineSubstate.Reboot:
						if (!smi.IsInsideState(smi.sm.offline.reboot))
							smi.GoTo(smi.sm.offline.reboot);
						break;
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[BionicBatterySyncPacket] Apply failed for NetId={NetId}: {ex.Message}");
			}
			finally
			{
				IsApplying = false;
			}
		}

		internal static byte ComputeOfflineSubstate(BionicBatteryMonitor.Instance smi)
		{
			if (smi == null || smi.sm == null)
				return (byte)BionicOfflineSubstate.Online;
			if (smi.IsInsideState(smi.sm.offline.reboot))
				return (byte)BionicOfflineSubstate.Reboot;
			if (smi.IsInsideState(smi.sm.offline.waitingForBatteryInstallation))
				return (byte)BionicOfflineSubstate.WaitingInstall;
			if (smi.IsInsideState(smi.sm.offline.waitingForBatteryDelivery))
				return (byte)BionicOfflineSubstate.WaitingDelivery;
			return (byte)BionicOfflineSubstate.Online;
		}
	}

	/// <summary>
	/// Host -> Client sync of BionicUpgradesMonitor 8-slot booster install/uninstall/lock/unlock and join snapshot.
	/// </summary>
	public class BionicUpgradeSlotPacket : IPacket
	{
		public const int MaxSlots = 32;
		public static bool IsApplying { get; private set; }

		public struct SlotSnapshotEntry
		{
			public byte SlotIndex;
			public bool IsLocked;
			public bool HasInstalled;
			public int BoosterNetId;
			public string BoosterPrefabTag;
		}

		public int MinionNetId;
		public byte Op;
		public byte SlotIndex;
		public int BoosterNetId;
		public string BoosterPrefabTag = string.Empty;
		public SlotSnapshotEntry[] SnapshotSlots;

		private static readonly FieldInfo UpgradesStorageField =
			AccessTools.Field(typeof(BionicUpgradesMonitor.Instance), "upgradesStorage");

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(MinionNetId);
			writer.Write(Op);
			writer.Write(SlotIndex);
			writer.Write(BoosterNetId);
			writer.Write(BoosterPrefabTag ?? string.Empty);

			int count = SnapshotSlots != null ? Math.Min(SnapshotSlots.Length, MaxSlots) : 0;
			writer.Write(count);
			for (int i = 0; i < count; i++)
			{
				var s = SnapshotSlots[i];
				writer.Write(s.SlotIndex);
				writer.Write(s.IsLocked);
				writer.Write(s.HasInstalled);
				writer.Write(s.BoosterNetId);
				writer.Write(s.BoosterPrefabTag ?? string.Empty);
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			MinionNetId = reader.ReadInt32();
			Op = reader.ReadByte();
			SlotIndex = reader.ReadByte();
			BoosterNetId = reader.ReadInt32();
			BoosterPrefabTag = reader.ReadString() ?? string.Empty;

			int count = reader.ReadInt32();
			if (count < 0 || count > MaxSlots)
			{
				DebugConsole.LogWarning($"[BionicUpgradeSlotPacket] Invalid slot count {count}; clamping.");
				SnapshotSlots = Array.Empty<SlotSnapshotEntry>();
				return;
			}

			if (count == 0)
			{
				SnapshotSlots = Array.Empty<SlotSnapshotEntry>();
				return;
			}

			SnapshotSlots = new SlotSnapshotEntry[count];
			for (int i = 0; i < count; i++)
			{
				SnapshotSlots[i] = new SlotSnapshotEntry
				{
					SlotIndex = reader.ReadByte(),
					IsLocked = reader.ReadBoolean(),
					HasInstalled = reader.ReadBoolean(),
					BoosterNetId = reader.ReadInt32(),
					BoosterPrefabTag = reader.ReadString() ?? string.Empty,
				};
			}
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient)
				return;

			if (!NetworkIdentityRegistry.TryGetGameObject(MinionNetId, out var minionGo) || minionGo == null)
				return;

			var smi = minionGo.GetSMI<BionicUpgradesMonitor.Instance>();
			if (smi == null || smi.upgradeComponentSlots == null)
				return;

			IsApplying = true;
			try
			{
				var op = (BionicUpgradeSlotOp)Op;
				if (op == BionicUpgradeSlotOp.FullSnapshot)
				{
					if (SnapshotSlots != null)
					{
						for (int i = 0; i < SnapshotSlots.Length; i++)
						{
							var entry = SnapshotSlots[i];
							if (entry.SlotIndex >= smi.upgradeComponentSlots.Length)
								continue;
							var slot = smi.upgradeComponentSlots[entry.SlotIndex];
							if (slot == null)
								continue;

							if (entry.IsLocked && !slot.IsLocked)
								slot.InternalLock();
							else if (!entry.IsLocked && slot.IsLocked)
								slot.InternalUnlock();

							if (entry.HasInstalled)
								ApplyInstall(smi, minionGo, slot, entry.BoosterNetId, entry.BoosterPrefabTag);
							else if (slot.HasUpgradeInstalled)
								slot.InternalUninstall();
						}
					}
					smi.UpdateBatteryMonitorWattageModifiers();
					return;
				}

				if (SlotIndex >= smi.upgradeComponentSlots.Length)
					return;
				var targetSlot = smi.upgradeComponentSlots[SlotIndex];
				if (targetSlot == null)
					return;

				switch (op)
				{
					case BionicUpgradeSlotOp.Lock:
						if (!targetSlot.IsLocked)
							targetSlot.InternalLock();
						break;
					case BionicUpgradeSlotOp.Unlock:
						if (targetSlot.IsLocked)
							targetSlot.InternalUnlock();
						break;
					case BionicUpgradeSlotOp.Uninstall:
						if (targetSlot.HasUpgradeInstalled)
							targetSlot.InternalUninstall();
						break;
					case BionicUpgradeSlotOp.Install:
						ApplyInstall(smi, minionGo, targetSlot, BoosterNetId, BoosterPrefabTag);
						break;
				}

				smi.UpdateBatteryMonitorWattageModifiers();
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[BionicUpgradeSlotPacket] Apply failed for MinionNetId={MinionNetId}: {ex.Message}");
			}
			finally
			{
				IsApplying = false;
			}
		}

		private static void ApplyInstall(
			BionicUpgradesMonitor.Instance smi,
			GameObject minionGo,
			BionicUpgradesMonitor.UpgradeComponentSlot slot,
			int boosterNetId,
			string boosterPrefabTag)
		{
			BionicUpgradeComponent booster = ResolveBooster(smi, slot, boosterNetId, boosterPrefabTag);
			if (booster == null)
				return;

			if (slot.HasUpgradeInstalled)
			{
				if (slot.installedUpgradeComponent == booster)
					return;
				slot.InternalUninstall();
			}

			var slotInstance = slot.GetAssignableSlotInstance();
			if (slotInstance != null && slot.assignedUpgradeComponent != booster)
			{
				var identity = minionGo.GetComponent<MinionIdentity>();
				var proxy = identity != null ? identity.assignableProxy.Get() : null;
				if (proxy != null)
				{
					bool prevAssign = AssignmentPacket.IsApplying;
					AssignmentPacket.IsApplying = true;
					try
					{
						if (booster.assignee != null)
							booster.Unassign();
						booster.Assign(proxy, slotInstance);
					}
					finally
					{
						AssignmentPacket.IsApplying = prevAssign;
					}
				}
			}

			if (slot.HasUpgradeComponentAssigned)
				slot.InternalInstall();
		}

		private static BionicUpgradeComponent ResolveBooster(
			BionicUpgradesMonitor.Instance smi,
			BionicUpgradesMonitor.UpgradeComponentSlot slot,
			int boosterNetId,
			string boosterPrefabTag)
		{
			if (boosterNetId != 0
				&& NetworkIdentityRegistry.TryGetComponent<BionicUpgradeComponent>(boosterNetId, out var byNetId)
				&& byNetId != null)
			{
				return byNetId;
			}

			if (slot.assignedUpgradeComponent != null
				&& (string.IsNullOrEmpty(boosterPrefabTag) || slot.assignedUpgradeComponent.PrefabID().Name == boosterPrefabTag))
			{
				return slot.assignedUpgradeComponent;
			}

			var storage = UpgradesStorageField?.GetValue(smi) as Storage;
			if (storage != null && storage.items != null && !string.IsNullOrEmpty(boosterPrefabTag))
			{
				for (int i = 0; i < storage.items.Count; i++)
				{
					var item = storage.items[i];
					if (item != null && item.PrefabID().Name == boosterPrefabTag
						&& item.TryGetComponent<BionicUpgradeComponent>(out var comp))
					{
						return comp;
					}
				}
			}

			return null;
		}
	}

	/// <summary>
	/// Host -> Client throttled state sync for Electrobank & SelfChargingElectrobank.
	/// </summary>
	public class ElectrobankStatePacket : IPacket
	{
		public int NetId;
		public float Charge;
		public float CurrentHealth;
		public float LifetimeRemaining;
		public bool HasLifetime;

		private static readonly FieldInfo ChargeField = AccessTools.Field(typeof(Electrobank), "charge");
		private static readonly FieldInfo CurrentHealthField = AccessTools.Field(typeof(Electrobank), "currentHealth");
		private static readonly FieldInfo LifetimeField = AccessTools.Field(typeof(SelfChargingElectrobank), "lifetimeRemaining");

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Charge);
			writer.Write(CurrentHealth);
			writer.Write(LifetimeRemaining);
			writer.Write(HasLifetime);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Charge = reader.ReadSingle();
			CurrentHealth = reader.ReadSingle();
			LifetimeRemaining = reader.ReadSingle();
			HasLifetime = reader.ReadBoolean();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient)
				return;

			if (!NetworkIdentityRegistry.TryGetComponent<Electrobank>(NetId, out var bank) || bank == null)
				return;

			try
			{
				ChargeField?.SetValue(bank, Mathf.Max(0f, Charge));
				CurrentHealthField?.SetValue(bank, Mathf.Clamp(CurrentHealth, 0f, 10f));
				if (HasLifetime && bank is SelfChargingElectrobank sce)
					LifetimeField?.SetValue(sce, Mathf.Max(0f, LifetimeRemaining));

				bank.UpdateHealthBar();

				var parent = bank.transform != null ? bank.transform.parent : null;
				if (parent != null)
				{
					if (parent.TryGetComponent<ElectrobankDischarger>(out var discharger) && discharger != null)
					{
						discharger.UpdateMeter();
						discharger.UpdateSymbolSwap();
					}
					else
					{
						var batterySmi = parent.gameObject.GetSMI<BionicBatteryMonitor.Instance>();
						batterySmi?.RefreshCharge();
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[ElectrobankStatePacket] Apply failed for NetId={NetId}: {ex.Message}");
			}
		}
	}

	/// <summary>
	/// Host -> Client FX/SFX mirror when an Electrobank or SelfChargingElectrobank explodes.
	/// </summary>
	public class ElectrobankExplodePacket : IPacket
	{
		public int NetId;
		public float PosX;
		public float PosY;
		public float PosZ;
		public bool IsSelfCharging;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(PosX);
			writer.Write(PosY);
			writer.Write(PosZ);
			writer.Write(IsSelfCharging);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			PosX = reader.ReadSingle();
			PosY = reader.ReadSingle();
			PosZ = reader.ReadSingle();
			IsSelfCharging = reader.ReadBoolean();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient)
				return;

			var pos = new Vector3(PosX, PosY, PosZ);
			if (Game.Instance != null)
				Game.Instance.SpawnFX((SpawnFXHashes)58009621, pos, 0f);
			string sound = GlobalAssets.GetSound("Battery_explode");
			if (!string.IsNullOrEmpty(sound))
				KFMOD.PlayOneShot(sound, pos, 1f);
		}
	}

	/// <summary>
	/// Host -> Client sync of ElectrobankCharger internal charge meter & electrobank presence.
	/// </summary>
	public class ElectrobankChargerStatePacket : IPacket
	{
		public int NetId;
		public int Cell;
		public float InternalChargeAmount;
		public bool HasElectrobank;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Cell);
			writer.Write(InternalChargeAmount);
			writer.Write(HasElectrobank);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			InternalChargeAmount = reader.ReadSingle();
			HasElectrobank = reader.ReadBoolean();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient)
				return;

			GameObject go = null;
			if (NetId != 0)
				NetworkIdentityRegistry.TryGetGameObject(NetId, out go);
			if (go == null && Grid.IsValidCell(Cell))
				go = Grid.Objects[Cell, (int)ObjectLayer.Building];
			if (go == null)
				return;

			var smi = go.GetSMI<ElectrobankCharger.Instance>();
			if (smi == null || smi.sm == null)
				return;

			smi.sm.internalChargeAmount.Set(Mathf.Max(0f, InternalChargeAmount), smi, false);
			smi.sm.hasElectrobank.Set(HasElectrobank, smi, false);
			smi.UpdateMeter();
		}
	}

	/// <summary>
	/// Lifecycle hooks & throttled state caches for DLC3 Bionic sync.
	/// Wire ResetOnLevelLoad() into GamePatch/Session reset and SendJoinSnapshot(clientId) into join ready flow.
	/// </summary>
	public static class BionicSyncManager
	{
		private struct BatteryCacheEntry
		{
			public bool IsOnline;
			public int ChargedCount;
			public int DepletedCount;
			public byte OfflineSubstate;
		}

		private struct ElectrobankCacheEntry
		{
			public float Charge;
			public float Health;
			public float Lifetime;
			public float LastSendTime;
		}

		private struct ChargerCacheEntry
		{
			public float Charge;
			public bool HasBank;
			public float LastSendTime;
		}

		private static readonly Dictionary<int, BatteryCacheEntry> _batteryCache = new Dictionary<int, BatteryCacheEntry>();
		private static readonly Dictionary<int, ElectrobankCacheEntry> _bankCache = new Dictionary<int, ElectrobankCacheEntry>();
		private static readonly Dictionary<int, ChargerCacheEntry> _chargerCache = new Dictionary<int, ChargerCacheEntry>();

		private static readonly FieldInfo BankCurrentHealthField = AccessTools.Field(typeof(Electrobank), "currentHealth");
		private static readonly FieldInfo BankLifetimeField = AccessTools.Field(typeof(SelfChargingElectrobank), "lifetimeRemaining");

		public static void ResetOnLevelLoad()
		{
			_batteryCache.Clear();
			_bankCache.Clear();
			_chargerCache.Clear();
		}

		public static void SendJoinSnapshot(ulong clientId)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;

			try
			{
				if (global::Components.LiveMinionIdentities != null)
				{
					foreach (var minion in global::Components.LiveMinionIdentities.Items)
					{
						if (minion == null || minion.gameObject == null)
							continue;
						var nid = minion.gameObject.GetComponent<NetworkIdentity>();
						if (nid == null || nid.NetId == 0)
							continue;

						var batterySmi = minion.gameObject.GetSMI<BionicBatteryMonitor.Instance>();
						if (batterySmi != null)
						{
							PacketSender.SendToPlayer(clientId, BuildBatteryPacket(nid.NetId, batterySmi));
						}

						var upgradeSmi = minion.gameObject.GetSMI<BionicUpgradesMonitor.Instance>();
						if (upgradeSmi != null)
						{
							var snap = BuildUpgradeSnapshotPacket(nid.NetId, upgradeSmi);
							if (snap != null)
								PacketSender.SendToPlayer(clientId, snap);
						}
					}
				}

				var banks = UnityEngine.Object.FindObjectsByType<Electrobank>(FindObjectsInactive.Include, FindObjectsSortMode.None);
				for (int i = 0; i < banks.Length; i++)
				{
					var bank = banks[i];
					if (bank == null || bank.gameObject == null)
						continue;
					var nid = bank.gameObject.GetComponent<NetworkIdentity>();
					if (nid == null || nid.NetId == 0)
						continue;
					PacketSender.SendToPlayer(clientId, BuildElectrobankPacket(nid.NetId, bank));
				}

				foreach (var nid in NetworkIdentityRegistry.AllIdentities)
				{
					if (nid == null || nid.NetId == 0 || nid.gameObject == null)
						continue;
					var chargerSmi = nid.gameObject.GetSMI<ElectrobankCharger.Instance>();
					if (chargerSmi != null && chargerSmi.sm != null)
					{
						PacketSender.SendToPlayer(clientId, new ElectrobankChargerStatePacket
						{
							NetId = nid.NetId,
							Cell = Grid.PosToCell(nid.gameObject),
							InternalChargeAmount = chargerSmi.sm.internalChargeAmount.Get(chargerSmi),
							HasElectrobank = chargerSmi.sm.hasElectrobank.Get(chargerSmi),
						});
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[BionicSyncManager] SendJoinSnapshot({clientId}) error: {ex.Message}");
			}
		}

		internal static BionicBatterySyncPacket BuildBatteryPacket(int netId, BionicBatteryMonitor.Instance smi)
		{
			return new BionicBatterySyncPacket
			{
				NetId = netId,
				IsOnline = smi.IsOnline,
				ChargedCount = smi.ChargedElectrobankCount,
				DepletedCount = smi.DepletedElectrobankCount,
				OfflineSubstate = BionicBatterySyncPacket.ComputeOfflineSubstate(smi),
			};
		}

		internal static void BroadcastBatteryIfChanged(BionicBatteryMonitor.Instance smi)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || smi == null || smi.gameObject == null)
				return;

			var nid = smi.gameObject.GetComponent<NetworkIdentity>();
			if (nid == null || nid.NetId == 0)
				return;

			var entry = new BatteryCacheEntry
			{
				IsOnline = smi.IsOnline,
				ChargedCount = smi.ChargedElectrobankCount,
				DepletedCount = smi.DepletedElectrobankCount,
				OfflineSubstate = BionicBatterySyncPacket.ComputeOfflineSubstate(smi),
			};

			if (_batteryCache.TryGetValue(nid.NetId, out var prev)
				&& prev.IsOnline == entry.IsOnline
				&& prev.ChargedCount == entry.ChargedCount
				&& prev.DepletedCount == entry.DepletedCount
				&& prev.OfflineSubstate == entry.OfflineSubstate)
			{
				return;
			}

			_batteryCache[nid.NetId] = entry;
			PacketSender.SendToAllClients(new BionicBatterySyncPacket
			{
				NetId = nid.NetId,
				IsOnline = entry.IsOnline,
				ChargedCount = entry.ChargedCount,
				DepletedCount = entry.DepletedCount,
				OfflineSubstate = entry.OfflineSubstate,
			});
		}

		internal static BionicUpgradeSlotPacket BuildUpgradeSnapshotPacket(int minionNetId, BionicUpgradesMonitor.Instance smi)
		{
			if (smi == null || smi.upgradeComponentSlots == null)
				return null;

			int len = Math.Min(smi.upgradeComponentSlots.Length, BionicUpgradeSlotPacket.MaxSlots);
			var entries = new BionicUpgradeSlotPacket.SlotSnapshotEntry[len];
			for (int i = 0; i < len; i++)
			{
				var slot = smi.upgradeComponentSlots[i];
				int boosterNetId = 0;
				string boosterTag = string.Empty;
				bool hasInstalled = slot != null && slot.HasUpgradeInstalled;
				if (hasInstalled)
				{
					var comp = slot.installedUpgradeComponent;
					if (comp != null && comp.gameObject != null)
					{
						var bnid = comp.gameObject.GetComponent<NetworkIdentity>();
						if (bnid != null)
							boosterNetId = bnid.NetId;
						boosterTag = comp.PrefabID().Name;
					}
					else if (slot.InstalledUpgradeID.IsValid)
					{
						boosterTag = slot.InstalledUpgradeID.Name;
					}
				}

				entries[i] = new BionicUpgradeSlotPacket.SlotSnapshotEntry
				{
					SlotIndex = (byte)i,
					IsLocked = slot != null && slot.IsLocked,
					HasInstalled = hasInstalled,
					BoosterNetId = boosterNetId,
					BoosterPrefabTag = boosterTag,
				};
			}

			return new BionicUpgradeSlotPacket
			{
				MinionNetId = minionNetId,
				Op = (byte)BionicUpgradeSlotOp.FullSnapshot,
				SnapshotSlots = entries,
			};
		}

		internal static ElectrobankStatePacket BuildElectrobankPacket(int netId, Electrobank bank)
		{
			float health = BankCurrentHealthField != null ? (float)BankCurrentHealthField.GetValue(bank) : 10f;
			bool hasLifetime = bank is SelfChargingElectrobank;
			float lifetime = hasLifetime && BankLifetimeField != null ? (float)BankLifetimeField.GetValue(bank) : 0f;

			return new ElectrobankStatePacket
			{
				NetId = netId,
				Charge = bank.Charge,
				CurrentHealth = health,
				LifetimeRemaining = lifetime,
				HasLifetime = hasLifetime,
			};
		}

		internal static void BroadcastElectrobankIfChanged(Electrobank bank, bool force = false)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || bank == null || bank.gameObject == null)
				return;

			var nid = bank.gameObject.GetComponent<NetworkIdentity>();
			if (nid == null || nid.NetId == 0)
				return;

			float charge = bank.Charge;
			float health = BankCurrentHealthField != null ? (float)BankCurrentHealthField.GetValue(bank) : 10f;
			bool hasLifetime = bank is SelfChargingElectrobank;
			float lifetime = hasLifetime && BankLifetimeField != null ? (float)BankLifetimeField.GetValue(bank) : 0f;
			float now = Time.unscaledTime;

			if (!force && _bankCache.TryGetValue(nid.NetId, out var prev))
			{
				bool chargeDelta = Math.Abs(charge - prev.Charge) >= 6000f || (charge <= 0f && prev.Charge > 0f);
				bool healthDelta = Math.Abs(health - prev.Health) >= 0.05f;
				bool lifetimeDelta = hasLifetime && Math.Abs(lifetime - prev.Lifetime) >= 30f;
				bool minIntervalOk = now - prev.LastSendTime >= 0.25f;
				if (!(healthDelta || (minIntervalOk && (chargeDelta || lifetimeDelta))))
					return;
			}

			_bankCache[nid.NetId] = new ElectrobankCacheEntry
			{
				Charge = charge,
				Health = health,
				Lifetime = lifetime,
				LastSendTime = now,
			};

			PacketSender.SendToAllClients(new ElectrobankStatePacket
			{
				NetId = nid.NetId,
				Charge = charge,
				CurrentHealth = health,
				LifetimeRemaining = lifetime,
				HasLifetime = hasLifetime,
			});
		}

		internal static void BroadcastChargerIfChanged(ElectrobankCharger.Instance smi, bool force = false)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || smi == null || smi.sm == null || smi.gameObject == null)
				return;

			var nid = smi.gameObject.AddOrGet<NetworkIdentity>();
			if (nid.NetId == 0)
				nid.RegisterIdentity();
			if (nid.NetId == 0)
				return;

			float charge = smi.sm.internalChargeAmount.Get(smi);
			bool hasBank = smi.sm.hasElectrobank.Get(smi);
			float now = Time.unscaledTime;

			if (!force && _chargerCache.TryGetValue(nid.NetId, out var prev))
			{
				bool bankChanged = prev.HasBank != hasBank;
				bool chargeChanged = Math.Abs(charge - prev.Charge) >= 6000f || (charge <= 0f && prev.Charge > 0f);
				if (!bankChanged && (!chargeChanged || now - prev.LastSendTime < 0.4f))
					return;
			}

			_chargerCache[nid.NetId] = new ChargerCacheEntry
			{
				Charge = charge,
				HasBank = hasBank,
				LastSendTime = now,
			};

			PacketSender.SendToAllClients(new ElectrobankChargerStatePacket
			{
				NetId = nid.NetId,
				Cell = Grid.PosToCell(smi.gameObject),
				InternalChargeAmount = charge,
				HasElectrobank = hasBank,
			});
		}
	}
}
