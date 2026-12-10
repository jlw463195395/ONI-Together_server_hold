using Database;
using HarmonyLib;
using ONI_Together.DebugTools;
using ONI_Together.Networking;
using ONI_Together.Networking.OxySync.Components;
using ONI_Together.Networking.Packets.Social;
using ONI_Together.SharedUniverse;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using Shared.Profiling;
using UnityEngine;

namespace ONI_Together.Patches.GamePatches
{
	// Note: ImmigrantScreen logic is complex. This is a partial implementation.
	// We need to sync the containers (Care Packages / Duplicants)

	/// <summary>
	/// Safety net for the card coroutine CharacterContainer.SetAttributes: in a session a card can be rebuilt
	/// from synced options while it runs. A NullReferenceException there would be shown as a crash screen;
	/// end the coroutine quietly instead.
	/// </summary>
	[HarmonyPatch]
	public static class CharacterContainerSetAttributesGuard
	{
		static System.Reflection.MethodBase TargetMethod() =>
			AccessTools.EnumeratorMoveNext(AccessTools.Method(typeof(CharacterContainer), "SetAttributes"));

		static System.Exception Finalizer(System.Exception __exception)
		{
			if (__exception is System.NullReferenceException && MultiplayerSession.InActiveSession)
			{
				DebugConsole.LogWarning("[ImmigrantScreen] a printing-pod card was rebuilt while it set its attributes; skipped");
				return null;
			}
			return __exception;
		}
	}

	public static class ImmigrantScreenPatch
	{
		// Options locked for the current cycle (first opener wins), keyed by the printing pod's world when the shared
		// universe runs per-world printing pods; vanilla's shared immigration keeps one set for every pod (SharedOptionsKey).
		private static readonly Dictionary<int, List<ImmigrantOptionEntry>> LockedOptions = new Dictionary<int, List<ImmigrantOptionEntry>>();

		public const int SharedOptionsKey = -1;

		public static int OptionsKey(int worldId) => WorldImmigration.IsPerWorld ? worldId : SharedOptionsKey;

		public static bool IsLocked(int worldId) => LockedOptions.ContainsKey(OptionsKey(worldId));

		public static List<ImmigrantOptionEntry> GetOptions(int worldId) =>
			LockedOptions.TryGetValue(OptionsKey(worldId), out var options) ? options : null;

		public static void LockOptions(int worldId, List<ImmigrantOptionEntry> options)
		{
			if (options == null || options.Count == 0) return;
			LockedOptions[OptionsKey(worldId)] = options;
		}

		/// <summary>World of the pod whose cards the screen holds (-1 before it was opened).</summary>
		public static int ScreenWorld(ImmigrantScreen screen) =>
			screen != null && screen.Telepad != null ? screen.Telepad.GetMyWorldId() : -1;

		/// <summary>The screen holds the cards of <paramref name="worldId"/>'s printables (always true with shared immigration).</summary>
		public static bool ScreenShowsWorld(ImmigrantScreen screen, int worldId) =>
			screen != null && screen.Telepad != null && OptionsKey(ScreenWorld(screen)) == OptionsKey(worldId);

		// Single-set view for the legacy ImmigrantOptionsPacket: the options of the world the screen shows.
		public static List<ImmigrantOptionEntry> AvailableOptions
		{
			get => GetOptions(ScreenWorld(ImmigrantScreen.instance));
			set
			{
				if (value == null) LockedOptions.Remove(OptionsKey(ScreenWorld(ImmigrantScreen.instance)));
				else LockedOptions[OptionsKey(ScreenWorld(ImmigrantScreen.instance))] = value;
			}
		}

		public static bool OptionsLocked
		{
			get => IsLocked(ScreenWorld(ImmigrantScreen.instance));
			set { if (!value) LockedOptions.Remove(OptionsKey(ScreenWorld(ImmigrantScreen.instance))); }
		}

		// Flag to skip ApplyOptionsToScreen when InitializeContainers has already created containers
		public static bool ContainersCreatedByPatch = false;

		// True while the screen's current cards were created from the screen world's locked options.
		// Prevents rebuilding the same cards when a delayed capture or RPC races with an apply.
		public static bool ScreenPopulatedByPatch = false;

		// Clear every lock when the screen closes or duplicant is printed with shared immigration.
		// Also destroys the current cards: vanilla only cleans them up in ImmigrantScreen.OnProceed,
		// which the client route skips, otherwise the next cycle reuses the previous cards.
		public static void ClearOptionsLock()
		{
			using var _ = Profiler.Scope();

			LockedOptions.Clear();
			DestroyScreenCards(ImmigrantScreen.instance);

			DebugConsole.Log("[ImmigrantScreen] Options lock cleared");
		}

		/// <summary>
		/// One world's cycle ended (print, rejection, host result): forget its locked options and drop the screen's cards if
		/// they are that world's. Another world's cards stay, so a second player's open screen is not disturbed.
		/// </summary>
		public static void ClearOptionsLock(int worldId)
		{
			using var _ = Profiler.Scope();

			int key = OptionsKey(worldId);
			LockedOptions.Remove(key);
			var screen = ImmigrantScreen.instance;
			if (key == SharedOptionsKey || ScreenShowsWorld(screen, worldId))
				DestroyScreenCards(screen);

			DebugConsole.Log($"[ImmigrantScreen] Options lock cleared for {(key == SharedOptionsKey ? "every pod" : "w" + worldId)}");
		}

		/// <summary>ImmigrationEndPatch: the ended world on the per-world host, nothing on a per-world client (it never ends locally), everything otherwise.</summary>
		public static void OnImmigrationEnded()
		{
			if (!WorldImmigration.TryGet(out var state))
			{
				ClearOptionsLock();
				return;
			}
			if (state.IsAuthority)
				ClearOptionsLock(WorldImmigration.CurrentWorld(state));
		}

		/// <summary>A save loads: options locked for the previous save's pods must not reach this one's.</summary>
		public static void ResetForNewSave()
		{
			LockedOptions.Clear();
			ContainersCreatedByPatch = false;
			ScreenPopulatedByPatch = false;
		}

		// Clear the cards and selectedDeliverables to prevent stale options from being
		// broadcast on the next cycle and "add beyond limit" errors on reopen.
		public static void DestroyScreenCards(ImmigrantScreen screen)
		{
			ContainersCreatedByPatch = false;
			ScreenPopulatedByPatch = false;
			try
			{
				if (screen != null)
				{
					if (screen.containers != null)
					{
						foreach (var container in screen.containers)
						{
							if (container == null) continue;
							var go = container.GetGameObject();
							if (go != null)
								UnityEngine.Object.Destroy(go);
						}
						screen.containers.Clear();
					}

					if (screen.selectedDeliverables != null)
						screen.selectedDeliverables.Clear();
				}
			}
			catch { }
		}

		/// <summary>
		/// True when the screen's current cards already represent the supplied option set.
		/// Containers are ordered the same way CaptureAndBroadcastOptions serializes them.
		/// </summary>
		public static bool ScreenMatchesOptions(ImmigrantScreen screen, List<ImmigrantOptionEntry> options)
		{
			using var _ = Profiler.Scope();

			if (screen == null || options == null || options.Count == 0)
				return false;
			if (screen.containers == null || screen.containers.Count != options.Count)
				return false;

			var containers = screen.containers
				.Where(c => c != null && c.GetGameObject() != null)
				.OrderBy(c => c.GetGameObject().transform.GetSiblingIndex())
				.ToList();
			if (containers.Count != options.Count)
				return false;

			for (int i = 0; i < containers.Count; i++)
			{
				ImmigrantOptionEntry entry = ImmigrantOptionEntry.INVALID;
				if (containers[i] is CharacterContainer cc)
				{
					if (cc.Stats == null) return false;
					entry = ImmigrantOptionEntry.FromGameDeliverable(cc.Stats);
				}
				else if (containers[i] is CarePackageContainer cpc)
				{
					if (cpc.Info == null) return false;
					entry = ImmigrantOptionEntry.FromGameDeliverable(cpc.Info);
				}

				if (!entry.IsValid || !entry.ContentEquals(options[i]))
					return false;
			}

			return true;
		}

		/// <summary>
		/// Builds the option list from the screen's current cards, ordered the same way the
		/// cards are laid out. Used by both the first-open capture and reshuffle updates.
		/// </summary>
		public static List<ImmigrantOptionEntry> BuildOptionsFromScreen(ImmigrantScreen screen)
		{
			using var _ = Profiler.Scope();

			var options = new List<ImmigrantOptionEntry>();
			if (screen == null || screen.containers == null)
				return options;

			var containers = screen.containers
				.Where(c => c != null && c.GetGameObject() != null)
				.OrderBy(c => c.GetGameObject().transform.GetSiblingIndex())
				.ToList();

			foreach (ITelepadDeliverableContainer container in containers)
			{
				ImmigrantOptionEntry fromContainer = ImmigrantOptionEntry.INVALID;
				if (container is CharacterContainer cc)
				{
					if (cc.Stats != null)
						fromContainer = ImmigrantOptionEntry.FromGameDeliverable(cc.Stats);
				}
				else if (container is CarePackageContainer cpc)
				{
					if (cpc.Info != null)
						fromContainer = ImmigrantOptionEntry.FromGameDeliverable(cpc.Info);
				}

				if (fromContainer.IsValid)
					options.Add(fromContainer);
				else
					DebugConsole.Log($"[ImmigrantScreen]   Container {container.GetType().Name} has no stats or carePackageInfo");
			}

			return options;
		}

		/// <summary>
		/// After a local card reshuffle, push the updated set to the other players.
		/// Reshuffles happen after the initial per-cycle lock, so this uses a forced refresh.
		/// </summary>
		public static void BroadcastReshuffledOptions()
		{
			using var _ = Profiler.Scope();

			var screen = ImmigrantScreen.instance;
			if (screen == null || !screen.gameObject.activeInHierarchy || screen.Telepad == null) return;

			int world = screen.Telepad.GetMyWorldId();
			if (!MultiplayerSession.InActiveSession)
			{
				// Offline per-world game: the reopened screen must show the reshuffled cards of this pod.
				if (WorldImmigration.IsPerWorld && IsLocked(world))
					LockOptions(world, BuildOptionsFromScreen(screen));
				return;
			}
			if (!WorldImmigration.IsAvailable(world)) return;

			var options = BuildOptionsFromScreen(screen);
			if (options.Count == 0) return;

			if (DebugConsole.VerboseEnabled)
				DebugConsole.LogVerbose($"[ImmigrantScreen] Reshuffle: broadcasting {options.Count} updated options");

			// Update local locked options immediately so closing/reopening the screen never reverts
			// to pre-reroll cards when the host echo is skipped for the originator.
			LockOptions(world, options);
			var blob = PrintingPodSyncer.SerializeOptionsBlob(options);
			PrintingPodSyncer.GetFor(screen.Telepad)?.RequestRefreshOptions(blob, screen.Telepad.GetMyWorldId());
		}

		private static int _applyGeneration;
		private static bool _dgsmIntegrationAttempted;
		private static bool _inDgsmPresetLoad;
		private static FieldInfo _dgsmCharacterHelperDupField;

		/// <summary>
		/// Optional runtime-discovered interop hooks for DGSM2 (Workshop 1838445101):
		/// 1. Skip DGSM's CharacterSelectionController_InitializeContainers.Prefix on HomeCrewScreen (avoids NRE &amp; crew-count override).
		/// 2. Broadcast ImmigrantScreen option edits made via DGSM's CharacterHelper / DuplicantManager.Load.
		/// 3. Suppress DGSM's bonus Bionic upgrade spawn on multiplayer clients.
		/// </summary>
		public static void EnsureDgsmIntegration()
		{
			InitializeDgsmIntegration(MultiplayerMod.Harmony);
		}

		public static void InitializeDgsmIntegration(Harmony harmony)
		{
			if (_dgsmIntegrationAttempted || harmony == null)
				return;
			_dgsmIntegrationAttempted = true;

			try
			{
				Assembly dgsmAsm = null;
				foreach (var asm in System.AppDomain.CurrentDomain.GetAssemblies())
				{
					if (string.Equals(asm.GetName().Name, "DGSM", System.StringComparison.OrdinalIgnoreCase))
					{
						dgsmAsm = asm;
						break;
					}
				}
				if (dgsmAsm == null)
					return;

				const BindingFlags AnyStatic = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;
				const BindingFlags AnyInstance = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
				int patched = 0;

				var initContainersType = dgsmAsm.GetType("Ony.OxygenNotIncluded.DGSM2.CharacterSelectionController_InitializeContainers");
				var initPrefix = initContainersType?.GetMethod("Prefix", AnyStatic);
				if (initPrefix != null)
				{
					harmony.Patch(initPrefix, prefix: new HarmonyMethod(typeof(ImmigrantScreenPatch), nameof(DgsmInitializeContainersPrefix)));
					patched++;
				}

				var bionicType = dgsmAsm.GetType("Ony.OxygenNotIncluded.DGSM2.BionicUpgradesMonitor_SpawnAndInstallInitialUpgrade");
				var bionicPostfix = bionicType?.GetMethod("Postfix", AnyStatic);
				if (bionicPostfix != null)
				{
					harmony.Patch(bionicPostfix, prefix: new HarmonyMethod(typeof(ImmigrantScreenPatch), nameof(DgsmBionicUpgradePrefix)));
					patched++;
				}

				var helperType = dgsmAsm.GetType("Ony.OxygenNotIncluded.DGSM2.CharacterHelper");
				if (helperType != null)
				{
					_dgsmCharacterHelperDupField = helperType.GetField("_dup", AnyInstance);
					var updateVisuals = helperType.GetMethod("UpdateVisuals", AnyInstance, null, System.Type.EmptyTypes, null);
					if (updateVisuals != null)
					{
						harmony.Patch(updateVisuals, postfix: new HarmonyMethod(typeof(ImmigrantScreenPatch), nameof(DgsmCharacterEditedPostfix)));
						patched++;
					}
					var onEdit = helperType.GetMethod("OnEditDuplicant", AnyInstance, null, System.Type.EmptyTypes, null);
					if (onEdit != null)
					{
						harmony.Patch(onEdit, postfix: new HarmonyMethod(typeof(ImmigrantScreenPatch), nameof(DgsmCharacterEditedPostfix)));
						patched++;
					}
				}

				var dupMgrType = dgsmAsm.GetType("Ony.OxygenNotIncluded.DGSM2.DuplicantManager");
				var loadMethod = dupMgrType?.GetMethod("Load", AnyStatic, null, new[] { typeof(string) }, null);
				if (loadMethod != null)
				{
					harmony.Patch(
						loadMethod,
						prefix: new HarmonyMethod(typeof(ImmigrantScreenPatch), nameof(DgsmPresetLoadPrefix)),
						finalizer: new HarmonyMethod(typeof(ImmigrantScreenPatch), nameof(DgsmPresetLoadFinalizer)));
					patched++;
				}

				DebugConsole.Log($"[ImmigrantScreen] DGSM2 integration installed ({patched} hooks).");
			}
			catch (System.Exception ex)
			{
				DebugConsole.LogWarning($"[ImmigrantScreen] DGSM2 integration skipped: {ex.Message}");
			}
		}

		// Positional __0 binds to DGSM's static Prefix(CharacterSelectionController __instance, ...) first arg safely.
		private static bool DgsmInitializeContainersPrefix(CharacterSelectionController __0, ref bool __result)
		{
			if (__0 is HomeCrewScreen)
			{
				__result = true;
				return false;
			}
			return true;
		}

		private static bool DgsmBionicUpgradePrefix()
		{
			return !MultiplayerSession.IsClient;
		}

		private static void DgsmPresetLoadPrefix()
		{
			_inDgsmPresetLoad = true;
		}

		private static System.Exception DgsmPresetLoadFinalizer(System.Exception __exception, bool __result)
		{
			_inDgsmPresetLoad = false;
			if (__exception == null && __result)
				BroadcastDgsmOptionsIfChanged();
			return __exception;
		}

		private static void DgsmCharacterEditedPostfix(object __instance)
		{
			if (_inDgsmPresetLoad || __instance == null)
				return;

			var screen = ImmigrantScreen.instance;
			if (screen == null || !screen.gameObject.activeInHierarchy || screen.Telepad == null || screen.containers == null)
				return;

			var dup = _dgsmCharacterHelperDupField?.GetValue(__instance) as CharacterContainer;
			if (dup == null && __instance is Component comp)
				dup = comp.GetComponent<CharacterContainer>();
			if (dup != null && !screen.containers.Contains(dup))
				return;

			BroadcastDgsmOptionsIfChanged();
		}

		private static void BroadcastDgsmOptionsIfChanged()
		{
			var screen = ImmigrantScreen.instance;
			if (screen == null || !screen.gameObject.activeInHierarchy || screen.Telepad == null)
				return;

			int world = screen.Telepad.GetMyWorldId();
			var locked = GetOptions(world);
			if (locked != null && ScreenMatchesOptions(screen, locked))
				return;

			BroadcastReshuffledOptions();
		}

		static IEnumerator SetMinionDelayed(CharacterContainer container, MinionStartingStats stats, int generation)
		{
			using var _ = Profiler.Scope();

			// Wait for end of frame to ensure proper initialization
			yield return SequenceUtil.WaitForNextFrame;
			// The screen can rebuild its cards in between (new options at a new cycle, a reroll from another
			// player): bail immediately if superseded or deactivated before calling SetMinion (DGSM hooks throw on inactive cards).
			if (generation != _applyGeneration || container == null || container.gameObject == null || !container.gameObject.activeInHierarchy)
				yield break;
			try
			{
				container.SetMinion(stats);
			}
			catch (System.Exception e)
			{
				DebugConsole.LogWarning($"[ImmigrantScreen] SetMinionDelayed: card went away while it was filled: {e.GetType().Name}");
				yield break;
			}
			// A reroll mod (DGSM) wires the button of the cards ImmigrantScreen.Initialize built; cards rebuilt
			// here got vanilla's starter-pool handler from OnSpawn (CharacterContainer) or none (care packages).
			// Rebind to the immigrant reroll, which our Reshuffle patches broadcast.
			if (container.reshuffleButton != null && container.reshuffleButton.gameObject.activeSelf)
			{
				container.reshuffleButton.ClearOnClick();
				container.reshuffleButton.onClick += () =>
				{
					container.DeselectDeliverable();
					container.Reshuffle(false);
				};
			}
			DebugConsole.Log($"[ImmigrantScreen] SetMinionDelayed: Set minion '{stats.Name}' in container");
		}
		static IEnumerator SetCarePackageInfoDelayed(CarePackageContainer carePackageContainer, CarePackageInfo pkg, int generation)
		{
			using var _ = Profiler.Scope();

			// Wait for end of frame to ensure proper initialization
			yield return SequenceUtil.WaitForNextFrame;
			if (generation != _applyGeneration || carePackageContainer == null || carePackageContainer.gameObject == null || !carePackageContainer.gameObject.activeInHierarchy)
				yield break;   // the card was rebuilt in between (see SetMinionDelayed)
			carePackageContainer.info = pkg;
			var packageInstance = new CarePackageContainer.CarePackageInstanceData();
			if (carePackageContainer.animController != null)
			{
				UnityEngine.Object.Destroy(carePackageContainer.animController.gameObject);
				carePackageContainer.animController = null;
			}
			packageInstance.info = pkg;
			if (pkg.facadeID == "SELECTRANDOM")
			{
				packageInstance.facadeID = Db.GetEquippableFacades().resources.FindAll((EquippableFacadeResource match) => match.DefID == pkg.id).GetRandom().Id;
			}
			else
			{
				packageInstance.facadeID = pkg.facadeID;
			}
			carePackageContainer.carePackageInstanceData = packageInstance;
			carePackageContainer.ClearEntryIcons();
			carePackageContainer.SetAnimator();
			carePackageContainer.SetInfoText();
			if (carePackageContainer.reshuffleButton != null && carePackageContainer.reshuffleButton.gameObject.activeSelf)
			{
				carePackageContainer.reshuffleButton.ClearOnClick();
				carePackageContainer.reshuffleButton.onClick += () =>
				{
					carePackageContainer.DeselectDeliverable();
					carePackageContainer.Reshuffle(false);
				};
			}
			DebugConsole.Log($"[ImmigrantScreen] SetCarePackageInfoDelayed: Set care package '{pkg.id}' in container");
		}

		public static void ApplyOptionsToScreen(ImmigrantScreen instance)
		{
			using var _ = Profiler.Scope();

            if (instance == null || instance.Telepad == null) return;

			var options = GetOptions(instance.Telepad.GetMyWorldId());
            if (options == null || options.Count == 0)
			{
				DebugConsole.LogWarning($"[ImmigrantScreen] ApplyOptionsToScreen: Cannot apply - Options:{options?.Count ?? 0}, Screen:{(instance != null ? "valid" : "null")}");
				return;
			}

			bool canRerollCarePackages = false, canRerollMinions = false;
			foreach (var cont in instance.containers)
			{
				// Braced: the old nested ifs bound the else to the inner if, so care packages never kept their
				// reroll button after a refresh (seen with DGSM's reroll buttons, play test 2026-11-30).
				if (cont is CharacterContainer cc)
				{
					if (cc.reshuffleButton.gameObject.activeSelf)
						canRerollMinions = true;
				}
				else if (cont is CarePackageContainer cpc)
				{
					if (cpc.reshuffleButton.gameObject.activeSelf)
						canRerollCarePackages = true;
				}
			}
			///Clearing existing containers
			instance.containers.ForEach(delegate (ITelepadDeliverableContainer cc)
			{
				var go = cc.GetGameObject();
				if (go == null) return;
				// A card can still run its own coroutines (CharacterContainer.SetAttributes after a reroll);
				// stop them before the card goes away, or they hit destroyed UI and ONI shows a crash screen
				// (play test with friends: two quick DGSM rerolls, then the host's refreshed options arrived).
				foreach (var behaviour in go.GetComponentsInChildren<MonoBehaviour>(true))
					if (behaviour != null) behaviour.StopAllCoroutines();
				go.SetActive(false);
				Object.Destroy(go);
			});
			instance.containers.Clear();

			DebugConsole.Log($"[ImmigrantScreen] ApplyOptionsToScreen: Applying {options.Count} options");

			instance.selectedDeliverables.Clear();
			instance.DisableProceedButton();

			int generation = ++_applyGeneration;
			foreach (var option in options)
			{
				DebugConsole.Log($"[ImmigrantScreen]   Type={option.EntryType}, Id={(option.GetId())}");
				var deliverable = option.ToGameDeliverable();
				if(deliverable is MinionStartingStats stats)
				{
					CharacterContainer characterContainer = Util.KInstantiateUI<CharacterContainer>(instance.containerPrefab.gameObject, instance.containerParent);
					characterContainer.SetController(instance);
					characterContainer.SetReshufflingState(canRerollMinions);

					Game.Instance.StartCoroutine(SetMinionDelayed(characterContainer, stats, generation));
					instance.containers.Add(characterContainer);
				}
				else if(deliverable is CarePackageInfo pkg)
				{
					CarePackageContainer carePackageContainer = Util.KInstantiateUI<CarePackageContainer>(instance.carePackageContainerPrefab.gameObject, instance.containerParent);
					carePackageContainer.SetController(instance);
					carePackageContainer.SetReshufflingState(canRerollCarePackages);
					Game.Instance.StartCoroutine(SetCarePackageInfoDelayed(carePackageContainer, pkg, generation));
					instance.containers.Add(carePackageContainer);
				}
			}
			ScreenPopulatedByPatch = instance.containers.Count > 0;
			Debug.Log("Container Count after apply: " + instance.containers.Count);
		}
	}

	[HarmonyPatch(typeof(ImmigrantScreen), nameof(ImmigrantScreen.Initialize))]
	public static class ImmigrantScreenInitializePatch
	{
		// Per-world printing pods: the one screen keeps the last pod's cards until a print clears them (vanilla only
		// rolls when it has none), so opening another world's pod must not show them.
		public static void Prefix(ImmigrantScreen __instance, Telepad telepad)
		{
			using var _ = Profiler.Scope();

			ImmigrantScreenPatch.EnsureDgsmIntegration();
			if (telepad == null || __instance.Telepad == null || !WorldImmigration.IsPerWorld) return;
			if (__instance.Telepad.GetMyWorldId() == telepad.GetMyWorldId()) return;

			DebugConsole.Log($"[ImmigrantScreen] Pod of w{telepad.GetMyWorldId()} opened; dropping the cards of w{__instance.Telepad.GetMyWorldId()}");
			ImmigrantScreenPatch.DestroyScreenCards(__instance);
		}

		public static void Postfix(ImmigrantScreen __instance)
		{
			using var _ = Profiler.Scope();

			// Offline per-world games keep each pod's cards here too (vanilla keeps the only pod's cards on the screen).
			if (!MultiplayerSession.InActiveSession && !WorldImmigration.IsPerWorld) return;
			if (__instance.Telepad == null) return;

			DebugConsole.Log("[ImmigrantScreen] Initialize postfix triggered");

			// If options are already locked but the screen doesn't show them yet, apply them
			var locked = ImmigrantScreenPatch.GetOptions(__instance.Telepad.GetMyWorldId());
			if (locked != null && locked.Count > 0)
			{
				if (!ImmigrantScreenPatch.ScreenPopulatedByPatch
				    && !ImmigrantScreenPatch.ScreenMatchesOptions(__instance, locked))
				{
					DebugConsole.Log($"[ImmigrantScreen] Options already locked, applying {locked.Count} cached options");
					ImmigrantScreenPatch.ApplyOptionsToScreen(__instance);
				}
				return;
			}

			// First-opener-wins: Whoever opens first captures and broadcasts
			// Use a delayed capture because container data isn't ready yet at Initialize time
			// Use Game.Instance because ImmigrantScreen is inactive at this point
			Game.Instance.StartCoroutine(DelayedCaptureAndBroadcast(__instance));
		}

		private static System.Collections.IEnumerator DelayedCaptureAndBroadcast(ImmigrantScreen screen)
		{
			using var _ = Profiler.Scope();

			// Wait for end of frame (let containers populate their data)
			yield return null;

			// Check again if locked (in case another player's packet arrived)
			if (screen == null || screen.Telepad == null) yield break;
			var locked = ImmigrantScreenPatch.GetOptions(screen.Telepad.GetMyWorldId());
			if (locked != null)
			{
				DebugConsole.Log("[ImmigrantScreen] Options locked during delay, applying cached options");
				if (!ImmigrantScreenPatch.ScreenPopulatedByPatch
				    && locked.Count > 0
				    && !ImmigrantScreenPatch.ScreenMatchesOptions(screen, locked))
				{
					ImmigrantScreenPatch.ApplyOptionsToScreen(screen);
				}
				yield break;
			}

			CaptureAndBroadcastOptions(screen);
		}

		private static void CaptureAndBroadcastOptions(ImmigrantScreen __instance)
		{
			using var _ = Profiler.Scope();

            if (__instance.Telepad == null) return;

            string role = MultiplayerSession.IsHost ? "Host" : "Client";
			DebugConsole.Log($"[ImmigrantScreen] {role}: Capturing options from containers...");

			DebugConsole.Log($"[ImmigrantScreen] Found {__instance.containers.Count} containers");

			var options = ImmigrantScreenPatch.BuildOptionsFromScreen(__instance);

			if (options.Count > 0)
			{
				int worldIndex = __instance.Telepad.GetMyWorldId();
				if (!MultiplayerSession.InActiveSession)
				{
					// Offline per-world game: this pod's cards stay until its print, like the only pod's cards in vanilla.
					ImmigrantScreenPatch.LockOptions(worldIndex, options);
					return;
				}

				DebugConsole.Log($"[ImmigrantScreen] {role}: Broadcasting {options.Count} options for w{worldIndex} (first-opener-wins)");

				var blob = PrintingPodSyncer.SerializeOptionsBlob(options);

				var component = PrintingPodSyncer.GetFor(__instance.Telepad);
				if (component != null)
					component.RequestBroadcastOptions(blob, worldIndex);
			}
			else
			{
				DebugConsole.LogWarning($"[ImmigrantScreen] {role}: No options to broadcast!");
			}
		}
	}

	[HarmonyPatch(typeof(ImmigrantScreen), nameof(ImmigrantScreen.OnProceed))]
	public static class ImmigrantScreenProceedPatch
	{
		public static bool Prefix(ImmigrantScreen __instance)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession) return true;

			if (__instance.Telepad == null) return true;

			if (__instance.selectedDeliverables.Count == 0) return false;

			if (MultiplayerSession.IsClient)
			{
				ITelepadDeliverable selected = __instance.selectedDeliverables[0];
				var selectedOption = ImmigrantOptionEntry.FromGameDeliverable(selected);
				var blob = PrintingPodSyncer.SerializeSelectionBlob(selectedOption);
				int worldIndex = __instance.Telepad.GetMyWorldId();

				PrintingPodSyncer.GetFor(__instance.Telepad)?.RequestMakeSelection(blob, worldIndex);

				ImmigrantScreenPatch.ClearOptionsLock(worldIndex);
				__instance.Deactivate();
				return false;
			}

			// Host: let original execute (Telepad.OnAcceptDelivery), Postfix notifies clients
			return true;
		}

		public static void Postfix(ImmigrantScreen __instance, bool __runOriginal)
		{
			using var _ = Profiler.Scope();

			if (!__runOriginal) return;
			if (!MultiplayerSession.InActiveSession) return;
			if (MultiplayerSession.IsHost)
			{
				DebugConsole.Log("[ImmigrantScreen] Host: Selection made via screen, notifying clients to close");

				PrintingPodSyncer.GetFor(__instance.Telepad)?.BroadcastCloseScreen(0);
				ImmigrantScreenPatch.ClearOptionsLock(ImmigrantScreenPatch.ScreenWorld(__instance));
			}
		}
	}

	// Patch for Reject All button
	[HarmonyPatch(typeof(ImmigrantScreen), "OnRejectAll")]
	public static class ImmigrantScreenRejectPatch
	{
		public static bool Prefix(ImmigrantScreen __instance)
		{
			using var _ = Profiler.Scope();

            if (__instance.Telepad == null) return true;

            if (!MultiplayerSession.InActiveSession) return true;

			DebugConsole.Log("[ImmigrantScreen] Reject All clicked");

			if (MultiplayerSession.IsClient)
			{
				DebugConsole.Log("[ImmigrantScreen] Client: Sending Reject All to host");
				int worldIndex = __instance.Telepad.GetMyWorldId();

				PrintingPodSyncer.GetFor(__instance.Telepad)?.RequestRejectAll(worldIndex);

				ImmigrantScreenPatch.ClearOptionsLock(worldIndex);
				if (ImmigrantScreen.instance != null)
					ImmigrantScreen.instance.Deactivate();

				return false;
			}

			// Host: let original execute (shows confirmation dialog).
			// The broadcast happens in ImmigrantScreenRejectionConfirmedPatch so cancelling
			// the confirmation does not end the cycle for everyone.
			return true;
		}
	}

	// Patch for the confirmed Reject All action (not the confirmation dialog opening)
	[HarmonyPatch(typeof(ImmigrantScreen), "OnRejectionConfirmed")]
	public static class ImmigrantScreenRejectionConfirmedPatch
	{
		public static void Postfix(ImmigrantScreen __instance)
		{
			using var _ = Profiler.Scope();

			if (!MultiplayerSession.InActiveSession) return;
			if (!MultiplayerSession.IsHost) return;

			DebugConsole.Log("[ImmigrantScreen] Host: Reject All confirmed, notifying clients");

			PrintingPodSyncer.GetFor(__instance.Telepad)?.BroadcastCloseScreen(-1);
			ImmigrantScreenPatch.ClearOptionsLock(ImmigrantScreenPatch.ScreenWorld(__instance));
		}
	}

	// A local reshuffle (care packages, or mods that re-enable dupe rerolls) happens after
	// the options were locked for the cycle. Push the updated cards to the other players.
	[HarmonyPatch(typeof(CarePackageContainer), "Reshuffle")]
	public static class CarePackageContainerReshufflePatch
	{
		public static void Postfix()
		{
			using var _ = Profiler.Scope();
			ImmigrantScreenPatch.BroadcastReshuffledOptions();
		}
	}

	[HarmonyPatch(typeof(CharacterContainer), nameof(CharacterContainer.Reshuffle))]
	public static class CharacterContainerReshufflePatch
	{
		private static int _lastReshuffleFrame = -1;
		private static int _lastReshuffleContainerId = 0;

		public static bool Prefix(CharacterContainer __instance)
		{
			if (__instance == null)
				return true;
			// DGSM2 attaches a reroll listener in ImmigrantScreen.Initialize before CharacterContainer.OnSpawn()
			// appends vanilla's starter-pool listener, causing a single click to invoke Reshuffle twice 2ms apart.
			// Block the duplicate same-frame invocation on the same card so DGSM2's locked roll isn't clobbered
			// and CmdRefreshOptions is only sent once.
			int frame = UnityEngine.Time.frameCount;
			int id = __instance.GetInstanceID();
			if (frame == _lastReshuffleFrame && id == _lastReshuffleContainerId)
				return false;
			_lastReshuffleFrame = frame;
			_lastReshuffleContainerId = id;
			return true;
		}

		public static void Postfix(bool __runOriginal)
		{
			if (!__runOriginal)
				return;
			using var _ = Profiler.Scope();
			ImmigrantScreenPatch.BroadcastReshuffledOptions();
		}
	}

	// Vanilla CharacterContainer.GenerateCharacter resets selectButton.onClick to SelectDeliverable()
	// without checking whether the controller is already at selectableCount (triggered when DGSM or a
	// reshuffle rerolls another card while one card is already selected), causing AddDeliverable to
	// call Debug.LogError("Tried to add minions beyond the allowed limit") and pop the crash screen.
	[HarmonyPatch(typeof(CharacterSelectionController), nameof(CharacterSelectionController.AddDeliverable))]
	public static class CharacterSelectionControllerAddDeliverablePatch
	{
		public static bool Prefix(CharacterSelectionController __instance, ITelepadDeliverable deliverable)
		{
			if (__instance == null || __instance.selectedDeliverables == null || deliverable == null)
				return true;
			if (__instance.selectedDeliverables.Contains(deliverable))
				return true;
			if (__instance.selectableCount <= 0)
				return false;

			while (__instance.selectedDeliverables.Count >= __instance.selectableCount)
			{
				if (!__instance.AllowsReplacing)
					return false;

				int before = __instance.selectedDeliverables.Count;
				__instance.RemoveLast();
				if (__instance.selectedDeliverables.Count >= before && __instance.selectedDeliverables.Count > 0)
				{
					// Stale deliverable whose container was rebuilt/reshuffled; drop it directly.
					var stale = __instance.selectedDeliverables[__instance.selectedDeliverables.Count - 1];
					__instance.RemoveDeliverable(stale);
				}
				if (__instance.selectedDeliverables.Count >= before)
					return false;
			}

			return true;
		}
	}
}

