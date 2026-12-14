using HarmonyLib;
using Klei.AI;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using Shared.Sync;
using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace ONI_Together.Networking.Packets.World
{
	/// <summary>
	/// Host -> Client synchronization of duplicant Klei.AI.AttributeLevels (attribute levels & XP).
	/// Prevents client attribute stats/bonuses from drifting as duplicants level up during long sessions.
	/// </summary>
	public class AttributeLevelsSyncPacket : IPacket
	{
		public static bool IsApplying { get; private set; }

		public struct Entry
		{
			public string AttributeId;
			public int Level;
			public float Experience;
		}

		private const int MaxEntries = 64;

		public int NetId;
		public List<Entry> Entries = new List<Entry>();

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(NetId);
			int count = Entries != null ? Math.Min(Entries.Count, MaxEntries) : 0;
			writer.Write(count);
			for (int i = 0; i < count; i++)
			{
				var e = Entries[i];
				writer.Write(e.AttributeId ?? string.Empty);
				writer.Write(e.Level);
				writer.Write(e.Experience);
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			NetId = reader.ReadInt32();
			int count = reader.ReadInt32();
			if (count < 0 || count > MaxEntries)
				throw new InvalidDataException($"[AttributeLevelsSyncPacket] Invalid entry count: {count}");
			Entries = new List<Entry>(count);
			for (int i = 0; i < count; i++)
			{
				Entries.Add(new Entry
				{
					AttributeId = reader.ReadString() ?? string.Empty,
					Level = reader.ReadInt32(),
					Experience = reader.ReadSingle(),
				});
			}
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient || NetId == 0 || Entries == null || Entries.Count == 0)
				return;

			if (!NetworkIdentityRegistry.TryGetGameObject(NetId, out var go) || go == null || go.IsNullOrDestroyed())
				return;

			if (!go.TryGetComponent<AttributeLevels>(out var levels) || levels == null)
				return;

			bool prev = IsApplying;
			IsApplying = true;
			try
			{
				for (int i = 0; i < Entries.Count; i++)
				{
					var e = Entries[i];
					if (string.IsNullOrEmpty(e.AttributeId))
						continue;
					var attrLevel = levels.GetAttributeLevel(e.AttributeId);
					if (attrLevel == null)
						continue;

					int clampedLevel = AttributeLevelDeltaPolicy.ClampLevel(e.Level);
					float clampedExp = AttributeLevelDeltaPolicy.ClampExperience(e.Experience);
					if (attrLevel.GetLevel() != clampedLevel)
						levels.SetLevel(e.AttributeId, clampedLevel);
					if (Mathf.Abs(attrLevel.experience - clampedExp) > 0.01f)
						levels.SetExperience(e.AttributeId, clampedExp);
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[AttributeLevelsSyncPacket] Apply failed for NetId={NetId}: {ex.Message}");
			}
			finally
			{
				IsApplying = prev;
			}
		}
	}

	public static class AttributeLevelsSyncManager
	{
		private struct CacheEntry
		{
			public int Level;
			public float Experience;
			public float LastSendTime;
		}

		private struct PendingEntry
		{
			public AttributeLevels Levels;
			public string AttributeId;
		}

		private static readonly Dictionary<long, CacheEntry> _cache = new Dictionary<long, CacheEntry>();
		private static readonly Dictionary<long, PendingEntry> _pending = new Dictionary<long, PendingEntry>();
		private static readonly List<long> _flushKeysScratch = new List<long>();
		private static float _flushTimer;

		public static void ResetOnLevelLoad()
		{
			_cache.Clear();
			_pending.Clear();
			_flushKeysScratch.Clear();
			_flushTimer = 0f;
		}

		public static void HostUpdate()
		{
			if (_pending.Count == 0 || !MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers)
				return;

			_flushTimer += Time.unscaledDeltaTime;
			if (_flushTimer < 0.25f)
				return;
			_flushTimer = 0f;

			float now = Time.unscaledTime;
			_flushKeysScratch.Clear();
			foreach (var kvp in _pending)
			{
				if (!_cache.TryGetValue(kvp.Key, out var prev) || (now - prev.LastSendTime) >= AttributeLevelDeltaPolicy.MinIntervalSeconds)
					_flushKeysScratch.Add(kvp.Key);
			}

			for (int i = 0; i < _flushKeysScratch.Count; i++)
			{
				long key = _flushKeysScratch[i];
				if (!_pending.TryGetValue(key, out var item))
					continue;
				_pending.Remove(key);
				if (item.Levels == null || item.Levels.gameObject == null || item.Levels.gameObject.IsNullOrDestroyed())
					continue;
				BroadcastSingleIfNeeded(item.Levels, item.AttributeId, force: false);
			}
			_flushKeysScratch.Clear();
		}

		private static long MakeKey(int netId, string attrId)
		{
			return ((long)netId << 32) | (uint)Shared.Helpers.DeterministicHash.Hash32(attrId ?? string.Empty);
		}

		internal static void BroadcastSingleIfNeeded(AttributeLevels levels, string attributeId, bool force)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers || AttributeLevelsSyncPacket.IsApplying)
				return;
			if (levels == null || levels.gameObject == null || string.IsNullOrEmpty(attributeId))
				return;

			var nid = levels.gameObject.GetExistingNetIdentity();
			if (nid == null || nid.NetId == 0)
				return;

			var attrLevel = levels.GetAttributeLevel(attributeId);
			if (attrLevel == null)
				return;

			int nextLevel = AttributeLevelDeltaPolicy.ClampLevel(attrLevel.GetLevel());
			float nextExp = AttributeLevelDeltaPolicy.ClampExperience(attrLevel.experience);
			float now = Time.unscaledTime;
			long key = MakeKey(nid.NetId, attributeId);

			bool hasPrev = _cache.TryGetValue(key, out var prev);
			if (!force && !AttributeLevelDeltaPolicy.ShouldBroadcast(hasPrev, prev.Level, prev.Experience, prev.LastSendTime, nextLevel, nextExp, now))
			{
				// Preserve trailing XP earned inside the 1s cooldown window (e.g. end of a chore or
				// SetLevel followed by AddExperience) by flushing once the cooldown expires.
				if (AttributeLevelDeltaPolicy.ShouldQueueTrailingFlush(hasPrev, prev.Level, prev.Experience, prev.LastSendTime, nextLevel, nextExp, now))
				{
					_pending[key] = new PendingEntry { Levels = levels, AttributeId = attributeId };
				}
				return;
			}

			_pending.Remove(key);
			_cache[key] = new CacheEntry
			{
				Level = nextLevel,
				Experience = nextExp,
				LastSendTime = now,
			};

			PacketSender.SendToAllClients(new AttributeLevelsSyncPacket
			{
				NetId = nid.NetId,
				Entries = new List<AttributeLevelsSyncPacket.Entry>(1)
				{
					new AttributeLevelsSyncPacket.Entry
					{
						AttributeId = attributeId,
						Level = nextLevel,
						Experience = nextExp,
					}
				}
			}, PacketSendMode.Reliable);
		}

		public static void SendJoinSnapshot(ulong clientId)
		{
			if (!MultiplayerSession.IsHostInSession || global::Components.LiveMinionIdentities == null)
				return;

			try
			{
				foreach (var minion in global::Components.LiveMinionIdentities.Items)
				{
					if (minion == null || minion.gameObject == null || minion.gameObject.IsNullOrDestroyed())
						continue;
					var nid = minion.gameObject.GetExistingNetIdentity();
					if (nid == null || nid.NetId == 0)
						continue;
					if (!minion.gameObject.TryGetComponent<AttributeLevels>(out var levels) || levels == null)
						continue;

					var entries = new List<AttributeLevelsSyncPacket.Entry>(16);
					foreach (var attr in levels)
					{
						if (attr == null || attr.attribute == null || string.IsNullOrEmpty(attr.attribute.Id))
							continue;
						entries.Add(new AttributeLevelsSyncPacket.Entry
						{
							AttributeId = attr.attribute.Id,
							Level = AttributeLevelDeltaPolicy.ClampLevel(attr.GetLevel()),
							Experience = AttributeLevelDeltaPolicy.ClampExperience(attr.experience),
						});
					}

					if (entries.Count > 0)
					{
						PacketSender.SendToPlayer(clientId, new AttributeLevelsSyncPacket
						{
							NetId = nid.NetId,
							Entries = entries,
						}, PacketSendMode.Reliable);
					}
				}
			}
			catch (Exception ex)
			{
				DebugConsole.LogWarning($"[AttributeLevelsSyncManager] SendJoinSnapshot({clientId}) failed: {ex.Message}");
			}
		}
	}

	internal static class AttributeLevelsPatches
	{
		[HarmonyPatch(typeof(AttributeLevels), nameof(AttributeLevels.AddExperience), new[] { typeof(string), typeof(float), typeof(float) })]
		public static class AttributeLevels_AddExperience_Patch
		{
			private static bool Prefix(ref bool __result)
			{
				if (!MultiplayerSession.IsClient || AttributeLevelsSyncPacket.IsApplying)
					return true;
				__result = false;
				return false;
			}

			private static void Postfix(AttributeLevels __instance, string attribute_id, bool __result)
			{
				using var _ = Profiler.Scope();
				AttributeLevelsSyncManager.BroadcastSingleIfNeeded(__instance, attribute_id, force: __result);
			}
		}

		[HarmonyPatch(typeof(AttributeLevels), nameof(AttributeLevels.SetLevel), new[] { typeof(string), typeof(int) })]
		public static class AttributeLevels_SetLevel_Patch
		{
			private static bool Prefix() => !MultiplayerSession.IsClient || AttributeLevelsSyncPacket.IsApplying;

			private static void Postfix(AttributeLevels __instance, string attribute_id)
			{
				using var _ = Profiler.Scope();
				AttributeLevelsSyncManager.BroadcastSingleIfNeeded(__instance, attribute_id, force: true);
			}
		}

		[HarmonyPatch(typeof(AttributeLevels), nameof(AttributeLevels.SetExperience), new[] { typeof(string), typeof(float) })]
		public static class AttributeLevels_SetExperience_Patch
		{
			private static bool Prefix() => !MultiplayerSession.IsClient || AttributeLevelsSyncPacket.IsApplying;

			private static void Postfix(AttributeLevels __instance, string attribute_id)
			{
				using var _ = Profiler.Scope();
				AttributeLevelsSyncManager.BroadcastSingleIfNeeded(__instance, attribute_id, force: false);
			}
		}
	}
}
