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
		private PodMailUnitMode _unitMode = PodMailUnitMode.DefaultMass;

		public Storage Outbox { get; private set; }
		public Storage Transit { get; private set; }
		public Telepad Telepad { get; private set; }
		public TreeFilterable Filterable => _filterable;
		public bool IsActive => _active;
		/// <summary>Local-only UI toggle: collapsed by default so clicking the Printing Pod stays compact.</summary>
		public bool IsUiExpanded { get; set; }
		public PodMailUnitMode UnitMode => _unitMode;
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
			if (_filterable != null)
				_filterable.OnFilterChanged += OnFilterChanged;
			SetActive(false, force: true);
			RefreshUnitMode();
			_filtered.FilterChanged();
		}

		public override void OnCleanUp()
		{
			if (_filterable != null)
				_filterable.OnFilterChanged -= OnFilterChanged;
			Boxes.Remove(this);
			_filtered?.CleanUp();
			base.OnCleanUp();
		}

		public override void OnForcedCleanUp()
		{
			if (_filterable != null)
				_filterable.OnFilterChanged -= OnFilterChanged;
			Boxes.Remove(this);
			_filtered?.CleanUp();
			base.OnForcedCleanUp();
		}

		private void OnFilterChanged(HashSet<Tag> tags)
		{
			RefreshUnitMode();
			PodMailPatches.RefreshActiveCapacityScreen(this);
			PodMailSideScreen.RefreshOpen();
		}

		/// <summary>Recomputes the display unit (Units / kcal / kg) from currently checked filter items.</summary>
		public void RefreshUnitMode()
		{
			if (_filterable == null)
			{
				_unitMode = PodMailUnitMode.DefaultMass;
				return;
			}

			var tags = _filterable.GetTags();
			if (tags == null || tags.Count == 0)
			{
				_unitMode = PodMailUnitMode.DefaultMass;
				return;
			}

			var specs = new List<PodMailItemSpec>(tags.Count);
			foreach (var tag in tags)
			{
				if (!tag.IsValid)
					continue;
				var food = EdiblesManager.GetFoodInfo(tag.Name);
				if (food != null && food.CaloriesPerUnit > 0f)
				{
					// ONI FoodInfo.CaloriesPerUnit is in calories per 1 kg (e.g. 600,000 = 600 kcal/kg).
					specs.Add(new PodMailItemSpec(true, food.CaloriesPerUnit / 1000f, false, 1f));
					continue;
				}
				if (ElementLoader.GetElement(tag) != null)
				{
					specs.Add(new PodMailItemSpec(false, 0f, false, 1f));
					continue;
				}
				var prefab = Assets.TryGetPrefab(tag);
				if (prefab != null && prefab.TryGetComponent<PrimaryElement>(out var pe) && pe.MassPerUnit > 0f)
				{
					specs.Add(new PodMailItemSpec(false, 0f, true, pe.MassPerUnit));
				}
				else
				{
					specs.Add(new PodMailItemSpec(false, 0f, false, 1f));
				}
			}
			_unitMode = PodMailUnits.Resolve(specs);
		}

		public string DisplayUnitLabel
		{
			get
			{
				switch (_unitMode.Kind)
				{
					case PodMailUnitKind.Units:
						return global::STRINGS.UI.UNITSUFFIXES.UNITS;
					case PodMailUnitKind.Kcal:
						return global::STRINGS.UI.UNITSUFFIXES.CALORIES.KILOCALORIE;
					default:
						return GameUtil.GetCurrentMassUnit();
				}
			}
		}

		public float DisplayMaxCapacity => _unitMode.SliderMaxDisplay(UserMaxCapacity, MaxCapacity);
		public bool DisplayWholeValues => _unitMode.WholeValues;
		public float KgToDisplay(float kg) => _unitMode.KgToDisplay(kg);
		public float DisplayToKg(float display) => _unitMode.DisplayToKg(display, MaxCapacity);

		public string FormatAmount(float kg)
		{
			switch (_unitMode.Kind)
			{
				case PodMailUnitKind.Units:
					return string.Format("{0:0} {1}", _unitMode.KgToDisplay(kg), global::STRINGS.UI.UNITSUFFIXES.UNITS.ToString().Trim());
				case PodMailUnitKind.Kcal:
					return GameUtil.GetFormattedCalories(_unitMode.KgToDisplay(kg) * 1000f);
				default:
					return GameUtil.GetFormattedMass(kg);
			}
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
