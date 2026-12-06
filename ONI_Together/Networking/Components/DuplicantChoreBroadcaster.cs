using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Chores;
using Shared.Profiling;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Networking.Components
{
	public class DuplicantChoreBroadcaster : KMonoBehaviour, IRender200ms
	{
		private static readonly Dictionary<int, HashSet<ulong>> SubscribedPeers = new();
		private static readonly List<int> _emptyKeysScratch = new();
		private static readonly List<ulong> _stalePeersScratch = new();
		public static readonly HashSet<int> PendingImmediate = new();

		private const float BroadcastIntervalSeconds = 0.5f;

		public static void SetSubscription(int dupeNetId, ulong peerId, bool subscribe)
		{
			if (subscribe)
			{
				if (!SubscribedPeers.TryGetValue(dupeNetId, out var peers))
				{
					peers = new HashSet<ulong>();
					SubscribedPeers[dupeNetId] = peers;
				}
				peers.Add(peerId);
				PendingImmediate.Add(dupeNetId);
			}
			else if (SubscribedPeers.TryGetValue(dupeNetId, out var peers))
			{
				peers.Remove(peerId);
				if (peers.Count == 0)
				{
					SubscribedPeers.Remove(dupeNetId);
					PendingImmediate.Remove(dupeNetId);
				}
			}
		}

		public static void ForgetPlayer(ulong peerId)
		{
			if (SubscribedPeers.Count == 0) return;
			_emptyKeysScratch.Clear();
			foreach (var kv in SubscribedPeers)
			{
				kv.Value.Remove(peerId);
				if (kv.Value.Count == 0)
					_emptyKeysScratch.Add(kv.Key);
			}
			for (int i = 0; i < _emptyKeysScratch.Count; i++)
			{
				int id = _emptyKeysScratch[i];
				SubscribedPeers.Remove(id);
				PendingImmediate.Remove(id);
			}
			_emptyKeysScratch.Clear();
		}

		public static void Clear()
		{
			SubscribedPeers.Clear();
			PendingImmediate.Clear();
		}

		[MyCmpGet] private NetworkIdentity identity;
		[MyCmpGet] private ChoreConsumer consumer;
		[MyCmpGet] private KSelectable selectable;

		private readonly ChoreConsumer.PreconditionSnapshot _scratchSnapshot = new();
		private float timeSinceLastBroadcast;

		public override void OnSpawn()
		{
			using var _ = Profiler.Scope();
			base.OnSpawn();
			timeSinceLastBroadcast = 0f;
		}

		public void Render200ms(float dt)
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsHostInSession) return;
			if (identity == null || consumer == null || selectable == null) return;
			if (!SubscribedPeers.TryGetValue(identity.NetId, out var peers) || peers.Count == 0) return;

			timeSinceLastBroadcast += dt;
			bool immediate = PendingImmediate.Remove(identity.NetId);
			if (!immediate && timeSinceLastBroadcast < BroadcastIntervalSeconds) return;
			timeSinceLastBroadcast = 0f;

            try
            {
                BroadcastSnapshot(peers);
            }
            catch (Exception ex)
            {
                DebugConsole.LogError($"[DuplicantChoreBroadcaster] Failed to broadcast for dupe {identity.NetId}: {ex}");
            }
        }

		private void BroadcastSnapshot(HashSet<ulong> peers)
		{
			using var _ = Profiler.Scope();

			var providers = consumer.providers;
			if (providers == null) return;

			bool wasSelected = selectable.IsSelected;
			selectable.selected = true;

			try
			{
				_scratchSnapshot.succeededContexts.Clear();
				_scratchSnapshot.failedContexts.Clear();
				consumer.consumerState.Refresh();

				for (int i = 0; i < providers.Count; i++)
					providers[i].CollectChores(consumer.consumerState, _scratchSnapshot.succeededContexts, _scratchSnapshot.failedContexts);

				_scratchSnapshot.succeededContexts.Sort();
				_scratchSnapshot.failedContexts.Sort();
			}
			finally
			{
				selectable.selected = wasSelected;
            }

			int listIndex = 0;
			var packet = new ChoreErrandsPacket { DupeNetId = identity.NetId };
			AppendCurrentChore(packet, ref listIndex);

			var lastContext = default(Chore.Precondition.Context);
			bool hasLastContext = false;
			AppendEntriesMerged(packet, _scratchSnapshot.succeededContexts, ref lastContext, ref hasLastContext, ref listIndex);
			AppendEntriesMerged(packet, _scratchSnapshot.failedContexts, ref lastContext, ref hasLastContext, ref listIndex);

			if (peers.Contains(0))
			{
				PacketSender.SendToAllClients(packet, PacketSendMode.Unreliable);
				return;
			}

			_stalePeersScratch.Clear();
			foreach (ulong peerId in peers)
			{
				if (peerId == MultiplayerSession.HostUserID || !MultiplayerSession.ConnectedPlayers.ContainsKey(peerId))
				{
					_stalePeersScratch.Add(peerId);
					continue;
				}
				PacketSender.SendToPlayer(peerId, packet, PacketSendMode.Unreliable);
			}
			for (int i = 0; i < _stalePeersScratch.Count; i++)
				peers.Remove(_stalePeersScratch[i]);
			_stalePeersScratch.Clear();
			if (peers.Count == 0)
				SubscribedPeers.Remove(identity.NetId);
		}

		private void AppendCurrentChore(ChoreErrandsPacket packet, ref int listIndex)
		{
			var currentDriver = consumer.choreDriver;
			if (currentDriver == null) return;
			var current = currentDriver.GetCurrentChore();
			if (current == null || current.target.isNull) return;
			var targetGO = current.target.gameObject;
			if (targetGO == null) return;

			var entry = BuildEntry(current, targetGO, isCurrent: true);
            entry.ListIndex = listIndex++;

            packet.Entries.Add(entry);
		}

		private void AppendEntriesMerged(ChoreErrandsPacket packet, List<Chore.Precondition.Context> contexts,
			ref Chore.Precondition.Context lastContext, ref bool hasLastContext, ref int listIndex)
		{
			var currentDriver = consumer.choreDriver;
			for (int i = contexts.Count - 1; i >= 0 && packet.Entries.Count < ChoreErrandsPacket.MaxEntries; i--)
			{
				var ctx = contexts[i];
				if (ctx.chore == null || ctx.chore.target.isNull) continue;
				if (!ctx.IsPotentialSuccess()) continue;
				if (ctx.chore.driver == currentDriver) continue;

				var targetGO = ctx.chore.target.gameObject;
				if (targetGO == null) continue;

				if (hasLastContext && GameUtil.AreChoresUIMergeable(ctx, lastContext))
				{
					var last = packet.Entries[packet.Entries.Count - 1];
					last.MoreAmount++;
					packet.Entries[packet.Entries.Count - 1] = last;
					continue;
				}

				var entry = BuildEntry(ctx.chore, targetGO, isCurrent: false);
                entry.ListIndex = listIndex++;

                packet.Entries.Add(entry);

				lastContext = ctx;
				hasLastContext = true;
			}
		}

		private ErrandEntry BuildEntry(Chore chore, GameObject targetGO, bool isCurrent)
		{
			string targetLabel;
			if (targetGO == gameObject)
				targetLabel = global::STRINGS.UI.UISIDESCREENS.MINIONTODOSIDESCREEN.SELF_LABEL.text;
			else
				targetLabel = targetGO.GetProperName();

			return new ErrandEntry
			{
				ChoreTypeId = chore.choreType?.Id ?? string.Empty,
				TargetCell = Grid.PosToCell(targetGO),
				TargetLabel = targetLabel,
				PriorityClass = (int)chore.masterPriority.priority_class,
				Priority = chore.masterPriority.priority_value,
				PersonalPriority = consumer.GetPersonalPriority(chore.choreType),
				IsCurrent = isCurrent,
				IconSpriteName = ResolveIconSprite(chore.choreType),
				ListIndex = 0, // Default to 0
			};
		}

		private string ResolveIconSprite(ChoreType choreType)
		{
			if (choreType == null || choreType.groups == null || choreType.groups.Length == 0)
				return string.Empty;
			var best = choreType.groups[0];
			for (int i = 1; i < choreType.groups.Length; i++)
			{
				if (consumer.GetPersonalPriority(best) < consumer.GetPersonalPriority(choreType.groups[i]))
					best = choreType.groups[i];
			}
			return best?.sprite ?? string.Empty;
		}
	}
}
