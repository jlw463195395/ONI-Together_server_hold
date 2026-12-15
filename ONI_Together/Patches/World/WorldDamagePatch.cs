using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using System;
using System.Collections.Generic;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	[HarmonyPatch(typeof(WorldDamage), nameof(WorldDamage.OnDigComplete))]
	public static class WorldDamagePatch
	{
		private static readonly HashSet<int> PendingBackwallDigCells = new HashSet<int>();

		public static void ResetOnLevelLoad()
		{
			PendingBackwallDigCells.Clear();
		}

		internal static void NoteHostBackwallDig(int cell)
		{
			if (Grid.IsValidCell(cell))
				PendingBackwallDigCells.Add(cell);
		}

		[HarmonyPrefix]
		public static bool Prefix(int cell, float mass, float temperature, ushort element_idx, byte disease_idx, int disease_count)
		{
			using var _ = Profiler.Scope();

			// The host owns dig completion and sends the resulting drop explicitly.
			// Spawning here on a client as well creates a second copy of the resource.
			if (MultiplayerSession.IsClient)
				return false;

			try
			{
				OnDigCompletedUpdated(cell, mass, temperature, element_idx, disease_idx, disease_count);
				return false;
			}
			catch (Exception ex)
			{
				DebugConsole.LogError($"[WorldDamagePatch.Prefix] {ex}");
				return true;
			}
		}

		private static void OnDigCompletedUpdated(int cell, float mass, float temperature, ushort element_idx, byte disease_idx, int disease_count)
		{
			using var _ = Profiler.Scope();

			Vector3 vector = Grid.CellToPos(cell, CellAlignment.RandomInternal, Grid.SceneLayer.Ore);
			Element element = ElementLoader.elements[element_idx];
			Grid.Damage[cell] = 0f;
			InvokePlaySoundForSubstance(element, vector);
			//Instance.PlaySoundForSubstance(element, vector);
			// Broadcast the cell destruction authoritatively from the C++ Sim completion callback BEFORE
			// the resource drop packet so non-Diggable destruction (overpressure, AutoMiner, meteors) and
			// Diggable.OnStopWork races open the cell on clients immediately instead of timing out in DeferredDrops.
			bool isBackwall = PendingBackwallDigCells.Remove(cell);
			if (MultiplayerSession.IsHost && MultiplayerSession.InActiveSession && Grid.IsValidCell(cell))
			{
				PacketSender.SendToAllClients(new DigCompletePacket
				{
					Cell = cell,
					Mass = mass,
					Temperature = temperature,
					ElementIdx = element_idx,
					DiseaseIdx = disease_idx,
					DiseaseCount = disease_count,
					Backwall = isBackwall
				});
			}

			float num = mass * 0.5f;
			if (!(num <= 0f))
			{
				GameObject gameObject;
				PickupablePatches.SuppressSpawnBroadcastDepth++;
				try
				{
					gameObject = element.substance.SpawnResource(vector, num, temperature, disease_idx, disease_count);
				}
				finally
				{
					PickupablePatches.SuppressSpawnBroadcastDepth--;
				}
				NetworkIdentity networkIdentity = gameObject.GetComponent<NetworkIdentity>();

				Pickupable component = gameObject.GetComponent<Pickupable>();
				if (component != null && component.GetMyWorld() != null && component.GetMyWorld().worldInventory.IsReachable(component))
				{
					PopFXManager.Instance.SpawnFX(PopFXManager.Instance.sprite_Resource, Mathf.RoundToInt(num) + " " + element.name, gameObject.transform);
				}

				if (MultiplayerSession.IsHost)
				{
					// Bug-D: host-side NetId=0 race. SpawnResource should have triggered
					// OnSpawn→RegisterIdentity synchronously, but some prefabs lack a
					// NetworkIdentity, or Grid.WidthInCells==0 during world-load skips
					// registration. Force a registration retry, then skip the send if
					// we still don't have a valid NetId — otherwise clients receive a
					// packet keyed to 0 and every subsequent pickup/update never matches.
					if (networkIdentity == null)
					{
						DebugConsole.LogWarning($"[WorldDamagePatch] spawned ore '{gameObject.name}' has no NetworkIdentity; skipping sync");
					}
					else
					{
						if (networkIdentity.NetId == 0)
							networkIdentity.RegisterIdentity();

						if (networkIdentity.NetId == 0)
						{
							DebugConsole.LogWarning($"[WorldDamagePatch] NetId still 0 after RegisterIdentity for '{gameObject.name}'; skipping spawn sync (client will be short one item)");
						}
						else
						{
							var packet = new WorldDamageSpawnResourcePacket
							{
								NetId = networkIdentity.NetId,
								Position = vector,
								Mass = num,
								Temperature = temperature,
								ElementIndex = element_idx,
								DiseaseIndex = disease_idx,
								DiseaseCount = disease_count
							};

							networkIdentity.AnnouncedToClients = true;
							networkIdentity.SuppressNextOnSpawnBroadcast = true;
							PacketSender.SendToAllClients(packet);
							if (DebugConsole.VerboseEnabled)
								DebugConsole.LogVerbose("Sent spawn resource packet with netid " + networkIdentity.NetId);
						}
					}
				}
			}
		}

		private static readonly System.Action<WorldDamage, Element, Vector3> CachedPlaySound = CreatePlaySoundDelegate();

		private static System.Action<WorldDamage, Element, Vector3> CreatePlaySoundDelegate()
		{
			var method = typeof(WorldDamage).GetMethod("PlaySoundForSubstance", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
			if (method == null)
			{
				DebugConsole.LogWarning("[Multiplayer] Could not find PlaySoundForSubstance via reflection.");
				return null;
			}
			return (System.Action<WorldDamage, Element, Vector3>)System.Delegate.CreateDelegate(
				typeof(System.Action<WorldDamage, Element, Vector3>), method);
		}

		private static void InvokePlaySoundForSubstance(Element element, Vector3 position)
		{
			using var _ = Profiler.Scope();

			var worldDamage = WorldDamage.Instance;
			if (worldDamage == null || CachedPlaySound == null)
				return;

			CachedPlaySound(worldDamage, element, position);
		}
	}

	/// <summary>
	/// Host: records cells where a DLC5 natural backwall dig was queued so the subsequent
	/// C++ Sim WorldDamage.OnDigComplete callback tags DigCompletePacket.Backwall = true.
	/// </summary>
	[HarmonyPatch(typeof(SimMessages), nameof(SimMessages.Dig), new[] { typeof(int), typeof(int), typeof(bool), typeof(bool) })]
	internal static class SimMessages_Dig_BackwallTrackPatch
	{
		private static void Postfix(int gameCell, bool skipEvent, bool backwall)
		{
			if (backwall && !skipEvent && MultiplayerSession.IsHostInSession)
				WorldDamagePatch.NoteHostBackwallDig(gameCell);
		}
	}

	/// <summary>
	/// Host: mirrors DLC5 natural backwall phase transitions / direct data updates to clients.
	/// </summary>
	[HarmonyPatch(typeof(SimMessages), nameof(SimMessages.SetBackwallData), new[] { typeof(int), typeof(ushort), typeof(float), typeof(float) })]
	internal static class SimMessages_SetBackwallData_HostSyncPatch
	{
		private static void Postfix(int cell, ushort elemIdx, float mass, float temperature)
		{
			if (!MultiplayerSession.IsHostInSession || BackwallSyncPacket.IsApplying || !Grid.IsValidCell(cell)
				|| ONI_Together.SharedUniverse.LiveWorldSwapGuard.ShouldSuppressCell(cell))
				return;

			PacketSender.SendToAllClients(new BackwallSyncPacket
			{
				Cell = cell,
				ElementIdx = elemIdx,
				Mass = mass,
				Temperature = temperature
			});
		}
	}

	/// <summary>
	/// Client: keeps BackwallManager's live sim data pointers updated while suppressing local
	/// backwall phase transitions that would call SimMessages.SetBackwallData / AddRemoveSubstance
	/// or spawn ghost debris via Substance.SpawnResource.
	/// </summary>
	[HarmonyPatch(typeof(BackwallManager), nameof(BackwallManager.UpdateFromSim))]
	internal static class BackwallManager_UpdateFromSim_ClientPatch
	{
		private static unsafe bool Prefix(Sim.GameDataUpdate* data)
		{
			if (MultiplayerSession.InActiveSession && MultiplayerSession.IsClient && data != null)
				data->numBackwallShouldTransitionInfos = 0;
			return true;
		}
	}
}
