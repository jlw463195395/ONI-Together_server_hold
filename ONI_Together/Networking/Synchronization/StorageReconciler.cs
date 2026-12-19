using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.ServerMode;
using Shared.ServerMode;
using Shared.Sync;
using Shared.Time;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;

namespace ONI_Together.Networking.Synchronization
{
	/// <summary>
	/// Host-authoritative storage contents, on the chunk reconciliation's schedule. With every entity digest the host
	/// sends a storage digest of the same chunks: per stored item the holder's NetId, the storage's index on the holder,
	/// the item's NetId, prefab and coarse mass step. A client whose own digest differs asks for those chunks (at most 4
	/// per digest, each chunk at most every 10 s) and the host answers with every reconciled storage there, empty ones
	/// included. The client then makes each storage match: items it lacks are created in the storage under the host's
	/// NetId (or moved in when it has that NetId elsewhere), local items of the same prefab take the host's NetId,
	/// extras are removed, mass, temperature and germs follow the host. Corrections that create, destroy or move an
	/// object are limited per frame (<see cref="HeavyStepsPerFrame"/>).
	/// Reconciled: every Storage whose holder has a NetId (buildings, construction sites, plants, critters) except
	/// duplicants (carried items are in flight), suits, the pitcher pump's pool view, held holders and rocket interiors.
	/// </summary>
	internal static class StorageReconciler
	{
		private const int ChunksPerRequest = 4;
		private const double ResyncCooldownSeconds = 10;
		private const int HeavyStepsPerFrame = 24;
		/// <summary>Clients stop creating stored chunks themselves only while the host's storage digests keep coming.</summary>
		private const double DigestsAliveSeconds = 30.0;
		private const string Reason = "Multiplayer storage sync";

		/// <summary>
		/// Host switch (TestHarness "recon storage off"; also off with FeatureFlags.StorageReconcile, i.e. "synccfg storage=0"
		/// or Host.Server.StorageReconcile=false): no storage digests, clients fall back to local creation.
		/// </summary>
		internal static bool Enabled
		{
			get => _enabled && FeatureFlags.StorageReconcile;
			set
			{
				if (_enabled != value)
				{
					_enabled = value;
					DebugConsole.Log($"[StorageReconciler] State changed: enabled={value}");
				}
			}
		}
		private static bool _enabled = true;

		/// <summary>
		/// Client switch: building logic does not create stored chunks here (the host's arrive with its NetIds), and
		/// unoperated fabricators make no products here. Follows the host's FeatureFlags.StorageReconcile.
		/// </summary>
		internal static bool BlockLocalCreation
		{
			get => _blockLocalCreation && FeatureFlags.StorageReconcile;
			set => _blockLocalCreation = value;
		}
		private static bool _blockLocalCreation = true;

		/// <summary>&gt; 0 while the mirror writes storage contents (absorption is off, local creation allowed).</summary>
		internal static int Applying;

		internal static int DigestsSent, DigestsChecked, Mismatches, Requests, StatesSent, StatesApplied;
		internal static int Updated, Adopted, Moved, Spawned, Removed, Skipped, LocalCreatesBlocked, LocalProductsBlocked;

		private static readonly HashSet<Storage> All = new HashSet<Storage>();
		private static readonly List<Storage> Dead = new List<Storage>();
		private static readonly List<Storage> ComponentBuffer = new List<Storage>();
		private static readonly ResyncPlanner Planner = new ResyncPlanner(ResyncCooldownSeconds, ChunksPerRequest);
		private static readonly CorrectionBudget Budget = new CorrectionBudget(HeavyStepsPerFrame);
		private static readonly Queue<Pending> Queue = new Queue<Pending>();
		private static readonly Dictionary<int, int> UnresolvedChunkFails = new Dictionary<int, int>();
		private static readonly Dictionary<int, double> UnresolvedChunkBackoffUntil = new Dictionary<int, double>();
		// perf/net M8 (B-F11): flow buffers whose corrections keep flipping between spawn and remove.
		private static readonly Shared.Perf.FlipTracker<int> FlowBufferFlips = new Shared.Perf.FlipTracker<int> { WindowSeconds = 60.0, Threshold = 3 };
		private const double FlowBufferFlipBackoffSeconds = 120.0;
		private static readonly DiagnosticLogRateLimiter<int> FlipBackoffLogLimiter = new DiagnosticLogRateLimiter<int>(256);

		/// <summary>Pumps, vents, toilets and converters refill and drain their buffers every tick on both sides.</summary>
		private static bool IsFlowBuffer(GameObject go)
		{
			return go.GetComponent<Pump>() != null || go.GetComponent<Vent>() != null
				|| go.GetComponent<FlushToilet>() != null || go.GetComponent<Toilet>() != null
				|| go.GetComponent<ElementConverter>() != null || go.GetComponent<ConduitConsumer>() != null
				|| go.GetComponent<ColdBreather>() != null;
		}

		private static void ObserveFlowBufferFlip(Storage storage, int spawned, int removed)
		{
			if ((spawned > 0) == (removed > 0) || storage == null || storage.IsNullOrDestroyed())
				return;
			var go = storage.gameObject;
			if (!IsFlowBuffer(go))
				return;
			int holderId = go.GetExistingNetIdentity()?.NetId ?? 0;
			if (holderId == 0)
				return;
			double now = MonotonicClock.Seconds;
			if (!FlowBufferFlips.Observe(holderId, spawned > 0 ? 1 : -1, now))
				return;
			int chunk = EntityDigest.ChunkOf(Grid.PosToCell(go), Grid.WidthInCells);
			UnresolvedChunkBackoffUntil[chunk] = now + FlowBufferFlipBackoffSeconds;
			ONI_Together.DebugTools.NetPerf.StorageFlipBackoffs++;
			if (FlipBackoffLogLimiter.ShouldEmit(chunk, now, 30.0, out int suppressed))
				DebugConsole.Log($"[StorageReconciler] {EntityDump.PrefabOf(go)}#{holderId} keeps flipping spawn/remove: chunk {chunk} backs off {FlowBufferFlipBackoffSeconds:F0}s{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}");
		}
		private static readonly Dictionary<(int Chunk, int HolderNetId), double> LastBackoffWarnAt = new Dictionary<(int, int), double>();
		private static readonly DiagnosticLogRateLimiter<ulong> HostResyncLogLimiter = new DiagnosticLogRateLimiter<ulong>(64);
		private static readonly DiagnosticLogRateLimiter<int> BackoffExpireLogLimiter = new DiagnosticLogRateLimiter<int>(256);
		private static readonly DiagnosticLogRateLimiter<int> ClientApplyLogLimiter = new DiagnosticLogRateLimiter<int>(256);
		private const double UnresolvedChunkBackoffSeconds = 60.0;
		private const double BackoffWarnThrottleSeconds = 300.0;
		private static double _lastDigestAt = -1000.0;

		internal static int ActiveBackoffCount => CountActiveBackoffs(MonotonicClock.Seconds);

		internal static int CountActiveBackoffs(double nowSeconds)
		{
			if (UnresolvedChunkBackoffUntil.Count == 0)
				return 0;
			int active = 0;
			foreach (var kv in UnresolvedChunkBackoffUntil)
			{
				if (kv.Value > nowSeconds)
					active++;
			}
			return active;
		}

		private sealed class ChunkBatchState
		{
			public int Chunk;
			public int Remaining;
			public int UnresolvedCount;
			public int LastUnresolvedHolder;
			public byte LastUnresolvedIndex;
			public bool AppliedAnyChange;
		}

		private sealed class Pending
		{
			public int Chunk;
			public StorageChunkStatePacket.StorageEntry Entry;
			public Dictionary<int, long> Claimed;
			public ChunkBatchState Batch;
		}

		internal static string Describe() =>
			$"sd{DigestsSent}/{DigestsChecked}-smm{Mismatches}-sreq{Requests}-sst{StatesSent}/{StatesApplied}-upd{Updated}-adopt{Adopted}-move{Moved}-spawn{Spawned}-rm{Removed}-skip{Skipped}-queue{Queue.Count}-blocked{LocalCreatesBlocked}/{LocalProductsBlocked}";

		internal static int Tracked => All.Count;

		internal static IEnumerable<Storage> AllStorages => All.Where(s => s != null);

		internal static void Track(Storage storage)
		{
			if (storage != null) All.Add(storage);
		}

		internal static void Untrack(Storage storage) => All.Remove(storage);

		// --- what is reconciled (the same filter on both sides) ---

		internal static bool Counts(Storage storage, out int holderNetId, out int index)
		{
			holderNetId = 0;
			index = -1;
			if (storage == null || storage.IsNullOrDestroyed()) return false;
			var go = storage.gameObject;
			if (go == null || !go.activeInHierarchy) return false;
			if (go.GetComponent<MinionIdentity>() != null || go.GetComponent<SolidTransferArm>() != null || go.GetComponent<Equippable>() != null || go.GetComponent<LiquidPumpingStation>() != null) return false;
			if (storage.storageID == ONI_Together.SharedUniverse.PodMailbox.OutboxStorageId || storage.storageID == ONI_Together.SharedUniverse.PodMailbox.TransitStorageId) return false;
			if (go.TryGetComponent<Pickupable>(out var held) && (held.storage != null || ONI_Together.Patches.World.SolidConduitSyncHelper.IsOnSolidConduit(held))) return false;
			// A repair errand's material storage exists on the host only (clients run no chores): listed in a chunk's
			// state, its unresolved holder made the client back the whole chunk off for 60 s (2026-12-15, 8 times).
			if (IsHostOnlyHelper(go)) return false;
			var identity = go.GetExistingNetIdentity();
			if (identity == null || identity.NetId == 0 || !EntityReconciler.InReplicatedWorld(go)) return false;
			// Rocket modules in flight sit off the grid (no chunk): their cargo bays and fuel/oxidizer tanks are mirrored
			// by their StorageSyncer only (m4/rockets-2); on a launch pad both paths apply the host's items the same way.
			if (!Grid.IsValidCell(Grid.PosToCell(go))) return false;
			go.GetComponents(ComponentBuffer);
			index = ComponentBuffer.IndexOf(storage);
			ComponentBuffer.Clear();
			if (index < 0 || index >= StorageDigest.MaxStoragesPerHolder) return false;
			holderNetId = identity.NetId;
			return true;
		}

		private static readonly Tag RepairableStorageProxyTag = new Tag(Shared.Sync.HostOnlyHelperRules.RepairableStorageProxyId);

		/// <summary>A storage holder only the host makes (see <see cref="Shared.Sync.HostOnlyHelperRules"/>).</summary>
		internal static bool IsHostOnlyHelper(GameObject go)
		{
			return go != null && go.TryGetComponent<KPrefabID>(out var kpid) && kpid != null && kpid.PrefabTag == RepairableStorageProxyTag;
		}

		internal static bool CountsItem(GameObject go, out NetworkIdentity identity, out KPrefabID kpid, out PrimaryElement pe)
		{
			identity = null;
			kpid = null;
			pe = null;
			if (go == null || go.IsNullOrDestroyed()) return false;
			if (!go.TryGetComponent(out kpid) || !go.TryGetComponent(out pe) || !StorageDigest.Counts(pe.Mass)) return false;
			if (go.GetComponent<CreatureBrain>() != null || go.GetComponent<MinionIdentity>() != null || go.GetComponent<Health>() != null || go.GetComponent<RemoteWorker>() != null) return false;
			identity = go.GetExistingNetIdentity();
			return identity != null && identity.NetId != 0;
		}

		/// <summary>Client: a stored item without mass (left out of the digest) whose NetId the host lists in this storage.</summary>
		private static bool DrainedHostItem(GameObject go, HashSet<int> hostIds, out NetworkIdentity identity, out KPrefabID kpid, out PrimaryElement pe)
		{
			identity = null;
			kpid = null;
			pe = null;
			if (go == null || go.IsNullOrDestroyed()) return false;
			if (!go.TryGetComponent(out kpid) || !go.TryGetComponent(out pe)) return false;
			if (go.GetComponent<CreatureBrain>() != null || go.GetComponent<MinionIdentity>() != null || go.GetComponent<Health>() != null || go.GetComponent<RemoteWorker>() != null) return false;
			identity = go.GetExistingNetIdentity();
			return identity != null && StorageDigest.RefillsDrained(pe.Mass, identity.NetId, hostIds);
		}

		private static Dictionary<int, ChunkDigest> Compute(List<int> chunks, int width)
		{
			var result = new Dictionary<int, ChunkDigest>(chunks.Count);
			foreach (int chunk in chunks) result[chunk] = default;
			foreach (var storage in All)
			{
				if (storage == null) { Dead.Add(storage); continue; }
				int chunk = EntityDigest.ChunkOf(Grid.PosToCell(storage), width);
				if (!result.TryGetValue(chunk, out var d) || !Counts(storage, out int holder, out int index)) continue;
				foreach (var go in storage.items)
				{
					if (!CountsItem(go, out var identity, out var kpid, out var pe)) continue;
					d.Add(StorageDigest.Item(holder, index, identity.NetId, kpid.PrefabTag.GetHashCode(), pe.Mass));
				}
				result[chunk] = d;
			}
			foreach (var dead in Dead) All.Remove(dead);
			Dead.Clear();
			return result;
		}

		// --- host ---

		private static readonly StorageStepWatch<Storage> StepWatch = new StorageStepWatch<Storage>();
		internal static long StepMarks;

		/// <summary>
		/// Host, before each digest batch: a storage whose items crossed a mass step since the last scan (consumed or
		/// produced in place, which fires no Store/Remove) puts its chunk into the next batch (StorageStepWatch).
		/// </summary>
		internal static void HostWatchSteps(DigestSchedule schedule)
		{
			if (!Enabled || schedule == null) return;
			using var _ = Shared.Profiling.Profiler.Scope();
			int width = Grid.WidthInCells;
			StepWatch.Begin();
			double now = MonotonicClock.Seconds;
			foreach (var storage in All)
			{
				if (storage == null || !Counts(storage, out int holder, out int index)) continue;
				// Flow buffers refill and drain every tick; their chunk objects churn on clients anyway (open issue: the
				// client's own pumps, vents and toilets), so they keep the walk's pace instead of marking every 20 s.
				var go = storage.gameObject;
				if (go.GetComponent<Pump>() != null || go.GetComponent<Vent>() != null || go.GetComponent<FlushToilet>() != null || go.GetComponent<Toilet>() != null) continue;
				ulong signature = 0;
				foreach (var item in storage.items)
				{
					if (!CountsItem(item, out var identity, out var kpid, out var pe)) continue;
					signature ^= StorageDigest.Item(holder, index, identity.NetId, kpid.PrefabTag.GetHashCode(), pe.Mass);
				}
				if (!StepWatch.Observe(storage, signature, now)) continue;
				schedule.MarkUrgent(EntityDigest.ChunkOf(Grid.PosToCell(storage), width));
				StepMarks++;
			}
			StepWatch.End();
		}

		/// <summary>Host: the storage digest of the batch the entity digest just covered.</summary>
		internal static void HostDigest(List<int> batch)
		{
			if (!Enabled || batch.Count == 0) return;
			int width = Grid.WidthInCells;
			var digests = Compute(batch, width);
			var packet = new StorageDigestPacket { GridWidth = width };
			foreach (int chunk in batch)
			{
				packet.Chunks.Add(chunk);
				packet.Hashes.Add(digests[chunk].Hash);
				packet.Counts.Add(digests[chunk].Count);
			}
			PacketSender.SendToAllClients(packet);
			DigestsSent++;
		}

		internal static void OnResyncRequest(StorageResyncRequestPacket packet)
		{
			if (!MultiplayerSession.IsHost || Grid.WidthInCells == 0 || packet?.Chunks == null || packet.Chunks.Count == 0) return;
			int chunksServed = System.Math.Min(packet.Chunks.Count, ChunksPerRequest);
			int servedCount = 0;
			int totalStorages = 0;
			int totalItems = 0;
			for (int c = 0; c < chunksServed; c++)
			{
				int chunk = packet.Chunks[c];
				if ((ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsSwapping
						&& ONI_Together.SharedUniverse.LiveWorldSwapGuard.SwappingRect.IntersectsChunk(chunk, Grid.WidthInCells))
					|| ONI_Together.SharedUniverse.LiveWorldSwapService.IsClientPendingSwapForChunk(packet.RequesterId, chunk, Grid.WidthInCells))
				{
					continue;
				}
				var state = BuildState(chunk);
				PacketSender.SendToPlayer(packet.RequesterId, state);
				StatesSent++;
				servedCount++;
				totalStorages += state.Storages.Count;
				for (int i = 0; i < state.Storages.Count; i++)
					totalItems += state.Storages[i].Items != null ? state.Storages[i].Items.Count : 0;
			}
			if (servedCount > 0 && HostResyncLogLimiter.ShouldEmit(packet.RequesterId, MonotonicClock.Seconds, 15.0, out int suppressed))
			{
				string actor = DedicatedDiagnostics.FormatActor(packet.RequesterId);
				DebugConsole.Log($"[StorageReconciler] Resync served: target={actor} chunks=[{string.Join(",", packet.Chunks.Take(chunksServed))}] storages={totalStorages} items={totalItems} totalStatesSent={StatesSent}{DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}");
			}
		}

		private static StorageChunkStatePacket BuildState(int chunk)
		{
			int width = Grid.WidthInCells;
			var state = new StorageChunkStatePacket { GridWidth = width, Chunk = chunk };
			foreach (var storage in All)
			{
				if (storage == null || EntityDigest.ChunkOf(Grid.PosToCell(storage), width) != chunk) continue;
				if (!Counts(storage, out int holder, out int index)) continue;
				var entry = new StorageChunkStatePacket.StorageEntry { HolderNetId = holder, Index = (byte)index, Items = new List<StorageChunkStatePacket.ItemEntry>() };
				foreach (var go in storage.items)
				{
					if (!CountsItem(go, out var identity, out var kpid, out var pe)) continue;
					entry.Items.Add(new StorageChunkStatePacket.ItemEntry
					{
						NetId = identity.NetId,
						PrefabHash = kpid.PrefabTag.GetHashCode(),
						IsElement = ONI_Together.Patches.World.PickupablePatches.IsElementResource(go, pe),
						Mass = pe.Mass, Temperature = pe.Temperature, DiseaseIdx = pe.DiseaseIdx, DiseaseCount = pe.DiseaseCount,
					});
				}
				state.Storages.Add(entry);
			}
			return state;
		}

		// --- client ---

		internal static void OnDigest(StorageDigestPacket packet)
		{
			if (MultiplayerSession.IsHost || packet.GridWidth != Grid.WidthInCells || !Utils.IsInGame() || ONI_Together.SharedUniverse.LiveWorldSwapGuard.IsSwapping) return;
			double now = MonotonicClock.Seconds;
			_lastDigestAt = now;
			var local = Compute(packet.Chunks, packet.GridWidth);
			for (int i = 0; i < packet.Chunks.Count; i++)
			{
				int chunk = packet.Chunks[i];
				var d = local[chunk];
				bool match = d.Hash == packet.Hashes[i] && d.Count == packet.Counts[i];
				if (match)
				{
					UnresolvedChunkFails.Remove(chunk);
					if (UnresolvedChunkBackoffUntil.Remove(chunk))
						DebugConsole.Log($"[StorageReconciler] Chunk {chunk} recovered from backoff (activeBackoffs={UnresolvedChunkBackoffUntil.Count}).");
				}
				else
				{
					Mismatches++;
					if (UnresolvedChunkBackoffUntil.TryGetValue(chunk, out double until))
					{
						if (now < until)
							continue;
						UnresolvedChunkBackoffUntil.Remove(chunk);
						UnresolvedChunkFails.Remove(chunk);
						if (BackoffExpireLogLimiter.ShouldEmit(chunk, now, 60.0, out int suppressed))
							DebugConsole.Log($"[StorageReconciler] Chunk {chunk} backoff expired, retrying resync (activeBackoffs={UnresolvedChunkBackoffUntil.Count}){DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}.");
					}
				}
				Planner.Observe(chunk, match);
			}
			DigestsChecked++;
			var request = Planner.Take(now);
			if (request.Count == 0) return;
			Requests++;
			PacketSender.SendToHost(new StorageResyncRequestPacket { RequesterId = MultiplayerSession.LocalUserID, Chunks = request });
		}

		internal static void OnChunkState(StorageChunkStatePacket state)
		{
			if (MultiplayerSession.IsHost || state.GridWidth != Grid.WidthInCells || !Utils.IsInGame()) return;
			StatesApplied++;
			// Which storage the host lists each NetId in: a local item carrying it is left for that storage to move.
			var claimed = new Dictionary<int, long>();
			foreach (var s in state.Storages)
				foreach (var item in s.Items)
					if (item.NetId != 0) claimed[item.NetId] = StorageKey(s.HolderNetId, s.Index);
			if (state.Storages.Count == 0) return;
			var batch = new ChunkBatchState { Chunk = state.Chunk, Remaining = state.Storages.Count };
			foreach (var s in state.Storages)
				Queue.Enqueue(new Pending { Chunk = state.Chunk, Entry = s, Claimed = claimed, Batch = batch });
			// Right away while the frame budget lasts: a store or removal packet right behind this state must land on top of
			// it, not be undone by it a frame later.
			Drain();
		}

		private static long StorageKey(int holder, int index) => ((long)holder << 8) | (uint)index;

		/// <summary>Client, every frame: apply queued storage states within the frame budget.</summary>
		internal static void ClientTick()
		{
			Budget.NewFrame();
			Drain();
		}

		private static void CompleteBatchEntry(ChunkBatchState batch)
		{
			if (batch == null) return;
			batch.Remaining--;
			if (batch.Remaining > 0) return;

			int prevFails = UnresolvedChunkFails.TryGetValue(batch.Chunk, out int prev) ? prev : 0;
			StorageBackoffRules.EvaluateBatch(prevFails, batch.UnresolvedCount, batch.AppliedAnyChange, out int nextFails, out bool shouldBackoff);
			if (nextFails == 0)
				UnresolvedChunkFails.Remove(batch.Chunk);
			else
				UnresolvedChunkFails[batch.Chunk] = nextFails;

			if (shouldBackoff)
			{
				double now = MonotonicClock.Seconds;
				UnresolvedChunkBackoffUntil[batch.Chunk] = now + UnresolvedChunkBackoffSeconds;
				var warnKey = (batch.Chunk, batch.LastUnresolvedHolder);
				if (!LastBackoffWarnAt.TryGetValue(warnKey, out double lastWarn) || now - lastWarn >= BackoffWarnThrottleSeconds)
				{
					if (LastBackoffWarnAt.Count > 256)
						LastBackoffWarnAt.Clear();
					LastBackoffWarnAt[warnKey] = now;
					DebugConsole.LogWarning($"[StorageReconciler] Backing off chunk {batch.Chunk} for {UnresolvedChunkBackoffSeconds:F0}s: unresolved holder NetId={batch.LastUnresolvedHolder}:{batch.LastUnresolvedIndex} (fails={nextFails}, unresolved={batch.UnresolvedCount}, activeBackoffs={UnresolvedChunkBackoffUntil.Count})");
				}
			}
		}

		private static void Drain()
		{
			if (Queue.Count == 0) return;
			if (MultiplayerSession.IsHost || !Utils.IsInGame()) { Queue.Clear(); return; }
			while (Queue.Count > 0)
			{
				var pending = Queue.Peek();
				if (!TryResolve(pending.Entry.HolderNetId, pending.Entry.Index, out var storage))
				{
					Queue.Dequeue();
					Skipped++;
					if (pending.Batch != null)
					{
						pending.Batch.UnresolvedCount++;
						pending.Batch.LastUnresolvedHolder = pending.Entry.HolderNetId;
						pending.Batch.LastUnresolvedIndex = pending.Entry.Index;
						CompleteBatchEntry(pending.Batch);
					}
					continue;
				}
				long key = StorageKey(pending.Entry.HolderNetId, pending.Entry.Index);
				var claimed = pending.Claimed;
				bool done;
				bool changed = false;
				try
				{
					done = Apply(storage, pending.Entry.Items, id => claimed.TryGetValue(id, out long where) && where != key, budgeted: true, out changed);
				}
				catch (System.Exception ex)
				{
					// A state that throws must not stay at the head of the queue and block every later one (integration audit).
					Queue.Dequeue();
					Skipped++;
					CompleteBatchEntry(pending.Batch);
					DebugConsole.LogWarning($"[StorageReconciler] state {pending.Entry.HolderNetId}:{pending.Entry.Index} failed, skipped: {ex.Message}");
					continue;
				}
				if (!done)
					break;
				Queue.Dequeue();
				if (pending.Batch != null)
				{
					if (changed) pending.Batch.AppliedAnyChange = true;
					CompleteBatchEntry(pending.Batch);
				}
			}
		}

		private static bool TryResolve(int holderNetId, int index, out Storage storage)
		{
			storage = null;
			if (!NetworkIdentityRegistry.TryGetGameObject(holderNetId, out var go) || go == null) return false;
			go.GetComponents(ComponentBuffer);
			if (index < ComponentBuffer.Count) storage = ComponentBuffer[index];
			ComponentBuffer.Clear();
			return storage != null && Counts(storage, out int holder, out int localIndex) && holder == holderNetId && localIndex == index;
		}

		/// <summary>Client: make this storage hold exactly the host's items now (StorageSyncer's blob of a mirrored storage).</summary>
		internal static void ApplyNow(Storage storage, List<StorageChunkStatePacket.ItemEntry> host)
		{
			if (storage == null || MultiplayerSession.IsHost) return;
			Apply(storage, host, _ => false, budgeted: false, out _);
		}

		/// <summary>False when the frame budget is used up (budgeted only); the storage is then tried again next frame.</summary>
		private static bool Apply(Storage storage, List<StorageChunkStatePacket.ItemEntry> host, System.Func<int, bool> claimedElsewhere, bool budgeted, out bool appliedAnyChange)
		{
			appliedAnyChange = false;
			var localItems = new List<GameObject>();
			var localFacts = new List<StoredItemFacts>();
			HashSet<int> hostIds = null;
			foreach (var go in storage.items)
			{
				if (!CountsItem(go, out var identity, out var kpid, out var pe))
				{
					// Drained to zero mass by local flow but still under the host's NetId: refill it (StorageDigest.RefillsDrained).
					if (hostIds == null) hostIds = new HashSet<int>(host.Select(i => i.NetId));
					if (!DrainedHostItem(go, hostIds, out identity, out kpid, out pe)) continue;
				}
				localItems.Add(go);
				localFacts.Add(new StoredItemFacts(identity.NetId, kpid.PrefabTag.GetHashCode(), pe.Mass));
			}
			var hostFacts = host.Select(i => new StoredItemFacts(i.NetId, i.PrefabHash, i.Mass)).ToList();
			var steps = StoragePlanner.Plan(hostFacts, localFacts, id => ElsewhereItem(id, storage) != null, claimedElsewhere);
			int heavy = StorageDigest.HeavySteps(steps);
			if (budgeted && !Budget.TryTake(heavy)) return false;

			int spawned = 0, removed = 0, moved = 0, adopted = 0, updated = 0;
			GameObject lastValueChangedGo = null;
			Applying++;
			ONI_Together.Patches.World.ClearablePatches.SuppressItemPackets++;
			try
			{
				foreach (var step in steps)
				{
					try
					{
						switch (step.Kind)
						{
							case StorageStepKind.Remove:
								{
									var go = localItems[step.Local];
									storage.Remove(go, false);
									// Unregister before deferred Unity Destroy so another ApplyNow in the same frame
									// cannot pick up this doomed object via ElsewhereItem.
									if (go.TryGetComponent<NetworkIdentity>(out var doomedId) && doomedId.NetId != 0)
										NetworkIdentityRegistry.Unregister(doomedId.NetId, doomedId);
									Utils.DestroyReplicatedItem(go);
									removed++;
									break;
								}
							case StorageStepKind.Update:
								{
									var go = localItems[step.Local];
									if (ApplyValues(go, host[step.Host]))
									{
										Updated++;
										updated++;
										lastValueChangedGo = go;
									}
									break;
								}
							case StorageStepKind.Adopt:
								{
									var go = localItems[step.Local];
									int netId = host[step.Host].NetId;
									if (netId != 0 && !NetworkIdentityRegistry.Exists(netId)) go.GetExistingNetIdentity()?.OverrideNetId(netId);
									if (ApplyValues(go, host[step.Host]))
										lastValueChangedGo = go;
									adopted++;
									break;
								}
							case StorageStepKind.MoveIn:
								{
									var go = ElsewhereItem(host[step.Host].NetId, storage);
									if (go == null) { Skipped++; break; }
									// A suit a duplicant still wears here comes off first (stored while equipped, it stayed
									// on the duplicant's body and in its equipment slot).
									SuitStateApplier.DetachForStorage(go);
									var pickupable = go.GetComponent<Pickupable>();
									if (pickupable.storage != null) pickupable.storage.Transfer(go, storage, block_events: false, hide_popups: true);
									else storage.Store(go, hide_popups: true, block_events: false, do_disease_transfer: false);
									if (ApplyValues(go, host[step.Host]))
										lastValueChangedGo = go;
									moved++;
									break;
								}
							case StorageStepKind.Spawn:
								if (Create(storage, host[step.Host]) != null) spawned++;
								else Skipped++;
								break;
						}
					}
					catch (System.Exception ex)
					{
						Skipped++;
						DebugConsole.LogWarning($"[StorageReconciler] {step} in {EntityDump.PrefabOf(storage.gameObject)}: {ex.Message}");
					}
				}
			}
			finally
			{
				ONI_Together.Patches.World.ClearablePatches.SuppressItemPackets--;
				Applying--;
			}
			// In-place PrimaryElement.Mass updates do not fire GameHashes.OnStorageChange automatically;
			// IrrigationMonitor and FertilizationMonitor are purely event-driven on OnStorageChange.
			if (lastValueChangedGo != null && !storage.IsNullOrDestroyed())
				storage.Trigger((int)GameHashes.OnStorageChange, lastValueChangedGo);
			appliedAnyChange = (spawned + removed + moved + adopted + updated) > 0;
			if (appliedAnyChange && !storage.IsNullOrDestroyed())
				BuildingMeterVisualSyncManager.RefreshStorageBackedMeters(storage.gameObject);
			Spawned += spawned; Removed += removed; Moved += moved; Adopted += adopted;
			ObserveFlowBufferFlip(storage, spawned, removed);
			if (spawned + removed + moved + adopted > 0)
			{
				int holderId = storage.gameObject.GetExistingNetIdentity()?.NetId ?? 0;
				if (DebugConsole.VerboseEnabled)
				{
					DebugConsole.LogVerbose($"[StorageReconciler] {EntityDump.PrefabOf(storage.gameObject)} {holderId}: spawned {spawned}, removed {removed}, moved {moved}, adopted {adopted} (host {host.Count}, local {localItems.Count})");
				}
				else if (ClientApplyLogLimiter.ShouldEmit(holderId, MonotonicClock.Seconds, 30.0, out int suppressed))
				{
					DebugConsole.Log($"[StorageReconciler] Reconciled {EntityDump.PrefabOf(storage.gameObject)}#{holderId}: spawned={spawned} removed={removed} moved={moved} adopted={adopted} updated={updated} (host={host.Count}, local={localItems.Count}){DiagnosticLogRateLimiter<int>.FormatSuppressedSuffix(suppressed)}");
				}
			}
			return true;
		}

		/// <summary>The loose or otherwise stored item this client has under <paramref name="netId"/>, outside <paramref name="storage"/>.</summary>
		private static GameObject ElsewhereItem(int netId, Storage storage)
		{
			if (netId == 0 || !NetworkIdentityRegistry.Exists(netId) || !NetworkIdentityRegistry.TryGetGameObject(netId, out var go) || go == null) return null;
			if (!go.TryGetComponent<Pickupable>(out var pickupable) || pickupable.storage == storage) return null;
			if (go.GetComponent<CreatureBrain>() != null || go.GetComponent<MinionIdentity>() != null || go.GetComponent<Health>() != null) return null;
			if (pickupable.storage != null && pickupable.storage.GetComponent<MinionIdentity>() != null) return null;
			return go;
		}

		/// <summary>The host's mass, temperature and germs; true when something changed.</summary>
		private static bool ApplyValues(GameObject go, StorageChunkStatePacket.ItemEntry item)
		{
			if (!go.TryGetComponent<PrimaryElement>(out var pe)) return false;
			bool changed = false;
			if (item.Mass > 0f && Mathf.Abs(pe.Mass - item.Mass) > 0.0001f) { pe.Mass = item.Mass; changed = true; }
			if (item.Temperature > 0f && Mathf.Abs(pe.Temperature - item.Temperature) > 0.01f) { pe.Temperature = item.Temperature; changed = true; }
			if (pe.DiseaseIdx != item.DiseaseIdx || pe.DiseaseCount != item.DiseaseCount)
			{
				if (pe.DiseaseCount > 0) pe.ModifyDiseaseCount(-pe.DiseaseCount, Reason);
				if (item.DiseaseIdx != byte.MaxValue && item.DiseaseCount > 0) pe.AddDisease(item.DiseaseIdx, item.DiseaseCount, Reason);
				changed = true;
			}
			return changed;
		}

		/// <summary>The host's item, created in <paramref name="storage"/> under the host's NetId (as Storage.AddLiquid / AddGasChunk / AddOre would).</summary>
		private static GameObject Create(Storage storage, StorageChunkStatePacket.ItemEntry item, bool consumePendingRemoval = true)
		{
			if (!StorageDigest.Counts(item.Mass)) return null;
			if (item.NetId != 0 && NetworkIdentityRegistry.Exists(item.NetId)) return null; // held by something that is not an item
			var tag = new Tag(item.PrefabHash);
			var position = storage.transform.GetPosition();
			GameObject go = null;
			var element = item.IsElement ? ElementLoader.GetElement(tag) : null;
			if (element != null && element.substance != null)
			{
				if (element.IsLiquid)
					go = LiquidSourceManager.Instance.CreateChunk(element.id, item.Mass, item.Temperature, item.DiseaseIdx, item.DiseaseCount, position)?.gameObject;
				else if (element.IsGas)
					go = GasSourceManager.Instance.CreateChunk(element.id, item.Mass, item.Temperature, item.DiseaseIdx, item.DiseaseCount, position)?.gameObject;
				else
				{
					go = element.substance.SpawnResource(position, item.Mass, item.Temperature, item.DiseaseIdx, item.DiseaseCount, prevent_merge: true, forceTemperature: false, manual_activation: true);
					if (go != null)
					{
						go.GetComponent<Pickupable>().prevent_absorb_until_stored = true;
						element.substance.ActivateSubstanceGameObject(go, item.DiseaseIdx, item.DiseaseCount);
					}
				}
			}
			else
			{
				var prefab = Assets.TryGetPrefab(tag);
				if (prefab == null) return null;
				go = GameUtil.KInstantiate(prefab, position, Grid.SceneLayer.Ore);
				if (go == null) return null;
				go.SetActive(true);
				if (go.TryGetComponent<PrimaryElement>(out var pe))
				{
					pe.Mass = item.Mass;
					if (item.Temperature > 0f) pe.Temperature = item.Temperature;
					if (item.DiseaseIdx != byte.MaxValue && item.DiseaseCount > 0) pe.AddDisease(item.DiseaseIdx, item.DiseaseCount, Reason);
				}
			}
			if (go == null) return null;
			if (item.NetId != 0)
			{
				var identity = go.AddOrGet<NetworkIdentity>();
				identity.OverrideNetId(item.NetId);
				// A store or a removal of this NetId may have arrived before the client had it; the host's state is newer.
				StorageItemPacket.TryConsumePending(item.NetId);
				if (consumePendingRemoval)
					GroundItemPickedUpPacket.TryConsumePending(item.NetId);
			}
			storage.Store(go, hide_popups: true, block_events: false, do_disease_transfer: false);
			return go;
		}

		/// <summary>
		/// Client: creates an item directly inside <paramref name="storage"/> when a real-time
		/// <see cref="StorageItemPacket"/> arrives for a split/in-storage chunk the client never saw loose.
		/// </summary>
		internal static GameObject CreateFromStorePacket(Storage storage, int netId, int prefabHash, bool isElement, float mass, float temperature, byte diseaseIdx, int diseaseCount)
		{
			if (storage == null || MultiplayerSession.IsHost) return null;
			// A removal queued before this store (same ordered channel) was for an older object with this deterministic
			// NetId (the previous gas chunk of a pump, the previous pile in the cell); it used to keep the new one out.
			if (netId != 0)
				GroundItemPickedUpPacket.SupersedePending(netId);
			var entry = new StorageChunkStatePacket.ItemEntry
			{
				NetId = netId,
				PrefabHash = prefabHash,
				IsElement = isElement,
				Mass = mass,
				Temperature = temperature,
				DiseaseIdx = diseaseIdx,
				DiseaseCount = diseaseCount,
			};
			Applying++;
			ONI_Together.Patches.World.ClearablePatches.SuppressItemPackets++;
			try
			{
				return Create(storage, entry, consumePendingRemoval: false);
			}
			finally
			{
				ONI_Together.Patches.World.ClearablePatches.SuppressItemPackets--;
				Applying--;
			}
		}

		/// <summary>
		/// Client: building logic (conduit consumers, element consumers and converters, toilets, plants, geysers)
		/// would create a new stored chunk here under a NetId of its own. It does not: the host's chunk arrives
		/// with the host's NetId, and later local flow only changes its mass.
		/// </summary>
		internal static bool ShouldBlockLocalCreate(Storage storage, SimHashes element)
		{
			if (!BlockLocalCreation || Applying > 0 || storage == null || !MultiplayerSession.IsClient || !MultiplayerSession.InActiveSession) return false;
			if (MonotonicClock.Seconds - _lastDigestAt > DigestsAliveSeconds || !Utils.IsInGame()) return false;
			var go = storage.gameObject;
			if (go.GetComponent<BuildingComplete>() == null
				&& !go.HasTag(GameTags.Plant)
				&& !go.HasTag(GameTags.GeyserFeature)
				&& go.GetComponent<ElementConsumer>() == null)
				return false;
			if (storage.FindPrimaryElement(element) != null || !Counts(storage, out _, out _)) return false;
			LocalCreatesBlocked++;
			return true;
		}

		internal static void OnWorldLiveSwapped()
		{
			Queue.Clear();
			Planner.Clear();
			UnresolvedChunkFails.Clear();
			UnresolvedChunkBackoffUntil.Clear();
			FlowBufferFlips.Clear();
			Dead.Clear();
			All.RemoveWhere(s => s == null || s.IsNullOrDestroyed());
		}

		internal static void Reset()
		{
			Queue.Clear();
			Planner.Clear();
			UnresolvedChunkFails.Clear();
			UnresolvedChunkBackoffUntil.Clear();
			FlowBufferFlips.Clear();
			LastBackoffWarnAt.Clear();
			HostResyncLogLimiter.Clear();
			BackoffExpireLogLimiter.Clear();
			ClientApplyLogLimiter.Clear();
			_lastDigestAt = -1000.0;
		}

		internal static void ResetOnLevelLoad()
		{
			Reset();
			All.Clear();
			Dead.Clear();
			StepWatch.Clear();
		}
	}
}
