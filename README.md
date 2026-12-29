<img src="assets/icon.png" width="64" height="64" alt="VisiGate">

# VisiGate

An in-game **Final Fantasy XIV** [Dalamud](https://dalamud.dev/) plugin (API 15 / .NET 10, future-proofed for **8.0 Evercold**) providing a **one-stop checklist of endgame dungeons, trials, raids, and Duty Roulettes**, live questlog objective tracking, prerequisite unlock quest chains with questgiver/NPC teleportation, ConsoleGamesWiki fallback, and high-end iLvl readiness tracking.

> [!NOTE]
> **AI-Built Project:** This project was conceived, directed, and tested by a human maintainer ([@schallblick](https://github.com/schallblick)), with the source code and documentation primarily written using AI coding agents. See [AI Disclosure](#ai-disclosure) below for details.

## Features

- **Roulette & Endgame Unlock Checklist**:
  - Live unlock overview cards for **Expert**, **Level Cap Dungeons**, **High-Level Dungeons**, **Trials**, **Normal Raids**, **Alliance Raids**, **Leveling**, and **Mentor** roulettes directly from Lumina's `ContentFinderCondition` sheet across all expansions.
  - Click any roulette card or toggle **Missing / Locked Only** to see every optional dungeon, trial, or raid you haven't unlocked yet.
- **Deep Quest Chains, Live Quest Log & Unlock NPCs**:
  - Resolves unlock quests (`Quest.InstanceContentUnlock` + `QuestParams`), `CustomTalk` unlock NPCs (Wandering Minstrel, Gabbro, Nemjiji, Lewrey, Osmon, Warmachina Fanatic, etc.), and multi-floor raid tier inheritance across every expansion.
  - Reads your live `QuestManager` questlog (`In Quest Log` / `Turn In Quest`) with active journal objective text and target coordinates.
  - Optional polite, locally cached **ConsoleGamesWiki** fallback cross-links wiki quest names back into Lumina for live questlog checks and 1-click **Teleport & Flag** / **Flag on Map** (automatically using **Lifestream** IPC when available, or standalone native teleport).
- **High-End Readiness & Recommended Learning iLvl**:
  - Compares your live equipped average item level against both official **Min Duty Finder Entry iLvl** and **Recommended Learning iLvl** (using sync caps + polite 24h-cached XIVGear/Balance baseline checks).
- **Optional Companion Link with [VisiBiS](https://github.com/schallblick/VisiBiS)**:
  - Works completely standalone for roulette/endgame checklists, quest unlock chains, and iLvl checks.
  - When paired with **VisiBiS** via Dalamud IPC, simulates exact gear upgrades needed to reach entry and recommended learning item levels.

## Installation (Dalamud Custom Plugin Repository)

Both **VisiGate** and **VisiBiS** are distributed through a single shared Dalamud Custom Plugin Repository:

```text
https://raw.githubusercontent.com/schallblick/DalamudPlugins/main/pluginmaster.json
```

1. In FFXIV, run `/xlsettings` → **Experimental** → **Custom Plugin Repositories**.
2. Paste the URL above, click **+**, and click **Save and Close**.
3. Open `/xlplugins` → **All Plugins** → search for **VisiGate** and click **Install**.
4. *(Optional — Testing Builds)* To opt into pre-release testing builds (`v*-testing.*`), enable **Get plugin testing builds** in `/xlsettings` → **Experimental**.

## In-Game Commands

- `/visigate` or `/gate` — Toggle the main VisiGate window.
- `/visigate config` — Open VisiGate settings.

## Building & Local Development Workflow

Prerequisites: [.NET 10 SDK](https://dotnet.microsoft.com/) and an installed XIVLauncher / Dalamud (`dev` hooks at `%APPDATA%\XIVLauncher\addon\Hooks\dev`).

### Branches
- `main` — Stable release branch (tagged `v1.x.y`, automatically published via GitHub Actions).
- `testing` — Active development and pre-release testing branch (tagged `v1.x.y-testing.N` when shipping testing builds).

### Local Testing (`visigate.testing`)

Run the staging script after changes to execute the full unit test suite, compile **Release x64**, and populate `visigate.testing/` with a clean runnable Dalamud bundle:

```powershell
.\scripts\stage-testing.ps1
```

#### Loading `visigate.testing` in Dalamud (Dev Plugin)
1. Open `/xlsettings` → **Experimental** → **Dev Plugin Locations**.
2. Add: `...\visigate\visigate.testing\VisiGate.dll` (Dalamud's picker filters to `.dll` files and automatically reads the sibling `VisiGate.json`).
3. Open `/xlplugins` → **Dev Tools** tab → enable **VisiGate**.

### Promoting to Release

Once in-game testing in `visigate.testing/` is confirmed working:

```powershell
# Re-verify tests + build and stage clean release bundle + latest.zip into ./release/
.\scripts\promote-release.ps1
```

Then merge `testing` → `main` and push a version tag (`v1.x.y` for Stable or `v1.x.y-testing.N` for Testing); GitHub Actions automatically builds `latest.zip` + `VisiGate.json` and attaches them to the GitHub Release, which [`schallblick/DalamudPlugins`](https://github.com/schallblick/DalamudPlugins) publishes to `pluginmaster.json`.

## AI Disclosure

- **Direction & Verification (Human):** Product design, feature decisions, in-game FFXIV testing, and final release ownership are handled by [@schallblick](https://github.com/schallblick).
- **Implementation (AI):** The codebase, unit tests, and documentation were largely generated and iterated on using AI coding agents under human guidance.
- **Accountability:** This notice is provided for transparency of origin—not as a waiver of responsibility. The maintainer remains accountable for the project and welcomes code reviews, bug reports, issues, and pull requests.

## License

[MIT](LICENSE) © 2026 schallblick
