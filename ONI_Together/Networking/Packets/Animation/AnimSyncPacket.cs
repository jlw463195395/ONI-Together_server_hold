using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using System.IO;

namespace ONI_Together.Networking.Packets.Animation
{
	internal class AnimSyncPacket : IPacket
	{
		public int NetId;
		public int AnimHash;
		public byte Mode;
		public float Speed;
		public float ElapsedTime;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(NetId);
			writer.Write(AnimHash);
			writer.Write(Mode);
			writer.Write(Speed);
			writer.Write(ElapsedTime);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			NetId = reader.ReadInt32();
			AnimHash = reader.ReadInt32();
			Mode = reader.ReadByte();
			Speed = reader.ReadSingle();
			ElapsedTime = reader.ReadSingle();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
				return;

			if (AnimHash == 0)
				return;

			if (!NetworkIdentityRegistry.TryGetComponent<KBatchedAnimController>(NetId, out var kbac))
				return;

			// Never let a stale/delayed host AnimSyncPacket overwrite a healthy growing crop with a
			// wilted sprite (wilt1/wilt2/wilt3); PlantSyncer owns authoritative crop wilting & growth visuals.
			if (kbac.TryGetComponent<StandardCropPlant>(out var cropPlant)
				&& kbac.TryGetComponent<WiltCondition>(out var wilt)
				&& !wilt.IsWilting()
				&& IsWiltAnimHash(cropPlant, AnimHash))
			{
				if (kbac.TryGetComponent<AnimStateSyncer>(out var ignoredSyncer))
					ignoredSyncer.MarkSnapshotReceived();
				return;
			}

			AnimReconciliationHelper.Reconcile(
				kbac,
				new HashedString(AnimHash),
				(KAnim.PlayMode)Mode,
				Speed,
				ElapsedTime,
				nameof(AnimSyncPacket),
				NetId);

			if (kbac.TryGetComponent<AnimStateSyncer>(out var syncer))
				syncer.MarkSnapshotReceived();
		}

		private static bool IsWiltAnimHash(StandardCropPlant cropPlant, int animHash)
		{
			if (cropPlant?.anims == null || animHash == 0)
				return false;
			for (int level = 1; level <= 3; level++)
			{
				string wiltName = cropPlant.anims.GetWiltLevel(level);
				if (!string.IsNullOrEmpty(wiltName) && new HashedString(wiltName).HashValue == animHash)
					return true;
			}
			return false;
		}
	}
}
