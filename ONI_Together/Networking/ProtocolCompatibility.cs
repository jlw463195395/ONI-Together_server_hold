using ONI_Together.Networking.Packets.Architecture;
using Shared.Profiling;

namespace ONI_Together.Networking
{
	internal static class ProtocolCompatibility
	{
		// Version 2 introduces deterministic OxySync field/RPC hashes, dedicated
		// TargetRpc dispatch, and bounded/null-aware RPC and Variant framing.
		// Version 1 peers must not connect because their wire identifiers differ.
		// Version 3 was used by two branches with different wire formats:
		// - liweijin M3 added the entity reconciliation packets (EntityDigestPacket,
		//   EntityResyncRequestPacket, EntityChunkStatePacket) and host re-announcements of known items;
		// - m4/foundations appended the persistent player key and display name to
		//   GameStateRequestPacket and changed chunk interest-group ids to bit-packed (world, chunk)
		//   ids (Shared/OxySync/InterestGroupIds.cs).
		// Version 4 was used twice as well: liweijin for the merge of both (M3 + foundations), and
		// m4/claim-flow (foundations only) for the home-claim packets (SharedUniverseInfoPacket,
		// HomeClaimRequestPacket, HomeClaimResultPacket; Shared/SharedUniverse/UniverseInfo.cs and
		// HomeClaimRules.cs hold their payloads).
		// Version 5 is liweijin with the claim flow merged in, so a peer built from either version-4
		// branch is rejected. Version 2 and 3 peers are rejected by the version check as before.
		// Version 6 is liweijin with m4/claim-ui merged in. The wire format is that of version 5, but the
		// behaviour differs: a listen-server host claims the start world itself and homeless clients
		// get the home picker, so neither a version-5 peer nor an m4/claim-ui (version 4) peer may join.
		// Version 7 is liweijin with m4/immigration merged in: every claimed home has its own printing
		// timer. PrintingPodSyncer gains two reliable SyncVars (_printablesAvailable, _printIndex) and
		// _timeBeforeSpawn now carries the pod's own world; a version-6 peer would tick the global
		// timer itself and overwrite it with every pod's time, so it must not join.
		// Version 8 is liweijin with m3/commands merged in: clients send their tool actions and side-screen
		// changes as sequenced commands the host acknowledges. Four new packets (PlayerCommandPacket,
		// PlayerCommandResultPacket, PlayerCommandAppliedPacket, PlayerCommandModePacket; payloads in
		// Shared/Commands/) change the packet registry, and BuildPacket / UtilityBuildPacket now place on
		// any world, not only the host's active one. m5/high-tick had planned 8 and takes 9 when it merges,
		// m4/rockets 10, m3/storage 11.
		// Version 9 is liweijin with m5/high-tick merged in: a new ClientViewPacket (client -> host, the
		// world the player looks at) changes the packet registry; WorldUpdatePacket is sent per player
		// (and may carry temperature-only changes), and players looking at another world receive the
		// host's duplicants as low-rate SyncVarBatchPacket snapshots instead of 30 Hz deltas.
		// Version 10 is fix/playtest-1 (play test 2026-11-30): DiagnosticPacket carries the world id and the
		// diagnostic's own id (world int32 first, then id, opinion, message), so a version-9 peer would read
		// it misaligned. m4/rockets and m3/storage, which had planned 10 and 11, move to 11 and 12.
		// Version 11 is integration/20261130: fix/playtest-1 + m5/resync + m3/storage + m4/rockets-2 (slices 1 and 2)
		// + m6/host-flow in one bump (the per-branch plans of 11 and 12 above are void):
		// - m5/resync: CellDigestRequestPacket (host -> client), CellDigestReplyPacket (client -> host) and
		//   CellChunkResyncPacket (host -> client; chunk repairs written through WorldUpdatePacket.OnDispatched);
		// - m3/storage: StorageDigestPacket, StorageResyncRequestPacket, StorageChunkStatePacket; StorageSyncer's blob
		//   (and StorageStateSyncer's "stor" value) now carries every item's NetId; StorageItemPacket stores the item on
		//   a client instead of destroying it; SpawnPrefabPacket of an item a client still holds in a storage means
		//   "dropped";
		// - m4/rockets (slice 1): RocketModuleOpPacket, RocketCraftStatePacket, RocketInteriorWorldPacket; rockets carry a
		//   NetworkIdentity; clients no longer create interiors or assemble rockets themselves;
		// - m4/rockets-2: RocketFlightStatePacket, RocketFlightOpPacket, ClusterFogPacket, SpaceStatePacket,
		//   RocketInteriorCellsRequestPacket; FuelTank and OxidizerTank gain a StorageSyncer (an OxySync behaviour, so
		//   both sides must have it); clients no longer launch, fly, land, reveal fog or recharge POIs themselves;
		// - m6/host-flow: no packet change, but universes can use the 2-5 home layouts (OniTogetherSharedUniverseH2..H5)
		//   that an older client cannot load;
		// - integration: SyncFeatureFlagsPacket (host -> client: the runtime feature switches, FeatureFlags); a rocket
		//   interior's cell resend goes through chunk resync when it is on.
		// Version 12 is m6/per-player (per-player research and schedules): PlayerResearchStatePacket,
		// PlayerResearchRequestPacket, ScheduleOwnershipPacket, and ScheduleAddPacket appends OwnerKey.
		// Version 13 is m6/pod-mail (printing-pod mail): PodMailStatePacket, PodMailArrivalPacket, and pod outbox/transit storages.
		// Version 14 is hotfix/friends-1 with duplicant death sync (new DuplicantDeathPacket).
		// Version 15 is integration/20261130b (11) with hotfix/friends-1 (14: duplicant death sync) merged in.
		// Version 16 is integration (15) + CritterRemovedPacket + m6/per-player (12) + m6/pod-mail (13).
		// Version 17 adds HostReloadingPacket for multiplayer Quick SL checkpoint rollback, plus default manual-resume and disconnect auto-pause.
		// Version 18 appends source world & entity NetId to NotificationPacket and TargetNetId to DiagnosticPacket,
		// adds full-world duplicant StatusItemsSyncer with per-world alert notifications, door cleanup/sealing/open-state sync, and gas-element resync.
		// Version 19 replaces runtime-dependent string.GetHashCode() wire/config/OxySync/NetId hashes with cross-runtime deterministic FNV-1a (Shared.Helpers.DeterministicHash.Hash32)
		// for full Mono <-> .NET CoreCLR (oni-moono) wire interoperability, plus zero-allocation packet/OxySync/reconciler hot-path optimizations and Blueprints integration.
		// Version 20 fixes thin-liquid/overpressure-vent cell sync (disables legacy SimMessagesPatch under CellDeltaSyncer, adds AllowElementChange to WorldUpdatePacket,
		// lowers FallingWater droplet threshold to 5g, adds ExhaustClientPatch, adds per-chunk LiquidCells/LiquidHash with 5g/50g thresholds to CellResyncDigest),
		// adds per-player colony defaults & policies (PlayerDefaultsStatePacket/RequestPacket: personal priorities, default forbidden consumables, Enable Proximity,
		// Auto-Disinfect toggle/threshold, LogicAlarm pause/zoom scoping, Bionic per-owner schedules, management table owner filtering on Priorities/Consumables/Vitals/Skills),
		// adds monotonic Version to PlayerResearchSnapshot (format v2), and fixes tool relay/slider leak/conduit/reactor/vitals/OxySync cleanup bugs.
		// Version 21 adds CritterOrderPacket for NetId-based attack (FactionAlignment.SetPlayerTargeted) and capture (Capturable.MarkForCapture)
		// syncing across side-panel buttons, drag tools, and cancellations, and fixes OxySyncManager NetId==0 BehaviourId drift & NetId re-indexing
		// alongside NetworkIdentity component ordering for critters, food, and structures.
		// Version 22 extends StorageItemPacket with StorageIndex + element/temperature/disease metadata for zero-loss multi-storage & in-storage
		// creation sync, removes localized GetProperName() and IEEE-754 float Mass/Temperature bits from NetIdHelper deterministic entity IDs,
		// appends IsDefaultForBionics to ScheduleAddPacket, preserves CongenitalTrait + reroll generation guards on PrintingPod options,
		// and ships comprehensive CoreCLR .NET 10, side-screen/UserMenu/DLC1-5, viewport/sim, rocket/Quick-SL, hot-path CPU/GC, and memory-leak fixes.
		// Version 23 fixes the multithreaded PlayerDefaultsState.TryResolve() Dictionary crash in Chore.Precondition.Context.SetPriority,
		// gives PlantLifecycleSyncer a deterministic non-zero NetId on Game.Instance so plant/branch RPCs are no longer dropped,
		// fixes NetIdHelper.GetDeterministicWorkableId PrefabID XOR cancellation & workTime race + PlantablePlot final-cell deposit timing,
		// adds deterministic NetId & Layer 44 fallback for MovePickupablePlacer yellow-alert hauling, fixes BuildingComplete.WasReplaced() tile deletion,
		// hardens per-player priority/consumables isolation & ClientReady ordering, and eliminates duplicate drag/reshuffle/SideScreen packet bursts.
		// Version 24 fixes rotated bridge placement & silent refusal swallowing (wires preview Building.rotatable orientation before
		// IsValidWireBridgeLocation/IsValidHighWattBridgeLocation and probes rotated bridge endpoint layers in SitePlacer.State),
		// prevents StandaloneInputModule Submit/Space/IME commits from deactivating focused TMP_InputFields or trapping KInputManager,
		// guards ClearablePatches/ClearableActionPacket/DeconstructCompletePacket/StorageItemPacket/GroundItemPickedUpPacket/StorageReconciler
		// so clients never cancel host sweep orders, adds ActiveWorldOf to DragToolPacket, fixes FoodStorage.SpicedFoodOnly NRE when
		// FilteredStorage is null, and adds MoveToLocation stale-NetId cell/prefab fallback + phantom cleanup.
		// Version 25 adds authoritative ReceptacleOccupantPacket synchronization for EggIncubator (egg deposit,
		// StoreBaby hatching, OrderRemoveOccupant/ClearOccupant, EggSong lullaby buff, incubation progress,
		// initial join snapshot) and other non-plant SingleEntityReceptacles (ItemPedestal/OrnamentReceptacle),
		// fixes IncubatorSideScreen/ReceptacleSideScreen egg-picker flickering (UpdateAvailableAmounts vs
		// RefreshToggleStates, RecycleToggle delegate leak, and in-place refresh without Select(null) teardown)
		// and client "Awaiting Delivery + Cancel" UI/status items, fixes RequestOperationalStatePacket single-entity
		// no-op and forwards operational changes to client EggIncubators, deduplicates inherited interface Harmony
		// detours (Activatable.OnSidescreenButtonPressed), eagerly registers NetworkIdentity on all building
		// Storage holders & DigPlacers, suppresses unannounced/dupe-carried Pickupable SyncVar & Edible WorkProgress
		// spam, adds reload-window guard and exact-NetId utility layer fallback to BuildingConfigPacket, defers
		// utility replacement builds to destroy events to prevent UtilityNetworkManager stomping, bounds
		// DeferredDrops relocations to the drop's own valid world, and prevents client gas/Hydrogen loss
		// (attaches StorageSyncer to GasReservoir/LiquidReservoir, stops client Reservoir ConduitDispenser/
		// ConduitConsumer local drain, disables client ElementConsumer sim suction symmetric with
		// ExhaustClientPatch, and caps CellResync gas presence thresholds at 0.5/2.5 kg so small Hydrogen
		// pockets inside Oxygen-heavy chunks always trigger resync).
		// Version 26 (Wave A + Wave B full /boost U60 audit):
		// - Excludes abstract IPacket types (DragToolPacket) from PacketRegistrationHelper.
		// - Hardens save transfer & transport lifecycle (SaveFileRequestPacket disconnect abort, SaveFileTransferManager timeout & cleanup,
		//   SecureTransferPacket IsHost/IsInGame guard, SaveChunkAssembler chunk size/reset/stall recovery, SteamworksClient host guard,
		//   NetworkConfig/SteamLobby/GameClient/GameServer/LiteNetLibServer/ExternalTransportServer teardown & error recovery,
		//   NetworkIdentityRegistry RegisterOverride/RegisterExisting & OxySync destroyed-wrapper guards, HostBroadcastPacket/PacketHandler guards,
		//   GameServerHardSync/SyncProgressPacket/CommandClient/PlayerControlledToggle/QuickCheckpoint/OxySyncChat/LogicState/PlantBranchSync resets).
		// - Fixes world sim/fluid/power/automation/HEP client desyncs (StateMachineGoToFreeze_Patch BaseState overload, BottleEmptier/Reactor/
		//   ElementConverter/ElementDropper/Polymerizer/ConduitDispenser/ConduitConsumer/AirConditioner/ConduitTemperatureManager/Sublimates/
		//   SteamTurbine/ElementEmitter/BuildingElementEmitter/GeothermalVent/ColdBreather/IceKettle/SolidTransferArm/AutoMiner/SolidConduit/
		//   Generator.ApplyDeltaJoules/PowerTransformer/overload/HEP client guards, HighEnergyParticleStorageSyncer, NuclearReactorSyncer fixes,
		//   CleanupOrphanedLogicVisElements LogicGate preservation, LogicStateSyncer signal propagation + LogicBroadcastReceiver,
		//   WorldUpdatePacket constructed solid tile temperature updates, OperationalStatePacket separate IsPowered flag).
		// - Fixes entity/critter/plant/receptacle/storage sync (ReceptacleOccupantPacket Grid.InvalidCell join snapshot + Ornament/MovingOrnament/
		//   ArtifactModule/SpecialCargoBayCluster fixes, IncubationMonitor DeleteSelf/DropSelfFromStorage, DeathMonitor client critters,
		//   MoltDropperMonitor/ElementDropperMonitor/DeathLoot, BeeHive/SweepBot/FetchDrone/RemoteWorker registration & AI guards,
		//   SpaceTreeBranch/VineBranch/SeaTreeBranch/UnderwaterVent sync, TrapTrigger/CritterTrapPlant/Flytrap + critter unstore broadcast,
		//   ComplexFabricator CompleteWorkingOrder queue sync).
		// - Fixes tools/SideScreens/UserMenus/rockets/isolation (BuildCompletePacket material+facade replacement, BuildPacket FacadeID + InstantBuild,
		//   DeconstructCompletePacket bridge 4-neighbor fallback, Assignable 2-arg Assign + SlotInstanceId, Toggleable targetIdx,
		//   MoveToLocation authorization leak, DiggablePacket/DigCommandHandler digTypeFlags, SandboxSpawnerTool ObjectLayer,
		//   12 unsynced SideScreens/UserMenus, ResearchCompletePacket GetOrAdd, GlobalChoreProvider Enable Proximity, Bionic 72-block schedules,
		//   DisinfectThresholdDiagram CanEditOwner guard, RailGun/Module ClusterDestinationSelector + RailGunPayload + SelfDestruct/ModuleFlightUtility/
		//   RocketRestriction/ClusterLocationFilter/AutoRocketUtility, IME Escape guard, SelectToolPatch Texture2D cache).
		// Version 27 (Full /swarm audit: P26 regression fixes + upstream 0.8.2 ports + full U60/4-mod/Moono hardening + Wave C):
		// - Fixes all P26 regressions (lazy concrete GoTo(BaseState) freeze avoiding abstract RVA=0 crash, Steamworks LoadingWorld
		//   disconnect order, Quick-SL SaveChunkAssembler.IsExpectingTransfer & TransferId, CargoLanderCell bool/null fix,
		//   ScheduleAddPacket direct 24/72-block construction, RocketInteriorSync Grid.FreeGridSpace, VineBranch/SeaTreeBranch
		//   parent linking, RemoteWorker NetId/HomeDepot, critter death sync, HEP cleanup & spawner visuals, read-only meters).
		// - Ports actionable upstream 0.8.2 fixes (474b6c75 NetworkingOverlayMode crashes + volatile worker safety, 97c046cd stale
		//   dupe position sync with <250ms out-of-order snap fix, a9f268b2 throttled absent-effect removal + critter Effects.Remove).
		// - Hardens Moono .NET 10 / Harmony / Wire (U60 Navigator IReadOnlyList<CellOffset> + targetOffsetsBuffer, ImGui managed
		//   KAssertHandler prefix, PortableTypeName replacing AssemblyQualifiedName, bounded deserialization & null-string guards,
		//   HardSync/SaveHelper deadlock fixes, 15+ level-load static resets).
		// - Full U60 client sim lockdown + DLC5 Backwall sync + P2 upgrades (duplicant respiration/CO2/bubbles, building/critter/food
		//   sim & drop guards, DigCompletePacket.Backwall + BackwallSyncPacket, CellDeltaSyncer germs, InteriorCellResync bounds,
		//   CellResyncHost thin-liquid cap, per-client ConduitFlowSyncer shadows, Storage.TryTransferPartialChunkByMerge, zero-GC LogicStateSyncer).
		// - Shared Universe, Commands & 4-Mod interop (DGSM2 HomeCrewScreen NRE + direct edit sync, ConsumablesTableScreen __runOriginal +
		//   StoredMinon, CryoTank/AutoRocket defaults, LogicAlarm/AlertStateManager isolation, PlayerResearch/WorldImmigration scoping,
		//   UtilityBuildCommandHandler connection bitmask fixing Blueprints utilities, instant replacement cleanup, DeconstructableCancelPatch,
		//   TimerSensorPatches, BetterInfoCards priority).
		// - Wave C full systems (DLC3 Bionics & Electrobanks, DLC4 HijackedHeadquarters/Printerceptor + Demolior/MeteorShower/MissileLauncher,
		//   MutantPlant & PlantSubSpeciesCatalog, critter scales/shearing, Sicknesses, MinionResume, ClusterTelescope, LoreBearer,
		//   PixelPack/Monument/PajamaDispenser/CopyCosmeticsTool, Story Traits, and all 11 remaining UserMenus).
		// Version 28 adds Per-Planet Independent Pause/Stasis, Offline Auto-Freeze, Independent Planet Timelines,
		// Secondary Asteroid Ownership, PodMail/Rocket/Meteor Pause Holding, Unfreeze/Rollback Timestamp Compensation,
		// and Self-Service Single-Planet Independent Rollback (.sav SIMSAVE+KSAV+GameSaveData splicing):
		// - Adds WorldTimelineStatePacket, WorldPauseRequestPacket, WorldTimelineNoticePacket, CheckpointListRequestPacket,
		//   CheckpointListResponsePacket, SingleWorldRollbackRequestPacket, SingleWorldRollbackResultPacket.
		// - Adds MoveToLocationToolSyncer Movable.ClearStorageProxy null-proxy safety guard.
		// Version 29 (Track B Part 1 — Dedicated Server & 64-Tick Authoritative Netcode Foundation):
		// - Adds MoonoDedicatedBridge reflection bridge for OniMoono.Engine.DedicatedServerRuntime.
		// - Migrates hot-path timers/throttles/timeouts from float32 Time.unscaledTime/realtimeSinceStartup to
		//   64-bit double Shared.Time.MonotonicClock for drift-free 7x24 operation.
		// - Purifies Ghost Host (CLIENT_ID = 1) via MultiplayerSession.IsDedicatedServer / RemotePlayerCount /
		//   HasRemotePlayers, PlayerIdentityService guard, and ReadyManager dedicated display cleanup.
		// - Adds 64-Tick authoritative netcode (ServerTickRate.TPS_64, 250 Hz LiteNetLib polling, 1024-slot OxySync
		//   time wheel, tiered entity/transform frequencies, frozen-world sync skip, 25ms/next-frame CommandClient,
		//   64 Hz BulkPacketMonitor, RTT/Jitter-adaptive client interpolation buffer, AIMD AdaptiveBandwidthGovernor,
		//   multi-endpoint LAN/Tailscale/Public-IP racing, and NAT-safe TCP+UDP save transfer with 3s connect fallback).
		// Version 30 (Deep State-Sync Audit — Waves 2-4):
		// - Operational refactor: OperationalStatePacket becomes sole client authority writing GameTags.Operational
		//   and triggering FunctionalChanged / OperationalChanged / ActiveChanged / OperationalChangedGlobal; adds
		//   HasReceivedState gating and eliminates 5Hz client UpdateOperational event storms.
		// - StandardWorker.CompleteWork stop-work broadcast + PR #299 laser aim/pickup multitool snapshots +
		//   PR #135 PickupItemPacket split-stack unit synchronization.
		// - Unified WorkableCompleteSyncPacket covering 25+ persistent completion Workables (Disinfectable,
		//   AutoDisinfectable, DropAllWorkable, Dumpable, Artable, Valve, Activatable, Unsealable, Capturable,
		//   Repairable, Tinkerable, POITechItemUnlock, FossilBits/DigSites, SetLocker, GravitasLocker, CryoTank,
		//   WarpReceiver, BuildingInternalConstructor, ClamHarvestable, SandboxWorkable, ArtifactAnalysisStation,
		//   DesalinatorWorkableEmpty, Carvable, ArmTrapWorkable, StorageTileSwitchItem, MissionControl).
		// - PlantSyncer WiltCondition 15-bit bitmask sync + client wilt-cause lockdown across all 14 IWiltCause
		//   implementers & non-Growing plants; extended AnimSyncEligibility (Geyser, plants, animated buildings).
		// - Reconstructable ("Change Material") full sync, StateMachineSyncer periodic drift self-heal (protecting
		//   NuclearReactorSyncer meltdown.pre -> meltdown.loop), TemperatureSwitchSideScreen, EmptySolidConduitWorkable,
		//   LightColorMenu, and Hard Sync / Late Join first-frame convergence snapshots.
		// - Wave 3: Logic sensor anti-fight (keep Sim200ms UI readings, guard auto Switch.SetState/Toggle + Timer/Counter/
		//   Buffer/Filter/CometDetector + LogicWattageSensor readout + Reliable broadcasts), SuitTankSyncer (O2/Jet/Lead/
		//   Durability + LeadSuitLocker meter), BuildingMeterVisualSync (MercuryLight/SapTree/UnderwaterVentDrill/DataMiner +
		//   client storage-backed meter refreshes), AttributeLevels XP/level sync, critter MilkProductionMonitor, Overheatable
		//   client damage trigger guard, and GridVisibility.Reveal incremental fog sync.
		// - Wave 4 (ONI_Together/Rockets completeness): EscapePodBatchPacket + DupeLanderSyncer (EscapePod/Pioneer/PodLander),
		//   PayloadSyncer (RailGunPayload/DebrisPayload), LanderDeploySyncer (Pioneer/Scout JettisonableCargoModule),
		//   base-game SpacecraftSyncer/RocketSeatSyncer/StarmapSyncer, and global-interest rocket module/launchpad storages
		//   (HEPFuelTank, ResourceHarvestModule, RoboPilotModule, BaseModularLaunchpadPortConfig).
		// 31 (2026-12-14): suits are host-authoritative (SuitTankSyncPacket appends TimeEquipped/PrefabHash/location/
		//   facade, SuitLockerEquipPacket appends SuitNetId/SuitPrefabHash/Stored; worn equipment left out of the chunk
		//   reconcile digests), and the desync fixes change behaviour peers must agree on (pending removals only cancelled
		//   by DeferredDrops, same-kind build links, host keeps its NetId in the BuildingConfigPacket cell fallback,
		//   shared-NetId buildings re-keyed at load). Old and new builds must not mix.
		// 32 (2026-12-14): synchronized sync snapshot diagnostics (SyncSnapshotControlPacket / SyncSnapshotReplyPacket /
		//   SyncSnapshotChunkPacket) — new packet types change the packet fingerprint.
		// 33 (2026-12-14): peers must agree on which building keeps a shared NetId when the registry is rebuilt from the
		//   scene (NetIdCollisionRule), the host flags storages whose mass band changed for the next digest batch, the
		//   client clock can be rewound to the host's, and the client no longer re-applies an unchanged game speed
		//   (which stole the keyboard from text fields). Old and new builds must not mix.
		// 34 (2026-12-14): sync speed and bandwidth (perf/net + perf/motion): PlayAnimPacket.Mode bit 8 = clear the
		//   queue first (zero-anim packets allowed) and Speed carries PlaySpeedMultiplier; StatusItemsSyncer blob v2
		//   (ids + data descriptors, magic 0xB2) plus the new StatusTextRequestPacket; WorldUpdatePacket flag byte with a
		//   compact layout (bit 7); SyncVars merged per tick into BulkSenderPacket; stop samples and sample-time
		//   position stamps; client clock slews instead of rewinding. Old and new builds must not mix.
		// 35 (2026-12-15): per-planet day clocks (WorldClockService): schedules, NewDay / Nighttime / NewBlock, day-night
		//   traits, critters, the cycle sensor, sunlight and the clock UI follow each planet's own active seconds, and
		//   clients advance those clocks locally between snapshots. Host and clients must agree on every planet's time
		//   of day, so old and new builds must not mix. Wire format unchanged.
		// 36 (2026-12-16): full SolidConduitFlow (solid conveyor rail) synchronization & ghost-drop elimination:
		//   adds SolidConduitContentsPacket + SolidConduitSyncer (real-time rail contents, 60 FPS smooth lerp, F11 overlay
		//   baskets, client identity-less visual pool), suppresses ghost ground drops & EntityReconciler loops for rail
		//   items, guards client SolidConduitFlow.Sim200ms / DumpPipeContents / ElementFilter.OnConduitTick / SolidConduitInbox
		//   / SolidConduitOutbox, announces real host rail deconstruct/empty drops, adds LimitValveAmount visual sync and
		//   SolidConduitOutbox meter refresh. New packet changes the packet registry fingerprint.
		// 37 (2026-12-16): MMO-like zero-disruption Hot-Join + Live In-Place Single-Home-Planet Rollback:
		//   - ClientReadyStatusPacket appends initial ActiveWorldId + camera viewport rect for immediate catch-up;
		//   - Eliminates host waiting overlays, double pause/unpause focus steals, speed-down to 1x, and cursor wipes
		//     on online teammates during join, adds Channel 2 BulkTransfer lane, zero-byte fallback tombstones, and
		//     10x-30x JoinReplayBuffer trimming;
		//   - Adds SingleWorldSwapChunkPacket + SingleWorldSwapAckPacket + LiveWorldSwapService so Home Planet
		//     independent rollback swaps ONLY the target planet live in-place on Host and all Clients without
		//     reloading the server or interrupting players on other planets (with automatic full-reload fallback).
		// 38 (2026-12-18): 3-layer vacuum/thin-gas desync fix + LiveWorldSwap ack-wait broadcast filter:
		//   - Layer 1: downgrades client-side SimMessages.ModifyCell ReplaceAndDisplace -> Replace so building tiles
		//     (SimCellOccupier.OnSpawn) and closing airlocks (Door.SetSimState) never shove stale gas into vacuum rooms;
		//   - Layer 2: adds bounded, deduplicated VacuumEchoQueue in CellDeltaSyncer to re-confirm Vacuum cells and
		//     adjacent already-Vacuum neighbors, breaking the client SimDLL backflow deadlock when pumping rooms down;
		//   - Layer 3: appends position-sensitive VacuumCells (ushort) + VacuumHash (uint) and CellResyncReason.Vacuum
		//     to CellResyncDigest (74 B/digest, wire format change) with host motion suppression, plus per-world
		//     LiveWorldSwap ack-wait broadcast suppression for un-ACKed clients (eliminating post-swap NetId lookup spam).
		// 39 (2026-12-18, Slice 2 of the sync deep update, feat/sim-edge-p2): ordered cell stream. WorldUpdatePacket flag
		//   bit 1 = ordered header (varuint host native frame number, ushort per-client Seq, byte WorldId, byte WorldEpoch;
		//   one world per packet); CellChunkResyncPacket and DigCompletePacket append the host frame (the repair also the
		//   epoch). The client drops cell data older than what the cell holds and packets from before its last live swap
		//   of the world (CellOrderFilter), replacing the 2 s ReliableElemGuard. Old and new builds must not mix.
		//   ---- Slice 3c: logic tick bundle ---- (still 39, unreleased) adds LogicTickBundlePacket (ch3, one per frame and
		//   client: every host logic tick's sender changes) and the DoorLogicState door event; the packet fingerprint changes.
		//   ---- Slice 4b: thermal streams ---- (still 39, unreleased) adds ThermalSyncPacket (unreliable, 1 Hz per stream and client: building / item temperatures + rot states, DLC1 radiation); the packet fingerprint changes.
		// ---- Slice 3b: conduit freeze (still 39, unreleased) ----
		//   ConduitContentsPacket gains a header before the compact body (ConduitTickHeader: flags tick edge / liquid / host
		//   freeze, then tick sequence + elapsedTime remainder on a tick edge; 1 or 3 B). Clients freeze gas/liquid pipes and
		//   re-phase on the host's ticks; header-only packets are tick-edge pulses.
		public const int CurrentProtocolVersion = 39;

		private static int? _packetFingerprint;
		private static string _modVersion;

		public static int PacketFingerprint
		{
			get
			{
				using var _ = Profiler.Scope();

				return _packetFingerprint ??= PacketRegistry.GetRegisteredPacketFingerprint();
			}
		}

		public static string ModVersion
		{
			get
			{
				using var _ = Profiler.Scope();

				return _modVersion ??= ONI_Together.ModUpdater.Updater.GetVersion();
			}
		}

		public static bool Matches(int protocolVersion, int packetFingerprint)
		{
			using var _ = Profiler.Scope();

			return protocolVersion == CurrentProtocolVersion
				&& packetFingerprint == PacketFingerprint;
		}

		public static string BuildMismatchReason(int remoteProtocolVersion, int remotePacketFingerprint, string remoteModVersion, bool hasMetadata)
		{
			using var _ = Profiler.Scope();

            if (!hasMetadata)
            {
                return STRINGS.UI.PROTOCOL.NO_METADATA;
            }

            if (remoteProtocolVersion != CurrentProtocolVersion)
            {
                return string.Format(STRINGS.UI.PROTOCOL.PROTOCOL_MISMATCH, CurrentProtocolVersion, remoteProtocolVersion);
            }

            if (remotePacketFingerprint != PacketFingerprint)
            {
                return string.Format(STRINGS.UI.PROTOCOL.PACKET_REGISTRY_MISMATCH, PacketFingerprint, remotePacketFingerprint);
            }

            if (!string.IsNullOrEmpty(remoteModVersion) && remoteModVersion != ModVersion)
            {
                return string.Format(STRINGS.UI.PROTOCOL.MOD_VERSION_MISMATCH, ModVersion, remoteModVersion);
            }

            return STRINGS.UI.PROTOCOL.INCOMPATIBLE;
        }
	}
}
