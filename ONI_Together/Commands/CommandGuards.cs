using System.Collections.Generic;
using ONI_Together.DebugTools;
using ONI_Together.Networking.Packets.Tools;
using ONI_Together.Networking.Packets.Tools.Clear;
using ONI_Together.Networking.Packets.World;

namespace ONI_Together.Commands
{
	/// <summary>
	/// Re-entrancy guards of the command pipeline.
	///  - <see cref="Applying"/>: the host applies a command, or a client corrects / replicates cells. The tool patches
	///    must neither capture this as a new command nor send their legacy packets.
	///  - <see cref="InLocalTool"/>: a client's own tool call that became a command. The legacy side paths it triggers
	///    (PrioritizablePatch, the Deconstructable / Constructable cancel and queue patches) stay quiet: the command
	///    covers them.
	/// Both also raise the legacy packets' own "applying" flags, so patches this branch does not touch stay quiet too.
	/// </summary>
	internal static class CommandGuards
	{
		private sealed class Scope : System.IDisposable
		{
			private readonly bool _applying;
			private readonly bool _prioritize;
			private readonly bool _buildingAction;
			private readonly bool _buildingConfig;
			private readonly bool _clearable;
			private bool _done;

			public Scope(bool applying)
			{
				_applying = applying;
				_prioritize = PrioritizeStatePacket.IsApplying;
				_buildingAction = BuildingActionPacket.ProcessingIncoming;
				_buildingConfig = BuildingConfigPacket.IsApplyingPacket;
				_clearable = ClearableActionPacket.ProcessingIncoming;
				PrioritizeStatePacket.IsApplying = true;
				BuildingActionPacket.ProcessingIncoming = true;
				BuildingConfigPacket.IsApplyingPacket = true;
				if (applying)
				{
					ClearableActionPacket.ProcessingIncoming = true;
					_applyingDepth++;
				}
				else
				{
					_localToolDepth++;
				}
			}

			public void Dispose()
			{
				if (_done)
					return;
				_done = true;
				PrioritizeStatePacket.IsApplying = _prioritize;
				BuildingActionPacket.ProcessingIncoming = _buildingAction;
				BuildingConfigPacket.IsApplyingPacket = _buildingConfig;
				if (_applying)
				{
					ClearableActionPacket.ProcessingIncoming = _clearable;
					_applyingDepth--;
				}
				else
				{
					_localToolDepth--;
				}
			}
		}

		private static int _applyingDepth;
		private static int _localToolDepth;
		private static readonly Stack<Scope> _localTools = new Stack<Scope>();

		public static bool Applying => _applyingDepth > 0;
		public static bool InLocalTool => _localToolDepth > 0;

		/// <summary>Host application of a command, or a client's correction / replication of cells.</summary>
		public static System.IDisposable Apply() => new Scope(applying: true);

		/// <summary>Opened by a tool patch's prefix when the call becomes a command, closed by its finalizer.</summary>
		public static void BeginLocalTool()
		{
			_localTools.Push(new Scope(applying: false));
		}

		public static void EndLocalTool()
		{
			if (_localTools.Count > 0)
				_localTools.Pop().Dispose();
		}

		/// <summary>Once a frame: tool calls are synchronous, so a scope still open here leaked through an exception.</summary>
		public static void Recover()
		{
			if (_localTools.Count == 0 && _applyingDepth == 0)
				return;
			DebugConsole.LogWarning($"[Commands] Guard scopes left open (localTool={_localTools.Count}, applying={_applyingDepth}); closing them");
			while (_localTools.Count > 0)
				_localTools.Pop().Dispose();
			_applyingDepth = 0;
			_localToolDepth = 0;
		}
	}
}
