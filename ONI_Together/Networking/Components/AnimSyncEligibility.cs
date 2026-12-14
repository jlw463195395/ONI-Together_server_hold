using UnityEngine;

namespace ONI_Together.Networking.Components
{
	internal static class AnimSyncEligibility
	{
		internal static bool IsAnimatedCritter(GameObject go)
		{
			return go != null
				&& (go.HasTag(GameTags.Creature) || go.GetComponent<CreatureBrain>() != null)
				&& !go.HasTag(GameTags.BaseMinion)
				&& go.GetComponent<KBatchedAnimController>() != null;
		}

		internal static bool IsAnimatedBuilding(GameObject go)
		{
			if (go == null
				|| go.GetComponent<BuildingComplete>() == null
				|| go.GetComponent<KBatchedAnimController>() == null)
			{
				return false;
			}

			// Limit building sync to components with visible state-driven animation changes. perf/net M3 (B-F4):
			// wires, pipes, rails and logic wires (IHaveUtilityNetworkMgr / KAnimGraphTileVisualizer only) draw their
			// connections from the client's own network and were most of the 178 unchanged AnimSyncs per second.
			if (go.GetComponent<Operational>() != null
				|| go.GetComponent<Door>() != null
				|| go.GetComponent<ComplexFabricator>() != null
				|| go.GetComponent<StorageLocker>() != null
				|| go.GetComponent<RationBox>() != null
				|| go.GetComponent<PlantablePlot>() != null
				|| go.GetComponent<SingleEntityReceptacle>() != null
				|| go.GetComponent<TrapTrigger>() != null
				|| go.GetComponent<CreatureDeliveryPoint>() != null
				|| go.GetComponent<Toilet>() != null
				|| go.GetComponent<FlushToilet>() != null
				|| go.GetComponent<Artable>() != null
				|| go.GetComponent<MonumentPart>() != null)
			{
				return true;
			}

			// StorageTile is a GameStateMachine (not a Component), so identify via KPrefabID tag.
			return go.TryGetComponent<KPrefabID>(out var kpid) && kpid != null && kpid.PrefabTag == StorageTileConfig.ID;
		}

		internal static bool IsAnimatedPlant(GameObject go)
		{
			return go != null
				&& go.GetComponent<KBatchedAnimController>() != null
				&& (go.GetComponent<Growing>() != null
					|| go.GetComponent<WiltCondition>() != null
					|| go.HasTag(GameTags.Plant));
		}

		internal static bool IsAnimatedGeyser(GameObject go)
		{
			return go != null
				&& go.GetComponent<Geyser>() != null
				&& go.GetComponent<KBatchedAnimController>() != null;
		}

		internal static bool IsAnimatedNonMinion(GameObject go)
		{
			return IsAnimatedCritter(go) || IsAnimatedBuilding(go) || IsAnimatedPlant(go) || IsAnimatedGeyser(go);
		}
	}
}
