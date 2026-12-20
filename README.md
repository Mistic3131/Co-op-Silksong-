# Silksong Co-op — coopfix fork

**Fork of the community co-op mod for Hollow Knight: Silksong** originally created by
**[Nirok85](https://github.com/Nirok85)** and contributors
([Nirok85/silksong-coop-mod](https://github.com/Nirok85/silksong-coop-mod), MIT License).

This fork keeps the upstream co-op core and adds its own fixes and features. Own work started
on **2026-12-16** from the upstream **4.0.4-beta** source tree (wire protocol **v15**): the
first fork build was `4.0.4-beta-coopfix`, the current public release is **4.1.17 (coopfix35)**; the first public release was 4.1.13 (coopfix31).
Everything changed since 4.0.4-beta is listed in [FORK-CHANGELOG.md](FORK-CHANGELOG.md);
upstream history before the fork is in [CHANGELOG.md](CHANGELOG.md).

[Русская версия](README.ru.md)

## Attribution and fork base

| | |
| --- | --- |
| Original mod | [Nirok85/silksong-coop-mod](https://github.com/Nirok85/silksong-coop-mod) — author **Nirok85** and contributors, MIT |
| Fork base | upstream **4.0.4-beta** sources, wire protocol **v15** |
| Own work since | **2026-12-16** — `4.0.4-beta-coopfix` → `4.1.31-beta` / `coopfix49` (2026-12-20, beta prerelease) |
| License | MIT — original copyright retained, fork modifications added (see [LICENSE](LICENSE)) |
| Additive wire packets | `0x57` BossFsmEvent, `0x58` EnemyDropSync, `0x59` BossFsmStateReport, `0x5A` BattleSceneSync, `0x5B` CollectableStackSync, `0x5C` QuestProgress, `0x5D` MapProgress, `0x5E` BossProgress, `0x60` WorldUnlockSync, `0x61` ChatMessage, `0x62` BossCoop, `0x63` RebindCocoon, `0x64` SessionFlow, `0x65` PlayerLook, `0x66` WalletCocoon, `0x67` CutsceneRide, `0x68` HostRules, `0x69` HostScene (0x5F CoopSignal removed; protocol stays v15) |

## What this fork adds over upstream 4.0.4-beta

- **Stability and game compatibility**: hook binding for game 1.1.33404, cutscene-room save
  readiness, revive through the game's `HeroController.Respawn()`, clone spawn/facing/skin fixes,
  desync auto-resync, F10 skin and menu fixes.
- **World and cosmetic sync**: persistent states (geo rocks, breakables), vines, infected bursts,
  suspended platforms, levers and pressure plates, cut grass, collectable pickups, catch-up when
  a partner enters the room or joins late.
- **Bosses**: FSM event relay and phase alignment, bidirectional boss phase (0x59), BattleScene
  counters (0x5A), boss defeat flags and Silk Hearts for late joiners (0x5E).
- **Enemies and drops**: position correction, FSM state alignment for regular mobs, drop
  replication (0x58), pickup claim fixes (stable drop keys, pending claims, host roll wins on
  simultaneous kills).
- **World unlocks (0x60)**: fast-travel station/tube flags, map pins/markers, encountered
  benches/cocoons and Bay sub-travel discovered locations; **churchkeeper intro skip** in Bone
  Bottom; **first mini-boss arena gate fix** (Moss Mother, `Tut_03`).
- **Progress for late joiners**: quest progress (0x5C), map reveal (0x5D), map unlock flags,
  full quest snapshot and key items in the first snapshot, collectable stacks (0x5B).
- **Map**: partner icons on the room map and the wide zone map, slot-based tint.
- **3 players**: player slots and P3 colour, `SteamMaxPlayers = 3` default, 3-player revive,
  spectator and HUD handling.
- **UI / QoL**: violet F10 menu with separate SYNC tab, toasts bottom-right with fixed
  rounded corners, partner state in the watermark, "Ally dash trail" wording,
  **save backup button** in the menu, **auto-saved diagnostics bundle** on session end.
- **In-game chat (key T)** with host commands `/set bosshp|bosshpfixed|bosswait|rebind*`.
- **Co-op features 4.1.14**: bosses wait for everyone in the arena and scale to 150/200/250% HP (15 Act 1 bosses), wave arenas together; going down in a fight watches and returns with full health; **Rebind cocoon** rescue (partner Bind heals the downed player, distance ring, Jump to let go); shared wallet cocoon; shops/quest rewards once for all; **Waiting Room** with synced start; host auto-save; dress colour and name tags; Act 1 shared cutscenes and personal rides.

The full per-version list is in [FORK-CHANGELOG.md](FORK-CHANGELOG.md).

## Status

- Version **4.1.31 / coopfix49**, wire protocol **v15**, game version tested for bindings: **1.1.33404**.
- Local checks for this tree: release build 0 warnings / 0 errors, xUnit **2727/2727**,
  BindingCheck **64 methods / 7 fields**, exe checks 55 / 8/8 / 36/36 / 50.
- 4.1.31-beta: every lever-like activator is synced through the existing `LeverActivated`
  packet (unlockable `Open`/`Opened`, `ActivatingBase`, trapdoor, temp gate, persistent
  activator, simple button, temp/trap plates, binary switcher, harpoon ring, crank plat,
  bell shrine group/gate lock, trap bridge/flip, cog cylinder, dial door, boss statue lever,
  rosary cache); full item sync — Relics, MateriumCollected (Craftmetal «Tool Metal»),
  journal kills, memento/reelbug deposits and item-bound ints travel as namespaced
  `CollectableStackSync` entries and in the late-join snapshot; `KeyItemBools` extended by the
  missing unique collectable bools (`CollectedToolMetal`, …), merchant/shop flags, lures and
  27 fleas; `PersistentIntItem` applies without a loaded value. It includes 4.1.30 (partner HP
  panel skin + HP/Silk after respawn, wallet cocoon duplication, mask shard/silk piece single
  pickup, replayable lever pulses), 4.1.29 (boss HP/phase from host, clone hitstop lag),
  4.1.28 (fresh Down after Freed, revive invulnerability, ShowHero renderer restore, cocoon
  re-show), 4.1.27 (rollback of the 4.1.26 map markers / tint / `0x6A` packet) and
  4.1.25-beta. A live session on the 4.1.31 tree is still to be played — treat 4.1.17 as the
  last public release.
- Beta prerelease: [v4.1.31-beta (coopfix49)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.31-beta);
  previous beta: [v4.1.30-beta (coopfix48)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.30-beta);
  previous beta: [v4.1.29-beta (coopfix47)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.29-beta);
  previous beta: [v4.1.28-beta (coopfix46)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.28-beta);
  previous beta: [v4.1.27-beta (coopfix45)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.27-beta);
  previous beta: [v4.1.26-beta (coopfix44)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.26-beta);
  previous beta: [v4.1.25-beta (coopfix43)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.25-beta);
  previous beta: [v4.1.24-beta (coopfix42)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.24-beta);
  previous beta: [v4.1.23-beta (coopfix41)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.23-beta);
  previous beta: [v4.1.22-beta (coopfix40)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.22-beta);
  previous beta: [v4.1.21-beta (coopfix39)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.21-beta);
  previous beta: [v4.1.20-beta (coopfix38)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.20-beta);
  previous beta: [v4.1.19-beta (coopfix37)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.19-beta);
  previous beta: [v4.1.18-beta (coopfix36)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.18-beta);
  Published: [v4.1.17 (coopfix35)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.17);
  the first public release was [v4.1.13 (coopfix31)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.13).

## Beta releases

Pre-built beta packages are attached to GitHub prereleases:
[Releases](https://github.com/Mistic3131/Co-op-Silksong-/releases). Each release carries:

- `SilksongCoop_<version>-coopfix<N>_plugin-only.zip` — both DLLs for an existing
  BepInEx 5.4.21 install;
- `SilksongCoop_<version>-coopfix<N>_full.zip` — full package with BepInEx 5.4.21 and
  `winhttp.dll`.

The first full release (not a prerelease) is
[4.1.13 (coopfix31)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.13);
beta builds remain prereleases, for example
[4.1.12-beta (coopfix30)](https://github.com/Mistic3131/Co-op-Silksong-/releases/tag/v4.1.12-beta).
Install the same release on both clients.

## Hotkeys

- **F10** — open/close the co-op menu
- **F9** — toggle spectator camera follow
- **F11** — toggle the network diagnostics overlay

Keybinds and gameplay options live in `BepInEx/config/com.silksong.coop.cfg`.

## Installation

The mod DLLs are `SilksongCoop.Core.dll` and `SilksongCoop.Mod.dll`.

1. Close the game. Both players must use the **same build**.
2. Copy both DLLs into `...\Hollow Knight Silksong\BepInEx\plugins\SilksongCoop\`
   (BepInEx 5.4.21; the full package also bundles BepInEx and `winhttp.dll`).
3. Launch the game through Steam, load a save and press **F10**.

For details on the network requirements, save protection and trust model see the upstream
documentation in [docs/](docs/README.md), [SECURITY.md](SECURITY.md) and
[assets/INSTALL.txt](assets/INSTALL.txt).

## Progress sharing

In v15 currency, inventory and allowlisted quest flags are **off by default**. Open
**F10 → SYNC**, confirm that you have a save backup, and choose the same sharing options on
both sides (the connection is refused when they differ). The backup checkbox only records
your acknowledgment; the fork's **Back up save now** button copies the active profile folder
into `BepInEx/SilksongCoop-save-backups/save-<profileID>-<yyyyMMdd-HHmmss>/` and keeps the
newest 5 copies.

## Build and test from source

```powershell
dotnet build SilksongCoop.sln -c Release `
  -p:ManagedDir="<game>\Hollow Knight Silksong_Data\Managed"
dotnet test tests\SilksongCoop.Tests\bin\Release\net8.0\SilksongCoop.Tests.dll
```

Additional checks: `tools\SilksongCoop.BindingCheck`, and the exe checks under
`tests\SilksongCoop.{ModSourceChecks,SolSessionChecks,WalletPumpChecks,RuntimeChecks}`.
See [docs/RELEASING.md](docs/RELEASING.md) and [docs/testing.md](docs/testing.md) for the
upstream build and release process.

## Credits and license

- Original mod: **Nirok85** and contributors — [Nirok85/silksong-coop-mod](https://github.com/Nirok85/silksong-coop-mod)
- Fork changes since 4.0.4-beta: **Mistic3131**
- License: [MIT](LICENSE) (original copyright (c) 2026 Nirok85 and contributors, retained).
- Bundled third-party components are listed in [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).

Unofficial fan mod, not affiliated with Team Cherry.
