using System.Collections.Generic;
using ONI_Together.Misc;
using ONI_Together.Networking;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// M6: who owns what, for per-player research and schedules. The host reads the claims of the save
	/// (<see cref="SharedUniverseState"/>), a client the universe info the host sent (<see cref="HomeClaimClient"/>), so both
	/// sides answer the same. A duplicant or station belongs to the owner of the world it is on; a rocket interior counts as
	/// the world the rocket stands on. Ownership is gameplay state, not a permission: anyone may still change anything.
	/// </summary>
	internal static class PerPlayerOwnership
	{
		private static string _cachedRawLocalKey;
		private static string _cachedNormalizedLocalKey = string.Empty;
		private static int _localKeyFrame = -1;

		/// <summary>Monotonically incremented whenever home claims or universe info change.</summary>
		public static int OwnershipVersion { get; private set; }

		internal static event System.Action OnOwnershipChanged;

		internal static void NotifyOwnershipChanged()
		{
			_localKeyFrame = -1;
			OwnershipVersion++;
			OnOwnershipChanged?.Invoke();
		}

		public static string LocalKey
		{
			get
			{
				int frame = Time.frameCount;
				if (_localKeyFrame == frame && _cachedRawLocalKey != null)
					return _cachedNormalizedLocalKey;
				_localKeyFrame = frame;
				string raw = LocalPlayerKey.Get();
				if (!string.Equals(raw, _cachedRawLocalKey, System.StringComparison.Ordinal))
				{
					_cachedRawLocalKey = raw;
					_cachedNormalizedLocalKey = PlayerKey.TryNormalize(raw, out string key) ? key : string.Empty;
				}
				return _cachedNormalizedLocalKey;
			}
		}

		private static bool UseHostView => !WorldImmigrationState.IsClientRoleNow();

		/// <summary>Owner key of the world (after resolving rocket interiors), or null when nobody owns it.</summary>
		public static string OwnerOfWorld(int worldId)
		{
			worldId = HomeWorldOf(worldId);
			if (worldId < 0)
				return null;
			if (UseHostView)
			{
				var claims = SharedUniverseState.Instance?.Model.Claims;
				if (claims != null && claims.TryGetOwner(worldId, out string owner))
					return owner;
				return WorldTimelineService.TryGetSecondaryOwner(worldId);
			}
			var home = HomeClaimClient.State.Info?.Find(worldId);
			if (home != null && home.IsClaimed)
				return home.OwnerKey;
			return WorldTimelineService.TryGetSecondaryOwner(worldId);
		}

		public static string OwnerOf(GameObject go) => go == null ? null : OwnerOfWorld(go.GetMyWorldId());

		/// <summary>
		/// True when <paramref name="worldId"/> is another player's claimed home world (or a rocket landed on it).
		/// Own claimed home, outer/unclaimed asteroids, and rockets in space return false.
		/// </summary>
		public static bool IsOtherPlayersHome(int worldId)
		{
			if (!MultiplayerSession.InActiveSession || worldId < 0 || worldId == byte.MaxValue)
				return false;
			if (UseHostView && SharedUniverseSettings.IsDedicatedServer && MultiplayerSession.IsHost)
				return false;
			string owner = OwnerOfWorld(worldId);
			if (string.IsNullOrEmpty(owner))
				return false;
			string local = LocalKey;
			if (string.IsNullOrEmpty(local))
				return false;
			return !string.Equals(owner, local, System.StringComparison.Ordinal);
		}

		/// <summary>True for own home world, outer/unclaimed worlds, rockets in space, and global (-1) alerts.</summary>
		public static bool IsWorldRelevantToLocalPlayer(int worldId) => !IsOtherPlayersHome(worldId);

		/// <summary>A rocket interior maps to the world it is landed on; other worlds map to themselves.</summary>
		public static int HomeWorldOf(int worldId)
		{
			if (worldId < 0)
				return -1;
			var world = ClusterManager.Instance != null ? ClusterManager.Instance.GetWorld(worldId) : null;
			if (world != null && world.IsModuleInterior && world.ParentWorldId >= 0 && world.ParentWorldId != worldId)
				return world.ParentWorldId;
			return worldId;
		}

		public static int StartWorldId()
		{
			var cm = ClusterManager.Instance;
			if (cm == null || cm.WorldContainers == null || cm.WorldContainers.Count == 0)
				return -1;
			var start = cm.GetStartWorld();
			return start != null ? start.id : -1;
		}

		public static string StartWorldOwner() => OwnerOfWorld(StartWorldId());

		/// <summary>Home owners by ascending home world id.</summary>
		public static List<string> HomeOwners()
		{
			var list = new List<string>();
			if (UseHostView)
			{
				var claims = SharedUniverseState.Instance?.Model.Claims;
				if (claims != null)
					foreach (var claim in claims.GetClaims())
						list.Add(claim.Value);
				return list;
			}
			var info = HomeClaimClient.State.Info;
			if (info != null)
				foreach (var home in info.Homes)
					if (home.IsClaimed)
						list.Add(home.OwnerKey);
			return list;
		}

		/// <summary>HOST: home owners in the order the registry first saw them (the "first claimer" for unowned research).</summary>
		public static List<string> HomeOwnersInFirstSeenOrder()
		{
			var list = new List<string>();
			var state = SharedUniverseState.Instance;
			if (state == null)
				return list;
			var claims = state.Model.Claims;
			foreach (var player in state.Model.Players.Snapshot())
				if (claims.TryGetHome(player.Key, out _))
					list.Add(player.Key);
			// A claim whose key the registry forgot still counts, after everyone it knows.
			foreach (var claim in claims.GetClaims())
				if (!list.Contains(claim.Value))
					list.Add(claim.Value);
			return list;
		}

		/// <summary>Display name of a key: the local player's own name, the registry (host) or the universe info (client).</summary>
		public static string NameOf(string key)
		{
			if (string.IsNullOrEmpty(key))
				return STRINGS.UI.PER_PLAYER.UNOWNED;
			if (key == LocalKey)
				return Utils.GetLocalPlayerName();
			var state = SharedUniverseState.Instance;
			if (UseHostView && state != null && state.Model.Players.TryGetPlayer(key, out var player))
				return player.DisplayName;
			var info = HomeClaimClient.State.Info;
			var home = info?.FindHomeOf(key);
			if (home != null && home.OwnerName.Length > 0)
				return home.OwnerName;
			if (PlayerResearchState.Instance != null && PlayerResearchState.Instance.TryGetHostName(key, out string name))
				return name;
			return PlayerKey.Abbreviate(key);
		}

		/// <summary>Owners to cycle through in the schedule view: the local player first, then every home owner.</summary>
		public static List<string> ViewOwners()
		{
			var list = new List<string>();
			string local = LocalKey;
			bool dedicatedHost = UseHostView && SharedUniverseSettings.IsDedicatedServer && MultiplayerSession.IsHost;
			if (local.Length > 0 && !dedicatedHost)
				list.Add(local);
			foreach (string owner in HomeOwners())
				if (!list.Contains(owner))
					list.Add(owner);
			return list;
		}
	}
}
