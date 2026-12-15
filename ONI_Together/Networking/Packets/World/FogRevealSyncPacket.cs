using HarmonyLib;
using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;
using Shared.Sync;
using System.IO;

namespace ONI_Together.Networking.Packets.World
{
	/// <summary>
	/// Host -> Client incremental fog-of-war reveal sync for GridVisibility.Reveal.
	/// Ensures off-camera exploration, rovers, telescopes, and rocket landings reveal
	/// identical map tiles across all clients.
	/// </summary>
	public class FogRevealSyncPacket : IPacket
	{
		public static bool IsApplying { get; private set; }

		public int BaseX;
		public int BaseY;
		public int Radius;
		public float InnerRadius;

		public void Serialize(BinaryWriter writer)
		{
			using var _ = Profiler.Scope();
			writer.Write(BaseX);
			writer.Write(BaseY);
			writer.Write(Radius);
			writer.Write(InnerRadius);
		}

		public void Deserialize(BinaryReader reader)
		{
			using var _ = Profiler.Scope();
			BaseX = reader.ReadInt32();
			BaseY = reader.ReadInt32();
			Radius = reader.ReadInt32();
			InnerRadius = reader.ReadSingle();
		}

		public void OnDispatched()
		{
			using var _ = Profiler.Scope();
			if (!MultiplayerSession.IsClient || Radius < 0 || Radius > 128)
				return;

			int cell = Grid.XYToCell(BaseX, BaseY);
			if (!Grid.IsValidCell(cell))
				return;

			bool prev = IsApplying;
			IsApplying = true;
			try
			{
				GridVisibility.Reveal(BaseX, BaseY, Radius, InnerRadius);
			}
			finally
			{
				IsApplying = prev;
			}
		}
	}

	public static class FogRevealSyncManager
	{
		private static readonly FogRevealDeduper Deduper = new FogRevealDeduper();

		public static void ResetOnLevelLoad() => Deduper.Clear();

		internal static void OnHostReveal(int baseX, int baseY, int radius, float innerRadius)
		{
			if (!MultiplayerSession.IsHostInSession || !MultiplayerSession.SessionHasPlayers)
				return;
			if (FogRevealSyncPacket.IsApplying || Game.Instance == null || !Game.Instance.isSpawned
				|| ONI_Together.SharedUniverse.LiveWorldSwapGuard.ShouldSuppressTile(baseX, baseY))
				return;
			if (!Deduper.ShouldBroadcast(baseX, baseY, radius))
				return;

			PacketSender.SendToAllClients(new FogRevealSyncPacket
			{
				BaseX = baseX,
				BaseY = baseY,
				Radius = radius,
				InnerRadius = innerRadius,
			}, PacketSendMode.Reliable);
		}
	}

	[HarmonyPatch(typeof(GridVisibility), nameof(GridVisibility.Reveal), new[] { typeof(int), typeof(int), typeof(int), typeof(float) })]
	internal static class GridVisibility_Reveal_SyncPatch
	{
		private static void Postfix(int baseX, int baseY, int radius, float innerRadius)
		{
			using var _ = Profiler.Scope();
			FogRevealSyncManager.OnHostReveal(baseX, baseY, radius, innerRadius);
		}
	}
}
