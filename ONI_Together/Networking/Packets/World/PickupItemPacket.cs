using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Packets.Architecture;
using System.Collections.Generic;
using System.IO;
using Shared.Profiling;
using UnityEngine;
using static Storage;
using static Klei.AI.Attribute;
using Shared.Interfaces.Networking;

namespace ONI_Together.Networking.Packets.World
{
    /// <summary>
    /// Modified version of GroundItemPickedUpPacket
    /// </summary>
    public class PickupItemPacket : IPacket, IBulkablePacket
    {
        public int NetId;
        public float UnitsTaken;
        public float UnitsRemaining;
        public bool SourceRemains;

        public int MaxPackSize => 500;

        public uint IntervalMs => 250;

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();
            writer.Write(NetId);
            writer.Write(UnitsTaken);
            writer.Write(UnitsRemaining);
            writer.Write(SourceRemains);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();
            NetId = reader.ReadInt32();
            UnitsTaken = reader.ReadSingle();
            UnitsRemaining = reader.ReadSingle();
            SourceRemains = reader.ReadBoolean();
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();

            if (MultiplayerSession.IsHost)
                return;

            // Exists() first: an item that is not here is no failed lookup for this packet. A client destroys what a
            // duplicant carries (it shows a carry visual), and this packet is bulked (250 ms) while StorageItemPacket
            // goes out at once, so the host keeps naming items this side has already let go (832 of the client's
            // 8,743 registry "lookup failures" on 2026-12-15; one Carbon stack was still being named half an hour on).
            if (!NetworkIdentityRegistry.Exists(NetId) || !NetworkIdentityRegistry.TryGetComponent<Pickupable>(NetId, out var pickupable))
                return; // skip

            // Never destroy living critters (e.g. wrangled critters) on pickup.
            if (pickupable.TryGetComponent<CreatureBrain>(out var brain) || pickupable.TryGetComponent<Baggable>(out var baggable))
                return;

            DisplayFX(pickupable.gameObject);

            if (SourceRemains)
            {
                var primaryElement = pickupable.GetComponent<PrimaryElement>();
                if (primaryElement != null && UnitsRemaining > 0f)
                {
                    primaryElement.Units = UnitsRemaining;
                    if (pickupable.storage != null && !pickupable.storage.IsNullOrDestroyed())
                    {
                        pickupable.storage.Trigger((int)GameHashes.OnStorageChange, pickupable.gameObject);
                        BuildingMeterVisualSyncManager.RefreshStorageBackedMeters(pickupable.storage.gameObject);
                    }
                }
            }
            else if (pickupable.storage == null)
            {
                // PickupItemPacket is bulked (250ms), whereas StorageItemPacket is sent immediately.
                // If this item has already been placed into a destination building Storage (or SuitLocker)
                // by an earlier StorageItemPacket, do NOT destroy it out of that storage.
                Utils.DestroyReplicatedItem(pickupable.gameObject);
            }
        }

        public void DisplayFX(GameObject go)
        {
            if (PopFXManager.Instance == null)
                return;

            PrimaryElement component = go.GetComponent<PrimaryElement>();
            if (component == null)
                return;

            LocString locString = global::STRINGS.UI.PICKEDUP;
            Transform target_transform = go.transform;
            Vector3 offset = Vector3.zero;

            float taken = UnitsTaken > 0f ? UnitsTaken : component.Units;
            string text = Assets.IsTagCountable(go.PrefabID())
                ? string.Format(locString, Mathf.Max(1, Mathf.RoundToInt(taken)), go.GetProperName())
                : string.Format(locString, GameUtil.GetFormattedMass(taken * component.MassPerUnit), go.GetProperName());
            PopFXManager.Instance.SpawnFX(Def.GetUISprite(go).first, PopFXManager.Instance.sprite_Plus, text, target_transform, offset);
        }
    }
}
