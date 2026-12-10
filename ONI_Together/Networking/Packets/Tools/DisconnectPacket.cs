using ONI_Together.DebugTools;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.Architecture;
using ONI_Together.Networking.Packets.Tools.Clear;
using Steamworks;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Networking.Packets.Tools
{
	internal class DisconnectPacket : DragToolPacket
	{
		public bool SingleDisconnectMode;

		public DisconnectPacket() : base()
		{
			using var _ = Profiler.Scope();

			ToolInstance = DisconnectTool.Instance;
			ToolMode = DragToolMode.OnDragComplete;
		}

		public override void Serialize(BinaryWriter writer)
		{
			base.Serialize(writer);
			writer.Write(SingleDisconnectMode);
		}

		public override void Deserialize(BinaryReader reader)
		{
			base.Deserialize(reader);
			SingleDisconnectMode = reader.ReadBoolean();
		}

		public override void OnDispatched()
		{
			var tool = DisconnectTool.Instance;
			if (tool == null)
			{
				base.OnDispatched();
				return;
			}

			bool prevMode = tool.singleDisconnectMode;
			tool.singleDisconnectMode = SingleDisconnectMode;
			try
			{
				base.OnDispatched();
			}
			finally
			{
				tool.singleDisconnectMode = prevMode;
			}
		}
	}
}
