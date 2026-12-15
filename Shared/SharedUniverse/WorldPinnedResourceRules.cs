using System;
using System.Collections.Generic;

namespace Shared.SharedUniverse
{
	/// <summary>
	/// Pure validation, authorization, and delta rules for per-world pinned/notified resource persistence
	/// (WorldInventory.pinnedResources &amp; notifyResources synced via PlayerDefaultsRequestPacket without a wire break).
	/// </summary>
	public static class WorldPinnedResourceRules
	{
		public const int MaxEntriesPerWorld = 256;
		public const int MaxTagLength = 128;

		public static bool IsWorldPinnedAction(PlayerDefaultsAction action)
		{
			return action == PlayerDefaultsAction.SetWorldPinnedResource
				|| action == PlayerDefaultsAction.SetWorldNotifyResource
				|| action == PlayerDefaultsAction.ClearWorldPinnedResources;
		}

		public static bool IsValidTagName(string? tagName)
		{
			return !string.IsNullOrEmpty(tagName)
				&& tagName.Length <= MaxTagLength
				&& !string.IsNullOrWhiteSpace(tagName);
		}

		/// <summary>
		/// Allows editing pins on a world if the caller is host/admin, the world is shared/unclaimed (e.g. outer
		/// planetoid or rocket interior), or the caller owns that homeworld. Prevents cross-homeworld tampering.
		/// </summary>
		public static bool CanEditWorldPins(bool isHostOrAdmin, string? worldOwnerKey, string? senderKey)
		{
			if (isHostOrAdmin)
				return true;
			if (string.IsNullOrEmpty(worldOwnerKey))
				return true;
			if (string.IsNullOrEmpty(senderKey))
				return false;
			return string.Equals(worldOwnerKey, senderKey, StringComparison.Ordinal);
		}

		/// <summary>
		/// Computes minimal add/remove changes from <paramref name="previous"/> to <paramref name="current"/>.
		/// Sets <paramref name="clearAll"/> when <paramref name="allowClearAll"/> is true and multiple pins were wiped at once.
		/// </summary>
		public static void ComputeDelta(
			IReadOnlyCollection<string> previous,
			IReadOnlyCollection<string> current,
			bool allowClearAll,
			List<(string Tag, bool Present)> outChanges,
			out bool clearAll)
		{
			outChanges.Clear();
			clearAll = false;

			if (allowClearAll && current.Count == 0 && previous.Count > 1)
			{
				clearAll = true;
				return;
			}

			var prevSet = previous as HashSet<string> ?? new HashSet<string>(previous, StringComparer.Ordinal);
			var curSet = current as HashSet<string> ?? new HashSet<string>(current, StringComparer.Ordinal);

			foreach (var tag in curSet)
			{
				if (IsValidTagName(tag) && !prevSet.Contains(tag))
					outChanges.Add((tag, true));
			}

			foreach (var tag in prevSet)
			{
				if (IsValidTagName(tag) && !curSet.Contains(tag))
					outChanges.Add((tag, false));
			}
		}

		/// <summary>
		/// Applies one add/remove mutation to a tag-name list with deduplication and bounded size.
		/// </summary>
		public static bool ApplyMutation(List<string> list, string? tagName, bool present, int maxEntries = MaxEntriesPerWorld)
		{
			if (list == null || !IsValidTagName(tagName))
				return false;

			if (present)
			{
				for (int i = 0; i < list.Count; i++)
				{
					if (string.Equals(list[i], tagName, StringComparison.Ordinal))
						return false;
				}
				if (list.Count >= maxEntries)
					return false;
				list.Add(tagName!);
				return true;
			}

			bool removed = false;
			for (int i = list.Count - 1; i >= 0; i--)
			{
				if (string.Equals(list[i], tagName, StringComparison.Ordinal))
				{
					list.RemoveAt(i);
					removed = true;
				}
			}
			return removed;
		}
	}
}
