using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using System.Security.Principal;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World.SideScreen
{
	/// <summary>
	/// Generic sync helpers for Side Screen UI components.
	/// Used by all side screen patches to send building config packets.
	/// </summary>
	public static class SideScreenSyncHelper
	{
		public static void SyncSliderChange(Component target, float value, int sliderIndex = 0)
		{
			if (target == null) return;
			SyncSliderChange(target.gameObject, value, sliderIndex);
		}

		public static void SyncSliderChange(GameObject target, float value, int sliderIndex = 0)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (target == null) return;

			var identity = target.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(target),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("Slider"),
				Value = value,
				ConfigType = BuildingConfigType.SliderIndex,
				SliderIndex = sliderIndex
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}

		public static void SendConfig(GameObject target, string configKey, float value = 0f, BuildingConfigType configType = BuildingConfigType.Float, string stringValue = "", int sliderIndex = 0)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (target == null) return;

			var identity = target.AddOrGet<NetworkIdentity>();
			if (identity.NetId == 0)
				identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(target),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32(configKey),
				Value = value,
				ConfigType = configType,
				SliderIndex = sliderIndex,
				StringValue = stringValue ?? string.Empty
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}

		public static void SyncThresholdChange(GameObject target, float value)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (target == null) return;

			var identity = target.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(target),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("Threshold"),
				Value = value,
				ConfigType = BuildingConfigType.Float
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}

		public static void SyncThresholdDirection(GameObject target, bool activateAbove)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (target == null) return;

			var identity = target.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(target),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("ThresholdDir"),
				Value = activateAbove ? 1f : 0f,
				ConfigType = BuildingConfigType.Boolean
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}

		public static void SyncCheckboxChange(GameObject target, bool value)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (target == null) return;

			var identity = target.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(target),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("Checkbox"),
				Value = value ? 1f : 0f,
				ConfigType = BuildingConfigType.Boolean
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}

		public static void SyncCapacityChange(GameObject target, float value)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (target == null) return;

			var identity = target.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(target),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("Capacity"),
				Value = value,
				ConfigType = BuildingConfigType.Float
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}

		public static void SyncDoorState(GameObject target, Door.ControlState state)
		{
			using var _ = Profiler.Scope();

			if (BuildingConfigPacket.IsApplyingPacket) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (target == null) return;

			var identity = target.GetNetIdentity();
			if (identity == null || identity.NetId == 0)
				return;

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(target),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("DoorState"),
				Value = (float)(int)state,
				ConfigType = BuildingConfigType.Float
			};

			if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
			else PacketSender.SendToHost(packet);
		}

		public static void SyncDoorStateComplete(GameObject target, Door.ControlState state)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHostInSession) return;
			if (target == null) return;

			var identity = target.GetNetIdentity();
			if (identity == null || identity.NetId == 0)
				return;

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(target),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("DoorStateComplete"),
				Value = (float)(int)state,
				ConfigType = BuildingConfigType.Float
			};

			PacketSender.SendToAllClients(packet);
		}

		public static void SyncDoorOpenState(GameObject target, bool isOpen)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.IsHostInSession) return;
			if (target == null) return;

			var identity = target.GetExistingNetIdentity();
			if (identity == null || identity.NetId == 0)
				return;

			var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(target),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("DoorOpenState"),
				Value = isOpen ? 1f : 0f,
				ConfigType = BuildingConfigType.Boolean
			};

			PacketSender.SendToAllClients(packet);
		}

        public static void SyncQueueToggleable(GameObject target, bool expectedQueue)
        {
	        using var _ = Profiler.Scope();

            if (BuildingConfigPacket.IsApplyingPacket) return;
            if (!MultiplayerSession.InActiveSession) return;
            if (target == null) return;

            var identity = target.AddOrGet<NetworkIdentity>();
            identity.RegisterIdentity();

            var packet = new BuildingConfigPacket
            {
                NetId = identity.NetId,
                Cell = Grid.PosToCell(target),
                ConfigHash = Shared.Helpers.DeterministicHash.Hash32("QueueToggleable"),
                Value = expectedQueue ? 1f : 0f,
                ConfigType = BuildingConfigType.Boolean
            };

            DebugConsole.Log($"[SideScreenSyncHelper.SyncQueueToggleable] Sending packet: ConfigHash={packet.ConfigHash}, Value={packet.Value}");

            if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
            else PacketSender.SendToHost(packet);
        }

        public static void SyncToggleableState(GameObject target, bool buildingEnabled)
        {
	        using var _ = Profiler.Scope();

            if (BuildingConfigPacket.IsApplyingPacket) return;
            if (!MultiplayerSession.InActiveSession) return;
            if (target == null) return;

            var identity = target.AddOrGet<NetworkIdentity>();
            identity.RegisterIdentity();

            var packet = new BuildingConfigPacket
			{
				NetId = identity.NetId,
				Cell = Grid.PosToCell(target),
				ConfigHash = Shared.Helpers.DeterministicHash.Hash32("ToggleableChange"),
				Value = buildingEnabled ? 1f : 0f,
				ConfigType = BuildingConfigType.Boolean
			};

            DebugConsole.Log($"[SideScreenSyncHelper.SyncToggleableState] Sending packet: ConfigHash={packet.ConfigHash}, Value={packet.Value}");

            // Only hosts sync building enabled state to clients
            if (MultiplayerSession.IsHost) PacketSender.SendToAllClients(packet);
		}
    }
}
