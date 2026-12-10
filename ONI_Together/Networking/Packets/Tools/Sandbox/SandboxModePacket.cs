using System.IO;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.Packets.Tools.Sandbox
{
    public class SandboxModePacket : IPacket
    {
        public bool Enabled;

        public SandboxModePacket() { }

        public SandboxModePacket(bool enabled)
        {
            Enabled = enabled;
        }

        public void Serialize(BinaryWriter writer)
        {
            using var _ = Profiler.Scope();
            writer.Write(Enabled);
        }

        public void Deserialize(BinaryReader reader)
        {
            using var _ = Profiler.Scope();
            Enabled = reader.ReadBoolean();
        }

        public void OnDispatched()
        {
            using var _ = Profiler.Scope();

            if (MultiplayerSession.IsHost)
            {
                // Only the host is authoritative over sandbox mode; reject client toggle requests
                // and re-sync the host's authoritative state back to the sender.
                bool hostEnabled = SaveGame.Instance != null && SaveGame.Instance.sandboxEnabled;
                DebugConsole.LogWarning($"[SandboxModePacket] Rejected client sandbox toggle request (requested={Enabled}, host={hostEnabled})");
                ulong sender = NetStats.CurrentRxPeer;
                if (sender != 0 && sender != MultiplayerSession.HostUserID)
                    PacketSender.SendToPlayer(sender, new SandboxModePacket(hostEnabled));
                return;
            }

            ApplySandboxMode(Enabled);
            DebugConsole.Log($"[SandboxModePacket] Sandbox mode synchronized: Enabled={Enabled}");
        }

        public static void ApplySandboxMode(bool enabled)
        {
            if (SaveGame.Instance != null)
            {
                SaveGame.Instance.sandboxEnabled = enabled;
            }

            if (Game.Instance != null)
            {
                try
                {
                    Game.Instance.SandboxModeActive = enabled;
                } catch { }
            }

            if (SandboxToolParameterMenu.instance != null)
            {
                SandboxToolParameterMenu.instance.gameObject.SetActive(enabled);
            }

            // Refresh TopLeftControlScreen sandbox toggle state using U60's UpdateSandboxToggleState()
            try
            {
                var topLeft = UnityEngine.Object.FindFirstObjectByType<TopLeftControlScreen>();
                if (topLeft != null)
                {
                    if (topLeft.sandboxToggle != null)
                        topLeft.sandboxToggle.gameObject.SetActive(enabled);
                    topLeft.UpdateSandboxToggleState();
                }
            } catch { }

            if (PlanScreen.Instance != null)
            {
                PlanScreen.Instance.Refresh();
            }

            if (BuildMenu.Instance != null)
            {
                BuildMenu.Instance.Refresh();
            }

            if (ManagementMenu.Instance != null)
            {
                ManagementMenu.Instance.Refresh();
            }

            // Keep WorldStateSyncer shadow in sync to avoid echo on client
            try
            {
                if (ONI_Together.Networking.Components.WorldStateSyncer.Instance != null)
                    ONI_Together.Networking.Components.WorldStateSyncer.Instance.NotifySandboxModeApplied(enabled);
            } catch { }
        }
    }
}
