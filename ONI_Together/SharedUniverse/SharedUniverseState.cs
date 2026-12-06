using System.Collections.Generic;
using Klei.CustomSettings;
using KSerialization;
using ONI_Together.DebugTools;
using Shared.SharedUniverse;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Universe state saved with the colony: known player keys and names, claimable home worlds and claims.
	/// Lives on the <c>SaveGame</c> object (added in <see cref="SharedUniversePatches"/>), which
	/// <c>SaveManager.Save</c> writes first; KSerialization stores the [Serialize] lists. Saves loaded
	/// without the mod skip the component (<c>SaveLoadRoot.LoadInternal</c> skips unknown component data).
	/// The pure model is <see cref="UniverseState"/>; this class only copies lists in and out.
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public class SharedUniverseState : KMonoBehaviour
	{
		public static SharedUniverseState Instance { get; private set; }

		[Serialize] private int dataVersion = UniverseSaveData.CurrentVersion;
		[Serialize] private List<string> playerKeys = new List<string>();
		[Serialize] private List<string> playerNames = new List<string>();
		[Serialize] private List<int> homeWorldIds = new List<int>();
		[Serialize] private List<int> claimableWorldIds = new List<int>();
		[Serialize] private bool claimableResolved;
		[Serialize] private List<int> foundedWorldIds = new List<int>();

		public UniverseState Model { get; } = new UniverseState();

		public bool IsSharedUniverse => SharedUniverseLayout.IsSharedUniverseCluster(CurrentClusterId());

		public override void OnPrefabInit()
		{
			base.OnPrefabInit();
			Instance = this;
		}

		[System.Runtime.Serialization.OnDeserialized]
		private void OnDeserialized()
		{
			var warnings = Model.Restore(new UniverseSaveData
			{
				Version = dataVersion,
				PlayerKeys = playerKeys,
				PlayerNames = playerNames,
				HomeWorldIds = homeWorldIds,
				ClaimableWorldIds = claimableWorldIds,
				ClaimableResolved = claimableResolved,
				FoundedWorldIds = foundedWorldIds,
			});
			foreach (string warning in warnings)
				DebugConsole.LogWarning($"[SharedUniverse] Save data: {warning}");
			PerPlayerOwnership.NotifyOwnershipChanged();
			DebugConsole.Log($"[SharedUniverse] Loaded {Model.Players.Count} known players, {Model.Claims.ClaimedCount}/{Model.Claims.ClaimableCount} homes claimed.");
		}

		[System.Runtime.Serialization.OnSerializing]
		private void OnSerializing()
		{
			EnsureClaimableWorldsResolved();
			var data = Model.Capture();
			dataVersion = data.Version;
			playerKeys = data.PlayerKeys;
			playerNames = data.PlayerNames;
			homeWorldIds = data.HomeWorldIds;
			claimableWorldIds = data.ClaimableWorldIds;
			claimableResolved = data.ClaimableResolved;
			foundedWorldIds = data.FoundedWorldIds;
		}

		public override void OnSpawn()
		{
			base.OnSpawn();
			EnsureClaimableWorldsResolved();
		}

		public override void OnCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnCleanUp();
		}

		public override void OnForcedCleanUp()
		{
			if (Instance == this)
				Instance = null;
			base.OnForcedCleanUp();
		}

		/// <summary>
		/// First time a shared-universe save has its worlds, record which world ids are claimable homes.
		/// Lazy because the world containers may not exist yet when SaveGame spawns.
		/// </summary>
		public void EnsureClaimableWorldsResolved()
		{
			if (Model.ClaimableResolved || ClusterManager.Instance == null || !IsSharedUniverse)
				return;

			var worlds = new List<KeyValuePair<int, string>>();
			foreach (var world in ClusterManager.Instance.WorldContainers)
			{
				if (world != null && !world.IsModuleInterior)
					worlds.Add(new KeyValuePair<int, string>(world.id, world.worldName));
			}
			if (worlds.Count == 0)
				return;

			var claimable = SharedUniverseLayout.SelectClaimableWorlds(worlds);
			foreach (string warning in Model.SetClaimableWorlds(claimable))
				DebugConsole.LogWarning($"[SharedUniverse] Claim dropped: {warning}");
			DebugConsole.Log($"[SharedUniverse] Shared universe: {claimable.Count} claimable homes [{string.Join(",", claimable)}] of {worlds.Count} worlds.");
			if (claimable.Count != SharedUniverseLayout.HomeWorlds.Count)
				DebugConsole.LogWarning($"[SharedUniverse] Expected {SharedUniverseLayout.HomeWorlds.Count} home worlds in {SharedUniverseLayout.ClusterId}, found {claimable.Count}.");
		}

		/// <summary>The current ClusterLayout setting id, or null before the cluster settings are loaded.</summary>
		public static string CurrentClusterId()
		{
			try
			{
				var config = CustomGameSettingConfigs.ClusterLayout;
				var levels = config?.GetLevels();
				if (CustomGameSettings.Instance == null || levels == null || levels.Count == 0)
					return null;
				return CustomGameSettings.Instance.GetCurrentQualitySetting(config)?.id;
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[SharedUniverse] Could not read the cluster layout setting: {ex.Message}");
				return null;
			}
		}
	}
}
