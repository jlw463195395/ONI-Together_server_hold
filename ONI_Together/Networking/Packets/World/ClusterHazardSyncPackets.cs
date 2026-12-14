using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	public enum ClusterHazardKind : byte
	{
		MeteorShower = 0,
		LargeImpactor = 1,
		LongRangeMissile = 2,
	}

	public enum ClusterHazardPhase : byte
	{
		Active = 0,
		Arrived = 1,
		Destroyed = 2,
	}

	/// <summary>
	/// Unified starmap hazard sync packet for ClusterMapMeteorShower, ClusterMapLargeImpactor (Demolior),
	/// and ClusterMapLongRangeMissile.
	/// </summary>
	public class ClusterMapHazardPacket : IPacket
	{
		public static bool IsApplying { get; private set; }

		public int NetId;
		public byte Kind;
		public string PrefabId = string.Empty;
		public int DestWorldId;
		public float ArrivalTime;
		public int Q;
		public int R;
		public float MoveProgress;
		public bool IsIdentified;
		public float IdentifyingProgress;
		public int Health;
		public byte Phase;

		private static readonly FieldInfo MovePotentialField =
			AccessTools.Field(typeof(ClusterTraveler), "m_movePotential");
		private static readonly FieldInfo ShowerIdentifyingProgressField =
			AccessTools.Field(typeof(ClusterMapMeteorShower.Instance), "identifyingProgress");

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			writer.Write(Kind);
			writer.Write(PrefabId ?? string.Empty);
			writer.Write(DestWorldId);
			writer.Write(ArrivalTime);
			writer.Write(Q);
			writer.Write(R);
			writer.Write(MoveProgress);
			writer.Write(IsIdentified);
			writer.Write(IdentifyingProgress);
			writer.Write(Health);
			writer.Write(Phase);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			Kind = reader.ReadByte();
			PrefabId = reader.ReadString() ?? string.Empty;
			DestWorldId = reader.ReadInt32();
			ArrivalTime = reader.ReadSingle();
			Q = reader.ReadInt32();
			R = reader.ReadInt32();
			MoveProgress = reader.ReadSingle();
			IsIdentified = reader.ReadBoolean();
			IdentifyingProgress = reader.ReadSingle();
			Health = reader.ReadInt32();
			Phase = reader.ReadByte();
		}

		internal static long Adopted;
		private static readonly List<(bool SamePrefab, bool SameDestination, bool HasNetId, int Q, int R)> AdoptScratch = new List<(bool, bool, bool, int, int)>();
		private static readonly List<GameObject> AdoptObjects = new List<GameObject>();

		private GameObject TryAdoptLocalCopy()
		{
			if (string.IsNullOrEmpty(PrefabId) || ClusterGrid.Instance == null || ClusterGrid.Instance.cellContents == null)
				return null;
			AdoptScratch.Clear();
			AdoptObjects.Clear();
			try
			{
				foreach (var kv in ClusterGrid.Instance.cellContents)
				{
					var list = kv.Value;
					if (list == null)
						continue;
					for (int i = 0; i < list.Count; i++)
					{
						var entity = list[i];
						if (entity == null || entity.gameObject == null || entity.gameObject.IsNullOrDestroyed())
							continue;
						var candidate = entity.gameObject;
						if (AdoptObjects.Contains(candidate))
							continue;
						bool samePrefab = candidate.PrefabID().Name == PrefabId;
						if (!samePrefab)
							continue;
						int dest = -1;
						var shower = candidate.GetSMI<ClusterMapMeteorShower.Instance>();
						if (shower != null)
							dest = shower.DestinationWorldID;
						else
						{
							var impactor = candidate.GetSMI<ClusterMapLargeImpactor.Instance>();
							if (impactor != null)
								dest = impactor.DestinationWorldID;
						}
						bool hasNetId = candidate.TryGetComponent<NetworkIdentity>(out var existing) && existing != null && existing.NetId != 0;
						AdoptObjects.Add(candidate);
						AdoptScratch.Add((true, DestWorldId < 0 || dest == DestWorldId, hasNetId, entity.Location.Q, entity.Location.R));
					}
				}
				int pick = Shared.Sync.ClusterHazardAdoption.Pick(AdoptScratch, Q, R);
				if (pick < 0)
					return null;
				var go = AdoptObjects[pick];
				go.AddOrGet<NetworkIdentity>().OverrideNetId(NetId);
				Adopted++;
				DebugConsole.Log($"[ClusterMapHazardPacket] Adopted the loaded {PrefabId} as NetId {NetId}");
				return go;
			}
			finally
			{
				AdoptScratch.Clear();
				AdoptObjects.Clear();
			}
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient || NetId == 0)
				return;

			IsApplying = true;
			try
			{
				var phase = (ClusterHazardPhase)Phase;
				var kind = (ClusterHazardKind)Kind;

				GameObject go = null;
				if (NetworkIdentityRegistry.Exists(NetId))
					NetworkIdentityRegistry.TryGetGameObject(NetId, out go);
				// The save this client loaded may hold the hazard without a NetId (created while nobody was online; the
				// host names it at the join snapshot): take that copy over instead of adding a second one beside it.
				if (go == null || go.IsNullOrDestroyed())
					go = TryAdoptLocalCopy();

				if (phase == ClusterHazardPhase.Destroyed || phase == ClusterHazardPhase.Arrived)
				{
					if (go != null && !go.IsNullOrDestroyed())
					{
						var status = go.GetSMI<LargeImpactorStatus.Instance>();
						if (status != null && status.sm != null)
							status.sm.Health.Set(Math.Max(0, Health), status, false);
						Util.KDestroyGameObject(go);
					}
					return;
				}

				// Spawn hazard entity on client if missing
				if (go == null || go.IsNullOrDestroyed())
				{
					if (string.IsNullOrEmpty(PrefabId))
						return;
					var prefab = Assets.GetPrefab(new Tag(PrefabId));
					if (prefab == null)
						return;

					go = Util.KInstantiate(prefab);
					var nid = go.AddOrGet<NetworkIdentity>();
					nid.OverrideNetId(NetId);
					go.SetActive(true);

					if (kind == ClusterHazardKind.MeteorShower)
					{
						var showerSmi = go.GetSMI<ClusterMapMeteorShower.Instance>();
						if (showerSmi != null && DestWorldId >= 0)
							showerSmi.Setup(DestWorldId, ArrivalTime);
					}
					else if (kind == ClusterHazardKind.LargeImpactor)
					{
						var impSmi = go.GetSMI<ClusterMapLargeImpactor.Instance>();
						if (impSmi != null && DestWorldId >= 0)
							impSmi.Setup(DestWorldId, ArrivalTime);
					}
				}

				// Update starmap hex position & travel progress
				var gridEntity = go.GetComponent<ClusterGridEntity>();
				var targetHex = new AxialI(Q, R);
				if (gridEntity != null && gridEntity.Location != targetHex)
					gridEntity.Location = targetHex;

				var traveler = go.GetComponent<ClusterTraveler>();
				if (traveler != null && MovePotentialField != null)
					MovePotentialField.SetValue(traveler, Mathf.Clamp(MoveProgress, 0f, 10f));

				if (kind == ClusterHazardKind.MeteorShower)
				{
					var showerSmi = go.GetSMI<ClusterMapMeteorShower.Instance>();
					if (showerSmi != null && showerSmi.sm != null)
					{
						bool wasIdentified = showerSmi.HasBeenIdentified;
						ShowerIdentifyingProgressField?.SetValue(showerSmi, Mathf.Clamp01(IdentifyingProgress));
						showerSmi.sm.IsIdentified.Set(IsIdentified, showerSmi, false);
						showerSmi.RefreshVisuals(!wasIdentified && IsIdentified);
					}
				}
				else if (kind == ClusterHazardKind.LargeImpactor)
				{
					var impSmi = go.GetSMI<ClusterMapLargeImpactor.Instance>();
					if (impSmi != null && impSmi.sm != null)
					{
						bool wasIdentified = impSmi.sm.IsIdentified.Get(impSmi);
						impSmi.sm.IsIdentified.Set(IsIdentified, impSmi, false);
						impSmi.RefreshVisuals(!wasIdentified && IsIdentified);
					}

					var statusSmi = go.GetSMI<LargeImpactorStatus.Instance>();
					if (statusSmi != null && statusSmi.sm != null)
					{
						int prevHealth = statusSmi.Health;
						statusSmi.sm.Health.Set(Math.Max(0, Health), statusSmi, false);
						if (Health < prevHealth)
							statusSmi.OnDamaged?.Invoke(prevHealth - Health);
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[ClusterMapHazardPacket] Apply failed for NetId={NetId}: {ex.Message}");
			}
			finally
			{
				IsApplying = false;
			}
		}
	}

	/// <summary>
	/// Host -> Client visual turret rotation and firing animation mirror for MissileLauncher.
	/// </summary>
	public class MissileLauncherFirePacket : IPacket
	{
		public int LauncherNetId;
		public int LauncherCell;
		public bool IsLongRange;
		public float CannonRotation;
		public float TargetPosX;
		public float TargetPosY;
		public float TargetPosZ;
		public float LaunchSpeed;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(LauncherNetId);
			writer.Write(LauncherCell);
			writer.Write(IsLongRange);
			writer.Write(CannonRotation);
			writer.Write(TargetPosX);
			writer.Write(TargetPosY);
			writer.Write(TargetPosZ);
			writer.Write(LaunchSpeed);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			LauncherNetId = reader.ReadInt32();
			LauncherCell = reader.ReadInt32();
			IsLongRange = reader.ReadBoolean();
			CannonRotation = reader.ReadSingle();
			TargetPosX = reader.ReadSingle();
			TargetPosY = reader.ReadSingle();
			TargetPosZ = reader.ReadSingle();
			LaunchSpeed = reader.ReadSingle();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient)
				return;

			GameObject go = null;
			if (LauncherNetId != 0)
				NetworkIdentityRegistry.TryGetGameObject(LauncherNetId, out go);
			if (go == null && Grid.IsValidCell(LauncherCell))
				go = Grid.Objects[LauncherCell, (int)ObjectLayer.Building];
			if (go == null)
				return;

			var smi = go.GetSMI<MissileLauncher.Instance>();
			if (smi == null)
				return;

			smi.cannonRotation = CannonRotation;
			if (smi.cannonAnimController != null)
			{
				smi.cannonAnimController.Rotation = CannonRotation;
				smi.cannonAnimController.Play("shoot", KAnim.PlayMode.Once, 1f, 0f);
			}
		}
	}

	/// <summary>
	/// Bidirectional sync for MissileLauncher.Instance.OnRowToggleClick (toggling CosmicBlast / MissileBasic filter rows).
	/// </summary>
	public class MissileRowTogglePacket : IPacket
	{
		public static bool IsApplying { get; private set; }

		public int LauncherNetId;
		public int LauncherCell;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(LauncherNetId);
			writer.Write(LauncherCell);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			LauncherNetId = reader.ReadInt32();
			LauncherCell = reader.ReadInt32();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			GameObject go = null;
			if (LauncherNetId != 0)
				NetworkIdentityRegistry.TryGetGameObject(LauncherNetId, out go);
			if (go == null && Grid.IsValidCell(LauncherCell))
				go = Grid.Objects[LauncherCell, (int)ObjectLayer.Building];
			if (go == null)
				return;

			var smi = go.GetSMI<MissileLauncher.Instance>();
			if (smi == null)
				return;

			IsApplying = true;
			try
			{
				smi.OnRowToggleClick();
			}
			finally
			{
				IsApplying = false;
			}

			if (MultiplayerSession.IsHostInSession && MultiplayerSession.SessionHasPlayers)
				PacketSender.SendToAllClients(this);
		}
	}

	/// <summary>
	/// Lifecycle hooks & throttled progress cache for starmap hazards (Meteor Showers, Demolior, Long-Range Missiles).
	/// </summary>
	public static class ClusterHazardSyncManager
	{
		private static readonly Dictionary<int, float> _lastIdentifyBroadcast = new Dictionary<int, float>();
		private static readonly FieldInfo MovePotentialField =
			AccessTools.Field(typeof(ClusterTraveler), "m_movePotential");

		public static void ResetOnLevelLoad()
		{
			_lastIdentifyBroadcast.Clear();
		}

		public static void SendJoinSnapshot(ulong clientId)
		{
			if (!MultiplayerSession.IsHostInSession)
				return;

			try
			{
				if (ClusterGrid.Instance == null || ClusterGrid.Instance.cellContents == null)
					return;

				var visited = new HashSet<int>();
				foreach (var kv in ClusterGrid.Instance.cellContents)
				{
					var list = kv.Value;
					if (list == null)
						continue;
					for (int i = 0; i < list.Count; i++)
					{
						var entity = list[i];
						if (entity == null || entity.gameObject == null)
							continue;
						int instId = entity.gameObject.GetInstanceID();
						if (!visited.Add(instId))
							continue;

						var pkt = TryBuildHazardPacket(entity.gameObject, ClusterHazardPhase.Active);
						if (pkt != null)
							PacketSender.SendToPlayer(clientId, pkt);
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[ClusterHazardSyncManager] SendJoinSnapshot({clientId}) error: {ex.Message}");
			}
		}

		internal static ClusterMapHazardPacket TryBuildHazardPacket(GameObject go, ClusterHazardPhase phase)
		{
			if (go == null || go.IsNullOrDestroyed())
				return null;

			ClusterHazardKind kind;
			int destWorldId = -1;
			float arrivalTime = 0f;
			bool isIdentified = false;
			float identifyingProgress = 0f;
			int health = 0;

			var showerSmi = go.GetSMI<ClusterMapMeteorShower.Instance>();
			if (showerSmi != null)
			{
				kind = ClusterHazardKind.MeteorShower;
				destWorldId = showerSmi.DestinationWorldID;
				arrivalTime = showerSmi.ArrivalTime;
				isIdentified = showerSmi.HasBeenIdentified;
				identifyingProgress = showerSmi.IdentifyingProgress;
			}
			else
			{
				var impSmi = go.GetSMI<ClusterMapLargeImpactor.Instance>();
				if (impSmi != null)
				{
					kind = ClusterHazardKind.LargeImpactor;
					destWorldId = impSmi.DestinationWorldID;
					arrivalTime = impSmi.ArrivalTime;
					isIdentified = impSmi.sm != null && impSmi.sm.IsIdentified.Get(impSmi);
					var statusSmi = go.GetSMI<LargeImpactorStatus.Instance>();
					if (statusSmi != null)
						health = statusSmi.Health;
				}
				else if (go.GetSMI<ClusterMapLongRangeMissile.StatesInstance>() != null)
				{
					kind = ClusterHazardKind.LongRangeMissile;
				}
				else
				{
					return null;
				}
			}

			var nid = go.AddOrGet<NetworkIdentity>();
			if (nid.NetId == 0)
				nid.RegisterIdentity();
			if (nid.NetId == 0)
				return null;

			var gridEntity = go.GetComponent<ClusterGridEntity>();
			var loc = gridEntity != null ? gridEntity.Location : AxialI.ZERO;
			float movePotential = 0f;
			var traveler = go.GetComponent<ClusterTraveler>();
			if (traveler != null && MovePotentialField != null)
				movePotential = (float)MovePotentialField.GetValue(traveler);

			return new ClusterMapHazardPacket
			{
				NetId = nid.NetId,
				Kind = (byte)kind,
				PrefabId = go.PrefabID().Name,
				DestWorldId = destWorldId,
				ArrivalTime = arrivalTime,
				Q = loc.Q,
				R = loc.R,
				MoveProgress = movePotential,
				IsIdentified = isIdentified,
				IdentifyingProgress = identifyingProgress,
				Health = health,
				Phase = (byte)phase,
			};
		}

		internal static void BroadcastHazard(GameObject go, ClusterHazardPhase phase = ClusterHazardPhase.Active)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || go == null)
				return;

			var pkt = TryBuildHazardPacket(go, phase);
			if (pkt != null)
				PacketSender.SendToAllClients(pkt);
		}

		internal static void BroadcastIdentifyProgressThrottled(ClusterMapMeteorShower.Instance smi)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || smi == null || smi.gameObject == null)
				return;

			int id = smi.gameObject.GetInstanceID();
			float progress = smi.IdentifyingProgress;
			if (!smi.HasBeenIdentified && _lastIdentifyBroadcast.TryGetValue(id, out float prev) && Math.Abs(progress - prev) < 0.05f)
				return;

			_lastIdentifyBroadcast[id] = progress;
			BroadcastHazard(smi.gameObject, ClusterHazardPhase.Active);
		}
	}
}
