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

        private float _syncTimer;

        [SyncVar(Hook = nameof(OnSyncedVitalsChanged))]
        private byte[] _syncedVitals = Array.Empty<byte>();

        public override void OnSpawn()
        {
            base.OnSpawn();
            _amounts = gameObject.GetAmounts();
            InterestGroup = -1;
        }

        private void Update()
        {
            if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers)
                return;

            _syncTimer += Time.unscaledDeltaTime;
            if (_syncTimer < 1f) return;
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
                writer.Write(amountInstance.amount.Id);
                writer.Write(amountInstance.value);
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
    }
}
