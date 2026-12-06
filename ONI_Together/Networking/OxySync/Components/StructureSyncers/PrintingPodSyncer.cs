using System;
using System.Collections.Generic;
using System.IO;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Social;
using ONI_Together.Patches.GamePatches;
using ONI_Together.SharedUniverse;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using Shared.Profiling;

namespace ONI_Together.Networking.OxySync.Components
{
    /// <summary>
    /// One per printing pod (NetId from the pod's world). Vanilla shared immigration: every pod mirrors the global
    /// <c>Immigration</c> timer. Per-world printing pods (shared universe, <see cref="WorldImmigration"/>): each pod carries
    /// its own world's time, printables and print count from the host, and its options/selection traffic is that world's.
    /// </summary>
    [SkipSaveFileSerialization]
    [FixedInterestGroup]
    public class PrintingPodSyncer : NetworkBehaviour
    {
        public static PrintingPodSyncer? Instance { get; private set; }

        private static readonly List<PrintingPodSyncer> Pods = new List<PrintingPodSyncer>();

        /// <summary>Every live pod (per-world resync when a player becomes ready).</summary>
        public static IReadOnlyList<PrintingPodSyncer> All => Pods;

        private Telepad _telepad;
        private int _worldId = -1;

        public int WorldId => _worldId;

        // The UI shows whole tenths of a cycle (60 s) and the meter has 8 notches: one update per game second is plenty.
        [SyncVar(Hook = nameof(OnTimeBeforeSpawnChanged), Epsilon = 1f)]
        private float _timeBeforeSpawn;

        // Per-world printing pods only: this world's printables and print count (vanilla clients derive them locally).
        [SyncVar(Hook = nameof(OnPrintablesAvailableChanged), SendMode = (int)PacketSendMode.Reliable)]
        private bool _printablesAvailable;

        [SyncVar(Hook = nameof(OnPrintIndexChanged), SendMode = (int)PacketSendMode.Reliable)]
        private int _printIndex;

        public override void OnSpawn()
        {
            // Resolve the identity before NetworkBehaviour registers itself, otherwise the
            // OxySync lookup is indexed under the telepad's previous NetId.
            _telepad = GetComponent<Telepad>();
            _worldId = gameObject.GetMyWorldId();
            NetId = Shared.Helpers.DeterministicHash.Hash32(nameof(Telepad) + "_" + _worldId);

            base.OnSpawn();

            Instance = this;
            if (!Pods.Contains(this))
                Pods.Add(this);
            SyncInterval = 0.2f;
            InterestGroup = -1;
        }

        public static PrintingPodSyncer? GetFor(Telepad telepad)
        {
            return telepad != null ? telepad.GetComponent<PrintingPodSyncer>() : null;
        }

        public override void OnCleanUp()
        {
            Pods.Remove(this);
            if (Instance == this)
                Instance = null;
            base.OnCleanUp();
        }

        public override void OnForcedCleanUp()
        {
            Pods.Remove(this);
            base.OnForcedCleanUp();
        }

        public void RequestBroadcastOptions(byte[] optionsBlob, int worldIndex)
        {
            CallCommand(nameof(CmdBroadcastOptions), optionsBlob, worldIndex);
        }

        public void RequestRefreshOptions(byte[] optionsBlob, int worldIndex)
        {
            ulong originatorId = MultiplayerSession.LocalUserID;
            if (isServer)
            {
                ApplyRefreshedOptions(optionsBlob, worldIndex, originatorId, applyOnHost: false);
                return;
            }

            CallCommand(nameof(CmdRefreshOptions), optionsBlob, worldIndex, originatorId);
        }

        public void RequestMakeSelection(byte[] selectionBlob, int worldIndex)
        {
            CallCommand(nameof(CmdMakeSelection), selectionBlob, worldIndex);
        }

        public void RequestRejectAll(int worldIndex)
        {
            CallCommand(nameof(CmdRejectAll), worldIndex);
        }

        public void BroadcastCloseScreen(int reason)
        {
            CallClientRpc(nameof(RpcCloseScreen), reason);
        }

        private void Update()
        {
            if (!isServer || !inSession) return;
            if (Immigration.Instance == null) return;

            if (WorldImmigration.TryGet(out var perWorld))
            {
                var state = perWorld.Model.Find(_worldId);
                if (state == null) return;
                if (Math.Abs(state.TimeRemaining - _timeBeforeSpawn) > 0.001f)
                    _timeBeforeSpawn = state.TimeRemaining;
                _printablesAvailable = state.Available;
                _printIndex = state.SpawnIdx;
                return;
            }

            float current = Immigration.Instance.GetTimeRemaining();
            if (Math.Abs(current - _timeBeforeSpawn) > 0.001f)
                _timeBeforeSpawn = current;
        }

        private void OnTimeBeforeSpawnChanged(float oldValue, float newValue)
        {
            if (WorldImmigration.ApplyHost(_worldId, newValue, null, null)) return;
            if (Immigration.Instance != null)
                Immigration.Instance.timeBeforeSpawn = newValue;
        }

        private void OnPrintablesAvailableChanged(bool oldValue, bool newValue)
        {
            WorldImmigration.ApplyHost(_worldId, null, newValue, null);
        }

        private void OnPrintIndexChanged(int oldValue, int newValue)
        {
            WorldImmigration.ApplyHost(_worldId, null, null, newValue);
        }

        /// <summary>The world a command is for: this pod's own (the sender looked the syncer up from the same pod).</summary>
        private int CommandWorld(int worldIndex, string command)
        {
            if (_worldId < 0) return worldIndex;
            if (worldIndex != _worldId)
                DebugConsole.LogWarning($"[PrintingPodSync] {command} for w{worldIndex} arrived at the pod of w{_worldId}; using w{_worldId}");
            return _worldId;
        }

        [Command(SendMode = (int)PacketSendMode.ReliableImmediate)]
        private void CmdBroadcastOptions(byte[] optionsBlob, int worldIndex)
        {
            int world = CommandWorld(worldIndex, nameof(CmdBroadcastOptions));
            if (Immigration.Instance == null || !WorldImmigration.IsAvailable(world)) return;

            var locked = ImmigrantScreenPatch.GetOptions(world);
            if (locked != null)
            {
                // Lost the first-opener race (or reloaded and forgot the set): tell everyone the winning set again, so
                // the late opener's screen switches to it (clients that already have it ignore the repeat).
                CallClientRpc(nameof(RpcOptionsReceived), SerializeOptionsBlob(locked));
                return;
            }

            var options = DeserializeOptionsBlob(optionsBlob);
            if (options == null || options.Count == 0) return;

            ImmigrantScreenPatch.LockOptions(world, options);

            DebugConsole.Log($"[PrintingPodSync] Server: Locked options for w{world}, broadcasting {options.Count} options to clients");

            // A client may have opened the pod first. In that case the host is still showing
            // its own locally generated cards and must switch to the winning set.
            var screen = ImmigrantScreen.instance;
            if (screen != null
                && screen.gameObject.activeInHierarchy
                && screen.Telepad != null
                && screen.Telepad.GetMyWorldId() == world
                && !ImmigrantScreenPatch.ScreenPopulatedByPatch
                && !ImmigrantScreenPatch.ScreenMatchesOptions(screen, options))
            {
                ImmigrantScreenPatch.ApplyOptionsToScreen(screen);
            }

            CallClientRpc(nameof(RpcOptionsReceived), optionsBlob);
        }

        /// <summary>
        /// Vanilla immigration checks the client's own (locally ticked) printables; per-world clients trust the host, whose
        /// availability SyncVar may arrive after this reliable call.
        /// </summary>
        private bool ClientAcceptsOptions()
        {
            if (WorldImmigration.IsPerWorld) return true;
            return Immigration.Instance != null && Immigration.Instance.ImmigrantsAvailable;
        }

        [ClientRpc(InterestGroup = -1, SendMode = (int)PacketSendMode.Reliable)]
        private void RpcOptionsReceived(byte[] optionsBlob)
        {
            if (ImmigrantScreenPatch.IsLocked(_worldId)) return;
            if (!ClientAcceptsOptions()) return;

            var options = DeserializeOptionsBlob(optionsBlob);
            if (options == null || options.Count == 0) return;

            ImmigrantScreenPatch.LockOptions(_worldId, options);

            DebugConsole.Log($"[PrintingPodSync] Client: Received {options.Count} options for w{_worldId}, applying to screen");

            var screen = ImmigrantScreen.instance;
            if (screen != null
                && screen.gameObject.activeInHierarchy
                && ImmigrantScreenPatch.ScreenShowsWorld(screen, _worldId)
                && !ImmigrantScreenPatch.ScreenPopulatedByPatch
                && !ImmigrantScreenPatch.ScreenMatchesOptions(screen, options))
            {
                ImmigrantScreenPatch.ApplyOptionsToScreen(screen);
            }
        }

        [Command(SendMode = (int)PacketSendMode.ReliableImmediate)]
        private void CmdRefreshOptions(byte[] optionsBlob, int worldIndex, ulong originatorId)
        {
            int world = CommandWorld(worldIndex, nameof(CmdRefreshOptions));
            if (Immigration.Instance == null || !WorldImmigration.IsAvailable(world)) return;
            ApplyRefreshedOptions(optionsBlob, world, originatorId, applyOnHost: true);
        }

        [ClientRpc(InterestGroup = -1, SendMode = (int)PacketSendMode.Reliable)]
        private void RpcOptionsRefreshed(byte[] optionsBlob, ulong originatorId)
        {
            if (!ClientAcceptsOptions()) return;

            var options = DeserializeOptionsBlob(optionsBlob);
            if (options == null || options.Count == 0) return;

            // DGSM2 rapid reroll fix: never let our own echoed refresh overwrite newer local rerolls
            // or rebuild cards (which destroys DGSM2 lock buttons and triggers flickering).
            if (originatorId != 0 && originatorId == MultiplayerSession.LocalUserID)
            {
                var localScreen = ImmigrantScreen.instance;
                if (localScreen == null
                    || !localScreen.gameObject.activeInHierarchy
                    || !ImmigrantScreenPatch.ScreenShowsWorld(localScreen, _worldId))
                {
                    ImmigrantScreenPatch.LockOptions(_worldId, options);
                }
                return;
            }

            ImmigrantScreenPatch.LockOptions(_worldId, options);

            var screen = ImmigrantScreen.instance;
            if (screen != null
                && screen.gameObject.activeInHierarchy
                && ImmigrantScreenPatch.ScreenShowsWorld(screen, _worldId)
                && !ImmigrantScreenPatch.ScreenMatchesOptions(screen, options))
            {
                ImmigrantScreenPatch.ApplyOptionsToScreen(screen);
            }

            DebugConsole.Log($"[PrintingPodSync] Client: Refreshed {options.Count} options for w{_worldId} after reshuffle");
        }

        private void ApplyRefreshedOptions(byte[] optionsBlob, int worldIndex, ulong originatorId, bool applyOnHost)
        {
            var options = DeserializeOptionsBlob(optionsBlob);
            if (options == null || options.Count == 0) return;

            ImmigrantScreenPatch.LockOptions(worldIndex, options);

            DebugConsole.Log($"[PrintingPodSync] Server: Refreshed {options.Count} options for w{worldIndex} after reshuffle");

            if (applyOnHost)
            {
                var screen = ImmigrantScreen.instance;
                if (screen != null
                    && screen.gameObject.activeInHierarchy
                    && screen.Telepad != null
                    && screen.Telepad.GetMyWorldId() == worldIndex
                    && !ImmigrantScreenPatch.ScreenMatchesOptions(screen, options))
                {
                    ImmigrantScreenPatch.ApplyOptionsToScreen(screen);
                }
            }

            CallClientRpc(nameof(RpcOptionsRefreshed), optionsBlob, originatorId);
        }

        [Command(SendMode = (int)PacketSendMode.ReliableImmediate)]
        private void CmdMakeSelection(byte[] selectionBlob, int worldIndex)
        {
            int world = CommandWorld(worldIndex, nameof(CmdMakeSelection));
            if (Immigration.Instance == null || !WorldImmigration.IsAvailable(world)) return;

            var opt = DeserializeSelectionBlob(selectionBlob);
            if (opt.EntryType < 0) return;

            Telepad telepad = FindTelepad(world);
            if (telepad == null) return;

            var deliverable = opt.ToGameDeliverable();
            if (deliverable == null) return;

            // Ends only this pod's printables when they are per world (WorldImmigrationPatches scope the call).
            telepad.OnAcceptDelivery(deliverable);

            ImmigrantScreenPatch.ClearOptionsLock(world);
            CloseHostScreen(world);
            CallClientRpc(nameof(RpcCloseScreen), 0);
        }

        [Command(SendMode = (int)PacketSendMode.ReliableImmediate)]
        private void CmdRejectAll(int worldIndex)
        {
            int world = CommandWorld(worldIndex, nameof(CmdRejectAll));
            if (Immigration.Instance == null || !WorldImmigration.IsAvailable(world)) return;

            Telepad telepad = FindTelepad(world);
            if (telepad == null) return;

            telepad.RejectAll();

            ImmigrantScreenPatch.ClearOptionsLock(world);
            CloseHostScreen(world);
            CallClientRpc(nameof(RpcCloseScreen), -1);
        }

        // IncludeHost so every peer, including the host, runs the same close/cleanup path.
        // Vanilla immigration: the EndImmigration guard keeps a host that already delivered/rejected from
        // advancing the cycle a second time. Per-world: the host already ended this world; a client applies
        // the host's result (no printables here) and gets the new time and print count through the SyncVars.
        [ClientRpc(InterestGroup = -1, SendMode = (int)PacketSendMode.Reliable, IncludeHost = true)]
        private void RpcCloseScreen(int reason)
        {
            ImmigrantScreenPatch.ClearOptionsLock(_worldId);

            var screen = ImmigrantScreen.instance;
            if (screen != null
                && screen.gameObject.activeInHierarchy
                && (_worldId < 0 || ImmigrantScreenPatch.ScreenShowsWorld(screen, _worldId)))
                screen.Deactivate();

            if (WorldImmigration.IsPerWorld)
            {
                WorldImmigration.ApplyHost(_worldId, null, false, null);
                return;
            }

            if (Immigration.Instance != null && Immigration.Instance.ImmigrantsAvailable)
                Immigration.Instance.EndImmigration();
        }

        private static Telepad FindTelepad(int worldIndex)
        {
            foreach (Telepad existing in global::Components.Telepads.Items)
                if (existing.GetMyWorldId() == worldIndex)
                    return existing;
            return null;
        }

        private static void CloseHostScreen(int worldIndex)
        {
            var screen = ImmigrantScreen.instance;
            if (screen != null && screen.gameObject.activeInHierarchy && ImmigrantScreenPatch.ScreenShowsWorld(screen, worldIndex))
                screen.Deactivate();
        }

        public static byte[] SerializeOptionsBlob(List<ImmigrantOptionEntry> options)
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);
            writer.Write(options.Count);
            foreach (var opt in options)
                opt.Serialize(writer);
            return ms.ToArray();
        }

        public static List<ImmigrantOptionEntry> DeserializeOptionsBlob(byte[] data)
        {
            using var ms = new MemoryStream(data);
            using var reader = new BinaryReader(ms);
            int count = reader.ReadInt32();
            if (count < 0 || count > 64)
                return new List<ImmigrantOptionEntry>(0);
            var result = new List<ImmigrantOptionEntry>(count);
            for (int i = 0; i < count; i++)
                result.Add(ImmigrantOptionEntry.Deserialize(reader));
            return result;
        }

        public static byte[] SerializeSelectionBlob(ImmigrantOptionEntry option)
        {
            using var ms = new MemoryStream();
            using var writer = new BinaryWriter(ms);
            option.Serialize(writer);
            return ms.ToArray();
        }

        public static ImmigrantOptionEntry DeserializeSelectionBlob(byte[] data)
        {
            using var ms = new MemoryStream(data);
            using var reader = new BinaryReader(ms);
            return ImmigrantOptionEntry.Deserialize(reader);
        }
    }
}
