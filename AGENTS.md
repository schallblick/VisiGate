# VisiGate — Project Agent Guidelines

> **Branch notice for agents:** The authoritative, up-to-date `AGENTS.md` and `HANDOFF.md` live on the **`testing`** branch (`origin/testing`). Always switch to and pull `testing` before starting work—`main` only holds promoted releases and may lag behind.

## Local Testing & Release Workflow
- **Active development branch:** Work on the `testing` branch unless explicitly asked otherwise. `main` is the stable release branch.
- **After every code change:** Run `.\scripts\stage-testing.ps1` before finishing. This runs the full `VisiGate.Tests` suite (`Release|x64`), builds `Release|x64`, and refreshes `./visigate.testing/` (`./visigate.testing/VisiGate.dll` is loaded directly in Dalamud via Dev Plugin Locations).
- **Release promotion:** Only run `.\scripts\promote-release.ps1` (or merge `testing` → `main`, commit, tag `v*`, or push) after the user explicitly confirms in-game testing passed and approves the release/git action.
- **GitHub & Dalamud Repository:**
  - Source repo: `https://github.com/schallblick/VisiGate`
  - Shared Dalamud Custom Plugin Repository: `https://raw.githubusercontent.com/schallblick/DalamudPlugins/main/pluginmaster.json`
  - Version tags (`v1.x.y` for Stable, `v1.x.y-testing.N` for Testing pre-releases) trigger `.github/workflows/release.yml`, which attaches `latest.zip` and `VisiGate.json` to the GitHub Release for `schallblick/DalamudPlugins` to ingest.
- **Gitignored staging folders:** Never commit `./visigate.testing/` or `./release/`.

## Key Commands
```powershell
# Run full unit tests, build Release|x64, and update ./visigate.testing/ for Dalamud
.\scripts\stage-testing.ps1

# Re-verify tests + build and stage clean release bundle + latest.zip into ./release/
.\scripts\promote-release.ps1
```

## Performance & Plugin Conventions
- Target **Dalamud API 15 / .NET 10 (`Dalamud.NET.Sdk/15.0.0`)**; keep all network I/O, disk cache reads, and Lumina indexing off the main framework thread and strictly read-only (teleport, map pin, and wiki browser actions must only trigger on explicit user click).
- **Optimize from the get-go — zero per-frame hot-path waste:**
  - Never invoke Dalamud IPC (`VisiBiS`, `Lifestream`), scan `IAetheryteList`, or run LINQ filtering/sorting/allocations inside `Draw()` every frame.
  - Cache IPC availability and attuned Aetherytes with a TTL (~5s) + login/logout/territory invalidation; memoize filtered/sorted duty tables keyed on `PlayerProgressService.SnapshotVersion` and filter state; use `ImGuiListClipper` for duty tables.
  - Throttle background `IFramework.Update` work when `MainWindow` is closed (`SetMainWindowOpen`), refreshing briskly only while open.
- **IPC compatibility:** Preserve backwards-compatible Dalamud IPC providers (`VisiGate.ApiVersion`, `VisiGate.OpenMainWindow`, `VisiGate.GetReadinessHeadline`) and companion **VisiBiS** subscribers (`VisiBiS.ApiVersion`, `VisiBiS.GetUpgradeSimulationJson`, `VisiBiS.OpenMainWindow`).
- **FFXIV 8.0 (*Evercold*) future-proofing:** Keep dynamic level-cap detection (`>= 50 && % 10 == 0` / per-expansion max), structural-first `ClassifyDuty` (`ContentType`, `ContentUICategory`, `AllianceRoulette`, `ContentMemberType`, `HighEndDuty`), unbounded `0x0B` `CustomTalk` EventHandler prefix, 3–4 digit iLvl (`500–2000`) baseline parsing with seasonal/prog wording, and ConsoleGamesWiki 7d positive / 4h negative TTL + duty-count patch invalidation intact.
