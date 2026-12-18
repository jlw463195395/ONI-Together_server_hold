using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.World.Handlers;
using ONI_Together.DebugTools;
using System.Collections.Generic;
using System.IO;
using UnityEngine;
using HarmonyLib;
using Shared.Profiling;
using System.Security.Principal;
using ONI_Together.Misc;

namespace ONI_Together.Networking.Packets.World
{
	public enum BuildingConfigType : byte
	{
		Float = 0,      // Standard float value (valve flow, thresholds)
		Boolean = 1,    // Checkbox values
		SliderIndex = 2, // Slider with index (for multi-slider controls)
		RecipeQueue = 3, // Fabricator recipe queue (ConfigHash = recipe ID hash, Value = count)
		String = 4       // String value (tag names, text fields)
	}

	public class BuildingConfigPacket : IPacket
	{
		private ulong Sender; // Who triggered this
		public int NetId;
		public int Cell; // Deterministic location-based identification
		public int ConfigHash; // Hash of the property name (e.g. "Threshold", "Logic")
		/// <summary>Protocol 39: host native frame (SimEdge.HostFrame) at send; 0 from clients.</summary>
		public uint HostFrame;
		public float Value;
		public BuildingConfigType ConfigType = BuildingConfigType.Float;
		public int SliderIndex = 0; // For ISliderControl multi-sliders
		public string StringValue = ""; // For tag names and text fields

		public static bool IsApplyingPacket = false;
		internal static readonly int UprootPlantHash = Shared.Helpers.DeterministicHash.Hash32("UprootPlant");
		internal static readonly int CancelUprootPlantHash = Shared.Helpers.DeterministicHash.Hash32("CancelUprootPlant");
		internal static readonly int EmptyConduitHash = Shared.Helpers.DeterministicHash.Hash32(AuthoritativeStateHandler.EmptyConduitKey);
		internal static readonly int EmptySolidConduitHash = Shared.Helpers.DeterministicHash.Hash32(AuthoritativeStateHandler.EmptySolidConduitKey);
		internal static readonly ObjectLayer[] CellFallbackLayers = new[]
		{
			ObjectLayer.Building,
			ObjectLayer.FoundationTile,
			ObjectLayer.Plants,
			ObjectLayer.LogicGate,
			ObjectLayer.LiquidConduitConnection,
			ObjectLayer.GasConduitConnection,
			ObjectLayer.SolidConduitConnection,
			ObjectLayer.WireConnectors,
			ObjectLayer.Backwall,
			ObjectLayer.AttachableBuilding,
			ObjectLayer.Gantry,
		};

		internal static readonly ObjectLayer[] UtilityFallbackLayers = new[]
		{
			ObjectLayer.LiquidConduit,
			ObjectLayer.GasConduit,
			ObjectLayer.SolidConduit,
			ObjectLayer.Wire,
			ObjectLayer.LogicWire,
		};

		internal static GameObject ResolveSpecialTarget(BuildingConfigPacket packet)
		{
			if (packet == null || !Grid.IsValidCell(packet.Cell))
				return null;
			if ((packet.ConfigHash == UprootPlantHash || packet.ConfigHash == CancelUprootPlantHash) && packet.NetId == 0)
				return UprootHandler.FindUprootableAtCell(packet.Cell)?.gameObject;
			if (packet.ConfigHash == EmptyConduitHash)
				return FindEmptyConduitAtCell(packet.Cell, packet.SliderIndex, solidOnly: false);
			if (packet.ConfigHash == EmptySolidConduitHash)
				return FindEmptyConduitAtCell(packet.Cell, (int)ObjectLayer.SolidConduit, solidOnly: true);
			return null;
		}
        
		// Delay refreshing because things like storage lockers cause lag
		private static float _lastRefreshTime = -999f;
        private const float REFRESH_COOLDOWN = 0.1f; // ~30 frames at 60fps, consistent regardless of FPS

        public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			Sender = NetworkConfig.GetLocalID();
			writer.Write(Sender);
			writer.Write(NetId);
			writer.Write(Cell);
			writer.Write(ConfigHash);
			writer.Write(Value);
			writer.Write((byte)ConfigType);
			writer.Write(SliderIndex);
			writer.Write(StringValue ?? "");
			// Protocol 39: the host's native frame number when the host sent it (door events order the door cells' data).
			HostFrame = MultiplayerSession.IsHost ? ONI_Together.Networking.Synchronization.SimEdge.HostFrame : 0u;
			writer.Write(HostFrame);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			Sender = reader.ReadUInt64();
			NetId = reader.ReadInt32();
			Cell = reader.ReadInt32();
			ConfigHash = reader.ReadInt32();
			Value = reader.ReadSingle();
			ConfigType = (BuildingConfigType)reader.ReadByte();
			SliderIndex = reader.ReadInt32();
			StringValue = reader.ReadString();
			HostFrame = reader.ReadUInt32();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			// We sent this ignore
			if (Sender == NetworkConfig.GetLocalID())
				return;

			// Drop config packets arriving while unloading/reloading a world (e.g. Quick-SL host reload).
			if (!Utils.IsInGame() || (MultiplayerSession.IsClient && GameClient.State != ONI_Together.Networking.States.ClientState.InGame))
				return;

			//DebugConsole.Log($"[BuildingConfigPacket] Received a config update packet. NetId={NetId}, Cell={Cell}");

			// UprootPlant / CancelUprootPlant packets target plants by Cell with NetId == 0. Never fall through to
			// ObjectLayer.Building or OverrideNetId(0) on a construction site sitting over the plant.
			if ((ConfigHash == UprootPlantHash || ConfigHash == CancelUprootPlantHash) && NetId == 0)
			{
				var uprootable = UprootHandler.FindUprootableAtCell(Cell);
				if (uprootable == null)
					return;

				bool wasApplying = IsApplyingPacket;
				IsApplyingPacket = true;
				try
				{
					ApplyConfig(uprootable.gameObject);
				}
				finally
				{
					IsApplyingPacket = wasApplying;
				}

				if (MultiplayerSession.IsHost)
					PacketSender.SendToAllExcluding(this, new HashSet<ulong> { MultiplayerSession.HostUserID, Sender });
				return;
			}

			// EmptyConduitMarked / EmptySolidConduitMarked target conduits on utility ObjectLayers (often co-located
			// inside a FoundationTile/Building). Never fall through to ObjectLayer.Building or
			// ObjectLayer.FoundationTile and corrupt a TileComplete's NetId.
			if (ConfigHash == EmptyConduitHash || ConfigHash == EmptySolidConduitHash)
			{
				bool isSolid = ConfigHash == EmptySolidConduitHash;
				GameObject conduitGo = null;
				if (NetId != 0 && NetworkIdentityRegistry.TryGet(NetId, out var conduitIdentity) && conduitIdentity != null &&
					conduitIdentity.gameObject != null &&
					(isSolid
						? conduitIdentity.gameObject.GetComponent<EmptySolidConduitWorkable>() != null
						: conduitIdentity.gameObject.GetComponent<EmptyConduitWorkable>() != null))
				{
					conduitGo = conduitIdentity.gameObject;
				}
				else
				{
					conduitGo = FindEmptyConduitAtCell(Cell, SliderIndex, solidOnly: isSolid);
					if (conduitGo != null && NetId != 0)
					{
						var existingId = conduitGo.GetComponent<NetworkIdentity>();
						if (!Shared.Sync.ConfigRekeyRules.ShouldRekey(
								MultiplayerSession.IsHost,
								NetIdHelper.GetDeterministicBuildingId(conduitGo) == NetId,
								existingId != null && existingId.NetId != 0))
						{
							// keep this conduit's NetId (see ConfigRekeyRules)
						}
						else if (existingId != null)
						{
							existingId.OverrideNetId(NetId);
						}
						else
						{
							existingId = conduitGo.AddOrGet<NetworkIdentity>();
							existingId.NetId = NetId;
							existingId.RegisterIdentity();
						}
					}
				}

				if (conduitGo == null)
					return;

				bool wasApplying = IsApplyingPacket;
				IsApplyingPacket = true;
				try
				{
					ApplyConfig(conduitGo);
					RefreshSideScreenIfOpen(conduitGo);
				}
				finally
				{
					IsApplyingPacket = wasApplying;
				}

				if (MultiplayerSession.IsHost)
					PacketSender.SendToAllExcluding(this, new HashSet<ulong> { MultiplayerSession.HostUserID, Sender });
				return;
			}

			NetworkIdentity identity = null;
			if (NetId != 0 && NetworkIdentityRegistry.Exists(NetId))
			{
				NetworkIdentityRegistry.TryGet(NetId, out identity);
			}

			if (identity != null)
			{
				bool wasApplying = IsApplyingPacket;
				IsApplyingPacket = true;
				try
				{
					ApplyConfig(identity.gameObject);
					RefreshSideScreenIfOpen(identity.gameObject);
				}
				finally
				{
					IsApplyingPacket = wasApplying;
				}

				// HOST RELAY: re-broadcast to the other clients (or all clients when client Prefix deferred apply).
				if (MultiplayerSession.IsHost)
				{
					var exclude = InteractionAndDlcHandler.NeedsEchoToSender(ConfigHash)
						? new HashSet<ulong> { MultiplayerSession.HostUserID }
						: new HashSet<ulong> { MultiplayerSession.HostUserID, Sender };
					PacketSender.SendToAllExcluding(this, exclude);
				}
				return;
			}

			// Cell fallback across building/conduit/logic/plant/utility layers:
			// Pass 1: exact deterministic NetId match across all layers (prevents co-located tiles from
			// stealing a pipe/wire BuildingHP packet).
			// Pass 2: handler probe across CellFallbackLayers then UtilityFallbackLayers.
			if (Grid.IsValidCell(Cell))
			{
				if (NetId != 0 && TryApplyCellFallback(CellFallbackLayers, requireExactNetId: true))
					return;
				if (NetId != 0 && TryApplyCellFallback(UtilityFallbackLayers, requireExactNetId: true))
					return;
				if (TryApplyCellFallback(CellFallbackLayers, requireExactNetId: false))
					return;
				if (TryApplyCellFallback(UtilityFallbackLayers, requireExactNetId: false))
					return;
			}

			DebugConsole.LogWarning($"[BuildingConfigPacket] FAILED to resolve entity for NetId {NetId} at Cell {Cell}");
		}

		private bool TryApplyCellFallback(ObjectLayer[] layers, bool requireExactNetId)
		{
			for (int i = 0; i < layers.Length; i++)
			{
				GameObject candidate = Grid.Objects[Cell, (int)layers[i]];
				if (candidate == null)
					continue;

				if (requireExactNetId && NetIdHelper.GetDeterministicBuildingId(candidate) != NetId)
					continue;

				bool handled = false;
				bool wasApplying = IsApplyingPacket;
				IsApplyingPacket = true;
				try
				{
					handled = BuildingConfigHandlerRegistry.TryHandle(candidate, this);
					if (handled)
						RefreshSideScreenIfOpen(candidate);
				}
				finally
				{
					IsApplyingPacket = wasApplying;
				}

				if (!handled)
					continue;

				if (NetId != 0 && !NetworkIdentityRegistry.Exists(NetId))
				{
					var current = candidate.GetComponent<NetworkIdentity>();
					if (Shared.Sync.ConfigRekeyRules.ShouldRekey(
							MultiplayerSession.IsHost,
							requireExactNetId,
							current != null && current.NetId != 0))
					{
						var candId = candidate.AddOrGet<NetworkIdentity>();
						candId.OverrideNetId(NetId);
					}
				}

				if (MultiplayerSession.IsHost)
				{
					var exclude = InteractionAndDlcHandler.NeedsEchoToSender(ConfigHash)
						? new HashSet<ulong> { MultiplayerSession.HostUserID }
						: new HashSet<ulong> { MultiplayerSession.HostUserID, Sender };
					PacketSender.SendToAllExcluding(this, exclude);
				}
				return true;
			}
			return false;
		}

        /// <summary>
        /// Applies the configuration to the target building.
        /// All handlers are now in the BuildingConfigHandlerRegistry.
        /// </summary>
        private void ApplyConfig(GameObject go)
		{
			using var _ = Profiler.Scope();

			if (go == null) return;

            // All handlers are now in the registry
            if (BuildingConfigHandlerRegistry.TryHandle(go, this))
			{
                return;
			}

			// Log unhandled configs for debugging
			DebugConsole.LogWarning($"[BuildingConfigPacket] Unhandled config: Hash={ConfigHash}, Type={ConfigType}, Value={Value}, String={StringValue} on {go.name}");
		}

		private static GameObject FindEmptyConduitAtCell(int cell, int preferredLayer, bool solidOnly = false)
		{
			if (!Grid.IsValidCell(cell))
				return null;

			if (solidOnly)
			{
				var solidObj = Grid.Objects[cell, (int)ObjectLayer.SolidConduit];
				return solidObj != null && solidObj.GetComponent<EmptySolidConduitWorkable>() != null ? solidObj : null;
			}

			if (preferredLayer == (int)ObjectLayer.LiquidConduit ||
				preferredLayer == (int)ObjectLayer.GasConduit)
			{
				var preferred = Grid.Objects[cell, preferredLayer];
				if (preferred != null && preferred.GetComponent<EmptyConduitWorkable>() != null)
					return preferred;
			}

			ObjectLayer[] conduitLayers =
			{
				ObjectLayer.LiquidConduit,
				ObjectLayer.GasConduit,
			};

			foreach (var layer in conduitLayers)
			{
				var obj = Grid.Objects[cell, (int)layer];
				if (obj != null && obj.GetComponent<EmptyConduitWorkable>() != null)
					return obj;
			}

			return null;
		}

        private void RefreshSideScreenIfOpen(GameObject go)
        {
            using var _ = Profiler.Scope();
            if (go == null) return;

            try
            {
                if (Utils.IsAnyTextInputFocused()) return;

                // Only consume the refresh cooldown when the target is actually open/selected so
                // background BuildingHP/StateMachine packets cannot starve the active SideScreen.
                if (ONI_Together.Patches.World.SideScreen.ReceptacleSideScreenSync.TryRefreshOpenSideScreen(go))
                    return;
                if (!go.TryGetComponent<KSelectable>(out var selectable) || SelectTool.Instance == null || SelectTool.Instance.selected != selectable)
                    return;

                if (Time.unscaledTime - _lastRefreshTime < REFRESH_COOLDOWN) return;
                _lastRefreshTime = Time.unscaledTime;

                SelectTool.Instance.Select(null, true);
                SelectTool.Instance.Select(selectable, true);
            }
            catch (System.Exception e)
            {
                DebugConsole.Log($"[BuildingConfigPacket] UI refresh failed: {e.Message}");
            }
        }
    }
}
