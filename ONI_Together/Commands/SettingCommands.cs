using System.Collections.Generic;
using System.IO;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Networking.Packets.World.Handlers;
using Shared.Commands;
using UnityEngine;

namespace ONI_Together.Commands
{
	/// <summary>
	/// Side-screen settings. Every BuildingConfigPacket a client sends to the host becomes a Setting command (one entry:
	/// cell = the building's cell, data = the packet), applied on the host by the same handler registry as before and
	/// relayed to the other clients as the legacy packet. The result carries the host's value of the setting after the
	/// change for the common settings (<see cref="ReadBack"/>: thresholds and their direction, sliders, capacities, door
	/// state, storage filters and sweep-only, element filters, checkboxes, fabricator queues, queued enable/disable),
	/// and the client takes it over. Others are acknowledged (accepted / refused with a reason) without a value.
	/// </summary>
	internal sealed class SettingCommandHandler : CellCommandHandler
	{
		private static readonly int Threshold = Shared.Helpers.DeterministicHash.Hash32("Threshold");
		private static readonly int ThresholdDir = Shared.Helpers.DeterministicHash.Hash32("ThresholdDir");
		private static readonly int ThresholdDirection = Shared.Helpers.DeterministicHash.Hash32("ThresholdDirection");
		private static readonly int Slider = Shared.Helpers.DeterministicHash.Hash32("Slider");
		private static readonly int Capacity = Shared.Helpers.DeterministicHash.Hash32("Capacity");
		private static readonly int DoorState = Shared.Helpers.DeterministicHash.Hash32("DoorState");
		private static readonly int StorageFilterAdd = Shared.Helpers.DeterministicHash.Hash32("StorageFilterAdd");
		private static readonly int StorageFilterRemove = Shared.Helpers.DeterministicHash.Hash32("StorageFilterRemove");
		private static readonly int StorageSweepOnly = Shared.Helpers.DeterministicHash.Hash32("StorageSweepOnly");
		private static readonly int FilterTagString = Shared.Helpers.DeterministicHash.Hash32("FilterTagString");
		private static readonly int FilterTag = Shared.Helpers.DeterministicHash.Hash32("FilterTag");
		private static readonly int FilterElement = Shared.Helpers.DeterministicHash.Hash32("FilterElement");
		private static readonly int Checkbox = Shared.Helpers.DeterministicHash.Hash32("Checkbox");
		private static readonly int QueueToggleable = Shared.Helpers.DeterministicHash.Hash32("QueueToggleable");
		private static readonly int UprootPlant = Shared.Helpers.DeterministicHash.Hash32("UprootPlant");
		private static readonly int StorageFilterSet = Shared.Helpers.DeterministicHash.Hash32("StorageFilterSet");

		/// <summary>
		/// Which setting a Setting command changes (PendingCommandTable part): a newer pending change of another setting
		/// of the building does not settle this one. The add / remove / set of a storage filter are one setting, as are the
		/// tag and element filters; 0 (unreadable) stands for every setting.
		/// </summary>
		internal static int PartOf(byte[] data)
		{
			try
			{
				var packet = Read(data);
				if (packet == null)
					return 0;
				int hash = packet.ConfigHash;
				if (hash == StorageFilterAdd || hash == StorageFilterRemove || hash == StorageFilterSet)
					return StorageFilterAdd;
				if (hash == FilterTag || hash == FilterTagString || hash == FilterElement)
					return FilterTag;
				return hash;
			}
			catch (System.Exception)
			{
				return 0;
			}
		}

		private static AccessTools.FieldRef<Toggleable, List<KeyValuePair<IToggleHandler, Chore>>> _toggleTargets;
		private static bool _toggleTargetsTried;

		/// <summary>Toggleable's private target list (as ToggleableHandler reads it); null when the field is not there.</summary>
		private static List<KeyValuePair<IToggleHandler, Chore>> ToggleTargets(Toggleable toggleable)
		{
			if (!_toggleTargetsTried)
			{
				_toggleTargetsTried = true;
				try
				{
					_toggleTargets = AccessTools.FieldRefAccess<Toggleable, List<KeyValuePair<IToggleHandler, Chore>>>("targets");
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[Commands] Toggleable.targets not readable: {ex.Message}");
				}
			}
			return _toggleTargets != null ? _toggleTargets(toggleable) : null;
		}

		public static long Routed;

		public override PlayerCommandKind Kind => PlayerCommandKind.Setting;

		/// <summary>Client: called by PacketSender.SendToHost for every BuildingConfigPacket. True when it went out as a command.</summary>
		public static bool TryRoute(BuildingConfigPacket packet)
		{
			if (packet == null || !CommandClient.Routes)
				return false;
			if (packet.ConfigHash == UprootPlant && IsUprootTheHostMakes(packet.Cell))
				return true; // swallowed: the host marks these plants itself
			var go = Resolve(packet);
			int cell = Grid.IsValidCell(packet.Cell) ? packet.Cell : (go != null ? Grid.PosToCell(go) : 0);
			CommandClient.SendNow(PlayerCommandKind.Setting, System.Array.Empty<byte>(), cell, Blob.Of(packet.Serialize));
			Routed++;
			return true;
		}

		/// <summary>
		/// Uproots that need no command of their own: from the dig tool's uproot layer (the dig command carries them) or
		/// marked by a construction site over the plant (the host's own site marks it the same way).
		/// </summary>
		private static bool IsUprootTheHostMakes(int cell)
		{
			// Only swallow UprootPlant during DigTool drag when the cell is actually solid (DigCommandHandler will
			// accept the dig entry and carry uproot=true). Open-cell plants must route through SettingCommandHandler
			// because DigTool.PlaceDig refuses non-solid cells.
			if (DigCommandHandler.InLocalDrag)
				return Grid.IsValidCell(cell) && Grid.Solid[cell] && !Grid.Foundation[cell];
			if (!Grid.IsValidCell(cell))
				return false;
			HashedString buildUproot = Db.Get().ChoreTypes.BuildUproot.IdHash;
			for (int layer = 0; layer < (int)ObjectLayer.NumLayers; layer++)
			{
				var go = Grid.Objects[cell, layer];
				var uprootable = go != null ? go.GetComponent<Uprootable>() : null;
				if (uprootable != null && uprootable.choreTypeIdHash == buildUproot)
					return true;
			}
			return false;
		}

		private static BuildingConfigPacket Read(byte[] data)
		{
			var packet = new BuildingConfigPacket();
			using var reader = new BinaryReader(new MemoryStream(data ?? System.Array.Empty<byte>()));
			packet.Deserialize(reader);
			return packet;
		}

		/// <summary>The building a config packet is about: special target, NetId, else 11-layer cell fallback.</summary>
		private static GameObject Resolve(BuildingConfigPacket packet, int hostNetId = 0)
		{
			var special = BuildingConfigPacket.ResolveSpecialTarget(packet);
			if (special != null)
				return special;
			if (hostNetId != 0 && NetworkIdentityRegistry.TryGetGameObject(hostNetId, out var linked) && linked != null)
				return linked;
			if (packet.NetId != 0 && NetworkIdentityRegistry.TryGetGameObject(packet.NetId, out var go) && go != null)
				return go;
			return CellFallback(packet);
		}

		/// <summary>Whatever sits in the packet's cell, building layers first: a guess, not the object the packet named.</summary>
		private static GameObject CellFallback(BuildingConfigPacket packet)
		{
			if (!Grid.IsValidCell(packet.Cell))
				return null;
			var layers = BuildingConfigPacket.CellFallbackLayers;
			for (int i = 0; i < layers.Length; i++)
			{
				var candidate = Grid.Objects[packet.Cell, (int)layers[i]];
				if (candidate != null)
					return candidate;
			}
			var utilLayers = BuildingConfigPacket.UtilityFallbackLayers;
			for (int i = 0; i < utilLayers.Length; i++)
			{
				var candidate = Grid.Objects[packet.Cell, (int)utilLayers[i]];
				if (candidate != null)
					return candidate;
			}
			return null;
		}

		private static bool ApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			bool was = BuildingConfigPacket.IsApplyingPacket;
			BuildingConfigPacket.IsApplyingPacket = true;
			try
			{
				bool handled = BuildingConfigHandlerRegistry.TryHandle(go, packet);
				RefreshSideScreen(go);
				return handled;
			}
			finally
			{
				BuildingConfigPacket.IsApplyingPacket = was;
			}
		}

		private static void RefreshSideScreen(GameObject go)
		{
			try
			{
				if (ONI_Together.Misc.Utils.IsAnyTextInputFocused())
					return;
				// Refresh ReceptacleSideScreen (Incubator / Planter / Pedestal) in-place instead of
				// Select(null)/Select(selectable) teardown which flickers and wipes the egg picker.
				if (ONI_Together.Patches.World.SideScreen.ReceptacleSideScreenSync.TryRefreshOpenSideScreen(go))
					return;
				if (go.TryGetComponent<KSelectable>(out var selectable) && SelectTool.Instance != null && SelectTool.Instance.selected == selectable)
				{
					SelectTool.Instance.Select(null, true);
					SelectTool.Instance.Select(selectable, true);
				}
			}
			catch (System.Exception ex)
			{
				DebugConsole.Log($"[Commands] Side screen refresh failed: {ex.Message}");
			}
		}

		private static byte[] Value(int hash, BuildingConfigType type, float value, int sliderIndex = 0, string text = "")
		{
			return Blob.Of(w =>
			{
				w.Write(hash);
				w.Write((byte)type);
				w.Write(value);
				w.Write(sliderIndex);
				w.Write(text ?? string.Empty);
			});
		}

		/// <summary>The packet that sets <paramref name="state"/> on the request's building.</summary>
		private static BuildingConfigPacket Corrective(BuildingConfigPacket request, byte[] state)
		{
			using var reader = new BinaryReader(new MemoryStream(state));
			return new BuildingConfigPacket
			{
				NetId = request.NetId,
				Cell = request.Cell,
				ConfigHash = reader.ReadInt32(),
				ConfigType = (BuildingConfigType)reader.ReadByte(),
				Value = reader.ReadSingle(),
				SliderIndex = reader.ReadInt32(),
				StringValue = reader.ReadString(),
			};
		}

		/// <summary>The building's current value of the setting a request changes, in the form of the request; empty when not read back.</summary>
		internal static byte[] ReadBack(GameObject go, BuildingConfigPacket packet)
		{
			int hash = packet.ConfigHash;
			try
			{
				if (packet.ConfigType == BuildingConfigType.RecipeQueue)
				{
					var fabricator = go.GetComponent<ComplexFabricator>();
					if (fabricator == null)
						return System.Array.Empty<byte>();
					foreach (var recipe in fabricator.GetRecipes())
					{
						if (Shared.Helpers.DeterministicHash.Hash32(recipe.id) == hash)
							return Value(hash, BuildingConfigType.RecipeQueue, fabricator.GetRecipeQueueCount(recipe));
					}
					return System.Array.Empty<byte>();
				}
				if (hash == Threshold)
				{
					var threshold = go.GetComponent<IThresholdSwitch>() ?? go.GetSMI<IThresholdSwitch>();
					return threshold != null ? Value(hash, BuildingConfigType.Float, threshold.Threshold) : System.Array.Empty<byte>();
				}
				if (hash == ThresholdDir || hash == ThresholdDirection)
				{
					var threshold = go.GetComponent<IThresholdSwitch>() ?? go.GetSMI<IThresholdSwitch>();
					return threshold != null ? Value(hash, BuildingConfigType.Boolean, threshold.ActivateAboveThreshold ? 1f : 0f) : System.Array.Empty<byte>();
				}
				if (hash == Slider)
				{
					var slider = go.GetComponent<ISliderControl>() ?? go.GetSMI<ISliderControl>();
					return slider != null ? Value(hash, packet.ConfigType, slider.GetSliderValue(packet.SliderIndex), packet.SliderIndex) : System.Array.Empty<byte>();
				}
				if (hash == Capacity)
				{
					var capacity = go.GetComponent<IUserControlledCapacity>() ?? go.GetSMI<IUserControlledCapacity>();
					return capacity != null ? Value(hash, BuildingConfigType.Float, capacity.UserMaxCapacity) : System.Array.Empty<byte>();
				}
				if (hash == DoorState)
				{
					var door = go.GetComponent<Door>();
					return door != null ? Value(hash, BuildingConfigType.Float, (int)door.RequestedState) : System.Array.Empty<byte>();
				}
				if ((hash == StorageFilterAdd || hash == StorageFilterRemove) && !string.IsNullOrEmpty(packet.StringValue))
				{
					var filterable = go.GetComponent<TreeFilterable>();
					if (filterable == null)
						return System.Array.Empty<byte>();
					bool accepted = filterable.ContainsTag(new Tag(packet.StringValue));
					return Value(accepted ? StorageFilterAdd : StorageFilterRemove, BuildingConfigType.String, 0f, 0, packet.StringValue);
				}
				if (hash == StorageSweepOnly)
				{
					var storage = go.GetComponent<Storage>();
					return storage != null ? Value(hash, BuildingConfigType.Boolean, storage.GetOnlyFetchMarkedItems() ? 1f : 0f) : System.Array.Empty<byte>();
				}
				if (hash == FilterTagString || hash == FilterTag || hash == FilterElement)
				{
					var filterable = go.GetComponent<Filterable>();
					return filterable != null ? Value(FilterTagString, BuildingConfigType.String, 0f, 0, filterable.SelectedTag.Name ?? string.Empty) : System.Array.Empty<byte>();
				}
				if (hash == Checkbox)
				{
					var checkbox = go.GetComponent<ICheckboxControl>() ?? go.GetSMI<ICheckboxControl>();
					return checkbox != null ? Value(hash, BuildingConfigType.Boolean, checkbox.GetCheckboxValue() ? 1f : 0f) : System.Array.Empty<byte>();
				}
				if (hash == QueueToggleable)
				{
					var toggleable = go.GetComponent<Toggleable>();
					var targets = toggleable != null ? ToggleTargets(toggleable) : null;
					int index = (targets != null && packet.SliderIndex >= 0 && packet.SliderIndex < targets.Count)
						? packet.SliderIndex
						: (targets != null ? targets.FindIndex(pair => pair.Key is Component c && c.gameObject == go) : -1);
					return index >= 0 ? Value(hash, BuildingConfigType.Boolean, toggleable.IsToggleQueued(index) ? 1f : 0f, index) : System.Array.Empty<byte>();
				}
				// Pod mail destination / auto-send (send-now has no state to read back).
				float? mail = ONI_Together.SharedUniverse.PodMailConfigHandler.ReadBack(go, hash);
				if (mail.HasValue)
					return Value(hash, packet.ConfigType, mail.Value);
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[Commands] Reading back setting {hash} of {go.name} failed: {ex.Message}");
			}
			return System.Array.Empty<byte>();
		}

		private sealed class SettingApply
		{
			public BuildingConfigPacket Packet;
			public GameObject Target;
			public CommandReason Reason;
			public string Text;
		}

		public override void ApplyOnHost(HostApplyContext context)
		{
			var payload = context.Payload;
			var applied = new SettingApply[payload.Entries.Count];
			context.Custom = applied;
			for (int i = 0; i < payload.Entries.Count; i++)
			{
				var entry = payload.Entries[i];
				var item = applied[i] = new SettingApply();
				try
				{
					item.Packet = Read(entry.Data);
				}
				catch (System.Exception ex)
				{
					item.Reason = CommandReason.Malformed;
					item.Text = ex.Message;
					continue;
				}
				item.Target = Resolve(item.Packet);
				if (item.Target == null)
				{
					item.Reason = CommandReason.TargetMissing;
					continue;
				}
				if (context.IsObstacle(entry.Cell))
				{
					item.Reason = CommandReason.Obstacle;
					continue;
				}
				bool handled = false;
				try
				{
					handled = ApplyConfig(item.Target, item.Packet);
					// If fallback picked a co-located tile/building on another layer (e.g. valve on a tile),
					// probe the remaining CellFallbackLayers and UtilityFallbackLayers before giving up.
					if (!handled && Grid.IsValidCell(item.Packet.Cell))
					{
						var layers = BuildingConfigPacket.CellFallbackLayers;
						for (int l = 0; l < layers.Length; l++)
						{
							var alt = Grid.Objects[item.Packet.Cell, (int)layers[l]];
							if (alt == null || ReferenceEquals(alt, item.Target))
								continue;
							if (ApplyConfig(alt, item.Packet))
							{
								item.Target = alt;
								handled = true;
								break;
							}
						}
						if (!handled)
						{
							var utilLayers = BuildingConfigPacket.UtilityFallbackLayers;
							for (int l = 0; l < utilLayers.Length; l++)
							{
								var alt = Grid.Objects[item.Packet.Cell, (int)utilLayers[l]];
								if (alt == null || ReferenceEquals(alt, item.Target))
									continue;
								if (ApplyConfig(alt, item.Packet))
								{
									item.Target = alt;
									handled = true;
									break;
								}
							}
						}
					}
				}
				catch (System.Exception ex)
				{
					DebugConsole.LogWarning($"[Commands] Setting {item.Packet.ConfigHash} on {item.Target.name} threw on the host: {ex}");
					item.Reason = CommandReason.Failed;
					item.Text = ex.GetType().Name;
					continue;
				}
				if (!handled)
				{
					item.Reason = CommandReason.Unsupported;
					item.Text = $"{item.Target.GetProperName()} ignores setting {item.Packet.ConfigHash}";
					continue;
				}
				// Relay to other clients (or all clients including sender when client Prefix deferred local apply).
				var exclude = ONI_Together.Networking.Packets.World.Handlers.InteractionAndDlcHandler.NeedsEchoToSender(item.Packet.ConfigHash)
					? new HashSet<ulong> { MultiplayerSession.HostUserID }
					: new HashSet<ulong> { MultiplayerSession.HostUserID, context.Envelope.PlayerId };
				PacketSender.SendToAllExcluding(item.Packet, exclude);
			}
		}

		public override void EvaluateOnHost(HostApplyContext context)
		{
			if (!(context.Custom is SettingApply[] applied))
				return;
			var payload = context.Payload;
			for (int i = 0; i < payload.Entries.Count && i < applied.Length; i++)
			{
				var entry = payload.Entries[i];
				var item = applied[i];
				var target = item.Target;
				byte[] state = target != null && item.Packet != null ? ReadBack(target, item.Packet) : null;
				int netId = target != null ? CommandHost.NetIdOf(target) : 0;
				if (item.Reason != CommandReason.None)
					context.Builder.Rejected(i, entry.Cell, item.Reason, item.Text, state, null, netId);
				else if (state != null && state.Length > 0 && !Blob.Equal(state, entry.Predicted))
					context.Builder.Diverged(i, entry.Cell, state, null, netId);
				else
					context.Builder.Matched(i, entry.Cell, netId, list: true);
			}
		}

		protected override EntryApply Apply(int cell, byte[] header, byte[] data) => EntryApply.Refused(CommandReason.Unsupported);

		public override byte[] ReadCore(int cell, byte[] header, byte[] data)
		{
			var packet = Read(data);
			var go = Resolve(packet);
			return go != null ? ReadBack(go, packet) : System.Array.Empty<byte>();
		}

		protected override CellResult Classify(byte[] predicted, byte[] host) => CellResult.Diverged;

		public override GameObject FindLocal(int cell, byte[] header, byte[] data) => Resolve(Read(data));

		/// <summary>
		/// For linking: the request's own object, by the typed special lookup or by the NetId the request carries.
		/// When that NetId names nothing here any more (the building was removed while the command was under way: a
		/// deconstructed farm tile's OnCleanUp cancel, bug #6 of 2026-12-15) the cell fallback is only a guess and is
		/// reported as one, so the wire or pipe in the cell is not given the removed building's NetId.
		/// </summary>
		public override GameObject FindLocal(int cell, byte[] header, byte[] data, out LinkTargetSource source)
		{
			source = LinkTargetSource.None;
			var packet = Read(data);
			var special = BuildingConfigPacket.ResolveSpecialTarget(packet);
			if (special != null)
			{
				source = LinkTargetSource.Identified;
				return special;
			}
			// Quiet lookup: a miss is expected here and must not count as a registry failure every frame of the retry.
			if (packet.NetId != 0 && NetworkIdentityRegistry.TryGetOtherLiveHolder(packet.NetId, null, out var named) && named != null)
			{
				source = LinkTargetSource.Identified;
				return named.gameObject;
			}
			var guess = CellFallback(packet);
			if (guess != null)
				source = LinkTargetSource.CellGuess;
			return guess;
		}

		public override void Converge(int cell, byte[] header, byte[] data, byte[] state, byte[] extra, int netId)
		{
			if (state == null || state.Length == 0)
				return;
			var request = Read(data);
			var go = Resolve(request, netId);
			if (go == null)
				return;
			if (Blob.Equal(ReadBack(go, request), state))
				return;
			ApplyConfig(go, Corrective(request, state));
		}
	}
}
