using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Synchronization;
using System.IO;
using Shared.Profiling;
using UnityEngine;
using TemplateClasses;

namespace ONI_Together.Networking.Packets.World
{
	public class WorldDamageSpawnResourcePacket : IPacket, IEventLanePacket
	{
		public static bool ProcessingIncoming;

		public int NetId;
		public Vector3 Position;
		public float Mass;
		public float Temperature;
		public ushort ElementIndex;
		public byte DiseaseIndex;
		public int DiseaseCount;

		public WorldDamageSpawnResourcePacket() { }

		public WorldDamageSpawnResourcePacket(int netId, Vector3 pos, float mass, float temp, ushort elementIdx, byte diseaseIdx, int diseaseCount)
		{
			using var _ = Profiler.Scope();

			NetId = netId;
			Position = pos;
			Mass = mass;
			Temperature = temp;
			ElementIndex = elementIdx;
			DiseaseIndex = diseaseIdx;
			DiseaseCount = diseaseCount;
		}

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(NetId);
			writer.Write(Position.x);
			writer.Write(Position.y);
			writer.Write(Position.z);
			writer.Write(Mass);
			writer.Write(Temperature);
			writer.Write(ElementIndex);
			writer.Write(DiseaseIndex);
			writer.Write(DiseaseCount);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			NetId = reader.ReadInt32();
			Position = new Vector3(
					reader.ReadSingle(),
					reader.ReadSingle(),
					reader.ReadSingle()
			);
			Mass = reader.ReadSingle();
			Temperature = reader.ReadSingle();
			ElementIndex = reader.ReadUInt16();
			DiseaseIndex = reader.ReadByte();
			DiseaseCount = reader.ReadInt32();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			// Already here (the reconciler or another packet already created it): check BEFORE
			// queueing in DeferredDrops so we never park an already-existing drop for 3s.
			bool removedWhileParked = !MultiplayerSession.IsHost && ONI_Together.Networking.Synchronization.DeferredDrops.ResolvePendingRemoval(NetId);
			if (!MultiplayerSession.IsHost && NetId != 0 && NetworkIdentityRegistry.Exists(NetId))
				return;

			// If the dig itself (DigCompletePacket) has not opened the cell yet, wait until it opens
			// so the drop is not entombed and folded back into the solid cell (DeferredDrops).
			if (DeferredDrops.DeferWhileSolid(this, Position))
				return;

			ProcessingIncoming = true;
			try
			{
				Element element = ElementLoader.elements[ElementIndex];

				InvokePlaySoundForSubstance(element, Position);

				float dropMass = Mass;
				if (dropMass <= 0f)
					return;

				GameObject dropped = element.substance.SpawnResource(Position, dropMass, Temperature, DiseaseIndex, DiseaseCount, prevent_merge: true);
				NetworkIdentity identity = dropped.GetComponent<NetworkIdentity>();
				identity.OverrideNetId(NetId);
				if (DebugConsole.VerboseEnabled)
					DebugConsole.LogVerbose($"[WorldDamageSpawnResourcePacket] Synchronized Network ID {NetId}");

				// First check GroundItemPickedUp, then PickupItem then StoreItem, TODO: Rope into 1 list
				if (removedWhileParked)
				{
					if (DebugConsole.VerboseEnabled)
						DebugConsole.LogVerbose($"[WorldDamageSpawnResourcePacket] Consumed pending ground-item pickup for NetId {NetId}");
					Utils.DestroyReplicatedItem(dropped);
					return;
				}

				Pickupable pickup = dropped.GetComponent<Pickupable>();
				if (pickup != null && pickup.GetMyWorld()?.worldInventory.IsReachable(pickup) == true)
				{
					PopFXManager.Instance.SpawnFX(
							PopFXManager.Instance.sprite_Resource,
							Mathf.RoundToInt(dropMass) + " " + element.name,
							dropped.transform
					);
				}
			}
			finally
			{
				ProcessingIncoming = false;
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
}
