using System.Collections;
using System.Collections.Generic;
using ONI_Together.DebugTools;
using Shared.Helpers;
using Shared.Sync;
using UnityEngine;

namespace ONI_Together.Networking.OxySync.Components
{
	/// <summary>
	/// Branches of branching plants (Arbor tree, Bonbon tree) follow the host's trunk (<see cref="PlantBranchSlots"/>).
	/// A branch is not a plant of its own: PlantBranchGrower grows it in one of its slots (SpawnBranchAtIndex sets the
	/// branch's Trunk), and PlantBranch.Instance.StartSM destroys a branch without a trunk. The host used to send each new
	/// branch as a wild plant (RpcSpawnPlant), so a client instantiated the branch prefab alone and it destroyed itself
	/// ("Tree Branch loaded with missing trunk reference. Destroying..."), while the client's copies of the trees grew their
	/// own random branches (188, shared universe: right after a claim the new crew revealed seven Arbor trees outside the
	/// home base, the host grew 23 branches in their worldgen state, the client kept none of them and had 6 of its own).
	/// Now the host reports trunk and slot, the client grows that branch in that slot, and clients never grow branches
	/// themselves (<c>Patches.World.Plants.PlantBranchGrowerClientPatch</c>).
	/// </summary>
	internal static class PlantBranchSync
	{
		/// <summary>GameHashes.TreeBranchCountChanged, which SpawnRandomBranch triggers on the trunk.</summary>
		private const int TreeBranchCountChanged = -1586842875;

		public struct BranchData
		{
			public int BranchNetId;
			public int TrunkNetId;
			public int TrunkCell;
			public int BranchCell;
			public int Slot;
			public string Prefab;
			public float Maturity;

			public override string ToString() => $"{Prefab} #{BranchNetId} at {BranchCell}, trunk #{TrunkNetId} at {TrunkCell} slot {Slot}";
		}

		/// <summary>Branch reports still waiting for their trunk (a removal cancels them).</summary>
		private static readonly HashSet<int> _waiting = new HashSet<int>();

		public static void ResetOnLevelLoad() => _waiting.Clear();

		public static bool IsBranch(GameObject go) =>
			go != null && (go.GetSMI<PlantBranch.Instance>() != null || go.GetDef<PlantBranch.Def>() != null);

		/// <summary>HOST: the branch, its trunk and its slot. False when <paramref name="go"/> is not a branch.</summary>
		public static bool TryDescribe(GameObject go, out BranchData data)
		{
			data = default;
			var branch = go != null ? go.GetSMI<PlantBranch.Instance>() : null;
			if (branch == null && (go == null || go.GetDef<PlantBranch.Def>() == null))
				return false;
			int cell = Grid.PosToCell(go);
			if (!Grid.IsValidCell(cell))
				return false;
			data.BranchCell = cell;
			data.Prefab = go.PrefabID().Name;
			data.BranchNetId = NetIdentityHelper.AddOrGetNetId(go, 0);
			data.Slot = -1;
			data.TrunkCell = Grid.InvalidCell;
			var growing = go.GetComponent<IManageGrowingStates>() ?? go.GetSMI<IManageGrowingStates>();
			data.Maturity = growing != null ? growing.PercentGrown() : 0f;
			var trunk = branch != null && branch.HasTrunk ? branch.trunk : null;
			if (trunk != null)
			{
				data.TrunkCell = Grid.PosToCell(trunk.gameObject);
				data.TrunkNetId = NetIdentityHelper.GetNetId(trunk.gameObject);
				data.Slot = SlotOnTrunk(trunk, go, cell);
			}
			return true;
		}

		/// <summary>CLIENT: applies one branch report now; false with <paramref name="retry"/> when the trunk is not there yet.</summary>
		public static bool TrySpawn(BranchData data, int attempt, out bool retry)
		{
			retry = false;
			var facts = new BranchSpawnFacts { Slot = data.Slot };
			GameObject known = Find(data.BranchNetId);
			facts.KnownByNetId = known != null;
			PlantBranchGrower.Instance trunk = facts.KnownByNetId ? null : FindTrunk(data);
			GameObject occupant = null;
			if (trunk != null)
			{
				facts.TrunkFound = true;
				facts.TrunkReady = trunk.IsRunning() && trunk.BranchPositionCount > 0;
				facts.PrefabMatches = trunk.def.BRANCH_PREFAB_NAME == data.Prefab;
				facts.SlotCount = trunk.BranchPositionCount;
				int geometrySlot = SlotFromCells(trunk, Grid.PosToCell(trunk.gameObject), data.BranchCell);
				if (facts.Slot < 0)
					facts.Slot = geometrySlot; // the host's branch had lost its trunk reference; its cell still says which slot
				facts.CellMatchesSlot = facts.Slot >= 0 && facts.Slot == geometrySlot;
				if (facts.TrunkReady && facts.Slot >= 0 && facts.Slot < facts.SlotCount)
					occupant = trunk.GetBranch(facts.Slot);
				facts.SlotOccupied = occupant != null;
				GameObject inCell = Grid.IsValidCell(data.BranchCell) ? Grid.Objects[data.BranchCell, (int)ObjectLayer.Plants] : null;
				facts.CellTakenByOther = inCell != null && inCell != occupant && inCell != trunk.gameObject;
			}

			var action = PlantBranchSlots.Decide(facts);
			switch (action)
			{
				case BranchSpawnAction.Known:
					SetMaturity(known, data.Maturity);
					return true;
				case BranchSpawnAction.Adopt:
					NetIdentityHelper.OverrideNetId(occupant, data.BranchNetId);
					SetMaturity(occupant, data.Maturity);
					DebugConsole.Log($"[PlantBranch] Slot {facts.Slot} of the trunk at {data.TrunkCell} already had its branch; it takes the host's NetId ({data})");
					return true;
				case BranchSpawnAction.Spawn:
					Spawn(trunk, facts.Slot, data);
					return true;
				case BranchSpawnAction.WaitForTrunk:
					retry = PlantBranchSlots.ShouldRetry(action, attempt);
					if (!retry)
						DebugConsole.LogWarning($"[PlantBranch] Gave up on {data}: trunk {(trunk == null ? "not found" : "not started")} after {attempt} tries");
					return false;
				default:
					DebugConsole.LogWarning($"[PlantBranch] Not growing {data}: trunk branch={trunk?.def.BRANCH_PREFAB_NAME} slots={facts.SlotCount} slotOnClient={facts.Slot} cellMatches={facts.CellMatchesSlot} cellTaken={facts.CellTakenByOther}");
					return false;
			}
		}

		/// <summary>CLIENT: a report whose trunk is still missing, tried again every <see cref="PlantBranchSlots.TrunkWaitSeconds"/>.</summary>
		public static IEnumerator RetrySpawn(BranchData data)
		{
			_waiting.Add(data.BranchNetId);
			for (int attempt = 1; ; attempt++)
			{
				yield return new WaitForSecondsRealtime(PlantBranchSlots.TrunkWaitSeconds);
				if (!MultiplayerSession.IsClient || !_waiting.Contains(data.BranchNetId))
					break;
				if (TrySpawn(data, attempt, out bool retry) || !retry)
					break;
			}
			_waiting.Remove(data.BranchNetId);
		}

		/// <summary>CLIENT: the host's branch is gone: remove ours (by NetId, else the one in the same slot of the same trunk).</summary>
		public static bool Remove(BranchData data)
		{
			_waiting.Remove(data.BranchNetId);
			GameObject go = Find(data.BranchNetId);
			if (go == null)
			{
				var trunk = FindTrunk(data);
				int slot = trunk != null ? (data.Slot >= 0 ? data.Slot : SlotFromCells(trunk, Grid.PosToCell(trunk.gameObject), data.BranchCell)) : -1;
				if (trunk != null && slot >= 0 && slot < trunk.BranchPositionCount)
					go = trunk.GetBranch(slot);
			}
			if (go == null)
				return false;
			Util.KDestroyGameObject(go);
			return true;
		}

		/// <summary>The tail of PlantBranchGrower.Instance.SpawnRandomBranch for one slot (seed rolls stay with the host).</summary>
		private static void Spawn(PlantBranchGrower.Instance trunk, int slot, BranchData data)
		{
			PlantBranch.Instance branch = trunk.SpawnBranchAtIndex(slot);
			if (branch == null)
			{
				DebugConsole.LogWarning($"[PlantBranch] The trunk at {data.TrunkCell} did not grow slot {slot} ({data})");
				return;
			}
			NetIdentityHelper.OverrideNetId(branch.gameObject, data.BranchNetId);
			SetMaturity(branch.gameObject, data.Maturity);
			branch.StartSM();
			trunk.gameObject.Trigger(TreeBranchCountChanged, branch);
			DebugConsole.Log($"[PlantBranch] Grew {data.Prefab} #{data.BranchNetId} in slot {slot} of the trunk at {data.TrunkCell} (maturity {data.Maturity:F2})");
		}

		private static void SetMaturity(GameObject go, float maturity)
		{
			if (go == null)
				return;
			var growing = go.GetComponent<IManageGrowingStates>() ?? go.GetSMI<IManageGrowingStates>();
			if (growing != null && Mathf.Abs(growing.PercentGrown() - maturity) > 0.001f)
				growing.OverrideMaturityLevel(maturity);
		}

		private static GameObject Find(int netId)
		{
			if (netId == 0 || !NetworkIdentityRegistry.Exists(netId))
				return null;
			return NetworkIdentityRegistry.TryGetGameObject(netId, out var go) ? go : null;
		}

		/// <summary>The trunk by NetId, else the branching plant whose own cell is the reported trunk cell.</summary>
		private static PlantBranchGrower.Instance FindTrunk(BranchData data)
		{
			GameObject go = Find(data.TrunkNetId);
			var trunk = go != null ? go.GetSMI<PlantBranchGrower.Instance>() : null;
			if (trunk != null || !Grid.IsValidCell(data.TrunkCell))
				return trunk;
			GameObject inCell = Grid.Objects[data.TrunkCell, (int)ObjectLayer.Plants];
			if (inCell == null || Grid.PosToCell(inCell) != data.TrunkCell)
				return null;
			return inCell.GetSMI<PlantBranchGrower.Instance>();
		}

		private static int SlotOnTrunk(PlantBranchGrower.Instance trunk, GameObject branch, int branchCell)
		{
			for (int i = 0; i < trunk.BranchPositionCount; i++)
				if (trunk.GetBranch(i) == branch)
					return i;
			return SlotFromCells(trunk, Grid.PosToCell(trunk.gameObject), branchCell);
		}

		private static int SlotFromCells(PlantBranchGrower.Instance trunk, int trunkCell, int branchCell)
		{
			if (!Grid.IsValidCell(trunkCell) || !Grid.IsValidCell(branchCell) || trunk.def.BRANCH_OFFSETS == null)
				return -1;
			var offsets = new List<(int X, int Y)>(trunk.def.BRANCH_OFFSETS.Length);
			foreach (var offset in trunk.def.BRANCH_OFFSETS)
				offsets.Add((offset.x, offset.y));
			Grid.CellToXY(trunkCell, out int tx, out int ty);
			Grid.CellToXY(branchCell, out int bx, out int by);
			return PlantBranchSlots.SlotOf(tx, ty, bx, by, offsets);
		}
	}
}
