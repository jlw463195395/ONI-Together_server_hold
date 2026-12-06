using HarmonyLib;
using ONI_Together.Networking.Components;
using System;
using System.Collections;
using System.Runtime.CompilerServices;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.World.SideScreen
{
	/// <summary>
	/// Patches for slider-based side screens: SingleSliderSideScreen, IntSliderSideScreen, SingleCheckboxSideScreen
	/// </summary>

	[HarmonyPatch(typeof(SingleSliderSideScreen), "SetTarget")]
	public static class SingleSliderSideScreen_SetTarget_Patch
	{
		private static readonly ConditionalWeakTable<KSlider, System.Action> SliderHandlers = new();
		private static readonly ConditionalWeakTable<KNumberInputField, System.Action> InputHandlers = new();

		public static void Postfix(SingleSliderSideScreen __instance, GameObject new_target)
		{
			using var _ = Profiler.Scope();

			if (new_target == null) return;

			var identity = new_target.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var sliderSets = Traverse.Create(__instance).Field("sliderSets").GetValue() as IList;
			if (sliderSets != null)
			{
				for (int i = 0; i < sliderSets.Count; i++)
				{
					var sliderSet = sliderSets[i];
					var slider = Traverse.Create(sliderSet).Field("valueSlider").GetValue<KSlider>();
					var numberInput = Traverse.Create(sliderSet).Field("numberInput").GetValue<KNumberInputField>();

					int index = i;
					if (slider != null)
					{
						if (SliderHandlers.TryGetValue(slider, out var prevSliderHandler))
							slider.onReleaseHandle -= prevSliderHandler;
						System.Action handler = () => OnSliderReleased(new_target, slider, index);
						SliderHandlers.Remove(slider);
						SliderHandlers.Add(slider, handler);
						slider.onReleaseHandle += handler;
					}
					if (numberInput != null)
					{
						if (InputHandlers.TryGetValue(numberInput, out var prevInputHandler))
							numberInput.onEndEdit -= prevInputHandler;
						System.Action handler = () => OnInputEndEdit(new_target, numberInput, index);
						InputHandlers.Remove(numberInput);
						InputHandlers.Add(numberInput, handler);
						numberInput.onEndEdit += handler;
					}
				}
			}
		}

		private static void OnSliderReleased(GameObject target, KSlider slider, int index)
		{
			using var _ = Profiler.Scope();

			if (target == null || slider == null) return;
			float value = slider.value;
			// Rounding for generators that use integer percentages
			if (ShouldRoundValue(target)) value = Mathf.Round(value);
			Send(target, value, index);
		}

		private static void OnInputEndEdit(GameObject target, KNumberInputField input, int index)
		{
			using var _ = Profiler.Scope();

			if (target == null || input == null) return;
			float value = input.currentValue;
			if (ShouldRoundValue(target)) value = Mathf.Round(value);
			Send(target, value, index);
		}

		private static bool ShouldRoundValue(GameObject target)
		{
			using var _ = Profiler.Scope();

			if (target == null)
				return false;

			// ManualGenerator, EnergyGenerator (Coal), WoodGasGenerator, SpaceHeater all need rounding
			return target.GetComponent<ManualGenerator>() != null ||
			       target.GetComponent<EnergyGenerator>() != null ||
			       target.GetComponent<SpaceHeater>() != null;
		}

		private static void Send(GameObject target, float value, int index)
		{
			using var _ = Profiler.Scope();

			if (target == null) return;

			if (target.GetComponent<ISliderControl>() != null
				|| target.GetComponent<ISingleSliderControl>() != null
				|| target.GetSMI<ISliderControl>() != null
				|| target.GetSMI<ISingleSliderControl>() != null)
			{
				SideScreenSyncHelper.SyncSliderChange(target, value, index);
			}
		}
	}

	[HarmonyPatch(typeof(IntSliderSideScreen), "SetTarget")]
	public static class IntSliderSideScreen_SetTarget_Patch
	{
		private static readonly ConditionalWeakTable<KSlider, System.Action> SliderHandlers = new();
		private static readonly ConditionalWeakTable<KNumberInputField, System.Action> InputHandlers = new();

		public static void Postfix(IntSliderSideScreen __instance, GameObject new_target)
		{
			using var _ = Profiler.Scope();

			if (new_target == null) return;

			var identity = new_target.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var sliderSets = Traverse.Create(__instance).Field("sliderSets").GetValue() as IList;
			if (sliderSets != null)
			{
				for (int i = 0; i < sliderSets.Count; i++)
				{
					var sliderSet = sliderSets[i];
					var slider = Traverse.Create(sliderSet).Field("valueSlider").GetValue<KSlider>();
					var numberInput = Traverse.Create(sliderSet).Field("numberInput").GetValue<KNumberInputField>();

					int index = i;
					if (slider != null)
					{
						if (SliderHandlers.TryGetValue(slider, out var prevSliderHandler))
							slider.onReleaseHandle -= prevSliderHandler;
						System.Action handler = () => OnSliderReleased(new_target, slider, index);
						SliderHandlers.Remove(slider);
						SliderHandlers.Add(slider, handler);
						slider.onReleaseHandle += handler;
					}
					if (numberInput != null)
					{
						if (InputHandlers.TryGetValue(numberInput, out var prevInputHandler))
							numberInput.onEndEdit -= prevInputHandler;
						System.Action handler = () => OnInputEndEdit(new_target, numberInput, index);
						InputHandlers.Remove(numberInput);
						InputHandlers.Add(numberInput, handler);
						numberInput.onEndEdit += handler;
					}
				}
			}
		}

		private static void OnSliderReleased(GameObject target, KSlider slider, int index)
		{
			using var _ = Profiler.Scope();

			if (target == null || slider == null) return;
			Send(target, Mathf.Round(slider.value), index);
		}

		private static void OnInputEndEdit(GameObject target, KNumberInputField input, int index)
		{
			using var _ = Profiler.Scope();

			if (target == null || input == null) return;
			Send(target, Mathf.Round(input.currentValue), index);
		}

		private static void Send(GameObject target, float value, int index)
		{
			using var _ = Profiler.Scope();

			if (target == null) return;
			if (target.GetComponent<ISliderControl>() != null
				|| target.GetComponent<ISingleSliderControl>() != null
				|| target.GetSMI<ISliderControl>() != null
				|| target.GetSMI<ISingleSliderControl>() != null)
			{
				SideScreenSyncHelper.SyncSliderChange(target, value, index);
			}
		}
	}

	[HarmonyPatch(typeof(SingleCheckboxSideScreen), nameof(SingleCheckboxSideScreen.SetTarget))]
	public static class SingleCheckboxSideScreen_SetTarget_Patch
	{
		private static readonly ConditionalWeakTable<object, System.Action<bool>> CheckboxHandlers = new();

		public static void Postfix(SingleCheckboxSideScreen __instance, GameObject target)
		{
			using var _ = Profiler.Scope();

			if (target == null) return;

			var identity = target.AddOrGet<NetworkIdentity>();
			identity.RegisterIdentity();

			var checkboxToggle = __instance.toggle;
			if (checkboxToggle != null)
			{
				if (CheckboxHandlers.TryGetValue(checkboxToggle, out var prevHandler))
					checkboxToggle.onValueChanged -= prevHandler;
				System.Action<bool> handler = value => OnCheckboxClicked(target, value);
				CheckboxHandlers.Remove(checkboxToggle);
				CheckboxHandlers.Add(checkboxToggle, handler);
				checkboxToggle.onValueChanged += handler;
			}
		}

		private static void OnCheckboxClicked(GameObject target, bool value)
		{
			using var _ = Profiler.Scope();

			if (target == null) return;
			SideScreenSyncHelper.SyncCheckboxChange(target, value);
		}
	}
}
