using ONI_Together.Networking.Packets.Architecture;
using System.Collections.Generic;
using System.IO;
using Shared.Profiling;
using Shared.Sync;

namespace ONI_Together.Networking.Packets.World
{
	public class PrioritizeStatePacket : IPacket
	{
		public struct PriorityData
		{
			public int NetId;
			public int Cell;
			public int PriorityClass;
			public int PriorityValue;
		}

		public List<PriorityData> Priorities = new List<PriorityData>();
		public static bool IsApplying = false;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();

			writer.Write(Priorities.Count);
			foreach (var p in Priorities)
			{
				writer.Write(p.NetId);
				writer.Write(p.Cell);
				writer.Write(p.PriorityClass);
				writer.Write(p.PriorityValue);
			}
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();

			int count = reader.ReadInt32();
			Priorities = new List<PriorityData>(count);
			for (int i = 0; i < count; i++)
			{
				Priorities.Add(new PriorityData
				{
					NetId = reader.ReadInt32(),
					Cell = reader.ReadInt32(),
					PriorityClass = reader.ReadInt32(),
					PriorityValue = reader.ReadInt32()
				});
			}
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();

			// Both host and client need to apply priority changes
			var resolved = new List<bool>(Priorities.Count);
			try
			{
				IsApplying = true;
				foreach (var p in Priorities)
				{
					Prioritizable prioritizable = null;
					if (NetworkIdentityRegistry.TryGet(p.NetId, out var identity) && identity != null)
					{
						prioritizable = identity.GetComponent<Prioritizable>();
					}

					// Fallback lookup by cell: check MovePickupablePlacer (Layer 44) first, then scan Pickupables list
					// without clobbering unrelated items when NetId was non-zero.
					if (prioritizable == null && Grid.IsValidCell(p.Cell))
					{
						var movePlacerGo = Grid.Objects[p.Cell, (int)ObjectLayer.MovePlacer];
						if (movePlacerGo != null)
						{
							var placerId = movePlacerGo.GetExistingNetIdentity();
							if (p.NetId == 0 || placerId == null || placerId.NetId == 0 || placerId.NetId == p.NetId)
								prioritizable = movePlacerGo.GetComponent<Prioritizable>();
						}

						if (prioritizable == null)
						{
							var pickupableGo = Grid.Objects[p.Cell, (int)ObjectLayer.Pickupables];
							if (pickupableGo != null && pickupableGo.TryGetComponent<Pickupable>(out var pickupable))
							{
								var item = pickupable.objectLayerListItem;
								int guard = 0;
								while (item != null && guard++ < 4096)
								{
									var itemGo = item.gameObject;
									item = item.nextItem;
									if (itemGo == null)
										continue;
									var itemId = itemGo.GetExistingNetIdentity();
									if (p.NetId == 0 || (itemId != null && itemId.NetId == p.NetId))
									{
										prioritizable = itemGo.GetComponent<Prioritizable>();
										if (prioritizable != null)
											break;
									}
								}
							}
						}
					}

					resolved.Add(prioritizable != null);
					if (prioritizable != null)
					{
						var newSetting = new PrioritySetting((PriorityScreen.PriorityClass)p.PriorityClass, p.PriorityValue);
						// Only update if different to avoid event spam
						if (!prioritizable.GetMasterPriority().Equals(newSetting))
						{
							prioritizable.SetMasterPriority(newSetting);
						}
					}
				}
			}
			finally
			{
				IsApplying = false;
			}

			// If host received from client, rebroadcast to all other clients - but only what the host itself resolved.
			// An entry the host cannot find (a client-local dig marker, an object already gone here) changed nothing
			// on the authoritative side; relaying it only made every client miss the same NetId again.
			if (MultiplayerSession.IsHost && Priorities.Count > 0)
			{
				var relay = PriorityRelayPolicy.Resolved(Priorities, resolved);
				if (relay.Count == Priorities.Count)
					PacketSender.SendToAllClients(this);
				else if (relay.Count > 0)
					PacketSender.SendToAllClients(new PrioritizeStatePacket { Priorities = relay });
			}
		}
	}
}
