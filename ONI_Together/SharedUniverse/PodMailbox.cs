using System.Collections.Generic;
using KSerialization;
using Shared.SharedUniverse;
using UnityEngine;

namespace ONI_Together.SharedUniverse
{
	/// <summary>
	/// Printing-pod mail on the Headquarters prefab (<see cref="PodMailPatches"/> adds it with two storages, a TreeFilterable
	/// and a Prioritizable). The outbox is the prefab's first Storage, so vanilla's FilteredStorage, TreeFilterable and the
	/// mod's storage / capacity / filter sync treat it like a storage locker's; the transit storage is hidden, sealed,
	/// insulated and preserving, and holds the item objects of shipments on their way. Inactive (mail off, not a shared
	/// universe, or the pod's world is no claimed home): capacity 0, so no errand fills it, and its screens are hidden.
	/// Saved with the pod: capacity, destination and auto-send ([Serialize]); filter and priority by their own components.
	/// </summary>
	[SerializationConfig(MemberSerialization.OptIn)]
	public class PodMailbox : KMonoBehaviour, IUserControlledCapacity
	{
		public static readonly Tag OutboxStorageId = new Tag("OniTogetherMailOutbox");
		public static readonly Tag TransitStorageId = new Tag("OniTogetherMailTransit");

		private static readonly List<PodMailbox> Boxes = new List<PodMailbox>();
		public static IReadOnlyList<PodMailbox> All => Boxes;

		[Serialize] private float userMaxCapacity = PodMailRules.DefaultCapacityKg;
		[Serialize] private int destinationWorld = PodMailRules.NoDestination;
		[Serialize] private bool autoSend = true;

		private FilteredStorage _filtered;
		private TreeFilterable _filterable;
		private bool _active;
		private bool _activeKnown;
		private bool _priorityRef;
		private int _worldId = -1;

		public Storage Outbox { get; private set; }
		public Storage Transit { get; private set; }
		public Telepad Telepad { get; private set; }
		public bool IsActive => _active;
		public int WorldId => _worldId >= 0 ? _worldId : (_worldId = gameObject.GetMyWorldId());
		public int Destination => destinationWorld;
		public bool AutoSend => autoSend;
		public float UserCapacitySetting => userMaxCapacity;
		/// <summary>Client: unscaled time of the last local change, so a host snapshot sent before it does not undo it.</summary>
		public float LocalChangeTime { get; set; } = -100f;

		public static PodMailbox ForWorld(int world)
		{
			foreach (var box in Boxes)
				if (box != null && box.WorldId == world)
					return box;
			return null;
		}

		public override void OnPrefabInit()
		{
			base.OnPrefabInit();
			foreach (var storage in GetComponents<Storage>())
			{
				if (storage.storageID == OutboxStorageId && Outbox == null)
					Outbox = storage;
				else if (storage.storageID == TransitStorageId && Transit == null)
					Transit = storage;
			}
			Telepad = GetComponent<Telepad>();
			_filterable = GetComponent<TreeFilterable>();
			// FilteredStorage takes the first Storage and the TreeFilterable of the object: the outbox. No meter: the pod's
			// own immigration meter sits on the same anim symbol.
			_filtered = new FilteredStorage(this, null, this, false, Db.Get().ChoreTypes.StorageFetch);
			_filtered.SetHasMeter(false);
		}

		public override void OnSpawn()
		{
			base.OnSpawn();
			_worldId = gameObject.GetMyWorldId();
			if (!Boxes.Contains(this))
				Boxes.Add(this);
			SetActive(false, force: true);
			_filtered.FilterChanged();
		}

		public override void OnCleanUp()
		{
			Boxes.Remove(this);
			_filtered?.CleanUp();
			base.OnCleanUp();
		}

		public override void OnForcedCleanUp()
		{
			Boxes.Remove(this);
			base.OnForcedCleanUp();
		}

		/// <summary>Applies the host's verdict (host: its own rules; client: the snapshot). Cheap when nothing changes.</summary>
		public void SetActive(bool active, bool force = false)
		{
			// Unchecking a category drops the outbox's items: only the host does that, clients mirror the host's outbox.
			if (_filterable != null)
				_filterable.dropIncorrectOnFilterChange = !WorldImmigrationState.IsClientRoleNow();
			if (!force && _activeKnown && active == _active)
				return;
			_active = active;
			_activeKnown = true;
			if (Outbox != null)
				Outbox.showInUI = active;
			if (_filterable != null)
				_filterable.showUserMenu = active;
			var prioritizable = GetComponent<Prioritizable>();
			if (prioritizable != null && active != _priorityRef)
			{
				if (active) prioritizable.AddRef();
				else prioritizable.RemoveRef();
				_priorityRef = active;
			}
			_filtered?.FilterChanged();
		}

		public void SetDestinationLocal(int world)
		{
			destinationWorld = world < 0 ? PodMailRules.NoDestination : world;
		}

		public void SetAutoSendLocal(bool on)
		{
			autoSend = on;
		}

		public float AmountStored => Outbox != null ? Outbox.MassStored() : 0f;

		public float UserMaxCapacity
		{
			get => PodMailRules.EffectiveCapacity(_active, userMaxCapacity, Outbox != null ? Outbox.capacityKg : PodMailRules.MaxCapacityKg);
			set
			{
				userMaxCapacity = PodMailRules.ClampCapacity(value, Outbox != null ? Outbox.capacityKg : PodMailRules.MaxCapacityKg);
				_filtered?.FilterChanged();
			}
		}

		public float MinCapacity => 0f;
		public float MaxCapacity => Outbox != null ? Mathf.Min(Outbox.capacityKg, PodMailRules.MaxCapacityKg) : PodMailRules.MaxCapacityKg;
		public bool WholeValues => false;
		public LocString CapacityUnits => GameUtil.GetCurrentMassUnit();
		public bool ControlEnabled() => _active;

		/// <summary>Auto-send trigger: as full as a storage locker counts as full.</summary>
		public bool IsFull => Outbox != null && PodMailRules.IsFull(AmountStored, UserMaxCapacity, Outbox.storageFullMargin);
	}
}
