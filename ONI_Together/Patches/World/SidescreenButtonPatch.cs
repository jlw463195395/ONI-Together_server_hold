using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.Components;
using ONI_Together.Networking.Packets.World;
using ONI_Together.Patches.World.SideScreen;
using Shared.Profiling;
using System;
using System.Collections.Generic;
using System.Reflection;
using UnityEngine;

namespace ONI_Together.Patches.World
{
	/// <summary>
	/// Generic interface-level patches for:
	/// 1. All gameplay ISidescreenButtonControl implementations (ButtonMenuSideScreen: Studyable, SetLocker,
	///    GravitasLocker, POITechItemUnlocks, CryoTank, TemporalTearOpener, BuildingInternalConstructor,
	///    KnockKnock, Activatable, FossilBits, ExcavateButton, MorbRoverMaker, GeothermalController,
	///    MinnowImperativePOIStates, ClusterMapMeteorShower; excludes pure UI camera pan SidescreenViewObjectButton).
	/// 2. All FewOptionSideScreen.IFewOptionSideScreen implementations (excluding IceMachine which has its own patch).
	/// 3. All IHighEnergyParticleDirection implementations (Radbolt Generator / Reflector 8-way direction).
	/// </summary>
	public static class SidescreenButtonPatches
	{
		internal static GameObject ResolveTargetGameObject(object target)
		{
			GameObject go = null;
			if (target is Component comp)
				go = comp != null ? comp.gameObject : null;
			else if (target is StateMachine.Instance smi)
				go = smi != null ? smi.gameObject : null;
			return go != null && !go.IsNullOrDestroyed() ? go : null;
		}

		internal static IEnumerable<MethodBase> FindInterfaceImplementations(Type interfaceType, string interfaceMethodName, Func<Type, bool> excludeType = null)
		{
			// Deduplicate by (DeclaringType, MetadataToken) and canonicalize inherited RuntimeMethodInfo
			// wrappers whose ReflectedType differs per subclass (prevents MonoMod multiple-detour warnings
			// on inherited interface methods such as Activatable.OnSidescreenButtonPressed).
			var seen = new HashSet<(Type DeclaringType, int MetadataToken)>();
			Type[] allTypes;
			try
			{
				allTypes = interfaceType.Assembly.GetTypes();
			}
			catch (ReflectionTypeLoadException ex)
			{
				allTypes = ex.Types;
			}

			if (allTypes == null)
				yield break;

			for (int i = 0; i < allTypes.Length; i++)
			{
				var t = allTypes[i];
				if (t == null || t.IsInterface || t.IsAbstract || t.IsGenericTypeDefinition)
					continue;
				if (!interfaceType.IsAssignableFrom(t))
					continue;
				if (excludeType != null && excludeType(t))
					continue;

				InterfaceMapping map;
				try
				{
					map = t.GetInterfaceMap(interfaceType);
				}
				catch
				{
					continue;
				}

				for (int m = 0; m < map.InterfaceMethods.Length; m++)
				{
					if (map.InterfaceMethods[m].Name != interfaceMethodName)
						continue;
					var impl = map.TargetMethods[m];
					if (impl == null || impl.IsAbstract || impl.IsGenericMethodDefinition)
						continue;

					var declaring = impl.DeclaringType;
					if (declaring == null || !seen.Add((declaring, impl.MetadataToken)))
						continue;

					MethodBase canonical = impl;
					if (impl.ReflectedType != declaring)
					{
						try
						{
							canonical = MethodBase.GetMethodFromHandle(impl.MethodHandle, declaring.TypeHandle) ?? impl;
						}
						catch
						{
							canonical = impl;
						}
					}
					yield return canonical;
				}
			}
		}

		public static void SyncButtonPress(UnityEngine.Component component, string configId, float value)
		{
			if (component == null) return;
			SideScreenSyncHelper.SendConfig(component.gameObject, configId, value, BuildingConfigType.Float);
		}

		[HarmonyPatch]
		public static class AllSidescreenButtons_OnPressed_Patch
		{
			public static IEnumerable<MethodBase> TargetMethods()
			{
				return FindInterfaceImplementations(
					typeof(ISidescreenButtonControl),
					nameof(ISidescreenButtonControl.OnSidescreenButtonPressed),
					t => t == typeof(SidescreenViewObjectButton)
						|| t == typeof(TemporalTearOpener.Instance));
			}

			public static bool Prefix(object __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return true;

				if (!MultiplayerSession.IsClient)
					return true;

				var go = ResolveTargetGameObject(__instance);
				if (go == null)
					return true;

				// Client requests authoritative execution from host instead of mutating local state
				// (prevents local DropAll/cutscene/chore side effects and toggle double-flips).
				SideScreenSyncHelper.SendConfig(
					go,
					"SidescreenButton",
					1f,
					BuildingConfigType.String,
					__instance.GetType().FullName ?? string.Empty);
				return false;
			}

			public static void Postfix(object __instance)
			{
				using var _ = Profiler.Scope();

				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || !MultiplayerSession.IsHost || __instance == null)
					return;

				var go = ResolveTargetGameObject(__instance);
				if (go == null)
					return;

				SideScreenSyncHelper.SendConfig(
					go,
					"SidescreenButton",
					1f,
					BuildingConfigType.String,
					__instance.GetType().FullName ?? string.Empty);
			}
		}

		[HarmonyPatch]
		public static class AllFewOptions_OnOptionSelected_Patch
		{
			public static IEnumerable<MethodBase> TargetMethods()
			{
				return FindInterfaceImplementations(
					typeof(FewOptionSideScreen.IFewOptionSideScreen),
					nameof(FewOptionSideScreen.IFewOptionSideScreen.OnOptionSelected),
					t => t == typeof(IceMachine));
			}

			public static void Prefix(object __instance, FewOptionSideScreen.IFewOptionSideScreen.Option option, out bool __state)
			{
				__state = false;
				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;
				var go = ResolveTargetGameObject(__instance);
				if (go == null || !go.TryGetComponent<KMonoBehaviour>(out var mb) || !mb.isSpawned)
					return;
				if (__instance is FewOptionSideScreen.IFewOptionSideScreen few && few.GetSelectedOption() == option.tag)
					return;
				__state = true;
			}

			public static void Postfix(object __instance, FewOptionSideScreen.IFewOptionSideScreen.Option option, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;

				var go = ResolveTargetGameObject(__instance);
				if (go == null)
					return;

				SideScreenSyncHelper.SendConfig(
					go,
					"FewOptionSelect",
					0f,
					BuildingConfigType.String,
					option.tag.Name);
			}
		}

		[HarmonyPatch]
		public static class AllHepDirection_SetDirection_Patch
		{
			public static IEnumerable<MethodBase> TargetMethods()
			{
				return FindInterfaceImplementations(
					typeof(IHighEnergyParticleDirection),
					"set_Direction",
					t => t == typeof(HEPBridgeTileVisualizer));
			}

			public static void Prefix(object __instance, EightDirection value, out bool __state)
			{
				__state = false;
				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;
				if (__instance is IHighEnergyParticleDirection dir)
					__state = dir.Direction != value;
			}

			public static void Postfix(object __instance, EightDirection value, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;

				var go = ResolveTargetGameObject(__instance);
				if (go == null)
					return;

				SideScreenSyncHelper.SendConfig(
					go,
					"HEPDirection",
					(int)value,
					BuildingConfigType.Float);
			}
		}

		[HarmonyPatch]
		public static class AllTurboMode_SetTurboModeActive_Patch
		{
			public static IEnumerable<MethodBase> TargetMethods()
			{
				return FindInterfaceImplementations(
					typeof(ITurboModeControl),
					nameof(ITurboModeControl.SetTurboModeActive));
			}

			public static void Prefix(object __instance, bool active, out bool __state)
			{
				__state = false;
				if (BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;
				if (__instance is ITurboModeControl ctrl)
					__state = ctrl.IsTurboModeActive != active;
			}

			public static void Postfix(object __instance, bool active, bool __state)
			{
				using var _ = Profiler.Scope();

				if (!__state || BuildingConfigPacket.IsApplyingPacket || !MultiplayerSession.InActiveSession || __instance == null)
					return;

				var go = ResolveTargetGameObject(__instance);
				if (go == null)
					return;

				SideScreenSyncHelper.SendConfig(
					go,
					"TurboModeActive",
					active ? 1f : 0f,
					BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(Studyable), "OnCompleteWork")]
		public static class Studyable_OnCompleteWork_HostPatch
		{
			public static void Postfix(Studyable __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || __instance == null || __instance.IsNullOrDestroyed())
					return;
				SideScreenSyncHelper.SendConfig(
					__instance.gameObject,
					"StudyableCompleted",
					1f,
					BuildingConfigType.Boolean);
			}
		}

		[HarmonyPatch(typeof(Studyable), "ToggleStudyChore")]
		public static class Studyable_ToggleStudyChore_HostPatch
		{
			public static void Postfix(Studyable __instance)
			{
				using var _ = Profiler.Scope();
				if (!MultiplayerSession.IsHostInSession || __instance == null || __instance.IsNullOrDestroyed() || !__instance.Studied)
					return;
				SideScreenSyncHelper.SendConfig(
					__instance.gameObject,
					"StudyableCompleted",
					1f,
					BuildingConfigType.Boolean);
			}
		}
	}
}
