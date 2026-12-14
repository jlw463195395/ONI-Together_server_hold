using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using Klei.AI;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using Shared.OxySync;
using Shared.OxySync.Attributes;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components
{
    [FixedInterestGroup]
    public class VitalStatsSyncer : NetworkBehaviour
    {
        private const int MaxSyncedAmounts = 64;
        private static readonly System.Text.UTF8Encoding Utf8NoBom = new System.Text.UTF8Encoding(false, false);

        [ThreadStatic]
        private static MemoryStream _tlsEncodeStream;
        [ThreadStatic]
        private static BinaryWriter _tlsEncodeWriter;

        [MyCmpReq]
        private NetworkIdentity _identity;
        [MyCmpReq]
        private PrimaryElement _element;
        private Amounts _amounts;
        private bool _isMinion;
        private float _syncInterval = 1f;

        private float _syncTimer;

        [SyncVar(Hook = nameof(OnSyncedVitalsChanged))]
        private byte[] _syncedVitals = Array.Empty<byte>();

        public override void OnSpawn()
        {
            base.OnSpawn();
            _amounts = gameObject.GetAmounts();
            _isMinion = TryGetComponent<MinionIdentity>(out _) || gameObject.HasTag(GameTags.BaseMinion);
            _syncInterval = _isMinion ? 1f : 4f;
            // Stagger critter initial sync into [0.25s..0.85s] so newly hatched/matured critters snap
            // to host Wildness/Calories within 1s without thundering-herd spikes across 100+ critters.
            if (!_isMinion)
                _syncTimer = _syncInterval - 0.25f - (Math.Abs(GetInstanceID()) % 60) * 0.01f;
            InterestGroup = -1;
        }

        private void Update()
        {
            if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers)
                return;

            if (!_isMinion
                && ONI_Together.SharedUniverse.WorldTimelineService.HasAnyPausedWorld
                && ONI_Together.SharedUniverse.WorldTimelineService.IsGameObjectPaused(gameObject))
            {
                return;
            }

            _syncTimer += Time.unscaledDeltaTime;
            if (_syncTimer < _syncInterval) return;
            _syncTimer = 0f;

            using var _ = Profiler.Scope();

            try
            {
                long startTicks = Stopwatch.GetTimestamp();
                int len = TryUpdateSerializedVitals();
                float elapsedMs = (float)((Stopwatch.GetTimestamp() - startTicks) * 1000.0 / Stopwatch.Frequency);
                if (len > 0)
                    SyncStats.RecordSync(SyncStats.VitalStats, 1, len, elapsedMs);
            }
            catch (Exception ex)
            {
                DebugConsole.LogError($"[VitalStatsSyncComponent] Exception: {ex}");
            }
        }

        private void OnSyncedVitalsChanged(byte[] oldData, byte[] newData)
        {
            using var _ = Profiler.Scope();

            try
            {
                Apply(newData);
            }
            catch (Exception ex)
            {
                DebugConsole.LogError($"[VitalStatsSyncComponent.OnSyncedVitalsChanged] Exception: {ex}");
            }
        }

        private int TryUpdateSerializedVitals()
        {
            if (_element == null || _amounts == null)
                return 0;

            var ms = _tlsEncodeStream;
            var writer = _tlsEncodeWriter;
            if (ms == null)
            {
                ms = new MemoryStream(256);
                writer = new BinaryWriter(ms, Utf8NoBom, leaveOpen: true);
                _tlsEncodeStream = ms;
                _tlsEncodeWriter = writer;
            }
            else
            {
                ms.Position = 0;
                ms.SetLength(0);
            }

            writer.Write(_element.DiseaseIdx);
            writer.Write(_element.DiseaseCount);

            var amounts = _amounts.ModifierList;
            writer.Write(amounts.Count);
            for (int i = 0; i < amounts.Count; i++)
            {
                var amountInstance = amounts[i];
                string id = amountInstance.amount.Id;
                // perf/net M8 (B-F7): duplicant amounts to 0.1 (finer than any vitals display); the 1 s cadence stays.
                float val = _isMinion
                    ? (float)System.Math.Round(amountInstance.value, 1)
                    : Shared.Sync.CritterVisibilityRules.QuantizeCritterAmount(id, amountInstance.value);
                writer.Write(id);
                writer.Write(val);
            }
            writer.Flush();

            int len = (int)ms.Length;
            byte[] buf = ms.GetBuffer();
            if (_syncedVitals != null && _syncedVitals.Length == len && BuffersEqual(_syncedVitals, buf, len))
                return 0;

            var next = new byte[len];
            Buffer.BlockCopy(buf, 0, next, 0, len);
            _syncedVitals = next;
            return len;
        }

        private static bool BuffersEqual(byte[] a, byte[] b, int len)
        {
            for (int i = 0; i < len; i++)
                if (a[i] != b[i])
                    return false;
            return true;
        }

        private void Apply(byte[] data)
        {
            if (data == null || data.Length == 0)
                return;

            var identity = _identity;
            if (identity.IsNullOrDestroyed()) return;

            var amounts = _amounts ?? identity.GetAmounts();
            if (amounts == null) return;

            using var ms = new MemoryStream(data, false);
            using var reader = new BinaryReader(ms, Utf8NoBom);

            byte targetDiseaseIdx = reader.ReadByte();
            int targetDiseaseCount = reader.ReadInt32();

            int amountsCount = reader.ReadInt32();
            if (amountsCount < 0 || amountsCount > MaxSyncedAmounts)
                return;
            for (int i = 0; i < amountsCount; i++)
            {
                string key = reader.ReadString();
                float value = reader.ReadSingle();
                amounts.SetValue(key, value);
                if (MultiplayerSession.IsClient)
                {
                    if (key == "BionicOxygenTank")
                        SyncBionicOxygenTankStorage(identity, value);
                    else if (key == "Wildness")
                        SyncCritterWildnessMonitor(identity, value);
                    else if (key == "Bladder")
                        SyncMinionBladderMonitor(identity, value);
                }
            }

            if (identity.TryGetComponent<PrimaryElement>(out var element))
            {
                int currentDiseaseCount = element.DiseaseCount;
                byte currentDiseaseIdx = element.DiseaseIdx;
                if (currentDiseaseIdx != targetDiseaseIdx)
                {
                    if (currentDiseaseCount > 0)
                        element.ModifyDiseaseCount(-currentDiseaseCount, "MP-Mod.SyncedDisease");
                    if (targetDiseaseIdx != byte.MaxValue && targetDiseaseCount > 0)
                        element.AddDisease(targetDiseaseIdx, targetDiseaseCount, "MP-Mod.SyncedDisease");
                }
                else if (currentDiseaseCount != targetDiseaseCount)
                {
                    element.ModifyDiseaseCount(targetDiseaseCount - currentDiseaseCount, "MP-Mod.SyncedDisease");
                }
            }
        }
        private static void SyncMinionBladderMonitor(NetworkIdentity identity, float bladderValue)
        {
            var smi = identity.GetSMI<BladderMonitor.Instance>();
            if (smi != null && smi.sm != null)
            {
                bool inUrgent = smi.IsInsideState(smi.sm.urgentwant);
                bool inBreak = smi.IsInsideState(smi.sm.breakwant);
                if (Shared.Sync.EffectSyncRules.ShouldResetClientBladderMonitor(
                        inUrgent, inBreak, smi.NeedsToPee(), smi.WantsToPee()))
                {
                    smi.GoTo(smi.sm.satisfied);
                }
            }

            if (identity.TryGetComponent<Effects>(out var effects) && effects != null)
            {
                if (Shared.Sync.EffectSyncRules.ShouldClearClientFullBladderEffect(
                        bladderValue, effects.HasEffect("FullBladder")))
                {
                    ONI_Together.Patches.Duplicant.EffectsPatch.RemoveEffect(effects, "FullBladder");
                }
            }
        }

        private static void SyncCritterWildnessMonitor(NetworkIdentity identity, float wildnessValue)
        {
            var smi = identity.GetSMI<WildnessMonitor.Instance>();
            if (smi == null || smi.sm == null)
                return;

            bool shouldBeWild = Shared.Sync.CritterVisibilityRules.IsWildFromAmount(wildnessValue);
            var targetState = shouldBeWild ? smi.sm.wild : smi.sm.tame;
            if (targetState != null && !smi.IsInsideState(targetState))
                smi.GoTo(targetState);
        }

        private static void SyncBionicOxygenTankStorage(NetworkIdentity identity, float targetMass)
        {
            var smi = identity.GetSMI<BionicOxygenTankMonitor.Instance>();
            var storage = smi?.storage;
            if (storage == null)
                return;

            float clamped = (float.IsNaN(targetMass) || float.IsInfinity(targetMass))
                ? 0f
                : Mathf.Clamp(targetMass, 0f, storage.capacityKg);
            float current = storage.GetMassAvailable(GameTags.Breathable);
            if (Mathf.Abs(current - clamped) < 0.05f)
                return;

            if (clamped <= 0.001f)
            {
                if (current > 0f)
                    storage.ConsumeIgnoringDisease(GameTags.Breathable, current);
                return;
            }

            PrimaryElement keeper = null;
            var items = storage.items;
            if (items != null)
            {
                for (int i = items.Count - 1; i >= 0; i--)
                {
                    var item = items[i];
                    if (item == null || item.IsNullOrDestroyed() || !item.HasTag(GameTags.Breathable))
                        continue;
                    if (!item.TryGetComponent<PrimaryElement>(out var itemPe) || itemPe == null)
                        continue;

                    if (keeper == null)
                    {
                        keeper = itemPe;
                    }
                    else
                    {
                        storage.Remove(item, do_disease_transfer: false);
                        if (item.TryGetComponent<NetworkIdentity>(out var dupNid) && dupNid != null)
                        {
                            if (dupNid.NetId != 0)
                                NetworkIdentityRegistry.Unregister(dupNid.NetId, dupNid);
                            UnityEngine.Object.DestroyImmediate(dupNid);
                        }
                        Util.KDestroyGameObject(item);
                    }
                }
            }

            if (keeper != null)
            {
                keeper.Mass = clamped;
                storage.Trigger((int)GameHashes.OnStorageChange, keeper.gameObject);
                storage.OnStorageChange?.Invoke(keeper.gameObject);
                return;
            }

            ONI_Together.Patches.World.PickupablePatches.SuppressClientIdentityDepth++;
            try
            {
                var added = storage.AddGasChunk(SimHashes.Oxygen, clamped, BionicOxygenTankMonitor.INITIAL_OXYGEN_TEMP, byte.MaxValue, 0, keep_zero_mass: false, do_disease_transfer: false);
                if (added != null && added.gameObject.TryGetComponent<NetworkIdentity>(out var addedNid) && addedNid != null)
                {
                    if (addedNid.NetId != 0)
                        NetworkIdentityRegistry.Unregister(addedNid.NetId, addedNid);
                    UnityEngine.Object.DestroyImmediate(addedNid);
                }
            }
            finally
            {
                ONI_Together.Patches.World.PickupablePatches.SuppressClientIdentityDepth--;
            }
        }
    }
}
