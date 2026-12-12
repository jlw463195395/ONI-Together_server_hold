using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using KSerialization;
using ONI_Together.DebugTools;
using ONI_Together.Misc;
using ONI_Together.Networking;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Printing-pod mail, saved with the colony on the SaveGame object next to <see cref="WorldImmigrationState"/>: the
	/// shipments in transit (<see cref="PodMailModel"/>; their items stay in the sending pod's transit storage, which the pod
	/// saves). The host (or an offline game) decides everything: which pods are active (mail on, shared universe, claimed
	/// home), auto-send, arrivals; the mode and transit time are read from its settings when the save is first used.
	/// Clients only mirror the host's <see cref="PodMailSnapshot"/> (<see cref="PodMailStatePacket"/>): pod activity,
	/// destination, auto-send, both storages' contents (storage sync format) and the shipments. Saves loaded without the
	/// mod skip this component.
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public partial class PodMailState : KMonoBehaviour
	{
		public static PodMailState Instance { get; private set; }

		[Serialize] internal int dataVersion;
		[Serialize] internal int nextId;
		[Serialize] internal List<int> ids = new List<int>();
		[Serialize] internal List<int> fromWorlds = new List<int>();
		[Serialize] internal List<int> toWorlds = new List<int>();
		[Serialize] internal List<float> dispatchedAt = new List<float>();
		[Serialize] internal List<float> arriveAt = new List<float>();
		[Serialize] internal List<int> itemCounts = new List<int>();
		[Serialize] internal List<int> itemIds = new List<int>();

		private MailSaveData _saved;
		private bool _resolved;
		private bool _reconciled;
		private bool _flushed;
		private float _resolvedAt;
		private float _nextActivity;
		private float _nextArrivals;
		private float _nextBroadcast;
		private float _nextWarning;
		private float _nextScreen;
		private string _lastSignature;
		private bool _dirty;
		private readonly Dictionary<int, byte[]> _appliedOutbox = new Dictionary<int, byte[]>();
		private readonly Dictionary<int, byte[]> _appliedTransit = new Dictionary<int, byte[]>();

		public PodMailModel Model { get; } = new PodMailModel();
		public bool IsResolved => _resolved;
		/// <summary>Host or offline game: moves items and decides. False on a client.</summary>
		public bool IsAuthority { get; private set; }
		/// <summary>Mail on for this save (host: setting and shared universe; client: the host's word).</summary>
		public bool Enabled { get; private set; }
		public float TransitSeconds { get; private set; }
		/// <summary>Client: the last host snapshot (null before the first one). Host: unused.</summary>
		public PodMailSnapshot Mirror { get; private set; }
		public List<string> LoadWarnings { get; } = new List<string>();
		public int Dispatched { get; set; }
		public int Delivered { get; set; }
		public int SnapshotsSent { get; private set; }
		public int SnapshotsApplied { get; private set; }

		public override void OnPrefabInit()
		{
			base.OnPrefabInit();
			Instance = this;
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

		[System.Runtime.Serialization.OnDeserialized]
		private void OnDeserialized()
		{
			if (SingleWorldRollbackService.IsSplicingSave)
				return;
			_saved = new MailSaveData
			{
				Version = dataVersion,
				NextId = nextId,
				Ids = ids,
				FromWorlds = fromWorlds,
				ToWorlds = toWorlds,
				DispatchedAt = dispatchedAt,
				ArriveAt = arriveAt,
				ItemCounts = itemCounts,
				ItemIds = itemIds,
			};
		}

		[System.Runtime.Serialization.OnSerializing]
		private void OnSerializing()
		{
			if (SingleWorldRollbackService.IsSplicingSave)
				return;
			// A client's copy of the save, or a save written before mail resolved: keep what was loaded.
			if (!_resolved || !IsAuthority)
				return;
			var data = Model.Capture();
			dataVersion = data.Version;
			nextId = data.NextId;
			ids = data.Ids;
			fromWorlds = data.FromWorlds;
			toWorlds = data.ToWorlds;
			dispatchedAt = data.DispatchedAt;
			arriveAt = data.ArriveAt;
			itemCounts = data.ItemCounts;
			itemIds = data.ItemIds;
		}

		private bool TryResolve()
		{
			var universe = SharedUniverseState.Instance;
			if (Game.Instance == null || ClusterManager.Instance == null || GameClock.Instance == null || universe == null)
				return false;
			IsAuthority = !WorldImmigrationState.IsClientRoleNow();
			if (IsAuthority)
			{
				Enabled = universe.IsSharedUniverse && SharedUniverseSettings.PodMail;
				TransitSeconds = PodMailRules.TransitSeconds(SharedUniverseSettings.PodMailTransitCycles);
				foreach (string warning in Model.Restore(_saved))
				{
					LoadWarnings.Add(warning);
					DebugConsole.LogWarning($"[PodMail] Save data: {warning}");
				}
			}
			_resolved = true;
			_resolvedAt = Time.unscaledTime;
			DebugConsole.Log(string.Format(CultureInfo.InvariantCulture, "[PodMail] {0}: {1}, transit {2:0} s, {3} shipments in transit (saved data v{4}).",
				IsAuthority ? "host" : "client", IsAuthority ? (Enabled ? "on" : "off") : "follows the host", TransitSeconds, Model.Count, _saved?.Version ?? 0));
			return true;
		}

		public float Now => GameClock.Instance != null ? GameClock.Instance.GetTime() : 0f;

		/// <summary>HOST view: the world is a claimed home.</summary>
		public bool IsClaimedHome(int world)
		{
			var claims = SharedUniverseState.Instance?.Model.Claims;
			return world >= 0 && claims != null && claims.IsClaimed(world);
		}

		/// <summary>HOST view: claimed homes whose pod carries a mailbox (every possible destination).</summary>
		public List<int> HomesWithPod()
		{
			var list = new List<int>();
			foreach (var box in PodMailbox.All)
				if (box != null && IsClaimedHome(box.WorldId) && !list.Contains(box.WorldId))
					list.Add(box.WorldId);
			return list;
		}

		/// <summary>Destinations the screen offers (host: its rules; client: active pods of the host's snapshot).</summary>
		public List<int> DestinationsFor(int world)
		{
			if (IsAuthority)
				return PodMailRules.Destinations(world, Enabled ? HomesWithPod() : null);
			var mirror = Mirror;
			return PodMailRules.Destinations(world, mirror != null && mirror.Enabled ? mirror.Pods.Where(p => p.Active).Select(p => p.World) : null);
		}

		public void MarkDirty() => _dirty = true;

		/// <summary>What sending from <paramref name="box"/> would meet right now (host: its rules; client: the mirror).</summary>
		public PodMailRefusal CheckSend(PodMailbox box)
		{
			if (box == null)
				return PodMailRefusal.NoPod;
			int sendable = IsAuthority ? PodMailService.SendableItems(box).Count : (box.Outbox != null ? box.Outbox.items.Count(go => go != null) : 0);
			bool claimed = IsAuthority ? IsClaimedHome(box.WorldId) : box.IsActive;
			return PodMailRules.CheckSend(Enabled, claimed, box.WorldId, box.Destination, DestinationsFor(box.WorldId), sendable);
		}

		/// <summary>"Owner (world name)" of a home, from the host's claims or the client's mirror.</summary>
		public string DescribeHome(int world)
		{
			string owner, worldName;
			var view = !IsAuthority ? Mirror?.FindPod(world) : null;
			if (view != null)
			{
				owner = view.OwnerKey.Length > 0 ? (view.OwnerKey == PerPlayerOwnership.LocalKey ? PerPlayerOwnership.NameOf(view.OwnerKey) : view.OwnerName) : string.Empty;
				worldName = view.WorldName.Length > 0 ? view.WorldName : WorldName(world);
			}
			else
			{
				string key = PerPlayerOwnership.OwnerOfWorld(world);
				owner = key != null ? PerPlayerOwnership.NameOf(key) : string.Empty;
				worldName = WorldName(world);
			}
			if (owner.Length == 0)
				owner = STRINGS.UI.PER_PLAYER.UNOWNED;
			return string.Format(STRINGS.UI.POD_MAIL.HOME_FORMAT, owner, worldName);
		}

		/// <summary>Shipments for screens and the harness (host: the model; client: the last snapshot).</summary>
		public List<PodMailShipmentView> ShipmentViews()
		{
			if (!IsAuthority)
				return Mirror?.Shipments ?? new List<PodMailShipmentView>();
			return Model.Shipments.Select(s => new PodMailShipmentView
			{
				Id = s.Id, From = s.FromWorld, To = s.ToWorld, ArriveAt = s.ArriveAt, Mass = s.Mass, ItemCount = s.ItemIds.Count, Lines = s.Lines,
			}).ToList();
		}

		public string Describe()
		{
			var parts = new List<string>();
			foreach (var box in PodMailbox.All.Where(b => b != null).OrderBy(b => b.WorldId))
				parts.Add(string.Format(CultureInfo.InvariantCulture, "w{0}{1} dest={2} auto={3} outbox={4:0.###}kg/{5} transit={6:0.###}kg/{7}",
					box.WorldId, box.IsActive ? "+" : "-", box.Destination, box.AutoSend ? 1 : 0,
					box.Outbox != null ? box.Outbox.MassStored() : 0f, box.Outbox != null ? box.Outbox.items.Count : 0,
					box.Transit != null ? box.Transit.MassStored() : 0f, box.Transit != null ? box.Transit.items.Count : 0));
			var shipments = ShipmentViews().Select(s => string.Format(CultureInfo.InvariantCulture, "#{0} w{1}->w{2} {3}x {4:0.###}kg in {5:0}s",
				s.Id, s.From, s.To, s.ItemCount, s.Mass, PodMailRules.Remaining(s.ArriveAt, Now)));
			return string.Format(CultureInfo.InvariantCulture, "mail {0} {1} transit={2:0}s pods=[{3}] shipments=[{4}] sent={5} arrived={6} snapshots={7}/{8}",
				IsAuthority ? "host" : "client", Enabled ? "on" : "off", TransitSeconds, string.Join("; ", parts), string.Join("; ", shipments),
				Dispatched, Delivered, SnapshotsSent, SnapshotsApplied);
		}

		private void Update()
		{
			try
			{
				if (Game.Instance == null)
					return;
				if (!_resolved && !TryResolve())
					return;
				if (IsAuthority)
					HostUpdate(Time.unscaledTime);
				else
					ClientUpdate(Time.unscaledTime);
				if (Time.unscaledTime >= _nextScreen)
				{
					_nextScreen = Time.unscaledTime + 0.5f;
					PodMailSideScreen.RefreshOpen();
				}
			}
			catch (System.Exception ex)
			{
				if (Time.unscaledTime >= _nextWarning)
				{
					_nextWarning = Time.unscaledTime + 30f;
					DebugConsole.LogWarning($"[PodMail] Update failed (next report in 30 s): {ex}");
				}
			}
		}
	}
}
