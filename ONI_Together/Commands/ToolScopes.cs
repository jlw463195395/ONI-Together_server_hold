using System.Collections.Generic;
using System.IO;

namespace ONI_Together.Commands
{
	/// <summary>
	/// Temporary overrides of the local game state that the vanilla tools read, so the host can apply a remote
	/// player's tool action with that player's filters, priority and world, and give the host player's own back after.
	/// </summary>
	internal static class ToolScopes
	{
		private sealed class Undo : System.IDisposable
		{
			private System.Action _undo;

			public Undo(System.Action undo)
			{
				_undo = undo;
			}

			public void Dispose()
			{
				var undo = _undo;
				_undo = null;
				undo?.Invoke();
			}
		}

		public static System.IDisposable None => new Undo(null);

		/// <summary>The named filters of a filtered drag tool on and every other off; the player's own come back after.</summary>
		public static System.IDisposable Filters(FilteredDragTool tool, ICollection<string> on)
		{
			var filters = tool != null ? tool.currentFilters : null;
			if (filters == null || on == null || on.Count == 0)
				return None;
			var saved = new ToolParameterMenu.ToggleState[filters.Length];
			for (int i = 0; i < filters.Length; i++)
			{
				saved[i] = filters[i].state;
				filters[i].state = on.Contains(filters[i].name) ? ToolParameterMenu.ToggleState.On : ToolParameterMenu.ToggleState.Off;
			}
			return new Undo(() =>
			{
				for (int i = 0; i < filters.Length && i < saved.Length; i++)
					filters[i].state = saved[i];
			});
		}

		/// <summary>The names of the filters that are on (what a command carries).</summary>
		public static List<string> ActiveFilters(FilteredDragTool tool)
		{
			var names = new List<string>();
			var filters = tool != null ? tool.currentFilters : null;
			if (filters == null)
				return names;
			foreach (var filter in filters)
			{
				if (filter.state == ToolParameterMenu.ToggleState.On)
					names.Add(filter.name);
			}
			names.Sort(System.StringComparer.Ordinal);
			return names;
		}

		/// <summary>The priority the vanilla tools read (the tool menu's priority screen) set to the command's.</summary>
		public static System.IDisposable ToolPriority(PrioritySetting priority)
		{
			var screen = ToolMenu.Instance != null ? ToolMenu.Instance.PriorityScreen : null;
			if (screen == null)
				return None;
			var saved = screen.lastSelectedPriority;
			screen.lastSelectedPriority = priority;
			return new Undo(() => screen.lastSelectedPriority = saved);
		}

		/// <summary>The priority the local player's tools would give right now (what a command carries).</summary>
		public static PrioritySetting CurrentToolPriority()
		{
			var screen = ToolMenu.Instance != null ? ToolMenu.Instance.PriorityScreen : null;
			return screen != null ? screen.GetLastSelectedPriority() : new PrioritySetting(PriorityScreen.PriorityClass.basic, 5);
		}

		/// <summary>
		/// Makes the cell's world the active one without any of the events of a world switch
		/// (ClusterManager.TimelapseModeOverrideActiveWorld). BuildingDef.TryPlace and BaseUtilityBuildTool.BuildPath
		/// refuse cells outside the active world, and on the host that is whatever world the host player looks at:
		/// a client building on another asteroid had its construction sites silently refused there.
		/// </summary>
		public static System.IDisposable ActiveWorldOf(int cell)
		{
			var cluster = ClusterManager.Instance;
			if (cluster == null || !Grid.IsValidCell(cell))
				return None;
			int world = Grid.WorldIdx[cell];
			int saved = cluster.activeWorldId;
			if (world == saved || world == byte.MaxValue)
				return None;
			cluster.TimelapseModeOverrideActiveWorld(world);
			return new Undo(() => cluster.TimelapseModeOverrideActiveWorld(saved));
		}

		public static void WritePriority(BinaryWriter writer, PrioritySetting priority)
		{
			writer.Write((int)priority.priority_class);
			writer.Write(priority.priority_value);
		}

		public static PrioritySetting ReadPriority(BinaryReader reader)
		{
			var priorityClass = (PriorityScreen.PriorityClass)reader.ReadInt32();
			int value = reader.ReadInt32();
			return new PrioritySetting(priorityClass, value);
		}

		public static void WriteStrings(BinaryWriter writer, IList<string> values)
		{
			int count = values == null ? 0 : System.Math.Min(values.Count, 64);
			writer.Write(count);
			for (int i = 0; i < count; i++)
				writer.Write(values[i] ?? string.Empty);
		}

		public static List<string> ReadStrings(BinaryReader reader)
		{
			int count = reader.ReadInt32();
			if (count < 0 || count > 64)
				throw new InvalidDataException($"string list of {count} entries");
			var values = new List<string>(count);
			for (int i = 0; i < count; i++)
				values.Add(reader.ReadString());
			return values;
		}
	}
}
