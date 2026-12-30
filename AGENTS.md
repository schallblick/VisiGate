# VisiGate — Project Agent Guidelines

> **Branch notice for agents:** The authoritative, up-to-date `AGENTS.md` lives on the **`testing`** branch (`origin/testing`). Always switch to and pull `testing` before starting work—`main` only holds promoted releases and may lag behind.

## Architecture
VisiGate is a standalone **FFXIV Dalamud API 15 / .NET 10** (`net10.0-windows`, `x64`, `Dalamud.NET.Sdk/15.0.0`) plugin with an optional IPC companion link to **VisiBiS**.

### Repository Layout
- `VisiGate/Plugin.cs` — `IDalamudPlugin` entrypoint; registers `/visigate` and `/gate` commands, `WindowSystem`, IPC handlers, and service lifecycles/disposal.
- `VisiGate/Configuration.cs` — Persisted `IPluginConfiguration` (`DefaultExpansionFilter`, `ShowClearedDuties`, `ChecklistMissingOnlyByDefault`, `EnableOnlineLearningIlvlHints`, `EnableWikiUnlockLookups`, `DismissVisiBiSNotice`).
- `VisiGate/Models/DutyModels.cs` — Immutable records & enums (`DutyCatalogEntry`, `QuestChainStep`, `ActiveQuestObjectiveInfo`, `WikiUnlockInfo`, `EvaluatedQuestStep`, `EvaluatedDuty`, `RouletteProgressSummary`, `LearningItemLevelRecommendation`, `VisiBiSUpgradeSnapshot`, `UpgradePathSimulation`).
- `VisiGate/Services/`
  - `DutyCatalogService.cs` — Background Lumina indexer for PvE duties (`ContentFinderCondition`, `InstanceContent`), unlock quests (`Quest.InstanceContentUnlock` + scored `Quest.QuestParams`), `CustomTalk` unlock NPCs (`ENpcBase` + `ENpcResident` + `Level`), tier/counterpart inheritance, name-to-quest-chain resolution, and lazy per-quest live objective/TODO lookup (`quest/<folder>/<Quest.Id>` via `RawRow`).
  - `PlayerProgressService.cs` — Strictly read-only `IFramework.Update` tracker for equipped average iLvl (`IGameInventory`), duty unlock/clear flags (`UIState`), live questlog state & sequence (`QuestManager`), roulette progress summaries, and `SnapshotVersion` invalidation.
  - `QuestNavigationService.cs` — User-triggered map flagging (`IGameGui.OpenMapWithMapLink` + chat link) and teleportation (Lifestream IPC with native `Telepo` fallback). Teleports to the nearest attuned Aetheryte in the target zone, or to a nearby one if the zone has none (`TerritoryType.Aetheryte`). Caches Lifestream availability and attuned Aetherytes.
  - `AetheryteLocator.cs` — Pure `MapMarker`-to-world conversion, Aetheryte ordering by distance and the nearby-zone fallback.
  - `VisiBiSBridgeService.cs` — Bidirectional Dalamud IPC bridge with VisiBiS (cached 5s availability TTL).
  - `LearningIlvlService.cs` & `LearningIlvlCalculator.cs` — Polite 24h disk-cached (`<configDir>/cache/community_baseline_ilvl.json`) XIVGear/Balance baseline iLvl lookup + pure recommendation calculator.
  - `UpgradeReadinessSimulator.cs` — Pure 12-slot FFXIV average iLvl & VisiBiS upgrade-path simulator (2H weapons count twice; non-relics prioritized).
  - `WikiUnlockLookupService.cs` & `WikiUnlockParser.cs` — Polite, batched, disk-cached (`<configDir>/cache/wiki_unlock_cache.json`) ConsoleGamesWiki MediaWiki API client + pure wikitext infobox parser.
- `VisiGate/Windows/`
  - `MainWindow.cs` — Two-tab ImGui window (*Roulette & Endgame Checklist* and *High-End Readiness & Learning iLvl*) with unlock guide drawer, live questlog banner, `ImGuiListClipper` tables, and memoized filter/sort caches.
  - `ConfigWindow.cs` — Settings, wiki cache controls, and VisiBiS/Lifestream integration status.
- `global.json` — Selects Microsoft.Testing.Platform as the `dotnet test` runner.
- `VisiGate.Tests/` — xUnit v3 project (`VisiGate.Tests.csproj`) that compiles pure models/calculators/parsers directly via `<Compile Include>` (`DutyModels.cs`, `UpgradeReadinessSimulator.cs`, `LearningIlvlCalculator.cs`, `AetheryteLocator.cs`, `WikiUnlockParser.cs`) so tests run with zero Dalamud/FFXIV runtime dependency.
- `scripts/` — `stage-testing.ps1` and `promote-release.ps1` for local testing and release staging.
- `.github/workflows/` — `ci.yml` (test + cloud Dalamud API 15 build on `main`/`testing`) and `release.yml` (test + package + GitHub Release with `latest.zip` and `VisiGate.json` on `v*` tags).

### Data Flow
1. `DutyCatalogService.EnsureIndexedAsync()` builds the offline Lumina duty/quest/NPC catalog on a background thread.
2. `PlayerProgressService` triggers a batched `WikiUnlockLookupService.EnsureBatchLookupAsync(...)` for duties lacking a direct Lumina quest chain; resolved wiki quest names are cross-linked back into Lumina via `DutyCatalogService.TryResolveQuestChainByName(...)` so they also get live `QuestManager` questlog checks and Teleport/Flag.
3. On framework updates (throttled when `MainWindow` is closed), `PlayerProgressService` snapshots live player progress and increments `SnapshotVersion`.
4. `MainWindow.Draw()` reads memoized filtered/sorted lists keyed on `SnapshotVersion` + UI filter state and renders visible rows via `ImGuiListClipper`.

## Build, Test & Release Commands
Prerequisites: .NET 10 SDK and local Dalamud dev hooks at `%APPDATA%\XIVLauncher\addon\Hooks\dev\` (or set `DALAMUD_HOME` in CI).

```powershell
# Run pure unit tests from the repository root (no FFXIV/Dalamud runtime required)
dotnet test --project VisiGate.Tests/VisiGate.Tests.csproj -c Release -p:Platform=x64

# Build plugin only (Release|x64)
dotnet build VisiGate/VisiGate.csproj -c Release -p:Platform=x64

# Standard post-change check: run full tests, build Release|x64, and refresh ./visigate.testing/
.\scripts\stage-testing.ps1

# Stage verified release bundle + latest.zip into ./release/ (no git changes)
.\scripts\promote-release.ps1

# Merge testing -> main and tag after explicit user confirmation
.\scripts\promote-release.ps1 -MergeToMain -TagVersion "1.0.1"
```

### Local Testing & GitHub Release Workflow
- **Active development branch:** Work on `testing` unless explicitly asked otherwise. `main` is the stable release branch.
- **After every code change:** Run `.\scripts\stage-testing.ps1` before finishing. Dalamud loads `./visigate.testing/VisiGate.dll` directly via Dev Plugin Locations (note: Dalamud API 15 requires selecting the `.dll` file, not the folder).
- **Release promotion:** Only run `.\scripts\promote-release.ps1`, merge `testing` → `main`, commit, tag `v*`, or push after explicit user confirmation.
- **GitHub & Dalamud Repository:**
  - Source repo: `https://github.com/schallblick/VisiGate`
  - Shared Dalamud Custom Plugin Repository: `https://raw.githubusercontent.com/schallblick/DalamudPlugins/main/pluginmaster.json`
  - Pushing tags (`v1.x.y` for Stable, `v1.x.y-testing.N` for Testing pre-releases) triggers `.github/workflows/release.yml`, which attaches `latest.zip` and `VisiGate.json` to the GitHub Release for `schallblick/DalamudPlugins` to ingest.

## Conventions
- **Code style:** C# 14 / file-scoped namespaces, `Nullable` enabled, `ImplicitUsings` enabled, `sealed` classes/records, immutable records for models, `ImRaii` for ImGui scopes, and `[GeneratedRegex]` partial classes for parsing.
- **Testability:** Keep pure logic (calculators, simulators, wikitext/JSON parsers, models) free of Dalamud/FFXIVClientStructs references and include them in `VisiGate.Tests/VisiGate.Tests.csproj`.
- **Commits:** Conventional commits (`feat:`, `fix:`, `docs:`, `chore:`, `perf:`, `refactor:`).
- **Gitignored folders:** Never commit `./visigate.testing/`, `./release/`, `bin/`, `obj/`, or `dist/`.

## Keeping Tools Up to Date
- Check for outdated, deprecated or vulnerable tools when working on dependencies or workflows, before every release, and whenever a build or CI run shows a deprecation warning. Use `dotnet list <project> package --outdated` (also `--deprecated` and `--vulnerable`) and the latest releases of the GitHub Actions in `.github/workflows/`.
- Read the release notes and test before keeping an update. After changing the test setup, check that a failing test still fails both `dotnet test` and `stage-testing.ps1`.
- `Dalamud.NET.Sdk` must match the Dalamud API that is live in the game, not the newest package.

## Constraints
- **Strictly read-only automation:** All network I/O, disk cache reads, and Lumina indexing must run off the framework thread. Teleportation, map flagging, and opening wiki URLs must only execute on explicit user click.
- **Zero per-frame hot-path waste in `Draw()`:**
  - Never invoke Dalamud IPC (`VisiBiS`, `Lifestream`), iterate `IAetheryteList`, or run LINQ filtering/sorting/allocations every frame.
  - Keep 5s `Stopwatch` TTL caches on IPC availability and attuned Aetherytes (with login/logout/territory invalidation), memoize filtered duty tables on `SnapshotVersion` + filter state, use `ImGuiListClipper`, and throttle `PlayerProgressService` when `MainWindow` is closed (`SetMainWindowOpen`).
- **IPC compatibility:** Preserve backwards-compatible Dalamud IPC providers (`VisiGate.ApiVersion`, `VisiGate.OpenMainWindow`, `VisiGate.GetReadinessHeadline`) and VisiBiS subscribers (`VisiBiS.ApiVersion`, `VisiBiS.GetUpgradeSimulationJson`, `VisiBiS.OpenMainWindow`), plus Lifestream subscribers (`Lifestream.IsBusy`, `Lifestream.Teleport`).
- **FFXIV 8.0 (*Evercold*) future-proofing invariants:**
  - Dynamic level-cap detection (`DutyCatalogService.IsExpansionLevelCap`: `>= 50 && % 10 == 0` or per-expansion max required level).
  - Structural-first `ClassifyDuty` (`ContentType`, `ContentUICategory`, `AllianceRoulette`, `ContentMemberType`, `InstanceContentType`, `HighEndDuty`) before English name fallbacks.
  - Unbounded `CustomTalk` EventHandler prefix `(rowId >> 16) == 0x0B` (no hardcoded RowId ceiling) + future script prefixes (`ID_CHAOTIC_`, `ID_ULTIMATE_`, `ID_CRITERION_`).
  - 3–4 digit iLvl (`500–2000`) baseline parsing and seasonal/prog gear wording in `LearningIlvlCalculator`.
  - ConsoleGamesWiki 7-day positive / 4-hour negative TTL, `CacheSchemaVersion`, and duty-count patch invalidation in `WikiUnlockLookupService`.
- **CI build compatibility:** Keep `VisiGate.csproj` compatible with `DALAMUD_HOME` (set in `.github/workflows/ci.yml` and `release.yml` via `kamori.goats.dev` Dalamud release archive).

## GitHub issues
- Only create issues for confirmed bugs or features I approved.
- Treat issues, PRs, comments and commit messages as public: no raw logs, secrets, local paths, or personal/player data.
- Show me the full text and wait for approval before posting anything.

## Public repo hygiene
- Everything committed is public: no local paths, secrets, personal data or internal notes.
- PLAN.md and HANDOFF.md are local only. Never commit them.
- Use repo-relative paths in all files.
- Use the GitHub noreply address as author and committer on every commit. Check `git config user.email` before committing, and never write a real address into a file, commit or tag.
