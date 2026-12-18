# Fork changelog — coopfix series

This repository is a fork of [Nirok85/silksong-coop-mod](https://github.com/Nirok85/silksong-coop-mod)
(MIT, Copyright (c) 2026 Nirok85 and contributors).

Own work began on **2026-12-16** from the upstream **4.0.4-beta** source tree (wire protocol
v15, `docs/protocol-v15.md`). The first fork build is `4.0.4-beta-coopfix`; the series
continues through `coopfix31`, which is released as **4.1.13**. Upstream history up to
4.0.4-beta is in [CHANGELOG.md](CHANGELOG.md) and was not rewritten.

> Status of 4.1.13: builds cleanly (0 warnings / 0 errors) and passes the local test and
> check suite (xUnit 2140/2140, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 49).
> A live two-player game session has **not** been run for this build yet. It is published
> as the first public release of the fork (`v4.1.13`).

## Versions at a glance

| Fork version | Build tag | Date (2026) | Highlights |
| --- | --- | --- | --- |
| 4.1.13 | coopfix31 | 18.12 | map partner marker fix, fast travel + benches/pins/Bay locations sync (0x60), Bone Bottom churchkeeper intro skip, Moss Mother gate fix, drop "x2 loot" fix, no disconnect when loading a save from the menu |
| 4.1.12 | coopfix30 | 18.12 | code-review fixes, F8 partner call, save-backup button, auto diagnostics bundle on session end |
| 4.1.11 | coopfix29 | 18.12 | "Ally dash trail" wording, boss defeat interior sync (0x5E), toasts moved bottom-right, 9-slice corners fixed |
| 4.1.10 | coopfix28 | 18.12 | partner icons on the map, vines/suspended platforms, quest progress (0x5C), map progress (0x5D), levers, violet UI pass |
| 4.1.9 | coopfix27 | 17.12 | partner icons on the wide zone map and on the room map |
| 4.1.8 | coopfix26 | 17.12 | map `Has*Map` flags, bidirectional boss phase (0x59), BattleScene counters (0x5A), collectable stacks (0x5B) |
| 4.1.7 | coopfix25 | 17.12 | enemy drop replication (0x58), full quest snapshot for late joiners, key items in the first snapshot |
| 4.1.6 | coopfix24 | 17.12 | dynamic geo/shard drops removed when the partner picks them up |
| 4.1.5 | coopfix23 | 17.12 | room-entry catch-up for cosmetic objects, per-room cosmetic history |
| 4.1.4 | coopfix22 | 17.12 | `GrassCut` sync, bind-clip diagnostics |
| 4.1.3 | coopfix21 | 17.12 | attack/bind animations canon, alt-attack flag, up/down attack detection, review fixes |
| 4.1.2 | coopfix20 | 17.12 | explicit body clips for angled attacks and bind on the partner clone |
| 4.1.1 | coopfix19 | 17.12 | 3-player revive/spectator/HUD, FSM state alignment for regular mobs, plate catch-up |
| 4.1.0 | coopfix17-18 | 17.12 | pressure plates, collectable pickups, catch-up broadcast, 3-player map markers; version bumped 4.0.4 → 4.1.0 |
| 4.0.4-beta | coopfix10-16 | 16-17.12 | 3-player slots (P3 colour, SteamMaxPlayers 3), fixes after a 3-player test, vines/bursts/levers |
| 4.0.4-beta | coopfix2-9 | 16.12 | hook/binding fixes, desync auto-resync, enemy position correction, geo rock/breakable hit states, boss FSM relay (0x57), ability visuals, shop purchases, map marker v1, clearer Sync tab |
| 4.0.4-beta | coopfix | 16.12 | first fork build: clone facing, cutscene-room save readiness, revive through `HeroController.Respawn`, F10 window skin, deferred clone spawn, `TakeDamage` binding for game 1.1.33404 |

## 4.1.13 / coopfix31 (18.12.2026)

- **Partner marker on the map**: the wide-map clone is validated/recreated every frame and
  shown only while the wide map is on screen; tint and visibility are applied to
  `SpriteRenderer`, `tk2dSprite` and `NestedFadeGroup` icons, slot colours follow the real
  slot (P1/P2/P3); the wide position is checked for Infinity and a real `compassNode`;
  diagnostics `w0[...]` / `wideWhy`.
- **World unlock sync (`WorldUnlockSync`, 0x60)**: fast-travel station/tube flags, map
  pins/markers, encountered benches/cocoons and Bay sub-travel discovered locations are
  shared; chunked ≤1500 bytes, validated, applied monotonically under `RemoteApplyScope`
  with an immediate map refresh.
- **Bone Bottom churchkeeper intro skip**: `churchKeeperIntro`, `completedTutorial`,
  `ChurchKeeperLeftBasement` are synchronised via the dialogue-flag allow-list; when the
  flag arrives while the guest is already in Bonetown, the intro is re-armed (native `Init`)
  and an active `Weakness Scene` is driven through the native `Audio Fade → Get Up → Resume`
  chain.
- **First mini-boss door (Moss Mother, `Tut_03`)**: when `defeatedMossMother` arrives after
  the scene loaded, `DeactivateIfPlayerdataTrue` is re-checked and the arena with gates is
  deactivated; arenas with `setPDBoolOnEnd` complete through `BattleCompleted`;
  `BattleScene.StartBattle` is skipped for an already defeated boss.
- **Enemy drop "x2 loot"**: drops carry a deterministic key derived from the death entry
  (enemy key + entry index + kind + captured spawn position), so a partner pickup claim
  matches the exact replica; pending claims handle `CurrencySync` arriving before
  `EnemyDropSync`; simultaneous kills let the host roll win; collectable pickup is guarded
  against double grant.
- **Session survives loading a save from the menu**: the save scope is only observed in
  gameplay scenes (`IsCoopGameplayScene`) — the menu flow passes through `Quit_To_Menu` /
  `Opening_Sequence`, which used to seed the tracker with the stale `PlayerData` and
  disconnect a guest that joined from the menu.

## 4.1.12 / coopfix30 (18.12.2026)

Code review fixes (4 major, several minor):

- Respawnable "boss-like" enemies (arena waves, `ignorePersistence`) are no longer kept in the
  death registry; the snapshot skips and drops a dead record whose key is alive again; the
  client accepts an alive snapshot as a respawn when the local object is alive.
- Cosmetic catch-up replay is queued and paced (16 packets per tick, pauses on reliable
  backlog) instead of sending the whole room history at once.
- Pending cosmetic events are not queued again for events already in the room history;
  `FindCosmeticTarget` can include inactive objects (`SuspendedPlatformCut`); pending retries
  are capped.
- Progress polls (shared bools, map, bosses, fragments) no longer touch `PlayerData.instance`
  before a save is loaded.
- Minor: wide-map marker needs a resolved position; marker tint by real player slot; Harmony
  patches (`BossFsmHooks`, `MapHooks`) and the map marker object are removed on plugin unload;
  `QuestProgressPacket.Serialize` clamps to the array length; UTF-8 byte limits are consistent
  in validators; invalid progress entries are dropped before batching; map/boss polls respect
  `SaveSharing.Inventory` and do not copy `scenesMapped` every poll; the open map refreshes
  immediately; `SyncDiagnostics` resets between sessions and gained progress counters;
  boss-phase/battle caches are cleared on scene/save change; `docs/protocol-v15.md` documents
  the additive packets; three more boss flags added to the allowlist
  (`garmondBlackThreadDefeated`, `defeatedCoralDrillers`, `defeatedCoralDrillerSolo`).

New in the fork:

- **Call partner (F8)**: additive packet `CoopSignal` (0x5F, one byte), keybind
  `Keybinds.CallPartner` (default F8), toast on the partner's screen, send/receive cooldowns.
- **Save backup button** in F10 → SYNC: copies the active profile folder to
  `BepInEx/SilksongCoop-save-backups/save-<profileID>-<yyyyMMdd-HHmmss>/`, keeps the newest 5.
- **Auto-saved diagnostics** on session end (`[Diagnostics] AutoSaveOnSessionEnd = true`).

## 4.1.11 / coopfix29 (18.12.2026)

- "Dash trail of player 2" option renamed to "Ally dash trail" (applies to P2 cyan and P3 violet).
- Boss defeat sync for late joiners: `BossProgress` (0x5E) carries the allowlisted defeat flags
  (`defeatedBellBeast`, …) and the Silk Heart count (`silkRegenMax`), applied through
  `PlayerData.SetBool` and `HeroController.AddToMaxSilkRegen`.
- Toasts moved from the top-right to the bottom-right corner; 9-slice texture V-flip fixed so
  window, buttons, tabs, fields and toasts have correct rounded corners and gradients.

## 4.1.10 / coopfix28 (18.12.2026)

- Partner markers on the game map (`MapPartnerMarker`), including the wide zone map.
- Vines, infected bursts, suspended platform cuts, levers and pressure plates stay in sync.
- `QuestProgress` (0x5C), `MapProgress` (0x5D) and unlock hooks (`VariableExtensionsGeneric.SetVariable`).
- UI pass in the violet palette: Sync tab, status of the partner in the watermark, diagnostics
  folder button.

## 4.1.9 / coopfix27 (17.12.2026)

- Partner icons on both map screens: the wide zone map (`InventoryWideMap`) and the room map
  (`GameMap`), with a partner-slot tint.

## 4.1.8 / coopfix26 (17.12.2026)

- Map unlock flags (`Has*Map`) shared with the partner.
- Bidirectional boss phase choice: client reports its FSM phase (`BossFsmStateReport`, 0x59),
  the host adopts a client phase that is further along the PlayMaker transition graph.
- BattleScene wave counters (`BattleSceneSync`, 0x5A).
- Collectable item stacks (`CollectableStackSync`, 0x5B).

## 4.1.7 / coopfix25 (17.12.2026)

- Enemy drop replication (`EnemyDropSync`, 0x58): the killer's drop list (geo, shell shards,
  item drops) is sent to partners, who suppress their own random drops and spawn replicas.
- Late joiners receive the full quest snapshot and key items in the first inventory snapshot.

## 4.1.6 / coopfix24 (17.12.2026)

- Dynamic geo/shard drops no longer stay behind on the partner's side after one player picks
  them up (nearest same-kind drop within 5 units is bound to the claim key and removed).

## 4.1.5 / coopfix23 (17.12.2026)

- Catch-up when a partner enters the room: cosmetic state (levers, cut grass, pickups, etc.)
  and room history are replayed for them.

## 4.1.4 / coopfix22 (17.12.2026)

- `GrassCut` sync for all players; diagnostics for an unresolved bind clip.

## 4.1.3 / coopfix21 (17.12.2026)

- Attack and bind animation fixes after review: canonical clips for normal/up/down attacks,
  alt-attack flag in `ActionTriggerPacket.Parameter`, up-attack detection, down-spike and wall
  slash clips, tool throw clips.

## 4.1.2 / coopfix20 (17.12.2026)

- The partner clone plays explicit body clips for angled attacks and for the bind (heal)
  animation; bind interruption clears the held clip.

## 4.1.1 / coopfix19 (17.12.2026)

- Revive, spectator camera, HUD and the F11 snapshot work with more than one partner.
- PlayMaker FSM state alignment extended to regular mobs (longer hysteresis than bosses).
- Pressure-plate catch-up.

## 4.1.0 / coopfix17-18 (17.12.2026)

- `PersistentPressurePlate` sync, `CollectableItemPickup` sync, cosmetic catch-up broadcast
  for already activated objects of the current room, per-peer map markers for 3 players.
- Version bumped from 4.0.4 to **4.1.0**.

## 4.0.4-beta-coopfix10 … coopfix16 (16-17.12.2026)

- 3-player support: player slots (0 host, 1 P2 cyan, 2 P3 magenta), P3 colour slider, default
  `SteamMaxPlayers = 3`, deterministic slot assignment by peer id.
- Fixes after a 3-player test: generic `SceneData` hook type lookup (`PersistentItemDataCollection\`2`),
  map purchases no longer pop the map screen open on the partner, no screen shake replay after a
  boss dies, fewer false desync detections.
- Vines, breakable objects, infected bursts and levers sync.

## 4.0.4-beta-coopfix … coopfix9 (16.12.2026)

- First fork build: clone facing direction (Hornet's sprite is drawn facing left), save
  readiness in in-room cutscene rooms, revive through the game's `HeroController.Respawn()`,
  F10 window skin states fixed, deferred clone spawn (no sprite-less clone), palette-swap
  guard, `HeroController.TakeDamage` binding for game 1.1.33404.
- Auto-resync after a detected desync, enemy position correction, `GeoRock`/`Breakable` hit
  states, boss FSM event relay (0x57), partner ability visuals, multi-hit breakable feedback,
  shop purchase sync (0x34), map marker v1, clearer F10 Sync tab.

## Additive wire packets introduced by this fork

Wire protocol stays **v15**; older peers reject an unknown packet type at the frame layer and
keep the session.

| Type | Packet | Since |
| --- | --- | --- |
| `0x57` | `BossFsmEvent` | coopfix8 |
| `0x58` | `EnemyDropSync` | coopfix25 |
| `0x59` | `BossFsmStateReport` | coopfix26 |
| `0x5A` | `BattleSceneSync` | coopfix26 |
| `0x5B` | `CollectableStackSync` | coopfix26 |
| `0x5C` | `QuestProgress` | coopfix28 |
| `0x5D` | `MapProgress` | coopfix28 |
| `0x5E` | `BossProgress` | coopfix29 |
| `0x5F` | `CoopSignal` | coopfix30 |
| `0x60` | `WorldUnlockSync` | coopfix31 |

## License and credits

- Upstream mod: [Nirok85/silksong-coop-mod](https://github.com/Nirok85/silksong-coop-mod),
  MIT License, Copyright (c) 2026 Nirok85 and contributors.
- Fork changes since 4.0.4-beta: Copyright (c) 2026 Mistic3131, same MIT License (see `LICENSE`).
