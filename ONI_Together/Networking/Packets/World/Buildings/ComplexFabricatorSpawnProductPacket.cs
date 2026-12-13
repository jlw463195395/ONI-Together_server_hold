using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Architecture;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World.Buildings
{
	internal class ComplexFabricatorSpawnProductPacket : IPacket
	{
		public int NetId, CompletedRecipeIdx, RemainingQueueCount = -1;
		public ComplexFabricatorSpawnProductPacket() { }
		public ComplexFabricatorSpawnProductPacket(ComplexFabricator cf, int completedRecipeIdx = -1, int remainingQueueCount = -1)
		{
			using var _ = Profiler.Scope();

			NetId = cf.GetNetId();
			CompletedRecipeIdx = completedRecipeIdx >= 0 ? completedRecipeIdx : cf.CurrentOrderIdx;
			RemainingQueueCount = remainingQueueCount;
		}
		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(NetId);
			writer.Write(CompletedRecipeIdx);
			writer.Write(RemainingQueueCount);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			NetId = reader.ReadInt32();
			CompletedRecipeIdx = reader.ReadInt32();
			RemainingQueueCount = reader.ReadInt32();
		}


		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			if (MultiplayerSession.IsHost)
				return;

			if (!NetworkIdentityRegistry.TryGetComponent<ComplexFabricator>(NetId, out var fab))
			{
				DebugConsole.LogWarning("[ComplexFabricatorSpawnProductPacket] Could not find ComplexFabricator for netId " + NetId);
				return;
			}

			// The host announces every product it spawns (PickupableOnSpawnPatch), so the client only
			// clears the progress bar, resets local working order state, and syncs the post-completion queue count.
			RemoteProgressRegistry.Clear(NetId, RemoteProgressKind.ComplexFabricatorOrder);
			fab.workingOrderIdx = -1;
			fab.orderProgress = 0f;

			if (RemainingQueueCount >= 0 && CompletedRecipeIdx >= 0)
			{
				var recipes = fab.GetRecipes();
				if (recipes != null && CompletedRecipeIdx < recipes.Length && recipes[CompletedRecipeIdx] != null)
				{
					bool prevApplying = BuildingConfigPacket.IsApplyingPacket;
					BuildingConfigPacket.IsApplyingPacket = true;
					try
					{
						fab.SetRecipeQueueCount(recipes[CompletedRecipeIdx], RemainingQueueCount);
					}
					finally
					{
						BuildingConfigPacket.IsApplyingPacket = prevApplying;
					}
				}
			}
		}
	}
}
