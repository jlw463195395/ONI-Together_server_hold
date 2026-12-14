using ONI_Together.Networking.Packets.Animation;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
	public class AnimStateSyncer : KMonoBehaviour
	{
		private const float MissingSnapshotRetryDelay = 3f;

		[MyCmpGet]
		private NetworkIdentity networkIdentity;
		[MyCmpGet]
		private KBatchedAnimController animController;
		[MyCmpGet]
		private KPrefabID prefabId;
		[MyCmpGet]
		private Operational operational;

		private float _spawnTime;
		private bool _hasReceivedSnapshot;

		public int NetId => networkIdentity != null ? networkIdentity.NetId : 0;

		public bool HasReceivedSnapshot => MultiplayerSession.IsHost || _hasReceivedSnapshot;

		public override void OnSpawn()
		{
			using var _ = Profiler.Scope();

			base.OnSpawn();

			_spawnTime = Time.unscaledTime;

			EnsureRegistered();
		}

		internal bool EnsureRegistered()
		{
			networkIdentity ??= GetComponent<NetworkIdentity>();
			animController ??= GetComponent<KBatchedAnimController>();
			prefabId ??= GetComponent<KPrefabID>();
			operational ??= GetComponent<Operational>();

			if (networkIdentity == null || animController == null || prefabId == null
				|| !AnimSyncEligibility.IsAnimatedNonMinion(gameObject))
			{
				enabled = false;
				return false;
			}

			enabled = true;
			AnimSyncCoordinator.Register(this);
			return true;
		}

		public override void OnCleanUp()
		{
			using var _ = Profiler.Scope();

			AnimSyncCoordinator.Unregister(this);
			if (networkIdentity != null && networkIdentity.NetId != 0)
				PlayAnimPacket.ForgetNetId(networkIdentity.NetId);
			base.OnCleanUp();
		}

		/// <summary>perf/net M7: the snapshot packet, built only when it is sent.</summary>
		internal bool TryBuildSnapshot(out AnimSyncPacket packet, out int activityKey)
		{
			packet = null;
			if (!TryReadState(out int netId, out int animHash, out byte mode, out float speed, out float elapsedTime, out activityKey))
				return false;
			packet = new AnimSyncPacket
			{
				NetId = netId,
				AnimHash = animHash,
				Mode = mode,
				Speed = speed,
				ElapsedTime = elapsedTime
			};
			return true;
		}

		/// <summary>perf/net M7: the current anim state and its activity key, allocation-free (evaluated ~4x a second
		/// per visible object; the old code built an AnimSyncPacket every time even when nothing was sent).</summary>
		internal bool TryReadState(out int netId, out int animHash, out byte mode, out float speed, out float elapsedTime, out int activityKey)
		{
			using var _ = Profiler.Scope();

			netId = 0;
			animHash = 0;
			mode = 0;
			speed = 0f;
			elapsedTime = 0f;
			activityKey = 0;

			try
			{
				if (networkIdentity.NetId == 0)
				{
					// Late-spawned entities may not have a NetId on the first coordinator tick.
					networkIdentity.RegisterIdentity();
					if (networkIdentity.NetId == 0)
						return false;
				}

				if (animController.CurrentAnim == null)
					return false;

				animHash = animController.currentAnim.hash;
				if (animHash == 0)
					return false;

				netId = networkIdentity.NetId;
				mode = (byte)animController.mode;
				speed = animController.playSpeed;
				elapsedTime = animController.GetElapsedTime();

				activityKey = BuildActivityKey(animHash, mode, speed);
				return true;
			}
			catch (System.Exception)
			{
				return false;
			}
		}

		public void MarkSnapshotReceived()
		{
			using var _ = Profiler.Scope();

			_hasReceivedSnapshot = true;
		}

		public int GetGridCell()
		{
			using var _ = Profiler.Scope();

			return Grid.PosToCell(gameObject);
		}

		public bool IsVisibleIn(RectInt viewport)
		{
			using var _ = Profiler.Scope();

			int cell = GetGridCell();
			if (!Grid.IsValidCell(cell))
				return false;

			Grid.CellToXY(cell, out int x, out int y);
			return x >= viewport.xMin
				&& x < viewport.xMax
				&& y >= viewport.yMin
				&& y < viewport.yMax;
		}

		public bool NeedsInitialSnapshot()
		{
			using var _ = Profiler.Scope();

			return !HasReceivedSnapshot && Time.unscaledTime - _spawnTime >= MissingSnapshotRetryDelay;
		}

		private int BuildActivityKey(int animHash, byte mode, float speed)
		{
			using var _ = Profiler.Scope();

			int operationalMask = 0;
			if (operational != null)
			{
				if (operational.IsOperational)
					operationalMask |= 1;
				if (operational.IsActive)
					operationalMask |= 2;
				if (operational.IsFunctional)
					operationalMask |= 4;
			}

			int speedKey = Mathf.RoundToInt(speed * 100f);

			unchecked
			{
				int key = animHash;
				key = (key * 397) ^ mode;
				key = (key * 397) ^ speedKey;
				key = (key * 397) ^ operationalMask;
				return key;
			}
		}
	}
}
