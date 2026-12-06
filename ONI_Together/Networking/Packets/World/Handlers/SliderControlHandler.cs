using UnityEngine;
using ONI_Together.DebugTools;
using Shared.Profiling;

namespace ONI_Together.Networking.Packets.World.Handlers
{
	/// <summary>
	/// Handles ISliderControl and ISingleSliderControl buildings.
	/// </summary>
	public class SliderControlHandler : IBuildingConfigHandler
	{
		private static readonly int[] _hashes = new int[]
		{
			Shared.Helpers.DeterministicHash.Hash32("Slider"),
			Shared.Helpers.DeterministicHash.Hash32("SliderIndex"),
		};

		public int[] SupportedConfigHashes => _hashes;

		public bool TryApplyConfig(GameObject go, BuildingConfigPacket packet)
		{
			using var _ = Profiler.Scope();

			int hash = packet.ConfigHash;

			// Handle single slider control (Component or StateMachine.Instance such as HEPBattery+Instance)
			if (hash == Shared.Helpers.DeterministicHash.Hash32("Slider"))
			{
				var singleSlider = go.GetComponent<ISingleSliderControl>() ?? go.GetSMI<ISingleSliderControl>();
				if (singleSlider != null)
				{
					try
					{
						singleSlider.SetSliderValue(packet.Value, -1);
					}
					catch (System.Exception e)
					{
						DebugConsole.Log($"[SliderControlHandler] Warning: SetSliderValue triggered exception on {go.name}: {e.Message}");
					}
					return true;
				}

				var multiSlider = go.GetComponent<ISliderControl>() ?? go.GetSMI<ISliderControl>();
				if (multiSlider != null)
				{
					try
					{
						multiSlider.SetSliderValue(packet.Value, packet.SliderIndex);
					}
					catch (System.Exception e)
					{
						DebugConsole.Log($"[SliderControlHandler] Warning: SetSliderValue triggered exception on {go.name}: {e.Message}");
					}
					return true;
				}
			}

			// Handle indexed slider control
			if (hash == Shared.Helpers.DeterministicHash.Hash32("SliderIndex") && packet.ConfigType == BuildingConfigType.SliderIndex)
			{
				var sliderControl = go.GetComponent<ISliderControl>() ?? go.GetSMI<ISliderControl>();
				if (sliderControl != null)
				{
					try
					{
						int sliderIndex = (int)(packet.Value / 1000000f);
						float actualValue = packet.Value - (sliderIndex * 1000000f);
						sliderControl.SetSliderValue(actualValue, sliderIndex);
					}
					catch (System.Exception e)
					{
						DebugConsole.Log($"[SliderControlHandler] Warning: SetSliderValue triggered exception on {go.name}: {e.Message}");
					}
					return true;
				}
			}

			return false;
		}
	}
}
