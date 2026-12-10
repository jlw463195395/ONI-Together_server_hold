using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	public enum PrinterceptorActionKind : byte
	{
		Intercept = 0,
		Unlock = 1,
		Print = 2,
		CompleteStory = 3,
	}

	/// <summary>
	/// Client -> Host authoritative RPC for DLC4 HijackedHeadquarters (Printerceptor) actions:
	/// Intercept, UnlockPrinterceptor, Print (event 1816718186 with SelectedTag), CompleteStory.
	/// </summary>
	public class PrinterceptorActionPacket : IPacket
	{
		public int NetId;
		public int Cell;
		public byte Action;
		public string SelectedTag = string.Empty;

		private static readonly FieldInfo ScreenSelectedTagField =
			AccessTools.Field(typeof(PrinterceptorScreen), "<selectedEntityTag>k__BackingField");
		private static readonly FieldInfo StorageField =
			AccessTools.Field(typeof(HijackedHeadquarters.Instance), "m_storage");

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Cell);
			writer.Write(Action);
			writer.Write(SelectedTag ?? string.Empty);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			Action = reader.ReadByte();
			SelectedTag = reader.ReadString() ?? string.Empty;
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsHostInSession)
				return;

			var smi = PrinterceptorSyncManager.ResolvePrinterceptor(NetId, Cell);
			if (smi == null || smi.sm == null)
				return;

			try
			{
				var kind = (PrinterceptorActionKind)Action;
				switch (kind)
				{
					case PrinterceptorActionKind.Intercept:
						smi.Intercept();
						PrinterceptorSyncManager.BroadcastState(smi);
						break;

					case PrinterceptorActionKind.Unlock:
						smi.UnlockPrinterceptor();
						PrinterceptorSyncManager.BroadcastState(smi);
						break;

					case PrinterceptorActionKind.Print:
						HandleHostPrint(smi, SelectedTag);
						break;

					case PrinterceptorActionKind.CompleteStory:
						smi.CompleteStory(null);
						PrinterceptorSyncManager.BroadcastState(smi);
						break;
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[PrinterceptorActionPacket] Host action {Action} failed for NetId={NetId}: {ex.Message}");
			}
		}

		private static void HandleHostPrint(HijackedHeadquarters.Instance smi, string selectedTagName)
		{
			if (string.IsNullOrEmpty(selectedTagName))
				return;

			var tag = new Tag(selectedTagName);
			if (Assets.GetPrefab(tag) == null)
				return;

			int charges = smi.sm.interceptCharges.Get(smi);
			if (charges < HijackedHeadquarters.MAX_INTERCEPT_CHARGES)
				return;

			int printCount = 0;
			if (smi.printCounts != null)
				smi.printCounts.TryGetValue(tag, out printCount);

			var storage = StorageField?.GetValue(smi) as Storage ?? smi.gameObject.GetComponent<Storage>();
			if (storage == null)
				return;

			float cost = HijackedHeadquartersConfig.GetDataBankCost(tag, printCount);
			if (storage.GetAmountAvailable(DatabankHelper.ID) < cost)
				return;

			// Queue per-instance override tag so ConsumeDatabanksForSelectedEntity and PrintSelectedEntity
			// work safely even if PrinterceptorScreen.Instance is null or showing another item on host.
			PrinterceptorSyncManager.SetPendingPrintTag(smi, tag);

			// Also set backing field on PrinterceptorScreen.Instance when present so any vanilla
			// CanAffordSelectedEntity() / UI reads match the client's chosen tag.
			if (PrinterceptorScreen.Instance != null && ScreenSelectedTagField != null)
				ScreenSelectedTagField.SetValue(PrinterceptorScreen.Instance, tag);

			smi.Trigger(1816718186, null);
			PrinterceptorSyncManager.BroadcastState(smi);
		}
	}

	/// <summary>
	/// Host -> Client state sync for DLC4 HijackedHeadquarters (Printerceptor).
	/// </summary>
	public class PrinterceptorStatePacket : IPacket
	{
		public const int MaxPrintCountEntries = 512;
		public static bool IsApplying { get; private set; }

		public int NetId;
		public int Cell;
		public int InterceptCharges;
		public bool PasscodeUnlocked;
		public bool HasBeenCompleted;
		public string[] PrintCountTags;
		public int[] PrintCountValues;

		private static readonly MethodInfo UpdateStatusItemsMethod =
			AccessTools.Method(typeof(HijackedHeadquarters.Instance), "UpdateStatusItems");

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Cell);
			writer.Write(InterceptCharges);
			writer.Write(PasscodeUnlocked);
			writer.Write(HasBeenCompleted);

			int count = (PrintCountTags != null && PrintCountValues != null)
				? Math.Min(Math.Min(PrintCountTags.Length, PrintCountValues.Length), MaxPrintCountEntries)
				: 0;
			writer.Write(count);
			for (int i = 0; i < count; i++)
			{
				writer.Write(PrintCountTags[i] ?? string.Empty);
				writer.Write(PrintCountValues[i]);
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			InterceptCharges = reader.ReadInt32();
			PasscodeUnlocked = reader.ReadBoolean();
			HasBeenCompleted = reader.ReadBoolean();

			int count = reader.ReadInt32();
			if (count < 0 || count > MaxPrintCountEntries)
			{
				DebugConsole.LogWarning($"[PrinterceptorStatePacket] Invalid printCounts length {count}; clamping.");
				PrintCountTags = Array.Empty<string>();
				PrintCountValues = Array.Empty<int>();
				return;
			}

			PrintCountTags = new string[count];
			PrintCountValues = new int[count];
			for (int i = 0; i < count; i++)
			{
				PrintCountTags[i] = reader.ReadString() ?? string.Empty;
				PrintCountValues[i] = reader.ReadInt32();
			}
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient)
				return;

			var smi = PrinterceptorSyncManager.ResolvePrinterceptor(NetId, Cell);
			if (smi == null || smi.sm == null)
				return;

			IsApplying = true;
			try
			{
				smi.sm.interceptCharges.Set(Mathf.Clamp(InterceptCharges, 0, HijackedHeadquarters.MAX_INTERCEPT_CHARGES), smi, false);
				smi.sm.passcodeUnlocked.Set(PasscodeUnlocked, smi, false);
				smi.sm.hasBeenCompleted.Set(HasBeenCompleted, smi, false);

				if (smi.printCounts == null)
					smi.printCounts = new Dictionary<Tag, int>();
				smi.printCounts.Clear();
				if (PrintCountTags != null && PrintCountValues != null)
				{
					int len = Math.Min(PrintCountTags.Length, PrintCountValues.Length);
					for (int i = 0; i < len; i++)
					{
						if (!string.IsNullOrEmpty(PrintCountTags[i]))
							smi.printCounts[new Tag(PrintCountTags[i])] = Math.Max(0, PrintCountValues[i]);
					}
				}

				if (HasBeenCompleted)
					smi.ChangeUIDescriptionToCompleted();

				smi.UpdateMeter();
				UpdateStatusItemsMethod?.Invoke(smi, null);
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[PrinterceptorStatePacket] Apply failed for NetId={NetId}: {ex.Message}");
			}
			finally
			{
				IsApplying = false;
			}
		}
	}

	/// <summary>
	/// Lifecycle manager & host print-tag override registry for DLC4 Printerceptor.
	/// </summary>
	public static class PrinterceptorSyncManager
	{
		private static readonly Dictionary<int, Tag> _pendingHostPrintTags = new Dictionary<int, Tag>();

		public static void ResetOnLevelLoad()
		{
			_pendingHostPrintTags.Clear();
		}

		public static void SendJoinSnapshot(ulong clientId)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;

			try
			{
				var instGo = HijackedHeadquarters.Instance.PrinterceptorInstance;
				if (instGo != null && !instGo.IsNullOrDestroyed())
				{
					var smi = instGo.GetSMI<HijackedHeadquarters.Instance>();
					if (smi != null)
					{
						var pkt = BuildStatePacket(smi);
						if (pkt != null)
							PacketSender.SendToPlayer(clientId, pkt);
					}
				}

				foreach (var nid in NetworkIdentityRegistry.AllIdentities)
				{
					if (nid == null || nid.gameObject == null || nid.gameObject == instGo)
						continue;
					var smi = nid.gameObject.GetSMI<HijackedHeadquarters.Instance>();
					if (smi != null)
					{
						var pkt = BuildStatePacket(smi);
						if (pkt != null)
							PacketSender.SendToPlayer(clientId, pkt);
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[PrinterceptorSyncManager] SendJoinSnapshot({clientId}) error: {ex.Message}");
			}
		}

		internal static void SetPendingPrintTag(HijackedHeadquarters.Instance smi, Tag tag)
		{
			if (smi == null || smi.gameObject == null)
				return;
			_pendingHostPrintTags[smi.gameObject.GetInstanceID()] = tag;
		}

		internal static bool TryPeekPendingPrintTag(HijackedHeadquarters.Instance smi, out Tag tag)
		{
			tag = Tag.Invalid;
			if (smi == null || smi.gameObject == null)
				return false;
			return _pendingHostPrintTags.TryGetValue(smi.gameObject.GetInstanceID(), out tag) && tag.IsValid;
		}

		internal static bool TryConsumePendingPrintTag(HijackedHeadquarters.Instance smi, out Tag tag)
		{
			tag = Tag.Invalid;
			if (smi == null || smi.gameObject == null)
				return false;
			int id = smi.gameObject.GetInstanceID();
			if (_pendingHostPrintTags.TryGetValue(id, out tag))
			{
				_pendingHostPrintTags.Remove(id);
				return tag.IsValid;
			}
			return false;
		}

		internal static HijackedHeadquarters.Instance ResolvePrinterceptor(int netId, int cell)
		{
			GameObject go = null;
			if (netId != 0)
				NetworkIdentityRegistry.TryGetGameObject(netId, out go);
			if (go == null && Grid.IsValidCell(cell))
				go = Grid.Objects[cell, (int)ObjectLayer.Building];
			if (go == null && HijackedHeadquarters.Instance.PrinterceptorInstance != null)
				go = HijackedHeadquarters.Instance.PrinterceptorInstance;
			return go != null ? go.GetSMI<HijackedHeadquarters.Instance>() : null;
		}

		internal static PrinterceptorStatePacket BuildStatePacket(HijackedHeadquarters.Instance smi)
		{
			if (smi == null || smi.sm == null || smi.gameObject == null)
				return null;

			var nid = smi.gameObject.AddOrGet<NetworkIdentity>();
			if (nid.NetId == 0)
				nid.RegisterIdentity();

			var tags = new List<string>();
			var counts = new List<int>();
			if (smi.printCounts != null)
			{
				foreach (var kv in smi.printCounts)
				{
					if (tags.Count >= PrinterceptorStatePacket.MaxPrintCountEntries)
						break;
					tags.Add(kv.Key.Name);
					counts.Add(kv.Value);
				}
			}

			return new PrinterceptorStatePacket
			{
				NetId = nid.NetId,
				Cell = Grid.PosToCell(smi.gameObject),
				InterceptCharges = smi.sm.interceptCharges.Get(smi),
				PasscodeUnlocked = smi.sm.passcodeUnlocked.Get(smi),
				HasBeenCompleted = smi.sm.hasBeenCompleted.Get(smi),
				PrintCountTags = tags.ToArray(),
				PrintCountValues = counts.ToArray(),
			};
		}

		internal static void BroadcastState(HijackedHeadquarters.Instance smi)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers)
				return;
			var pkt = BuildStatePacket(smi);
			if (pkt != null)
				PacketSender.SendToAllClients(pkt);
		}
	}
}
