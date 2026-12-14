using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shared.Profiling;
using UnityEngine;
using static RancherChore;

namespace ONI_Together.Networking.Packets.Animation
{
	internal class StandardWorker_WorkingState_Packet : IPacket
	{
		public StandardWorker_WorkingState_Packet() { }

		public StandardWorker_WorkingState_Packet(StandardWorker worker, Workable workable, bool startedWorking)
		{
			using var _ = Profiler.Scope();

			WorkerNetId = worker.GetNetId();
			StartingToWork = startedWorking;
			if (startedWorking && workable != null)
			{
				WorkableNetId = workable.GetNetId();
				WorkableType = ONI_Together.Networking.Packets.Events.PortableTypeName.Encode(workable.GetType());
				WorkableIndex = System.Array.IndexOf(workable.GetComponents(workable.GetType()), workable);
				WorkerPosition = worker.transform.GetPosition();
				TargetPoint = workable.GetTargetPoint();
				FacingLeft = worker.TryGetComponent(out Facing facing) && facing.GetFacing();
				NavType = worker.TryGetComponent(out Navigator navigator) && navigator.CurrentNavType != NavType.NumNavTypes ? navigator.CurrentNavType : NavType.Floor;
				Anims = (worker.smi as MultitoolController.Instance)?.anims;
			}
		}

		private static readonly Dictionary<int, int> _workerStateVersions = new Dictionary<int, int>();

		public static void ClearState()
		{
			_workerStateVersions.Clear();
		}

		int WorkerNetId, WorkableNetId;
		string WorkableType;
		int WorkableIndex;
		bool StartingToWork;
		Vector3 WorkerPosition, TargetPoint;
		bool FacingLeft;
		NavType NavType = NavType.Floor;
		string[] Anims;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(WorkerNetId);
			writer.Write(StartingToWork);
			if (StartingToWork)
			{
				writer.Write(WorkableNetId);
				writer.Write(WorkableType ?? string.Empty);
				writer.Write(WorkableIndex);
				writer.Write(WorkerPosition);
				writer.Write(TargetPoint);
				writer.Write(FacingLeft);
				writer.Write((int)NavType);
				WriteAnims(writer, Anims);
			}
		}
		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			WorkerNetId = reader.ReadInt32();
			StartingToWork = reader.ReadBoolean();
			if (StartingToWork)
			{
				WorkableNetId = reader.ReadInt32();
				WorkableType = reader.ReadString();
				WorkableIndex = reader.ReadInt32();
				WorkerPosition = reader.ReadVector3();
				TargetPoint = reader.ReadVector3();
				FacingLeft = reader.ReadBoolean();
				NavType = (NavType)reader.ReadInt32();
				Anims = ReadAnims(reader);
			}
		}

		internal static void WriteAnims(BinaryWriter writer, string[] anims)
		{
			int count = anims != null ? Math.Min(anims.Length, 64) : 0;
			writer.Write(count);
			for (int i = 0; i < count; i++)
				writer.Write(anims[i] ?? string.Empty);
		}

		internal static string[] ReadAnims(BinaryReader reader)
		{
			int count = reader.ReadInt32();
			if (count == 0)
				return null;
			if (count < 0 || count > 64)
				throw new InvalidDataException($"[StandardWorker_WorkingState_Packet] Invalid anim count: {count}");
			var anims = new string[count];
			for (int i = 0; i < count; i++)
				anims[i] = reader.ReadString();
			return anims;
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
				return;

			// perf/motion A-F9 (protocol 33 version): start / stop work sets the nav type, facing and work anims, which
			// arrived buffer + 50 ms ahead of the delayed body. They now wait in the worker's visual queue like its anims:
			// due at the arrival's host time (the fastest-trip mapping) plus the playback delay, after anything queued.
			if (NetworkIdentityRegistry.TryGetComponent<ONI_Together.Networking.OxySync.Components.OxySyncEntityPositionHandler>(WorkerNetId, out var handler)
				&& handler != null && handler.isActiveAndEnabled)
			{
				var copy = Clone();
				handler.TryEstimateHostNow(out long hostNow);
				handler.DeferVisual(hostNow, copy.ApplyDispatched);
				return;
			}

			ApplyDispatched();
		}

		private void ApplyDispatched()
		{
			int version = NextWorkerVersion(WorkerNetId);

			if (TryApply())
				return;

			if (StartingToWork && Game.Instance != null)
			{
				Game.Instance.StartCoroutine(RetryStartWork(Clone(), version));
			}
		}

		private static int NextWorkerVersion(int workerNetId)
		{
			_workerStateVersions.TryGetValue(workerNetId, out int current);
			int next = unchecked(current + 1);
			_workerStateVersions[workerNetId] = next;
			return next;
		}

		private static void StopMultitoolSmi(StandardWorker worker)
		{
			if (worker != null && worker.smi != null)
			{
				worker.smi.StopSM("NetworkStopWork");
				worker.smi = null;
			}
		}

		private bool TryApply(bool logFailure = false)
		{
			using var _ = Profiler.Scope();

			if (!NetworkIdentityRegistry.TryGetComponent<StandardWorker>(WorkerNetId, out var worker))
			{
				if (logFailure)
				{
					DebugConsole.LogWarning($"[StandardWorker_WorkingState_Packet] Could not find worker {WorkerNetId}");
				}
				return false;
			}

			GameObject workableGO = null;
			if (!StartingToWork)
			{
				worker.StopWork();
				StopMultitoolSmi(worker);
				return true;
			}

			if (!NetworkIdentityRegistry.TryGetComponent<Workable>(WorkableNetId, out var protoWorkable))
			{
				if (logFailure)
				{
					DebugConsole.Log($"[StandardWorker_WorkingState_Packet] Could not resolve workable {WorkableNetId} for worker {worker.name}");
				}
				return false;
			}

			workableGO = protoWorkable.gameObject;

			var workableType = ONI_Together.Networking.Packets.Events.PortableTypeName.Resolve(WorkableType);
			if (workableType == null)
			{
				if (logFailure)
				{
					DebugConsole.LogWarning("Could not find workable type " + WorkableType);
				}
				return false;
			}

			var candidates = workableGO.GetComponents(workableType);
			var targetWorkableCmp = candidates.Length == 0 ? null : candidates[Mathf.Clamp(WorkableIndex, 0, candidates.Length - 1)];
			if (targetWorkableCmp == null || targetWorkableCmp is not Workable workable)
			{
				if (logFailure)
				{
					DebugConsole.LogWarning("Could not find workable of type " + WorkableType + " on " + workableGO.GetProperName());
				}
				return false;
			}

			if (!worker.isSpawned || !workable.isSpawned)
			{
				if (logFailure)
				{
					DebugConsole.LogWarning($"[StandardWorker_WorkingState_Packet] Workable {WorkableType} for worker {worker.name} is not spawned yet");
				}
				return false;
			}

			if (workable is Pickupable)
			{
				return true;
			}

			if (workable is Diggable diggable && diggable.originalDigElement == null)
			{
				if (logFailure)
				{
					DebugConsole.LogWarning($"[StandardWorker_WorkingState_Packet] Diggable at cell {Grid.PosToCell(workableGO)} has no originalDigElement (OnSpawn has not run)");
				}
				return false;
			}

			try
			{
				if (!worker.state.Equals(StandardWorker.State.Idle))
				{
					worker.StopWork();
				}
				StopMultitoolSmi(worker);
				StartWorkAimed(worker, workable);
			}
			catch (System.Exception ex)
			{
				if (logFailure)
				{
					DebugConsole.LogWarning($"[StandardWorker_WorkingState_Packet] StartWork failed for {worker.name} on {workableGO.name}: {ex.GetType().Name}");
				}
				return false;
			}

			return true;
		}

		private void StartWorkAimed(StandardWorker worker, Workable workable) =>
			Aimed(worker, workable, WorkerPosition, TargetPoint, FacingLeft, NavType, Anims, () => worker.StartWork(new(workable)));

		internal static void Aimed(StandardWorker worker, Workable workable, Vector3 hostWorker, Vector3 hostTarget, bool facingLeft, NavType navType, string[] hostAnims, System.Action start)
		{
			Transform transform = worker.transform;
			Vector3 shown = transform.position;
			if (worker.TryGetComponent(out Facing facing))
				facing.SetFacing(facingLeft);
			if (worker.TryGetComponent(out Navigator navigator))
				navigator.SetCurrentNavType(navType);
			transform.position = workable.GetTargetPoint() - hostTarget + hostWorker;
			ForcedAnims = hostAnims;
			try
			{
				start();
			}
			finally
			{
				ForcedAnims = null;
				transform.position = shown;
			}
		}

		internal static string[] ForcedAnims;

		[HarmonyPatch]
		static class MultitoolController_Instance_Patch
		{
			static System.Reflection.MethodBase TargetMethod() =>
				AccessTools.FirstConstructor(typeof(MultitoolController.Instance), c => c.GetParameters().Length > 0);

			static void Postfix(MultitoolController.Instance __instance)
			{
				if (ForcedAnims != null && __instance.anims != null && ForcedAnims.Length == __instance.anims.Length)
					__instance.anims = ForcedAnims;
			}
		}

		private StandardWorker_WorkingState_Packet Clone()
		{
			return new StandardWorker_WorkingState_Packet
			{
				WorkerNetId = WorkerNetId,
				WorkableNetId = WorkableNetId,
				WorkableType = WorkableType,
				WorkableIndex = WorkableIndex,
				StartingToWork = StartingToWork,
				WorkerPosition = WorkerPosition,
				TargetPoint = TargetPoint,
				FacingLeft = FacingLeft,
				NavType = NavType,
				Anims = Anims
			};
		}

		private static IEnumerator RetryStartWork(StandardWorker_WorkingState_Packet packet, int expectedVersion)
		{
			for (int attempt = 0; attempt < 10; attempt++)
			{
				yield return null;

				if (!MultiplayerSession.InActiveSession || MultiplayerSession.IsHost)
					yield break;

				// Abort if a newer StartWork or StopWork arrived for this worker,
				// preventing stale retries from spawning lingering/misdirected laser beams.
				if (!_workerStateVersions.TryGetValue(packet.WorkerNetId, out int currentVersion) || currentVersion != expectedVersion)
					yield break;

				// Avoid polluting NetworkIdentityRegistry failure counts on intermediate retry frames.
				if (attempt < 9 && (!NetworkIdentityRegistry.Exists(packet.WorkerNetId) || !NetworkIdentityRegistry.Exists(packet.WorkableNetId)))
					continue;

				if (packet.TryApply(logFailure: attempt == 9))
					yield break;
			}
		}
	}
}
