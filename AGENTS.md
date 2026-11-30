# ONI Together — Liweijin Maintained Branch

> **Colab 多项目根目录规则继承**：本仓库作为 `colab/` 总工作区的一级子项目，在使用 Google Colab CLI / 云端实例执行测试、分析或构建时，**强制继承上级根目录 `../AGENTS.md` 的全部算力预算、用完即停（`colab stop`）、密钥与安全底线规范**。

## Project identity

- Upstream: `https://github.com/Lyraedan/Oxygen_Not_Included_Together`
- Fork: `https://github.com/jlw463195395/ONI-Together_server_hold` (renamed from `Oxygen_Not_Included_Together` on 2026-11-30; the local checkout keeps the old directory name)
- Upstream mirror branch: `main`
- Maintained branch: `liweijin`
- Local source-reading workspace: `/home/jlw/projects/Oxygen_Not_Included_Together` (Windows Colab hub: `F:\jlw\some_code_for_use\colab\Oxygen_Not_Included_Together`)
- Remote build/test workspace: `root@192.168.0.110:/opt/mengyao-build/Oxygen_Not_Included_Together` (8ka); pure-managed `.NET 8` unit tests (`tests/ONI_Together.Core.Tests`) may also run on ephemeral Google Colab CPU sessions via `colab-cli`.
- SSH key from the control host: `/home/jlw/.ssh/jlw-8card-coolify`
- From the Windows Colab hub, `ssh 8ka` logs in as `jlw`. Since 2026-11-30 the maintained 8ka build workspace is the jlw-owned `~/oni-build/Oxygen_Not_Included_Together` (its untracked `Directory.Build.props.user` points `GameLibsFolder` at `~/oni-build/game/u60-764961/OxygenNotIncluded_Data/Managed` and `ModFolder` at `~/oni-build/mod-output`); commits reach it as `git bundle` files over `scp`, because GitHub access from 8ka is slow. The root-owned `/opt` workspace is stale (pre-rebase `e7f7691`) and unused.
- Build on 8ka with `DOTNET_ROLL_FORWARD=Major` (only the .NET 8 runtime is installed; the pinned publicizer/refasmer tools target older runtimes).

## Non-negotiable workflow rules

1. Treat ONI Together as the sole upstream.
2. Synchronization is one-way: pull/fetch upstream changes and merge them into `liweijin` after review. Do not routinely send fixes upstream; only do so when the user explicitly approves or feedback is exceptionally necessary. The `upstream` remote has push URL `DISABLED` on maintained workspaces to prevent accidental pushes.
3. Keep `main` as a clean fast-forward mirror of `upstream/main`. Never place project-specific commits on `main`.
4. Put all maintained fixes, compatibility work, documentation, and releases on `liweijin` or short-lived branches based on it.
5. Never run builds, tests, package restore, publicizer, game launch, or runtime smoke checks on the control host. Builds and core tests run on 8ka; game runtime tests (two instances, host + client) run on the LAN Windows test machine `192.168.0.188` (same ONI build, all DLC) through `tools/runtime-harness/`. The owner's main PC is used only with explicit permission, and its `mods.json` must be restored afterwards.
6. The control host may only perform lightweight source reading, Git metadata inspection, diff review, documentation edits, and other non-build static analysis.
7. Do not commit or redistribute Klei game DLLs, decompiled ONI source, game assets, Steam credentials, or private keys.
8. `Directory.Build.props.user`, `PublicisedAssembly/`, build outputs, and local game libraries remain untracked.
9. Every client and host in a multiplayer test must use the exact same game build, DLC configuration, mod DLL, packet registry, and protocol version.
10. Do not call a change verified until fresh build/test/runtime evidence exists from 8ka after the final edit.

## Product priority

This is a trusted friends/family co-op Mod for a single-player colony simulation. Optimize for gameplay, true concurrent control, low latency, visual continuity, simulation agreement, and recovery from drift.

- Do not spend maintenance time on account authentication, authorization systems, anti-cheat, adversarial clients, player-owned inventories, or per-player asset isolation unless the user explicitly changes scope.
- Player/connection IDs are routing and session-lifecycle tools, not a security boundary.
- 2026-11-30 owner scope change: build a **server mode** (always-on authoritative host, drop-in/drop-out players) and a **shared universe** in which each player claims a home asteroid inside one Spaced Out cluster. Resources stay per asteroid by default (ONI's per-world inventories), with optional sharing. Everyone may still view and control every asteroid. Asteroid ownership is gameplay state, not a security boundary; authentication, anti-cheat and enforced permissions remain out of scope. Plan: `docs/plans/2026-11-30-server-mode-shared-universe.md`.
- Prioritize player-visible synchronization: cursors and tools, duplicant movement/animation/chores, buildings, world cells, conduits, automation, resources, plants/critters, pause/speed, save loading, reconnect, and hard sync.
- Treat frame pacing, network bandwidth, GC pressure, packet loss behavior, interpolation, viewport catch-up, and host/client divergence as first-class correctness concerns.
- Every networking review must actively search for synchronization bugs, stale state, unsynchronized gameplay paths, latency spikes, redundant scans/packets, and avoidable hard syncs.

## One-way upstream synchronization

Preferred flow:

```bash
git fetch upstream
git switch main
git merge --ff-only upstream/main
git push origin main

git switch liweijin
git switch -c merge/upstream-YYYYMMDD
git merge main
```

Resolve and review the merge on the temporary branch. Build and test only on 8ka. Merge the temporary branch into `liweijin` only after remote verification.

Since the 2026-11-30 scope change this fork diverges toward server mode, so upstream review is periodic (for example when upstream tags a release) and selective: merge or cherry-pick only what helps, and skip changes that conflict with the server-mode architecture.

Do not automatically merge upstream directly into a release used by players. Pay special attention to:

- packet types, packet fingerprints, serialization field order, and protocol version;
- save transfer and hard-sync behavior;
- Harmony patch target signatures;
- game build compatibility and `TargetGameVersion`;
- host/client authority boundaries;
- Steamworks and Riptide transport changes;
- changes to `staticID`, package version, or generated metadata.

## Current baseline (2026-11-29)

- `main` mirrors upstream `450822e0` (tag `v0.8.1`, released 2026-11-28); `liweijin` merged it in `1f17d276` with no conflicts. `TargetGameVersion = NovBugFix = 764025` and `ProtocolCompatibility.CurrentProtocolVersion = 2` are unchanged from `v0.8`.
- `v0.8.1` removes the Riptide transport from the main mod (`NetworkTransport` is now `STEAMWORKS` / `LITENETLIB` / `CUSTOM`; only the experimental dedicated server still references Riptide), adds a transport-agnostic provider API under `ONI_Together_API/Transport/` for external transports, reworks Steam lobby/rich presence, and moves `NetworkTransform` interpolation to a local `Stopwatch` clock with host-offset estimation and out-of-order snapshot rejection.
- Previous baseline: `v0.8` (2026-11-24; introduced OxySync, Interest Groups, LiteNetLib LAN transport, Server Tick Rate, and Network Overlay).
- Main mod target: `netstandard2.1`; dedicated-server experiment & core unit tests: `net8.0`.
- Main entry point: `ONI_Together/MultiplayerMod.cs` (`MultiplayerMod : UserMod2`).
- OxySync hub: `ONI_Together/Networking/OxySync/Components/OxySyncManager.cs` and `Shared/OxySync/`.
- Packet registration: `ONI_Together/Networking/Packets/Architecture/PacketRegistry.cs`.
- Protocol guard: `ONI_Together/Networking/ProtocolCompatibility.cs` (`CurrentProtocolVersion = 8` on `liweijin` since the M3 command-pipeline merge; 7 was the immigration merge, 6 the claim-UI merge, 5 the claim-flow merge, 4 the foundations merge; upstream `v0.8.1` is 2; `m5/high-tick` took 9; `fix/playtest-1` takes 10 (per-world `DiagnosticPacket`, see `docs/progress/2026-11-30-playtest-1.md`); `integration/20261130` (play test 1 + `m5/resync` + `m3/storage` + `m4/rockets-2` + `m6/host-flow`, see `docs/progress/2026-11-30-integration.md`) takes **11** for all of them).
- Session state: `ONI_Together/Networking/MultiplayerSession.cs`.
- Main mod build depends on the licensed ONI installation's `OxygenNotIncluded_Data/Managed` DLLs and publicizes `Assembly-CSharp.dll` plus `Assembly-CSharp-firstpass.dll` during the remote build.
- 8ka owns full ONI assembly builds and dual-instance runtime verification; ephemeral Colab CPU sessions may run pure-managed tests (`tests/ONI_Together.Core.Tests`) and must be stopped immediately after verification.
- Game libraries: the owner's licensed install is **U60-764961** (`KleiVersion.ChangeList`, newer than the declared `764025`; all DLC directories present). Its `Managed` folder and a full-game archive are kept privately in the owner's GCS/Drive (paths in the workspace `PROGRESS.md`, never in this repo) and extracted on 8ka as above.
- 2026-11-30: `361fdd15` builds the main mod on 8ka against U60-764961 (0 errors, ILRepacked `ONI_Together.dll`, `mod_info.yaml` `minimumSupportedBuild: 764025`) and passes core tests 13/13. Batch-1 sync fixes (`12b6e5cc..ba169957`) build there with core tests 20/20. First runtime smoke (2026-11-30, owner PC and 188, identical results): join works in about 20 s, but the client diverges right away (entity census −21/−23, client clock 5–9 s ahead, stacked pause needs two `unpause`); see the plan's §1.5. Merge review: `docs/audits/2026-11-29-v081-merge-review.md`.
- 2026-11-30 M3 entity-divergence slice (`410f62b0..e3ddb079`): per-entity dump/diff + entity journal in the TestHarness (`entities`, `entdiff`, `recon`), seven lost-entity paths fixed, bounded per-chunk reconciliation of buildings and loose items; protocol 3 at the time (superseded by 4 at the M4 merge below). 188 smoke: per-entity divergence 0 in two runs (only items carried by dupes and unreplicated storage contents differ). Progress: `docs/progress/2026-11-30-m3-entity-divergence.md`.
- 2026-11-30 M4 foundations merged into `liweijin` (merge `4054fb9c`, follow-ups `473db7d2`, `eac75e43`): collision-free chunk interest-group ids (`Shared/OxySync/InterestGroupIds.cs`: bit 30 tag, 8-bit world, 10 bits per chunk axis), persistent player keys (`steam:<SteamID64>`; LAN `guid:` stored in `mods/config/<staticID>/player_key.txt`; `ONI_TOGETHER_PLAYER_KEY` overrides) sent at the end of `GameStateRequestPacket`, a host player registry and home-world claim rules saved by the `SharedUniverseState` save component (no claim command, UI or duplicant spawning yet), and the `clusters/OniTogetherSharedUniverse` layout v1 (16 worlds, 6 claimable homes; `ModAssets/worldgen/`). **`ProtocolCompatibility.CurrentProtocolVersion = 4`**: both branches had used 3 with different wire formats. The reconciliation digests and the interest groups share one chunk grid (16×16 squares of the global grid from cell 0; `EntityDigest.ChunkSize`, core test). TestHarness `universe` prints the registry; `tools/runtime-harness/scenario_universe.ps1` checks identity across rejoin and reload. 8ka (`eac75e43`): 0 errors, 265 unique warnings (baseline), core tests 92/92, `ONI_Together.dll` `47dbb155dd5b6ea32ef9c1fcf743b8b8742d36a907f9c351254d5bcfb0b75a84`. 188 (LAN, host + client): smoke per-entity divergence 0 in two runs (census −7/−8, all carried or internal-storage items), `scenario_pause.ps1 -Server` 11/11, `scenario_universe.ps1` 12/12 (distinct `guid:` keys, client back on the same key after quit/rejoin and after a host reload, `Reconnected` not `NewPlayer`). Not yet run on real hardware: the shared-universe cluster's new-game/worldgen path, v3-peer rejection, Steam keys. Progress: `docs/progress/2026-11-30-merge-m4-foundations.md`.
- 2026-11-30 M4 claim flow merged into `liweijin` (merge `68d91238`, fixes `72ed2895..9f448434`): unattended new universe (`ONI_TOGETHER_AUTO=new|seed|ip|port[|colony]`, a seed whose worldgen fails is retried with the next, up to 10), `SharedUniverseInfo` / `HomeClaimRequest` / `HomeClaimResult` packets, host claim service printing the starting crew at the home's own pod, client claim state and `ONI_TOGETHER_AUTO_CLAIM`, TestHarness `claims` / `claim … [random] [force]` / `save` / `worlds`. **`ProtocolCompatibility.CurrentProtocolVersion = 5`** (both branches had used 4). Layout v2 (`SharedUniverseLayout.LayoutVersion = 2`): v1's OilyMoonlet and SmallRadioactiveLandingSite are files no vanilla cluster uses (OilyMoonlet failed worldgen on every seed) and became WarpOilySwamp and SwampyLandingSite. Worldgen leaves every base but the start world's as pending `WorldGenSpawner` spawnables, so `HomeBaseSpawner` opens each home's base circle on the host before anyone joins (otherwise only w0 has a printing pod); clients no longer spawn worldgen entities themselves (`WorldGenSpawnSyncPatch`, all saves: the host's spawns reach them). 8ka (`9f448434`): 0 errors, 265 unique warnings, core tests 124/124, `ONI_Together.dll` `c2e0be5c790fe23f72fddd867765cca0929df75617f17d47cca45bfea1d42161`. 188: new universe 16 worlds / 6 pods in 90 s (two bad seeds retried; 53 s with a good seed), grid 1708×304; client claim, host claim, local and host-side refusals, save/reload/rejoin all pass; after 3 min at speed 3 per-entity divergence 0 on all worlds; open: 17 tree branches the client drops on its first load (see the doc). Regression on `9f448434` (warehouse save): smoke ×2 per-entity divergence 0 (census −8), `scenario_pause.ps1 -Server` 11/11, `scenario_identity.ps1` 12/12. The identity scenario is now `scenario_identity.ps1`; `scenario_universe.ps1` is the shared-universe end-to-end scenario. Progress: `docs/progress/2026-11-30-merge-m4-claim-flow.md`.
- 2026-11-30 M4 claim UI merged into `liweijin` (merge `102a3a83`, fixes `d5f2da8b..653bd497`): home picker for homeless clients (PLib list, pause-menu "Home World", ONI's own starting-duplicant cards with reroll / rename / Escape, Chinese strings in `zh.po`), a listen-server host claims the start world before hosting, a dedicated server (`Host.Server.DedicatedServer` or `ONI_TOGETHER_SERVER=1`) leaves it claimable and its first claimer takes over the worldgen crew, story-trait setting `Host.Server.SharedUniverseStoryTraits` / `ONI_TOGETHER_STORY_TRAITS` (chosen from the seed of each worldgen attempt). **`ProtocolCompatibility.CurrentProtocolVersion = 6`** (claim-ui kept the wire format but behaves differently; the merge adds two branch RPCs). Root cause of the claim-flow merge's "17 branches lost at the first load": not save loading but branch sync. The host broadcast every new tree branch as a stand-alone wild plant (`RpcSpawnPlant`), the client instantiated it without the trunk that `PlantBranchGrower.SpawnBranchAtIndex` sets, and `PlantBranch.Instance.StartSM` destroyed it; meanwhile clients grew their own random branches. Now branches grow on the host only and reach clients through trunk + slot (`PlantBranchSync`, `Shared/Sync/PlantBranchSlots.cs`). Also fixed on 188: the unattended listen host claimed under its Steam key before switching to LAN, clients replayed the printing pod's bionic bonus delivery from the saved pod state (now host-only), crew cards overflowed a 1024x576 window. 8ka (`653bd497`): 0 errors, 265 unique warnings, core tests 145/145, `ONI_Together.dll` `9f60dbed2d75227245c68daf0b4dae8144110275b040ed7b6a7a73bd5a8b376c`. 188: `scenario_universe.ps1` listen 63/63 and `-Server` 76/76 (per-entity diff 0 after each claim, after reload + rejoin and after 3 min at speed 3), `scenario_claim_ui.ps1` cards 38/38, random + `-StoryTraits random` 32/32, `-Server` 30/30, regression smoke x2 per-entity divergence 0 (census -7/-5), `scenario_pause.ps1 -Server` 11/11, `scenario_identity.ps1` 12/12. 188 runs the game in Chinese; TestHarness adds `stories`, `dialogs [close]`, `resolution [W H]`, `picker esc|rename`, and no longer replays commands written before its process started. Progress: `docs/progress/2026-11-30-merge-m4-claim-ui.md`.
- 2026-11-30 M4 per-world printing pods merged into `liweijin` (merge `3eb5a9c1`, follow-ups `4478da98..257b7910`): every claimed home has its own printing timer, printables, option lock and selection (`WorldImmigrationState` save component next to `SharedUniverseState`; `Host.Server.PerWorldImmigration` / `ONI_TOGETHER_PER_WORLD_IMMIGRATION`, read at load); unclaimed homes halt (a dedicated server's start world until someone claims it); the start world inherits vanilla's global timer, so saves written before this merge migrate and a save can switch to vanilla's shared timer and back. Owner decision implemented: the "printables available" notification shows only for the home's owner and for players viewing that world (`Telepad.Update` transpiler swaps in a notification-less copy of `NewDuplicantsAvailable`; `ImmigrationRules.NotifiesLocalPlayer`); the pod's status and screens stay usable for everyone. **`ProtocolCompatibility.CurrentProtocolVersion = 7`** (two reliable `PrintingPodSyncer` SyncVars, the pod time now carries its own world at 1 s precision). Also fixed on 188: a client NRE in `ScheduleAssignmentPacket` for freshly printed duplicants (present since the claim flow). 8ka (`257b7910`): 0 errors, 265 unique warnings, core tests 168/168, `ONI_Together.dll` `d8369f05445be84f6e40812b0a01e3859975ddfeb07455e3dd8740de589ff5b1`. 188: `scenario_immigration.ps1` listen 69/69 (68/68 before the schedule fix), `-Server` 58/58, `-SharedImmigration` 8/8, `-OldSave` 12/12 (a claim-UI-era universe save; the start world inherited the global timer exactly), per-entity diff 0 after prints and after reload + rejoin; vanilla interval table 1500 s, then 1800 s repeated. Regression on `257b7910`: smoke ×2 per-entity divergence 0 (census −10/−11), `scenario_pause.ps1 -Server` 11/11, `scenario_identity.ps1` 12/12, `scenario_universe.ps1` listen 63/63 and `-Server` 76/76. TestHarness `immigration … view W` and the JSON's `status` / `notified` / `notifies` / `loadedGlobal` / `saved`; the pre-immigration universe saves are backed up on 188 in `D:\oni-test\save-backup\universe-pre-immigration\`. Progress: `docs/progress/2026-11-30-merge-m4-immigration.md`.
- 2026-11-30 M3 command pipeline merged into `liweijin` (merge `6c2c11d9`, follow-ups `44bac7a7..ba50ff64`): every client tool action (dig, mop, build incl. facade/rotation/materials, wire/pipe paths, deconstruct, cancel, prioritize, harvest, menu deconstruct/cancel, the dig tool's uproot layer) and every side-screen setting (`BuildingConfigPacket`, hooked in `PacketSender.SendToHost`) is a sequenced command the host acknowledges: `Accepted` / `Partial` / `Rejected` with a reason, refused cells reverted on the client with a pop-up, the host's resulting state forwarded to other clients (`Shared/Commands/`, `ONI_Together/Commands/`; design: `docs/progress/2026-11-30-m3-commands.md`). Old bugs fixed on both paths: `BuildingDef.TryPlace` / `BuildPath` refused every cell outside the host's active world (clients could not build on their own home), single-cell wire/pipe paths encoded to nothing, dig filter and harvest option were not sent. Switch: `Host.Server.CommandPipeline` (default true) or `ONI_TOGETHER_COMMAND_PIPELINE=0/1`; TestHarness `commands …`. **`ProtocolCompatibility.CurrentProtocolVersion = 8`** (four new packets). Fixed on 188: a same-frame menu deconstruct + cancel reported as a refusal (`CellStates.ClassifyObjectAction`), `LogicStateSyncer.Unregister` adding a `NetworkIdentity` to every destroyed building (NullReferenceException per destroyed site), several settings of one building in one burst where only the last one's host value reached the client (pending-table `part`). 8ka (`ba50ff64`): 0 errors, 265 unique warnings, core tests 187/187, `ONI_Together.dll` `494af3e6c1e9a4f6186c167ba53a9f4204c89e7becea3b1550e1346966083cbb`. 188: `scenario_commands.ps1` warehouse 34/34 and `-Universe` 38/38 (client builds/digs on its home while the host views w0; `lost=0`, only the deliberate refusals, cell-by-cell and per-entity diff 0), regression on `b9123567`: smoke ×2 divergent 0 (census −7/−10), smoke with `ONI_TOGETHER_COMMAND_PIPELINE=0` divergent 0, `scenario_pause.ps1 -Server` 11/11, `scenario_identity.ps1` 12/12, `scenario_universe.ps1` listen 63/63 and `-Server` 76/76, `scenario_immigration.ps1` listen 67/68 (a critter care package printed by the host: the client spawns the critter itself, pre-existing, open) and 69/69 on a rerun; smoke on `ba50ff64` divergent 0. Progress: `docs/progress/2026-11-30-merge-m3-commands.md`.
- Pitfall: Assembly-CSharp declares a global `Action` input enum that shadows `System.Action` in files whose `using System;` sits at compilation-unit level. Write `System.Action` (the codebase convention) or keep usings inside the namespace; `tests/ONI_Together.Core.Tests/OniGlobalActionShadow.cs` reproduces the shadowing so core tests catch regressions. The same goes for the global `DateTime` UI widget: write `System.DateTime`.

## Verification expectations on 8ka

Before marking a code change complete, choose the relevant subset and record exact output:

- restore pinned/local .NET tools;
- compile the affected project(s);
- run available automated/unit/debug tests;
- inspect Harmony patch failures and ONI logs;
- package the Local mod folder and inspect generated `mod.yaml` / `mod_info.yaml`;
- perform host/client smoke tests when networking or simulation behavior changed;
- validate Steam and/or LAN paths as applicable;
- verify hard sync, save transfer, version rejection, and reconnect behavior when touched;
- report artifact path, version, supported ONI build, Git commit, and SHA-256.

A compile-only result is not runtime verification. A local source check is not a build or test.

## License boundary

Since `v0.8`, upstream uses the custom source-available **Lyraedan ONI Together License v1.0** (`LICENSE.md`); it is no longer MIT.

- Publicly hosting the source, including this fork and modified versions, is permitted. Keep `LICENSE.md` and the copyright notice intact.
- Do not publish compiled builds, binaries, packages, or other executable distributions without the maintainer's written permission: no GitHub Releases, public CI artifacts, NuGet packages, or Workshop uploads containing built code.
- Actions are enabled on the fork and `.github/workflows/DISABLED_publish.yml` is still *active* (renaming a workflow file does not disable it). It runs on `v*` tag pushes and tries to pack and push the API NuGet package, so do not push `v*` tags to the fork unless the workflow has been disabled with `gh workflow disable`.
- No commercial use, and do not reuse author-owned non-code assets in other projects.
- Upstream contributions must not be substantially AI-generated unless the maintainer approves, so AI-assisted work on this branch is not submitted upstream (consistent with the one-way sync rule).
- Oxygen Not Included itself is proprietary; reference locally owned game assemblies for development but never add them or decompiled game source to this repository.
