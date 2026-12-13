using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using System.Collections;
using System.IO;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	internal class WorkableProgressPacket : IPacket
	{
		private static readonly System.Collections.Generic.Dictionary<System.Type, string> TypeNameCache =
			new System.Collections.Generic.Dictionary<System.Type, string>();

		private static string GetCachedTypeName(System.Type type)
		{
			if (type == null) return string.Empty;
			if (!TypeNameCache.TryGetValue(type, out string name))
				TypeNameCache[type] = name = ONI_Together.Networking.Packets.Events.PortableTypeName.Encode(type);
			return name;
		}

		private int TargetNetId;
		private string TargetTypeName;
		private RemoteProgressKind ProgressKind;
		private float PercentComplete;
		private bool ShowProgressBar;
		private float WorkTimeRemaining;
		private float WorkTimeTotal;

		public WorkableProgressPacket() { }

		public WorkableProgressPacket(Workable workable)
		{
			using var _ = Profiler.Scope();

			PopulateFromWorkable(workable, showProgressBar: true);
		}

		public static WorkableProgressPacket CreateHidden(Workable workable)
		{
			using var _ = Profiler.Scope();

			var packet = new WorkableProgressPacket();
			packet.PopulateFromWorkable(workable, showProgressBar: false);
			return packet;
		}

		public static WorkableProgressPacket CreateComplexFabricator(ComplexFabricator fabricator, bool showProgressBar)
		{
			using var _ = Profiler.Scope();

			var id = fabricator.GetExistingNetIdentity();
			var packet = new WorkableProgressPacket
			{
				TargetNetId = id != null ? id.NetId : 0,
				TargetTypeName = GetCachedTypeName(fabricator.GetType()),
				ProgressKind = RemoteProgressKind.ComplexFabricatorOrder,
				PercentComplete = Mathf.Clamp01(fabricator.OrderProgress),
				ShowProgressBar = showProgressBar,
				WorkTimeRemaining = showProgressBar ? 1f - Mathf.Clamp01(fabricator.OrderProgress) : 0f,
				WorkTimeTotal = 1f
			};
			return packet;
		}

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(TargetNetId);
			writer.Write(TargetTypeName ?? string.Empty);
			writer.Write((int)ProgressKind);
			writer.Write(PercentComplete);
			writer.Write(ShowProgressBar);
			writer.Write(WorkTimeRemaining);
			writer.Write(WorkTimeTotal);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			TargetNetId = reader.ReadInt32();
			TargetTypeName = reader.ReadString();
			ProgressKind = (RemoteProgressKind)reader.ReadInt32();
			PercentComplete = reader.ReadSingle();
			ShowProgressBar = reader.ReadBoolean();
			WorkTimeRemaining = reader.ReadSingle();
			WorkTimeTotal = reader.ReadSingle();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost || TargetNetId == 0)
				return;

			// Hide packets for already-destroyed workables can clear RemoteProgressRegistry and return immediately.
			if (!ShowProgressBar && !NetworkIdentityRegistry.Exists(TargetNetId))
			{
				RemoteProgressRegistry.Clear(TargetNetId, ProgressKind, hideTarget: false);
				return;
			}

			if (TryApply())
				return;

			if (ShowProgressBar && Game.Instance != null)
			{
				Game.Instance.StartCoroutine(RetryApply(Clone()));
			}
		}

		private void PopulateFromWorkable(Workable workable, bool showProgressBar)
		{
			using var _ = Profiler.Scope();

			var id = workable.GetExistingNetIdentity();
			TargetNetId = id != null ? id.NetId : 0;
			TargetTypeName = GetCachedTypeName(workable.GetType());
			ProgressKind = RemoteProgressKind.WorkablePercent;
			PercentComplete = Mathf.Clamp01(workable.GetPercentComplete());
			ShowProgressBar = showProgressBar;
			WorkTimeRemaining = showProgressBar ? workable.WorkTimeRemaining : 0f;
			WorkTimeTotal = workable.GetWorkTime();
		}

		private WorkableProgressPacket Clone()
		{
			return new WorkableProgressPacket
			{
				TargetNetId = TargetNetId,
				TargetTypeName = TargetTypeName,
				ProgressKind = ProgressKind,
				PercentComplete = PercentComplete,
				ShowProgressBar = ShowProgressBar,
				WorkTimeRemaining = WorkTimeRemaining,
				WorkTimeTotal = WorkTimeTotal
			};
		}

		private bool TryApply()
		{
			using var _ = Profiler.Scope();

			switch (ProgressKind)
			{
				case RemoteProgressKind.WorkablePercent:
					return TryApplyWorkableProgress();

				case RemoteProgressKind.ComplexFabricatorOrder:
					return TryApplyComplexFabricatorProgress();

				default:
					return true;
			}
		}

		private bool TryApplyWorkableProgress()
		{
			using var _ = Profiler.Scope();

			if (!NetworkIdentityRegistry.TryGet(TargetNetId, out var identity) || identity == null || identity.gameObject.IsNullOrDestroyed())
				return false;

			Workable workable = null;
			if (!string.IsNullOrEmpty(TargetTypeName))
			{
				var workableType = ONI_Together.Networking.Packets.Events.PortableTypeName.Resolve(TargetTypeName);
				if (workableType == null)
					return false;

				workable = identity.gameObject.GetComponent(workableType) as Workable;
			}

			workable ??= identity.gameObject.GetComponent<Workable>();
			if (workable == null)
				return false;

			if (WorkTimeTotal > 0f && !float.IsInfinity(WorkTimeTotal) && !float.IsNaN(WorkTimeTotal))
			{
				workable.SetWorkTime(WorkTimeTotal);
				workable.WorkTimeRemaining = Mathf.Clamp(WorkTimeRemaining, 0f, WorkTimeTotal);
			}

			workable.ShowProgressBar(ShowProgressBar);
			if (ShowProgressBar)
			{
				RemoteProgressRegistry.SetProgress(TargetNetId, ProgressKind, PercentComplete, true, WorkTimeRemaining, WorkTimeTotal);
			}
			else
			{
				RemoteProgressRegistry.Clear(TargetNetId, ProgressKind, hideTarget: false);
			}

			// Fallback for geyser/POI analysis completion (also covers unmodified P28 hosts when final tick arrives).
			if (workable is Studyable studyable && !studyable.Studied && PercentComplete >= 0.999f)
			{
				ONI_Together.Networking.Packets.World.Handlers.InteractionAndDlcHandler.ApplyStudiedOnClient(studyable);
			}

			return true;
		}

		private bool TryApplyComplexFabricatorProgress()
		{
			using var _ = Profiler.Scope();

			if (!NetworkIdentityRegistry.TryGetComponent<ComplexFabricator>(TargetNetId, out var fabricator) || fabricator == null || fabricator.gameObject.IsNullOrDestroyed())
				return false;

			fabricator.OrderProgress = Mathf.Clamp01(PercentComplete);
			fabricator.ShowProgressBar(ShowProgressBar);
			if (ShowProgressBar)
			{
				RemoteProgressRegistry.SetProgress(TargetNetId, ProgressKind, PercentComplete, true, WorkTimeRemaining, WorkTimeTotal);
			}
			else
			{
				RemoteProgressRegistry.Clear(TargetNetId, ProgressKind, hideTarget: false);
			}

			return true;
		}

		private static IEnumerator RetryApply(WorkableProgressPacket packet)
		{
			// Check Exists() before TryApply() so retries do not spam NetworkIdentityRegistry lookup failure stats.
			for (int attempt = 0; attempt < 3; attempt++)
			{
				yield return null;

				if (!MultiplayerSession.InActiveSession || MultiplayerSession.IsHost)
					yield break;

				if (!NetworkIdentityRegistry.Exists(packet.TargetNetId))
					continue;

				if (packet.TryApply())
					yield break;
			}
		}
	}
}
