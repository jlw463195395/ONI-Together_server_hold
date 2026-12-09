using UnityEngine;
using ONI_Together.DebugTools;
using ONI_Together.Patches.World.SideScreen;
using Shared.Profiling;
using Shared.Sync;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	/// <summary>
	/// Handles SingleEntityReceptacle buildings (planters, incubators, pedestals, etc.).
	/// </summary>
	public class ReceptacleHandler : IBuildingConfigHandler
	{
		private static readonly int ReceptacleEntityTagHash = Shared.Helpers.DeterministicHash.Hash32("ReceptacleEntityTag");
		private static readonly int ReceptacleFilterTagHash = Shared.Helpers.DeterministicHash.Hash32("ReceptacleFilterTag");
		private static readonly int ReceptacleCancelRequestHash = Shared.Helpers.DeterministicHash.Hash32("ReceptacleCancelRequest");
		private static readonly int IncubatorAutoReplaceHash = Shared.Helpers.DeterministicHash.Hash32("IncubatorAutoReplace");

		private static readonly int[] _hashes = new int[]
		{
			ReceptacleEntityTagHash,
			ReceptacleFilterTagHash,
			ReceptacleCancelRequestHash,
			IncubatorAutoReplaceHash,
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			int hash = packet.ConfigHash;

			// Handle SingleEntityReceptacle
			var receptacle = go.GetComponent<SingleEntityReceptacle>();
			if (receptacle != null)
			{
				if (hash == ReceptacleEntityTagHash)
				{
					if (packet.ConfigType == BuildingConfigType.String)
					{
						ReceptacleSyncRules.DecodeOrderTagNames(packet.StringValue, out string entityName, out string filterName);
						Tag entityTag = string.IsNullOrEmpty(entityName) ? Tag.Invalid : new Tag(entityName);
						Tag filterTag = string.IsNullOrEmpty(filterName) ? Tag.Invalid : new Tag(filterName);
						if (entityTag.IsValid)
						{
							// Never create a duplicate FetchChore on an already-occupied receptacle on the host;
							// instead re-broadcast the true occupant state so any out-of-sync client self-heals.
							if (MultiplayerSession.IsHost && receptacle.Occupant != null && !receptacle.Occupant.IsNullOrDestroyed())
							{
								if (ReceptacleOccupantPacket.IsSupportedReceptacle(receptacle))
									ReceptacleOccupantPacket.BroadcastDeposit(receptacle);
								return true;
							}
							receptacle.CreateOrder(entityTag, filterTag);
						}
						else
						{
							receptacle.CancelActiveRequest();
						}
						ReceptacleSideScreenSync.TryRefreshOpenSideScreen(go);
						return true;
					}
				}

				if (hash == ReceptacleFilterTagHash)
				{
					// Legacy / additional filter tag (now packed into ReceptacleEntityTag as "Entity|Filter").
					return true;
				}

				if (hash == ReceptacleCancelRequestHash)
				{
					receptacle.CancelActiveRequest();
					ReceptacleSideScreenSync.TryRefreshOpenSideScreen(go);
					return true;
				}
			}

			// Handle EggIncubator auto-replace
			var incubator = go.GetComponent<EggIncubator>();
			if (incubator != null && hash == IncubatorAutoReplaceHash)
			{
				incubator.autoReplaceEntity = packet.Value > 0.5f;
				ReceptacleSideScreenSync.TryRefreshOpenSideScreen(go);
				return true;
			}

			return false;
		}
	}
}
