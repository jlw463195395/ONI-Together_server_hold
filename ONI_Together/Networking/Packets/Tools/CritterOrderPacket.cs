using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.World;
using Shared.Profiling;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.Networking.Packets.Tools
{
    /// <summary>
    /// Syncs attack (<see cref="FactionAlignment.SetPlayerTargeted"/>) and capture
    /// (<see cref="Capturable.MarkForCapture(bool, PrioritySetting, bool)"/>) orders by entity
    /// <see cref="NetId"/> so side-panel buttons and drag tools work reliably even when a moving
    /// critter's client/host cell differs by a tile or more.
    /// </summary>
    public class CritterOrderPacket : IPacket
    {
        public static bool ProcessingIncoming;

        public CritterOrderPayload Payload;

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();
            Payload.Write(writer);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();
            Payload = CritterOrderPayload.Read(reader);
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();

            if (!NetworkIdentityRegistry.TryGet(Payload.NetId, out var identity)
                || identity == null
                || identity.gameObject == null)
            {
                DebugConsole.LogWarning(
                    $"[CritterOrderPacket] NetId {Payload.NetId} not found (kind={Payload.Kind}, enabled={Payload.Enabled})");
                return;
            }

            var go = identity.gameObject;
            bool prevProcessing = ProcessingIncoming;
            bool prevPrioritize = PrioritizeStatePacket.IsApplying;
            ProcessingIncoming = true;
            PrioritizeStatePacket.IsApplying = true;
            try
            {
                switch (Payload.Kind)
                {
                    case CritterOrderKind.Attack:
                        ApplyAttack(go);
                        break;
                    case CritterOrderKind.Capture:
                        ApplyCapture(go);
                        break;
                }
            }
            finally
            {
                PrioritizeStatePacket.IsApplying = prevPrioritize;
                ProcessingIncoming = prevProcessing;
            }
        }

        private void ApplyAttack(GameObject go)
        {
            if (!go.TryGetComponent<FactionAlignment>(out var alignment) || alignment == null)
                return;

            if (Payload.Enabled)
            {
                if (alignment.Alignment == FactionManager.FactionID.Duplicant)
                    return;
                if (FactionManager.Instance != null
                    && FactionManager.Instance.GetDisposition(FactionManager.FactionID.Duplicant, alignment.Alignment)
                        == FactionManager.Disposition.Assist)
                    return;
            }

            alignment.SetPlayerTargeted(Payload.Enabled);

            if (Payload.Enabled && Payload.HasPriority && go.TryGetComponent<Prioritizable>(out var prioritizable))
            {
                var setting = new PrioritySetting(
                    (PriorityScreen.PriorityClass)Payload.PriorityClass,
                    Payload.PriorityValue);
                if (!prioritizable.GetMasterPriority().Equals(setting))
                    prioritizable.SetMasterPriority(setting);
            }
        }

        private void ApplyCapture(GameObject go)
        {
            if (!go.TryGetComponent<Capturable>(out var capturable) || capturable == null)
                return;

            if (Payload.Enabled && !capturable.allowCapture)
                return;

            var priority = Payload.HasPriority
                ? new PrioritySetting((PriorityScreen.PriorityClass)Payload.PriorityClass, Payload.PriorityValue)
                : new PrioritySetting(PriorityScreen.PriorityClass.basic, 5);

            capturable.MarkForCapture(Payload.Enabled, priority, updateMarkedPriority: Payload.UpdateMarkedPriority);
        }
    }
}
