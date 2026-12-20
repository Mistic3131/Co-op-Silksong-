# Fork changelog — coopfix series

This repository is a fork of [Nirok85/silksong-coop-mod](https://github.com/Nirok85/silksong-coop-mod)
(MIT, Copyright (c) 2026 Nirok85 and contributors).

Own work began on **2026-12-16** from the upstream **4.0.4-beta** source tree (wire protocol
v15, `docs/protocol-v15.md`). The first fork build is `4.0.4-beta-coopfix`; the series
continues through `coopfix35` (4.1.17, the current public release); the first public release
was **4.1.13** (coopfix31). Upstream history up to 4.0.4-beta is in
[CHANGELOG.md](CHANGELOG.md) and was not rewritten.

> Status of 4.1.13: builds cleanly (0 warnings / 0 errors) and passes the local test and
> check suite (xUnit 2140/2140, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 49).
> A live two-player game session has **not** been run for this build yet. It is published
> as the first public release of the fork (`v4.1.13`).

## Versions at a glance

| Fork version | Build tag | Date (2026) | Highlights |
| --- | --- | --- | --- |
| 4.1.31-beta (prerelease) | coopfix49 | 20.12 | every lever-like activator synced through the existing `LeverActivated` packet (action codes 12-35 + optional argument in `StateRevision` bits 8-23): unlockable props (`Open`/`Opened` of TimelineGate, ExtenderPlats, MovePlatform, CogEnergyTimeline, BounceBalloon*, skipping ones opened by a synced lever/plate/activator), `ActivatingBase`, `Trapdoor` open/close, `TempGate.SetBroken`, `PersistentActivator`, `SimpleButton`, temp/trap pressure plates, binary switcher, harpoon slide lock/ring slider, `CrankPlat`, bell shrine group/gate lock, trap bridge (incl. flip), cog cylinder, dial door bridge, boss statue lever, rosary cache hit (`SaveState`); persistent plates no longer filtered by `playerDataBool`; full item sync: Relics, MateriumCollected (Craftmetal `Tool Metal` entry), journal kills (max), memento/reelbug deposits, item-bound ints (`ToolKitUpgrades`, `ToolPouchUpgrades`, `attunement`, `QuillState`) ride `CollectableStackSync` as namespaced `@relic:`/`@materium:`/`@memento:`/`@reelbug:`/`@journal:`/`@pdint:` entries (also in the late-join snapshot); `KeyItemBools` extended by the missing collectable unique bools (`CollectedToolMetal` etc.), shop/merchant flags, `ConstructedMaterium`, `DeskPlacedRelicList`, lures and 27 fleas; `PersistentItem<int>` apply no longer requires a loaded value; unlockable `Open` depth finalizer only undoes on exception |
| 4.1.30-beta (prerelease) | coopfix48 | 20.12 | partner HP panel restyled with the shared rounded glass skin (shadow, rounded panel, accent pill, pill bars) and HP/Silk now refresh after a bench/team-wipe respawn (PlayerData.MaxHealth and HeroController.AddSilk hooks, explicit revive/bench/rebind broadcasts, dead-peers zeroed on death packets, max-health base follows, 1 Hz safety reconcile); wallet cocoon duplication fixes (unconfirmed currency journal and sequence survive a non-resumed reseed, death cocoon delta clamped to the shared wallet, pendingCocoonMoneyPool excluded and cleared, own-cocoon Spawn relay ignored, no owner replica); mask shard / silk piece single pickup (remote persistent bool now applies to items without a loaded value, duplicate pickup blocked at AddHeroInputBlocker, arrived keyed pieces consume the world object, live key-item/piece/melody bool sync + poll); levers: one-shot pulses recorded per scene and replayed (idempotent token in StateRevision), scripted lever state actions recorded for catch-up, refused cosmetic sends retried, pending lever pulses kept longer, Lever.SetActivated hook, Lever_tk2d fallback uses Open/"OPEN" |
| 4.1.29-beta (prerelease) | coopfix47 | 20.12 | live report + full code review: boss HP and phase now always follow the host (a live boss sync target is sent every snapshot tick, the client takes the host value for it even after a local hit - forceHost); the partner clone no longer lags/sinks through the floor when the sender takes damage (interpolation clock re-anchors after a hitstop, no extrapolation from a frozen/stale snapshot); review fixes: reliable-queue order on a failed send, rate-limiter leak on peer disconnect, log-redactor timeout guard, quest-sync PlayerData guard, rebind watch/win invulnerability + ShowHero parent-slash check + dispose restore, late-join cancel/reconnect keep the in-flight jump recovery, wallet-seed capture reset on resume, boss fight reset on leaving the room, cocoon catch-up retry, map marker teardown, auto-save bind throttle, transform-refusal log throttle |
| 4.1.28-beta (prerelease) | coopfix46 | 19.12 | fixes after the 4.1.27 live test: a fresh Down right after a Freed is accepted (Flags bit `DownFresh`) so the freed friend gets a new cocoon instead of being dropped by the host's grace; a freed hero gets the revive invulnerability window (2.5 s) instead of the short hit window; `ShowHero` restores only the renderers it hid (no more nail-slash meshes woken up — the frozen slash around the hero after any revive); a partner's cocoon is shown again if its object was unloaded; the late-join give-up clock pauses while the guest cannot move |
| 4.1.27-beta (prerelease) | coopfix45 | 19.12 | rollback of the 4.1.26 cocoon map markers / tint / 0x6A packet (they overlapped the partner map icon and showed wrong positions); frozen "death slash" fixed: the Rebind cocoon look no longer falls back to HeroController.heroDeathPrefab, a partner's Rebind cocoon is dropped on Expired/timeout, and leftover HeroDeathSequence bursts are swept twice a second while the hero is alive; rejected packets are now logged with their type and peer |
| 4.1.26-beta (prerelease) | coopfix44 | 19.12 | wallet cocoons are fully distinguishable: own cocoon gold, partner's blue (world replica and map); cocoon markers on the room/quick map and wide zone map placed at the exact cocoon position even in a not-loaded room (scene size relayed via additive packet 0x6A WalletCocoonExtra); own vanilla corpse markers tinted gold **— rolled back in 4.1.27** |
| 4.1.25-beta (prerelease) | coopfix43 | 19.12 | live-test fixes: room jump finishes the hero entry after the empty-gate transition (no stuck EXITING_SCENE: input, camera, FULL_DAMAGE/isInvincible and silk audio restored); revive-at-partner/bench reset FULL_DAMAGE, remove leftover death burst (HeroDeathSequence), invulnerability watchdogs; cocoon replica stripped like RebindLook and placed at marker.transform (position/rotation) |
| 4.1.24-beta (prerelease) | coopfix42 | 19.12 | wallet cocoons: catch-up Spawn accepted from any peer when the Owner is in the session, existing local cocoon adopted+announced on connect, catch-up waits for currency sharing, Spawn validated before send, break announced for the "Return Cocoon" item too (no ghost replica / no double credit); PoolAfterDeath never negative |
| 4.1.23-beta (prerelease) | coopfix41 | 19.12 | code-review fixes: teleport prompt timeout also in the same-frame answer + expired prompt notice ("Time is up..."), "no" cancels an armed move, fade-in restored even after cancel/timeout, all give-up paths report in chat, stale HostScene packets ignored; silk gain clamp fixed; shop enum-int reads + item-name consistency; Bonetown story-skip guard; rescue/boss state cleared on session reset; parser tolerates trailing punctuation |
| 4.1.22-beta (prerelease) | coopfix40 | 19.12 | the late-join teleport prompt ("Move to the host? Type yes or no in chat") now expires after 3 minutes (`PromptTimeoutSeconds = 180`): no answer in time cancels the move for the rest of the connection — a late "yes" no longer arms it; chat note "No answer — move to the host cancelled"; new connection asks again |
| 4.1.21-beta (prerelease) | coopfix39 | 19.12 | late-join teleport now asks the guest in chat first ("Move to the host? Type yes or no in chat"): `yes` (да, y, д, 1, +) arms the move, `no` (нет, n, н, 0, -) leaves the guest where it is; the answer is consumed by the mod (not broadcast as chat); reminder every 20 s while pending; `YesNoAnswerParser` in Core |
| 4.1.20-beta (prerelease) | coopfix38 | 19.12 | late-join teleport to the host now works across rooms: the host announces its scene name (`HostScenePacket` 0x69) on change and every 1.5 s, the guest moves to the host's room through the game's own `BeginSceneTransition` (empty entry gate, fade-in restored on arrival) and lands on safe ground next to the host; same preconditions/timeout as before |
| 4.1.19-beta (prerelease) | coopfix37 | 19.12 | fixes after the 4.1.18-beta two-player game: SessionFlow/Waiting Room removed (`0x64` ignored, every player loads its own save); chat command hints on "/" + command fixes (host `/set` works before a guest connects, rules reset per session, boss HP rolls back to 100%, host `rebindtime` owns the cocoon window); shared Act 1 cutscenes fixed (press steps pass validation, pending state/press queues, host priority by yielding, release/cancel applied even when also a skip state, FSM set on PlayMaker's execution stack, watchers rebuild on a packet); Spectate fixed (single `SpectatorState`, idempotent death hook, team-wipe rollback, one death path, revive confirmed after Respawn, fuller hero restore, same-room camera target, partner coordinates kept); late-join teleport to the host (waits for the opening, lands on safe ground); Act 1 story flags synced at handshake; host's already-open persistent objects announced on room seed |
| 4.1.18-beta (prerelease) | coopfix36 | 18.12 | persistent-value arrival rules ported from Silkbound (`PersistentArrivalPolicy`): an arriving lever value plays the lever's own hit (sound, animation, delayed gates), a gate value is left to its own activated lever, a live `StateChangeSequence` plays its states forward (`SetState(int)`, OnEnter events), a saved object whose FSM only checks `Activated` on load is sent along its done event one second after the value arrives (`DoneState`) |
| 4.1.17 (published) | coopfix35 | 18.12 | ability sync hook fix (`TeamCherry.SharedUtils.VariableExtensions.SetVariable` is the setter the FSM actually calls — `hasBrolly` from the guest now reaches the host) + ability polling; boss wait near the arena (`NearBoss` radius 22 for the 7 Room bosses); wave arenas (guest starts via host sync, no double `StartBattle`, wave follow, wave mobs are not treated as bosses); levers: scripted `SetActivatedInert`/`JoinedLevers` states + persistent lever replay; paid bell benches synced via `PersistentState`; bug-hunt fixes (shop tool loadout, spectator state after leaving save, wallet cocoon replica, `GateClosed` repeatable, Rebind scene hash/scene filter/restore, revive locks, cutscene pending state, bench checkpoint relay) |
| 4.1.16 (published) | coopfix34 | 18.12 | fixes after the 4.1.15 live test: Rebind cocoon — host Down carries cocoon X/Y + window (guest sees the host's cocoon), freed hero restored with ≥1 mask + 1.5 s grace, stale Down right after Freed ignored, all hero lock states cleared; lever sync built on the game's own `Lever.Hit`/`Execute` (doesNotActivate/trapdoor levers broadcast, one-shot pulses transient, `Lever_tk2d`/`BridgeLever`); guest keeps its own save slot and saves once after the session ends (guest save guard removed) |
| 4.1.15 (unreleased) | coopfix33 | 18.12 | fixes after the 4.1.14 live test: enemy position sync removed (mobs keep their own AI; boss FSM alignment only for bosses), deferred death claims for mobs accepted, pending-claim log spam fixed; desync checksum ignores delta currency (stable signature, 3 confirmations, round history); Bonetown churchkeeper collapse + weakness cutscene shared in the room |
| 4.1.14 (unreleased) | coopfix32 | 18.12 | in-game chat + host `/set` rules, boss co-op (wait for everyone in arena, HP scaling 150/200/250%, 15 Act 1 bosses, wave arenas), down-and-back in boss fights, Rebind cocoon rescue, shared wallet cocoon, shops/quest rewards once for all, Waiting Room + synced start, host auto-save, personal bench/loadout, dress colour + name tags, Act 1 shared cutscenes, personal rides; F8 partner ping removed; shared story flags; power resilience (null guards around optional systems) |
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

## 4.1.31-beta / coopfix49 (20.12.2026, beta prerelease)

Follow-up to the 4.1.30 request "every lever and every pickup item must be synced": the
non-lever activators and all item containers that were still missing. Protocol v15 unchanged
(no new packets: activator actions reuse `WorldEventType.LeverActivated` with action codes
12-35 in the low byte of `StateRevision` and an optional 16-bit argument in bits 8-23;
item containers reuse `CollectableStackSync` with namespaced item names).
Build 0 warnings / 0 errors, xUnit 2727/2727, BindingCheck 64/7, exe checks 55 / 8/8 / 36/36 / 50.

Generic world activators (`WorldEventPacket`, `WorldSyncHooks`, `EnemySyncController.World`):
- New action codes `UnlockableOpenRevision` 12 … `BossStatueLeverToggleRevision` 35,
  `EncodeWorldActionRevision(code, arg)`, `WorldActionArg`; `IsLeverStateAction` accepts the
  whole range. Lasting states are recorded per object/scene (`_leverStateActions`) for room
  catch-up; transient presses/hits are sent live only.
- `InstallUnlockableOpenHooks`: one shared prefix/postfix/finalizer on every concrete
  `UnlockablePropBase` subclass that declares `Open()` (TimelineGate, ExtenderPlatsController,
  MovePlatform, CogEnergyTimeline, BounceBalloon, BounceBalloonCrane; `Gate` and `BellBench`
  keep their own channels). Open() calls that come from a lever/plate/activator connected to
  the prop (`unlockables` / `connectedGates`) are skipped so the owner event is not replayed
  twice; nested Opens are collapsed by depth; the finalizer decrements only on exception.
- `ActivatingBase.SetActive`, `Trapdoor.InternalOpenDoor` / `CloseDoorCustom`,
  `TempGate.SetBroken`, `PersistentActivator.Activate` (+ immediate `SaveState`),
  `SimpleButton.SetDepressed` / `UnlockActivate`, `TempPressurePlate.Activate` / `Raised`,
  `PressurePlateBinarySwitcher.Toggle`, `TrapPressurePlate.OnInsideStateChanged`,
  `HarpoonRingSlideLock.HeroOnRing`, `HarpoonRingSlider.ActivateRing`, `CrankPlat.DoHit` /
  `SetComplete`, `BellShrineTuningForkGroup.DoActivation` / `DoCompletion`,
  `BellShrineGateLock.StartedPlaying` / `StoppedPlaying`, `TrapBridge.Open`,
  `TrapBridgeFlip.ReportOpened`, `CogCylinderPuzzle.SetComplete`,
  `DialDoorBridge.OnLeverHitDelayed`, `BossStatueLever.OnTriggerEnter2D` (statue toggle),
  `RosaryCache.Hit` (calls `SaveState` so the int persistent channel carries the hit state).
- `PostfixPersistentPressurePlateActivate` broadcasts for both plate variants (no
  `playerDataBool` filter).
- `TryApplyPersistentState` Int branch no longer requires `HasLoadedValue` for a found
  `PersistentIntItem` (same as the Bool branch since 4.1.30).

Item containers and pickup items (`SharedSaveBoolPolicy`, `CollectableContainerHooks`,
`InventoryApplicationCoordinator`, `SilksongCoopPlugin.GameBindings`):
- `KeyItemBools` extended by 57 verified `PlayerData` bools: the collectable unique bools
  (`CollectedToolMetal` — Craftmetal "Tool Metal"/«руда», `CollectedCommonSpine`,
  `CollectedMementoGrey`, `CollectedMementoSprintmaster`, `collectedGiantGullRemains`,
  `collectedPirateLodestone`, `collectedBayKelpPsalmCylinder`, `CompletedRedMemory`),
  `ConstructedMaterium`, `DeskPlacedRelicList`, `HasLocketLure`, `hasLavaLure`, the
  merchant/shop flags (`MerchantEnclave*`, `Purchased*`/`purchased*` 19 names) and 27
  `SavedFlea_*` fleas. Existing poll (`PollSharedBools`, 0.25 s), `SetBool` hook, live
  `ItemUnlockPacket(KeyItem)` and the late-join snapshot now carry them; this stops the
  partner's `CollectableItemBasic.CanGetMore()` from allowing a second pickup of Craftmetal
  and unlocks Materium entries gated on those bools.
- New `CollectableContainerHooks.Install(harmony)` (called from `GameBindings`):
  - `SerializableNamedList<…>.SetData` of `CollectableRelicsData` → `@relic:<name>` mask
    (bit0 IsCollected, bit1 IsDeposited, bit2 HasSeenInRelicBoard);
  - `MateriumItemsData.SetData` → `@materium:<name>` (bit0 IsCollected, bit1 HasSeen);
  - `BasicCollectionBoardData.SetData` → `@memento:<name>` / `@reelbug:<name>` (reference
    check against `PlayerData.MementosDeposited` / `ReelbugsDeposited`, bit0 IsDeposited,
    bit1 HasSeen);
  - `EnemyJournalKillData.RecordKillData` → `@journal:<name>` = Kills;
  - `PlayerData.SetInt` for `ToolKitUpgrades`, `ToolPouchUpgrades`, `attunement`,
    `QuillState` → `@pdint:<name>`.
- `ProcessRemoteCollectableStack` routes `@…` entries to `TryApplyNamespacedItemEntry`
  (Relics, MateriumCollected, both deposit boards, journal kills raised with max(), allowlisted
  ints via reflection); unknown `@…` namespaces are consumed, ordinary names still go to
  `PlayerData.Collectables`. One over-long name would fail validation, so senders skip names
  that exceed 64 chars.
- `TrySendCollectableStacks` (late-join snapshot) appends the container entries with
  `AppendItemContainerSnapshot`.
- WalletPumpChecks gained coordinator-level tests for namespaced apply, the snapshot and edge
  cases; `CoopFix49Tests.cs` adds source/contract guards; `SharedSaveBoolPolicyTests` and
  `LeverSyncTests` updated. `PluginShim.cs` in WalletPumpChecks gained the container stubs and
  the four int fields.
- Not taken: `Collectables.AmountWhileHidden`/`IsSeenMask` (still needs a wire change of
  `CollectableStackSync`), `Journal.HasBeenSeen` (cosmetic "new" dot), `seenMateriumMsg`/
  `seenJournalMsg`/`HasSeenGeo*` popup flags, `ToolLiquids`/equip loadout, `mossBerryValueList`,
  `Breakable`-spawned ore drops (the node break itself is already synced; the unique bool and
  stack now match).

## 4.1.30-beta / coopfix48 (20.12.2026, beta prerelease)

Fixes after the 4.1.29 live report: partner HP panel style and stale HP, duplicated money after
a wallet cocoon break, a mask shard picked up twice (host + client), and levers that were not
synced (first lever in Greymoor). Protocol v15 unchanged (no new packets; additive fields only
inside the existing `StateRevision` of lever `WorldEvent` packets).
Build 0 warnings / 0 errors, xUnit 2663/2663, BindingCheck 64/7, exe checks 55 / 8/8 / 33/33 / 50.
Published as GitHub prerelease v4.1.30-beta.

Partner HP panel (top right) now uses the mod skin: rounded glass card (`SilksongSkin.DrawPanel`),
soft shadow, left accent pill, pill-shaped HP/Silk bars, 220x92 metrics, 12-13 px text — the same
surface as the F10 window cards and toasts (violet palette, transparent background).

Partner HP no longer sticks at an old value after a death + respawn:
- `HeroVitalsHooks.PostfixMaxHealth`: the respawn refill goes through `PlayerData.MaxHealth()`
  (never `HeroController.AddHealth`), so the restored HP was never broadcast; it is now.
- `HeroVitalsHooks.PostfixAddSilk` + 1 Hz reconcile in `VitalsSyncManager`: Silk gains and any
  missed health/silk change reach the partner (death resets silk to 0).
- `OnBenchRespawnCompleted` no longer broadcasts the still-zero HP from `ReadyForRespawn`.
- Revive at partner / Rebind free / bench: explicit health broadcast after the restore and after
  the direct-write fallback; `PostfixAddHealth` skips a swallowed call (`__runOriginal`).
- `OnLocalMaxHealthUpgrade(newMax, currentHealth)`: the upgrade broadcasts the real restored HP
  instead of the stale cached one; `OnSharedMaxHealthChanged` also raises `maxHealthBase`
  (respawn resets `maxHealth` from the base).
- Downed hero (spectator, Rebind down, fight watch) sends 0 HP; a death packet from the partner
  zeroes their displayed HP/Silk (`VitalsSyncService.MarkRemotePeerDead`).

Shared wallet / cocoon duplication (e.g. 2880 -> 5762 after a break):
- `PeerHandshakeCoordinator`: on a non-resumed reseed a client keeps its unconfirmed currency
  journal (`ResetCurrencyJournal(keepPending: true)`) and its local sequence
  (`CarryLocalCurrencySequence`), so the host seed folds the pending death debit into the wallet
  (`ApplyWalletSeed(pendingLocal)`) instead of restoring the pre-death amount while the cocoon
  still holds it; the pending packets are re-sent once the peer is enabled.
- `WalletCocoonController.OnLocalDeathStep` clamps the wallet part to the shared balance and
  excludes/does not re-add `HeroController.pendingCocoonMoneyPool`; the delta uses the clamped
  amount.
- `ClearLocalCocoonFields` clears `pendingCocoonMoneyPool` and `PendingCocoonBreak` (a prepared
  Return Cocoon item could pay the same cocoon twice).
- The owner ignores a Spawn for its own cocoon relayed by a peer and never builds a mod replica
  of its own cocoon; catch-up sends skip the peer's own entry.

Mask shard (heart piece) and items:
- `TryApplyPersistentState` Bool applies to a `PersistentBoolItem` that has `HasLoadedValue ==
  false` (a shard room the guest has never collected): the host's `true` reached nobody before.
- `FragmentHooks`: a pickup whose persistent key is already known collected is blocked at
  `AddHeroInputBlocker` (piece marked collected, saved, broadcast; object switched off, no input
  blocker added); an arrived keyed piece consumes the matching world object
  (`FragmentPickupConsumer`).
- Key/item/mask-piece/melody bools (`SharedSaveBoolPolicy.KeyItemBools`, +25 flags) are now sent
  live as `ItemCategory.KeyItem` and polled every 0.25 s like abilities (were snapshot-only).

Levers (Greymoor «Мрачная топь» and similar):
- One-shot pulses (`Lever.doesNotActivate` — every `Lever` in greymoor_02/06/07/15/15b/16/20c)
  never set `activated` and were lost when the peer was not in the room. Pulses are now recorded
  per scene+object (`_leverPulses`), replayed in room catch-up and per-peer room replay, cached
  as pending (up to 40 attempts instead of 3), and carry a per-origin token in the upper bits of
  `StateRevision` (`EncodeLeverPulseRevision`) so replays are applied once
  (`_appliedLeverPulseTokens`).
- Scripted lever state actions (`SetActivatedInert*`, `JoinedLevers` group methods) are recorded
  and replayed the same way; a refused cosmetic send is retried through `_cosmeticReplay` with
  its `StateRevision` preserved.
- `Lever.SetActivated(bool)` is hooked (`PostfixLeverSetActivated`, revision
  `LeverSetActivatedRevision = 11`, skipped for `fromStart` / hit / group calls) and replayed via
  `SetActivated()` in `RemoteApplyScope`.
- `Lever_tk2d` fallback now mirrors `Execute()`: `Open()` + `"OPEN"` (was `Opened()` + "ACTIVATE").

Not taken (needs live data / separate design): generic unhooked activators (`Trapdoor.*` called
from FSMs, `TempGate`, `TimelineGate`, `HitResponse`, `BossStatueLever`, `Bubble*`, `SimpleButton`,
`CrankPlat`, …), bell shrines (`BellShrineTuningFork*` / `BellShrineGateLock`),
`PersistentPressurePlate` non-playerDataBool variant, `CollectableStackSync` hidden/seen fields
(wire format change), Relics / Materium / Journal containers, resetting `_cosmeticHistory` on
`JoinedLevers.ResetLevers`, and the theoretical case where the host already applied a guest
debit whose receipt was lost (guest would fold it once more after the reseed).

## 4.1.29-beta / coopfix47 (20.12.2026, beta prerelease)

Live report fixes on top of 4.1.28 plus the full code-review pass. Protocol v15 unchanged.
Build 0 warnings / 0 errors, xUnit 2625/2625, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 50.
Published as GitHub prerelease v4.1.29-beta.

Boss HP and phase did not follow the host (mobs synced, bosses did not):
- `EnemySyncController.SendSnapshot`: a live boss sync target (`IsBossSyncTarget`) is now put
  into EVERY snapshot tick (4 Hz) regardless of the change-driven policy. A host-scaled boss
  (hp == initHp after the 150% scaling) fell out of `EnemySnapshotSendPolicy.ShouldSend`, so
  its HP and FSM state hash were sent at most once; the client's 0.5 s alignment hysteresis
  needs repeated hashes. With the repeated boss state hash the client's boss phase follows
  the host again and `TrackBossState` can complete its alignment.
- `EnemySyncService.TryAcceptSnapshot(..., forceHost)`: for a boss sync target the client takes
  the host's HP as is even when a local hit was applied more recently than the previous
  snapshot (`LastLocalHitOrder > LastSnapshotOrder`). That ordering rule kept the local,
  lower HP and rejected the host snapshot, so a boss the client had hit stayed on the
  client's value. A boss now follows the host's HP bar and phase absolutely (timestamp
  ordering and the death/respawn rules are unchanged).

Partner clone lagged and sank through the floor when the partner took damage (visual only):
- `InterpolationClock.FrozenReanchorThresholdMs` lowered 250 -> 80 ms and the clone's
  `senderClockFrozen` window 0.3 -> 0.1 s: the hitstop on damage freezes the sender's game
  clock, timestamps repeat, and the old thresholds left the mapping behind by the hitstop
  length on every hit (the clone then extrapolated with gravity until it drifted a full
  second and re-anchored with a visible snap).
- `RemotePlayerController.Update` no longer extrapolates from a newest snapshot older than
  300 ms (hazard respawn sends no transforms): the clone holds the last position instead of
  0.25 s of gravity pulling it through the floor and popping it back.

Code review fixes (second pass):
- Reliable queue keeps its order when a send fails (peek, dequeue only on success; re-queueing
  the head at the tail let later packets overtake it).
- UDP transport: rate-limiter bucket removed on a peer-initiated Disconnect (leak).
- LogRedactor: RegexMatchTimeoutException is caught per line (a slow line no longer kills the
  whole log tail of the diagnostics bundle).
- QuestStatePacket.Serialize clamps Count to the array length / null-safe.
- QuestStateSyncManager: `PlayerData.HasInstance` instead of touching `PlayerData.instance`
  before a save is loaded (the getter creates a default save as a side effect).
- VitalsSyncService.InitializeState(preserveWallet: true) resets the wallet-seed capture
  (stale WalletSeedOverflow disconnected a resumed connection on every retry).
- SharedSkip.Received only restarts the hold window when the skip count advances.
- RebindCoordinator: ComeBackFromWatch/RiseForWin set `_restoredAt` and start the restore
  invulnerability; ShowHero matches the slash component in parents and drops a stale hidden
  record; Dispose restores a cocoon-held hero; OnSessionStarted hides the self cocoon look
  and clears the one-shot bypass; ResetHooksStatics clears the static hidden-renderer record.
- ReviveLifecycleCoordinator.OnBenchRespawnCompleted guards `hero.cState`.
- LateJoinTeleport: a "no" during an in-flight room jump no longer clears `_fadeInPending`
  (the hero would stay in EXITING_SCENE); jump recovery runs before the disconnected early
  return and reconnect does not drop an in-flight jump.
- BossCoopService: leaving the fight's room resets CoopBossFight; NotifyStartedOnce keeps the
  service's own fight tracking in step.
- WalletCocoonController: a peer is marked caught up only after every catch-up Spawn was
  accepted by the transport.
- MapPartnerMarker: OnDestroy destroys the scene markers too.
- HostAutoSave: failed save-event binding is retried at most every 30 s and warned once.
- NetworkOrchestrator: refused transform logs throttled to one per second.

Tests: new `CoopFix47Tests` +9 (forceHost boss snapshot, timestamp ordering, host boss
emission source guards, hitstop re-anchor, clone stale-snapshot guard, watch/win restore
grace, dispose/ShowHero/parent-slash guards, late-join cancel guard, review-fix source guards).

## 4.1.28-beta / coopfix46 (19.12.2026, beta prerelease)

Fixes after the 4.1.27 live test (host and guest logs, 19.12 ~18:20–18:34). Protocol v15,
additive only: the Down packet uses the already reserved `Flags` byte (bit 0x01).
Build 0 warnings / 0 errors, xUnit 2616/2616, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 50.
Published as GitHub prerelease v4.1.28-beta.

Boss fight / wave revives kept looping (freed → down again → host dropped the down):
- The host log showed "ignored a Down from player … right after their Freed" right after
  each "freed them (heal 3)" (Fourth Chorus, Room_CrowCourt waves), and the guest was left
  downed without a cocoon the host could see. Now a Down carries
  `RebindCocoonFlags.DownFresh` (Flags bit 0x01) on the first send from `GoDown`; its
  one-second retries do not. The host accepts a fresh down even inside the 1.5 s restore
  grace (`RebindRule.IgnoreDownAfterFreed`) and drops only a retry of the old down; the
  accepted Down news keeps the bit so the other peer shows the new cocoon too.
- A freed hero now gets the configured revive invulnerability (default 2.5 s,
  `RebindRule.RestoreInvulnerability`, never less than the game's own `INVUL_TIME`) instead
  of the short hit window — in the middle of a fight the friend was cut down again before
  they could move and opened another cocoon at once.

Frozen slash around the hero after any revive (the real source):
- `RebindCoordinator.ShowHero` used to switch on every renderer in the hero's children when
  the held hero came back. That woke the nail-slash meshes (`NailSlash.mesh`, disabled by
  the game while idle): a frozen white slash stuck to the hero wherever the revive happened.
  Hiding now records the renderers that were actually on, and showing switches back only
  those (attack slashes are never restored); with no record (hero rebuilt by a scene reload)
  only the body `MeshRenderer` is enabled, as the game's own `Respawn` does.

A partner's cocoon not shown:
- `RebindLook.IsShowing` + `TickRemoteCocoons`: when the cocoon object was unloaded (room
  reload) while `Visible` stayed true, the cocoon never came back. The look is re-shown now
  (throttled to twice a second).

Late-join teleport "not always":
- the 3-minute give-up clock now pauses while the guest is in no state to move (dead,
  downed, watching, in a cutscene, transitioning, no input) instead of cancelling a move
  the guest had already accepted (`LateJoinTeleport.PauseGiveUpWhileBlocked`).

Tests: new `RebindBossReviveTests` +8 (fresh-down rule, restore invulnerability, packet
flag round-trip, source guards for ShowHero, the fresh-down host path, the invulnerability
window, the cocoon re-show, the late-join clock).

## 4.1.27-beta / coopfix45 (19.12.2026, beta prerelease)

Fixes after the 4.1.26 live test. Protocol v15; the 4.1.26 additive packet `0x6A` and the
map/tint changes are removed (back to the 4.1.25 tree).
Build 0 warnings / 0 errors, xUnit 2608/2608, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 50.
Published as GitHub prerelease v4.1.27-beta.

Rollback of 4.1.26 cocoon map markers and colours:
- Removed `UI/MapCocoonMarker.cs`, the `WalletCocoonExtra` packet (0x6A), the scene-size
  fields on `WalletCocoonState` and the gold/blue tint in `WalletCocoonController`. The
  cloned compass (Hornet-head) icons covered the partner's map icon, were taken for the
  partner marker and were misplaced on the wide map; `MapPartnerMarker` is back to its
  4.1.25 behaviour (partner icons only, no cocoon marker on the map).

Frozen white/yellow "death slash" (4.1.26 photo report):
- `RebindLook.CopyCocoon` no longer falls back to `HeroController.heroDeathPrefab`: that
  prefab is the death-slash burst, not a cocoon. It was copied as a "cocoon" for a downed
  partner and stayed frozen where the partner went down (the guest's view in Bone_East_14).
  The corpse prefab is now looked up through every loaded `CustomSceneManager`; without it
  the procedural cocoon disc is drawn.
- A partner's Rebind cocoon is now also dropped when its window is over: the guest handles
  `RebindCocoonKind.Expired` news (previously only host-side packets were applied, so an
  expired cocoon could stay), `ApplyNewsLocally` handles `Expired` news, and
  `TickRemoteCocoons` forgets a remote cocoon whose window passed by 10 s away from a
  pending rescue (`RebindRooms.IsRescueUnderWay`).
- `ReviveLifecycleCoordinator.TickStaleDeathEffects` (twice a second in `Update`) removes
  any `HeroDeathSequence` left in the room while the local hero is alive (not dead, not
  spectating, not downed) — covers in-place revives, suppressed deaths and late leftovers.

Diagnostics:
- `IncomingPacketRouter` logs the first three rejected packets of each type as
  `[IncomingPacketRouter] rejected packet 0xNN (Type) from peer N len=…`, so the
  diagnostics "Rejected" counter can be traced to a packet type and peer.

Tests: `RebindCocoonTests` +6 (IsRescueUnderWay, Expired handling, no death-prefab fallback,
rollback guards, death-slash sweep, rejected-packet logging).

## 4.1.26-beta / coopfix44 (19.12.2026, beta prerelease)

> Rolled back in 4.1.27-beta: the map markers, the colours and the 0x6A packet described
> below were removed after the live test (see 4.1.27).

Wallet-cocoon visibility pass (follow-up to 4.1.24/4.1.25): how cocoons look for every
player, and where they are on the map. Protocol v15, additive packet `0x6A`
`WalletCocoonExtra` (old peers simply ignore it).
Build 0 warnings / 0 errors, xUnit 2608/2608, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 50.
Published as GitHub prerelease v4.1.26-beta.

Colours (own vs partner):
- Own cocoon is warm gold `OwnCocoonColor` (1.00, 0.84, 0.35), a partner's cocoon is cool
  blue `FriendCocoonColor` (0.55, 0.70, 1.00). The colour is applied to the look-only replica
  and to the game's own cocoon prefab in the room (`ApplyCocoonTint`, tk2d sprites and
  SpriteRenderers), so two cocoons in one room are told apart at a glance.

Map markers (`UI/MapCocoonMarker`, own `MonoBehaviour`; `MapPartnerMarker` untouched):
- Partner cocoons get a marker on the room / quick map (`GameMap`) and on the wide zone
  map (`InventoryWideMap`): clones of the map compass icon tinted blue, shown only when
  the map is open, the room is visible and the point is inside the viewport.
- Own cocoon: the game already draws its corpse markers (`GameMap.shadeMarker`,
  `InventoryWideMap.corpseIcon`); the mod tints them gold while the local cocoon exists
  and restores the original colours when it is gone or the map closes.
- Exact position in a room that is not loaded locally: the owner sends the death room's
  tilemap size (`PlayerData.HeroDeathSceneSize`) in `WalletCocoonExtra` (owner, cocoon id,
  scene width/height), stored on the cocoon entry (`WalletCocoonState.ApplySceneSize`).
  In the local room `GameMap.GetMapPosition` is used with the live room object; in another
  room `GetSceneInfo` / the room index + scene size reproduce the vanilla
  `GameMap.GetCorpsePosition` maths. On the wide map the world point is resolved through
  the room's bounds (`GetPositionLocalBounds` / `GetClosestNodePosLocalBounds`).
- Marker sprites are forced visible (fade groups) and follow the map's sorting layer.

Core: `PacketType.WalletCocoonExtra = 0x6A`, `PacketHeader` extended-type list,
`WalletCocoonState` keeps `SceneWidth/SceneHeight` per entry (validated 0 < size <= 100000).
Tests: `WalletCocoonExtraAndMapTests` (packet round-trip/validation, state scene size,
source guards for the marker and colours).

## 4.1.25-beta / coopfix43 (19.12.2026, beta prerelease)

Live-test fixes after the 4.1.24 two-client run. Protocol v15 (no new packets).
Build 0 warnings / 0 errors, xUnit 2602/2602, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 50.
Published as GitHub prerelease v4.1.25-beta.

Room jump (LateJoinTeleport):
- The jump to the host's room uses an empty EntryGateName; GameManager.EnterHero() then
  takes its "no gate" branch, which calls only GameManager.FinishedEnteringScene() and
  never HeroController.FinishedEnteringScene(). The hero stayed in HeroTransitionState.
  EXITING_SCENE with cState.transitioning = true, DamageMode.NO_DAMAGE
  (playerData.isInvincible = true), no input, camera not positioned and SilkSpool audio
  stopped by BeginSceneTransition — off-screen and frozen (and invulnerable, no sounds).
- After the room has loaded (same place where FadeSceneIn is issued) the mod now completes
  the hero's own entry: SendHeroInPosition(false) -> FinishedEnteringScene(true,false) ->
  SilkSpool.ResumeSilkAudio() -> hero.UnPause() if paused, before the fade-in. Input,
  camera positioning, FULL_DAMAGE and audio come back, and the placement next to the host
  (ground prober) runs on the next tick.

Revive-at-partner / freed cocoon:
- TryReviveAtPartner now resets DamageMode.FULL_DAMAGE after spectator mode's NO_DAMAGE;
  Respawn() clears playerData.isInvincible but not the damage mode field.
- ReviveInvulnerabilityRoutine always restores invulnerable = false, recoiling = false and
  DamageMode.FULL_DAMAGE in a finally block, and a watchdog in Update() clears a stuck
  revive invulnerability window (flag set, routine lost) after duration + 3 s.
- RebindCoordinator.StartInvulnerable has its own watchdog: if the game's Invulnerable()
  coroutine on the hero is lost (hero reloaded mid-window) so cState.invulnerable stays
  true and hazardInvulnRoutine non-null, it clears the flag, stops InvulnerablePulse and
  nulls hazardInvulnRoutine once INVUL_TIME + 3 s passed.
- OnBenchRespawnCompleted restores FULL_DAMAGE and unpauses hero audio as well; Restore
  (freed) unpauses hero audio if paused.
- Leftover death burst: HeroController.Die() spawns heroDeathPrefab (HeroDeathSequence),
  which normally disappears with the scene reload; an in-room revive/Respawn does not
  unload the room. DestroyLeftoverDeathEffects() removes all HeroDeathSequence objects
  after Respawn (revive at partner), on bench respawn completion and on Rebind Restore —
  no more frozen white/yellow "slash" effect at the death spot.

Wallet cocoon replica:
- PrepareLookOnly now strips the clone like RebindLook.CopyCocoon (DestroyImmediate of
  every component except Transform, MeshFilter, tk2dBaseSprite, tk2dSpriteAnimator,
  Animator and non-particle Renderers) instead of only disabling MonoBehaviours.
- Position/rotation: the replica is placed at marker.transform.position and takes the
  marker's rotation (as HeroCorpseMarkerFollow does for the game's own cocoon) instead of
  marker.Position, which adds cocoonOffset.

Tests: new LiveTestFixTests (source guards for all four areas); xUnit 2602/2602.
## 4.1.24-beta / coopfix42 (19.12.2026, beta prerelease)

Shared wallet cocoon visibility and break-flow fixes. Protocol v15 (no new packets).
Build 0 warnings / 0 errors, xUnit 2598/2598, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 50.
Published as GitHub prerelease v4.1.24-beta.

Wallet cocoon (0x66):
- A Spawn packet repeated by a peer (late-join catch-up, reconnect) is now accepted when
  the packet's Owner is part of the session (own peer or any peer in RemotePeerIds), not
  only when it comes directly from the Owner. Before, catch-up Spawn about a third
  player's cocoon — or about the reconnecting player's own cocoon — was dropped, so
  teammates could miss each other's cocoons.
- Existing local cocoon: at the start of a session (once per connection, once the save is
  ready) the controller reads PlayerData.HeroCorpseScene / HeroCorpseMoneyPool /
  HeroCorpseMarkerGuid / HeroDeathScenePos and, if an unbroken cocoon is saved from
  single-player or an earlier session, registers it and announces it to partners
  ("Announcing existing local cocoon"). It then shows for everyone and can be broken by
  anyone, with the money returning to the shared wallet.
- Catch-up Spawns are sent only after currency sharing with that peer is live
  (HandshakeCoordinator.CanShareWith(peer, SaveSharing.Currency)) and every packet is
  validated before sending, so a Spawn sent into a half-open handshake is no longer lost
  for good.
- Breaking a cocoon with the "Return Cocoon" item (UseTypes.ReturnCocoon calls
  PrepareCocoonBreak — clearing HeroCorpseScene — before CocoonBroken) now announces the
  break: CocoonBrokenPrefix no longer requires HeroCorpseScene to be non-empty and uses
  HasLocalCocoon(). Before, partners kept a ghost replica that could be "broken" later
  and credit the shared wallet a second time (money duplication); now the ghost and the
  double credit are gone.
- WalletCocoonRule.PoolAfterDeath clamps a negative maxAmount to zero.

Tests: new WalletCocoonAndWalletFixTests (PoolAfterDeath boundary, source guards for the
new acceptance/adoption/ready-gate/break-hook behaviour).
## 4.1.23-beta / coopfix41 (19.12.2026, beta prerelease)

Code review and polish pass over the 4.1.22 tree. Protocol v15 (no new packets). Build
0 warnings / 0 errors, xUnit 2594/2594, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 50.
Published as GitHub prerelease v4.1.23-beta.

Late-join teleport prompt:
- The 3-minute deadline is now enforced in the chat-input path too (a "yes" typed in the
  same frame the window ends cannot arm the move): both the Tick and TryHandleChatInput
  go through ExpirePromptIfDue.
- After the deadline the guest enters a dedicated PromptExpired stage: a late "yes"/"no"
  is consumed locally with the notice "Time is up — move to the host cancelled" instead of
  being broadcast to the partner as chat; the move remains impossible for the connection.
- While the move is Armed, "no" cancels it ("Staying where you are"); a repeated "yes" is
  swallowed locally.
- The fade-in after our own scene jump is restored even if the move was cancelled or timed
  out while the transition was in flight (previously a black screen until reconnect).
- Every give-up path (Armed timeout, MaxSceneJumps, repeated scene-jump failures) reports
  "Could not move to the host — cancelled" in chat; failed jumps are counted separately
  and throttled.
- Unreliable HostScene packets are sequence-checked so a reordered old-room announcement
  cannot throw the guest back; host send failures are throttled to one retry per 1.5 s.
- YesNoAnswerParser accepts trailing punctuation ("да!", "нет.", "yes?", "no,").
- Tests: TeleportPrompt_CancelsAfterThreeMinutesWithoutAnswer updated,
  TeleportPrompt_LateAnswerIsConsumedWithNoticeAndArmedNoCancels, parser cases.

Core / Mod fixes:
- VitalsSyncService.OnLocalSilkGained compared silk units with the spool count (clamped
  silk to 9 with 2 spools); now Math.Max(0, newSilk) like OnLocalSilkUsed (test added).
- ShopHooks reads numeric PlayerData flags through TryReadPlayerInt (PlayerData.GetInt
  unboxes enums directly and threw on BellhomePaintColours; -9999 sentinel filtered for
  extra ints too) and only sets ItemName for ToolItem/CollectableItem so a None-kind
  packet is never rejected by the validator.
- StorySkipHooks: a running Bonetown cutscene (TrySkipBonetownStory returns false) now
  stops the Weakness Scene handling for that flag, and the Bonetown path does not run
  CancelWeaknessForFlag twice for churchKeeperIntro.
- RebindCoordinator.OnSessionReset clears an unfinished rescue (_rescuing/_heal/_bindDone)
  even when no local down/watch was active, so AddHealth is not swallowed next session.
- BossCoopService resets leftover boss-fight state (active key, synced percent, peers,
  scaled HP, CoopBossFight) whenever the session is not connected.
- Tests: CodeReviewFixTests (silk gain, shop reads/name, story-skip guard, session reset).
## 4.1.22-beta / coopfix40 (19.12.2026, beta prerelease)

Follow-up to 4.1.21-beta: the late-join teleport question has a time limit. Protocol v15
(no new packets). Build 0 warnings / 0 errors, xUnit 2583/2583, BindingCheck 61/7, exe
checks 54 / 8/8 / 33/33 / 50. Published as GitHub prerelease v4.1.22-beta.

- The "Move to the host? Type yes or no in chat" prompt (asked once per connection after
  the save/opening is ready) expires after 3 minutes (PromptTimeoutSeconds = 180). If no
  answer arrives, the stage becomes Done, the chat gets "No answer — move to the host
  cancelled", reminders stop and the teleport is no longer possible for this connection:
  TryHandleChatInput only accepts answers while the prompt is Pending, so a late "yes"
  goes through as an ordinary chat message and does not arm the move.
- Answering "no" (or "yes" before the limit) behaves exactly as in 4.1.21-beta; a new
  connection/session resets the state and asks again.
- Test: TeleportPrompt_CancelsAfterThreeMinutesWithoutAnswer (timeout constant, start
  time, cancellation log/text, late answer gate); xUnit 2583/2583.
## 4.1.21-beta / coopfix39 (19.12.2026, beta prerelease)

Follow-up to 4.1.20-beta: the late-join teleport no longer moves the guest silently — the
chat asks first and only a "yes" moves. Protocol v15 (no new packets). Build 0 warnings /
0 errors, xUnit 2582/2582, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 50. Published
as GitHub prerelease v4.1.21-beta.

- **Chat prompt on join**: once the guest has loaded its save (and, for a new save, the
  opening/first cinematics are over), the chat asks "Move to the host? Type yes or no in
  chat" (reminded every 20 s while unanswered). The teleport is armed only by "yes"
  (yes/y/да/д/1/+); "no" (no/n/нет/н/0/-) leaves the guest at its original position for the
  rest of the session. Any other line is an ordinary chat message.
- The answer is consumed locally by the mod (LateJoinTeleport.TryHandleChatInput called
  from ChatService.OnLocalSubmit before the chat send) and is not broadcast as a player
  message; system replies "Moving to the host..." / "Staying where you are".
- After "yes" the previous behaviour applies unchanged: same room -> safe ground next to
  the host; another room -> game scene transition to the host's scene (HostScene 0x69) and
  then the placement; waits for cutscenes/transitions/dead/downed/spectator, 180 s timeout,
  at most 8 room jumps.
- Core: YesNoAnswerParser (YesNoAnswer.None/Yes/No); tests for the parser and wiring.
## 4.1.20-beta / coopfix38 (19.12.2026, beta prerelease)

Follow-up to 4.1.19-beta: the late-join teleport now moves the guest to the host in any
case, not only when both are already in the same room. Additive packet HostScene (0x69),
protocol stays v15. Build 0 warnings / 0 errors, xUnit 2560/2560, BindingCheck 61/7,
exe checks 54 / 8/8 / 33/33 / 50. Published as GitHub prerelease v4.1.20-beta.

- **Host scene announcement**: the host sends HostScenePacket (its current gameplay scene
  name; ASCII letters/digits/underscore only, validated) to all peers when the room changes
  and as a 1.5 s keep-alive while connected, ready and in GameState.PLAYING. A guest stores
  it only from its host peer (fresh for 4 s).
- **Cross-room teleport**: when the host is in another scene, the guest starts the game's own
  GameManager.BeginSceneTransition with the host's scene (EntryGateName empty, EntrySkip,
  AlwaysUnloadUnusedAssets, Default visualization). On arrival the mod calls
  GameManager.FadeSceneIn() once (an empty entry gate skips the fade-in), then with the host
  in the same room places the hero on safe ground next to the host exactly as before
  (GroundProber.TryFindSafeGround, body velocity zeroed, camera repositioned, chat note).
- Same preconditions as before: the move waits for the opening (Opening_Sequence*),
  cutscenes, scene transitions, an unready host, the guest being dead/downed/watching/in
  spectator mode, or the hero not in control; cooldown 3 s between room jumps, at most 8
  jumps, overall timeout 180 s. A host that changes rooms resends its new scene and the guest
  follows on the next tick.
- LateJoinTeleport.Install()/Uninstall() register/unregister the 0x69 handler from the
  plugin startup/teardown.
- Tests: LateJoinTeleportTests (packet round-trip/validation, additive type 0x69, wiring
  source checks); xUnit 2560/2560.
## 4.1.19-beta / coopfix37 (19.12.2026, beta prerelease)

Beta build after a two-player game on 4.1.17 / 4.1.18-beta. Build 0 warnings / 0 errors,
xUnit 2549/2549, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 50. Protocol v15 (no new
packets; SessionFlow 0x64 is ignored on receive). Published as GitHub prerelease
`v4.1.19-beta` (a live two-player session is still to be played).

- **"Start by host command" (Waiting Room / SessionFlow 0x64) removed**: SessionFlowCoordinator,
  SessionFlowRuntime, WaitingRoomOverlay, Core SessionFlowState and the SessionFlow packet
  handler are gone; incoming 0x64 packets are ignored, the menu/status sections and localization
  strings were removed. Every player now loads its own save and starts on its own; nothing waits
  for a host start command.
- **Chat**: typing / shows the list of all commands above the input (filtered as you type, from
  ChatCommandCatalog; ru descriptions); host /set rules now work while hosting before the
  first guest connects, rules reset when a new session/role starts, a guest's displayed name comes
  from the peer name; usage/error messages localized. Command fixes: lowering /set bosshp /
  /set bosshpfixed 100 rescales the boss already in the room back to its original HP (and a rule
  change rescales the held/active boss); the host's /set rebindtime owns the cocoon window for a
  guest's down (stale WindowSeconds replaced).
- **Shared Act 1 cutscenes**: press steps (bind/parry/Needolin) were rejected by packet
  validation (Seq 0 + \n separator) — the separator is now a symbol and press packets validate;
  partner states/presses that cannot be applied at once (hero in a transition, FSM not bound yet,
  watcher list stale after a room change) are queued and retried instead of dropped; the host's
  run wins over a guest's own copy (a leading guest yields and follows); a release/cancel state is
  applied even when it is also listed as a skip state (run no longer stuck, hero released); an FSM
  is moved on PlayMaker's execution stack (PushFsm/SetState/UpdateStateChanges/PopFsm) like the
  FSM's own update; press listener fields are matched case-insensitively; reactivation of a
  followed state is no longer refused after the follower's own transition.
- **Spectate after death**: one SpectatorState (the plugin's unused copy forwarded stale
  IsActive=false checks); the death hook is idempotent while already spectating / respawning /
  downed; a boss-fight watch refused at entry rolls the death back to a normal one; a team wipe
  starts through EnterTeamWipe (packet + state) instead of a bare state change; one death path
  for a team wipe (no double PlayerDead); partner revive confirms PartnerReviveTrigger /
  ReturnToActive / invulnerability only after Respawn finished (fallback to the bench when it
  cannot run); leaving spectator restores body, hit box, damage mode, locks, gravity and control;
  the spectator camera only follows a living partner in the same room (ReviveTargetPeer first);
  ConfirmReviveAtPartner no longer overwrites the partner's coordinates; OnSessionStarted exits
  a leftover spectator view and drops stale death state.
- **Late-join teleport to the host**: a guest that connects mid-run is moved once to safe ground
  next to the host when both are in the same room. It waits while the game is in the opening
  (Opening_Sequence*), a cutscene, a transition, the guest is dead/downed/watching/spectating,
  or the host is in another room or not ready; a timeout gives up silently; the guest sees a chat
  note.
- **Story state with the host**: the handshake allow-list now also carries 60+ Act 1 story flags
  (tutorial entry, Greymoor crash, bell shrines, memories, arena battles, bay town flags, act 2
  start), so a late-joining guest gets the host's story state.
- **Already-open persistent objects**: when the host first seeds a room's persistent bools, every
  "on" value is announced and recorded for replay (doors, levers, chests, caches opened earlier),
  so a guest entering the room sees the same opened world; a guest never pushes its seed values.
## 4.1.18-beta / coopfix36 (18.12.2026, beta prerelease)

Arrival rules for persistent world values ported from
[Silkbound](https://github.com/Dahshan228/silkbound) (`PersistentApply`, `LeverHit`): an
arriving `PersistentState` value for an object that is already live in the current room now
plays the object's own animation/sequence where loading the value jumped to its end state.
Build 0 warnings / 0 errors, xUnit 2486/2486, BindingCheck 61/7, exe checks
54 / 8/8 / 33/33 / 50. Protocol v15 (no new packets). Published as GitHub prerelease
`v4.1.18-beta` (a live two-player session is still to be played).

- **An arriving lever's "on" value plays the lever's own hit** (`LeverArrival.Hit`): for a
  `Lever_tk2d` / `Lever` that is still off here, the receiver replays the lever's hit path
  (sound, animation, camera shake, delayed gates via `Execute`) instead of the load path
  (`OnSetSaveState`), which switched the lever on at once and jumped its connected gates
  open with none of the opening sequence. A lever that is already on here only has its
  saved value persisted. Covers persistent replay on join and the generic `PersistentState`
  sync (previously only the `LeverActivated` world event replayed the hit).
- **A gate is left to its own lever** (`LeftToItsLever`): an arriving "open" value for a
  gate (`UnlockablePropBase`) that a live, already activated lever of this room references
  in `connectedGates` / `unlockables` / `fsmGates` is skipped — that lever's own delayed
  sequence opens the gate, so the gate no longer jumps open ahead of the animation.
- **A live `StateChangeSequence` plays its states forward** (`ForSequence`): when an
  arriving int is ahead of the live sequence's current state, the mod calls the game's own
  non-returning `SetState(int)` so the OnEnter events run as the acting player's game ran
  them (bell shrine etc.) and saves the value; states at or behind the current value are
  ignored. The load path (`OnSetSaveState` → returning states / `CheckCompleteBool` jump to
  the last state) remains only for a sequence that is not live in this room.
- **A saved object whose FSM checks `Activated` once as the room loads is sent along its
  done event** (`DoneState`): after an arriving "done" bool (for example a moss berry taken
  by the partner) the FSM of the object is checked once, one second later; if it is still
  waiting in the not-done state of the `BoolTest` / `FINISHED` pair, it is moved (through
  `CutsceneFollower.SetStateSafe`) to the state the check's true event leads to. A FSM busy
  with the local player's own interaction does not match and plays out on its own; enemies
  (`HealthManager`) stay with enemy sync.
- Pure rules live in `SilksongCoop.Core.Progression.PersistentArrivalPolicy` (20 xUnit
  cases in `PersistentArrivalPolicyTests`), wired into
  `EnemySyncController.TryApplyPersistentState` and `PumpPendingDoneFsms` in the update loop.

## 4.1.17 / coopfix35 (18.12.2026, published)

Release after the 4.1.16 two-player test of 18.12. Build 0 warnings / 0 errors, xUnit
2466/2466, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 50. Published as GitHub release
`v4.1.17`.

- **Abilities gained by the guest now reach the host (e.g. the "float" Brolly)**:
  the game's PlayMaker action `SetPlayerDataVariable` (and `SetPlayerDataBool`, collectable
  pickups, etc.) calls `TeamCherry.SharedUtils.VariableExtensions.SetVariable(IIncludeVariableExtensions,
  string, object, Type)` — a different extension class than the
  `GenericVariableExtension.VariableExtensionsGeneric` that `ProgressionHooks` patched, so
  FSM-granted ability flags were never announced. New `SharedVariableHooks` patches the real
  setter; additionally `PollSharedBools` now watches `SharedSaveBoolPolicy.AbilityBools` like
  map/met flags as a safety net.
- **Boss wait-for-all starts near the boss arena, not across the whole room**: the 7 bosses
  that used `Room()` (`bellBeast`, `skullKing`, `lace`, `antTrapper`, `farFieldsGuard`,
  `widow`, `phantom`) now use `NearBoss` (hero within 22 units of the boss object; falls
  back to the whole room when the object is unresolved). Trigger arenas are unchanged.
- **Wave arenas**:
  - the guest's `StartBattle` from host sync no longer goes through the wait-for-all hold
    (the host already started — this deadlocked the guest before), and the start is sent
    once (`IsBattleSceneStartInProgress` guard against the double `StartBattle` from
    `ApplyRemoteBattleSceneSync` + `FollowHostWaveArena`);
  - the guest starts the arena even when not overlapping the trigger collider (standing
    near the arena is enough);
  - a guest who starts the arena first tells the host (periodic battle-start notice);
  - the host relays its start immediately instead of waiting for the 0.4 s throttle;
  - `_hostArenaWave` is no longer wiped on the first call in a room (race at packet arrival);
  - ordinary wave mobs (`BattleWave` sets `ignorePersistence`) are no longer treated as
    boss sync targets, so their FSM events are not relayed and kill claims use the normal
    (unconditional for regular mobs) policy instead of the boss damage proof.
- **Levers (full audit of all 662 scene bundles)**: scripted lever state actions
  (`Lever.SetActivatedInert[WithAnim]`, `JoinedLevers.SetLeversActivated/ForceActivateLevers/
  ResetLevers/ForceResetLevers/PlayHitAnim`) are relayed through the existing
  `LeverActivated` event (StateRevision 2–10, protocol v15 unchanged); persistent lever hits
  are also recorded in the world-event replay registry for late join/reconnect.
- **Paid Bell Benches (rosaries)** are shared: the game persists a bought bench as a
  `PersistentBoolItem` record that is already transported by `PersistentState`. New
  `BenchHooks` (installed from `ProgressionHooks.Install`) broadcasts `BellBench.Opened/Open`
  and applies a partner's unlock immediately (persistent record, FSM `Activated`/`ACTIVATED`,
  fallback `Opened()`), ignores a stale `false`, remembers unlocks for rooms not loaded yet
  and opens already-bought benches on re-entry; 13 paid bench scenes covered.
- **Bug-hunt fixes (same classes of bugs as before)**:
  - a partner's shop purchase of a tool uses `UnlockToolKeepingOwnLoadout` (no more
    `ReplaceToolEquips`/`Lock` rewriting the receiver's loadout/crest);
  - leaving the save from a spectator / rebind watch abandons the death lifecycle
    (`DeathLifecycleCoordinator.AbandonForSessionEnd()`), so a leftover spectator countdown
    can no longer revive/teleport the hero outside the session;
  - a partner's wallet cocoon replica is created even when the local player's own vanilla
    cocoon lies in the same room (`HasVanillaCocoonInScene` now only skips the local owner's
    own record);
  - `GateClosed` is repeatable: no longer written to / deduplicated against the one-shot
    cosmetic history (a gate that closes again is mirrored again);
  - Rebind: `BroadcastNews` uses the news' own room hash (not `LocalSceneHash()`),
    `UpPeersInRoom` filters by the down's scene, `OnSessionStarted` restores the hero with
    ≥1 mask + invulnerability, and `AbandonForSessionEnd` drops stale death state;
  - revive: lock states and `hazardRespawning` are cleared after `Respawn` and after a bench
    respawn;
  - `CutsceneFollower.Follow` keeps the latest state when the FSM is not bound yet and
    applies it on attach;
  - 3-player bench checkpoint: a guest's checkpoint is relayed by the host to every other
    peer, and another peer's pending checkpoint is no longer wiped.

## 4.1.16 / coopfix34 (18.12.2026, published)

Release after the 4.1.15 two-player test of 18.12. Build 0 warnings / 0 errors, xUnit
2425/2425, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 50. Published as GitHub release
`v4.1.16`.

- **Rebind cocoon rescue**:
  - The host's own Down news now carries the cocoon position and window (`RebindNews.X/Y`,
    `RebindRooms.Down(..., x, y)`, `BroadcastNews`): a guest previously received `X=0, Y=0,
    WindowSeconds=0` and drew the host's cocoon at the world origin (off the room), so the
    host's cocoon could not be found or reached.
  - A freed/risen hero is always put back with at least one mask (`RebindRule.RestoreHealth`,
    `EnsureAliveAfterRestore`: `AddHealth` with a direct `PlayerData.health` fallback if a hook
    swallowed it) and starts invulnerable. `Restore()` used to leave health at 0; the game's
    death catch called `Die` on the next frame, which opened a new cocoon — the cocoon
    "disappeared for a second and came back" while the friend really died.
  - 1.5 s restore grace (`RebindRule.InRestoreGrace`): a lethal `Die` call right after being
    freed is swallowed (heals instead), and a stale/duplicated Down within the grace after a
    Freed is ignored by the host and by peers; a duplicate Down for the same cocoon no longer
    restarts its look.
  - `RestoreHeroVisuals` clears every `HeroLockStates` (`HeroLockStates.All`) instead of only
    gravity/control; the restore log now prints `health A->B` and the rescue heal.
- **Lever sync**:
  - `Lever.Hit`/`Lever_tk2d.Hit` postfixes check the hit result (`IHitResponder.Response !=
    None`) instead of the `activated` flag: `doesNotActivate` levers (trapdoor levers in
    `Bone_East_12`, `Room_Forge`, `Mosstown_01`) never set `activated`, so their hits were
    dropped before. Such one-shot pulses carry `StateRevision = 1`
    (`WorldEventPacket.TransientLeverRevision` / `IsTransientLeverPulse`), are not written
    to or deduplicated against the room history and are not queued as pending events of
    another scene; the wire format and protocol v15 are unchanged.
  - The receiving peer replays the game's own `Lever.Hit`/`Lever_tk2d.Hit` with a synthetic
    hit instance (`IsFirstHit`, `IsNailTag=true`, `AttackType=Generic` — keeps
    `IsNailDamage` true without recoiling the receiving hero; `canHitTrigger` is cleared
    while the call runs). This reproduces `OnHit`, the hit animation and `Execute()`
    (`Open`/`"OPEN"`, `OnActivated`) instead of `SetActivated()` (`Opened`/`ACTIVATE`).
    The old manual path remains as a fallback; `BridgeLever` plays `"Lever Hit"`;
    `PersistLeverState` writes the `PersistentBoolItem` after a successful `Hit()` as well.
- **Guest save no longer rolls back**:
  - The 4.1.14 guest save guard (every guest disk save suppressed while connected) is
    removed: the guest plays in its own loaded save, so the game's bench/death/quest/quit
    saves write the guest's own slot again.
  - When a guest session ends (host left, timeout, disconnect) the guest saves its own slot
    once as soon as the hero is in control (`HostAutoSaveSchedule.ShouldSaveGuestAfterSession`,
    up to 120 s; log `[AutoSave] Guest session ended; will save profile N` /
    `Guest save after session end`). Host auto-save is unchanged.

## 4.1.15 / coopfix33 (18.12.2026, unreleased local build)

Local candidate after the 4.1.14 two-player test of 18.12. Build 0 warnings / 0 errors,
xUnit 2415/2415, BindingCheck 61/7, exe checks 54 / 8/8 / 33/33 / 50. Not pushed to GitHub.

- **Mobs no longer lag or teleport in a shared room**: the client never moves or snaps an
  enemy transform from host data anymore (position smoothing/extrapolation and the 8-unit
  hard snap removed; the host no longer re-sends on movement). Regular mobs simulate their
  own AI/FSM on every peer; HP, death, drops and pickup claims are still replicated.
  Boss FSM phase alignment (`Aligned boss ... state X -> Y`) is now applied to boss sync
  targets only.
- **Deferred death claims**: a client's kill of a regular mob is applied on the host even
  when the host never damaged that mob (was `Ignored ... no damage` / `Dropped ...
  insufficient damage`); bosses keep the shared-HP damage proof. `Pending claim ...
  replica not spawned yet` is logged once per key and a deferred enemy-drop claim no longer
  counts as a missed pickup claim (`pickup_claims missed` spam stops).
- **Desync detector**: the checked signature is now stable shared progression only
  (scene, max health, needle level, max silk) — shared currency (rosaries/shards) is
  delta-synced and was producing a desync + full enemy reconcile on almost every pickup.
  Three mismatching rounds within an 8-round window confirm a report; a matching round
  resets the count; the logged `localState=[...]` is the signature the round actually hashed.
- **Rebind cocoon / fight watch after the live test** (`RebindRooms`, `RebindCoordinator`):
  - `RebindRooms.Down` is idempotent for a resent `Down` in the same room (the window and a
    pending rescuer's Bind are no longer reset); a down in another room still replaces it.
  - The Bind at a friend's cocoon clears the rescue state only AFTER sending the outcome
    (was zeroed by the local news path → `freed them (0)` and a double heal); the log now
    reads `freed them (heal N)`.
  - `RestoreHeroVisuals` clears stale locks (`GravityLocked` / `ControlLocked`), the death
    flags, sets the idle state, hit box, gravity and control back, re-engages the camera —
    a restored hero is never left standing locked. A new `_heroHeld` latch makes `Freed` /
    `Ended` / `Risen` restore the hero even when `_downed` was lost (cocoon vanished while
    the friend stayed held).
  - `GoDown` refuses to enter a cocoon while a team wipe is already under way (the death
    goes on); `OnSessionReset` / `OnSessionEnded` / `HandleDisconnected` release a local
    down or fight watch (`session ended while down: hero restored`), so leaving the party
    never leaves an invisible cocoon; a client repeats its `Down` once a second until the
    host echoes it; `TickDown` compares the real scene; no friend left → the down ends.
  - Wave arenas without a catalog entry (`key=''`): a finished BattleScene (host or the
    guest's copy of the host's completion) raises the fight-won event (`NotifyArenaWon`),
    so a player downed in it (cocoon or watch) comes back in play after the win.
- **Boneyard (Bone Bottom) first story**: the Churchkeeper intro (`churchkeeper_intro`) and
  the collapse Weakness Scene (`bonetown_weakness`) are followed room cutscenes now, so a
  partner in the room shares the collapse instead of only skipping it; `StorySkipHooks`
  leaves a followed run alone while it is playing. `CutsceneFollower.Find` falls back to
  the leaf object/FSM name in the active scene when the catalog path differs.

## 4.1.14 / coopfix32 (18.12.2026, unreleased local build)

Local candidate: release build 0 warnings / 0 errors, xUnit 2402/2402, BindingCheck 61/7,
exe checks 54 / 8/8 / 33/33 / 49. Live two-player session not run yet; not pushed to GitHub.

- **F8 partner ping removed**: `CoopSignal` (0x5F), the `CallPartner` keybind and its toast are
  gone; packet id 0x5F is retired and never reused.
- **In-game chat** (key `T`, keybind `Keybinds.ToggleChat`): IMGUI chat overlay with history and
  fade; `ChatMessage` (0x61) player/system lines; host commands `/set bosshp N`,
  `/set bosshpfixed N`, `/set bosswait on|off`, `/set rebind on|off`, `/set rebindtime N`,
  `/set rebinds N`; `HostRules` (0x68) broadcasts the rules with a revision and ack.
- **Boss fights** (`BossCatalog`, `BossCoop` 0x62): all 15 Act 1 bosses catalogued
  (Moss Mother, Bell Beast, Skull King, Lace, Dock Foremen, Fourth Chorus, Savage Beastfly,
  Ant Trapper, Far Fields guard, Moorwing, Crawfather, Widow, Sister Splinter, Phantom, Last
  Judge); a fight waits until every player is in the arena and the chat says
  `Waiting for <name> (k of n in the arena)`; boss HP scales 150/200/250% (`100 + 50` per extra
  player) or by `/set bosshpfixed`; wave arenas start and end together with up to 5 s wait for
  a player still in the room; `defeatedGuardBoneEast25` added to the boss-defeat allow-list.
- **Go down, then come back**: a player who falls during a boss fight watches the fight
  (spectator) instead of dying; after the win they return beside the partner with full health
  and their rosaries; if everyone falls the normal wipe path runs.
- **Rebind rescue** (`RebindCocoon` 0x63): a player who runs out of masks with a friend in the
  room is bound in a cocoon instead of dying; the friend stands at the cocoon and Binds — that
  Bind's healing goes to the downed player; the cocoon waits to be freed, the downed player can
  hold Jump to let go; a ring around the cocoon shows the rescue radius; per-fight limit and
  optional time limit (`/set rebind*`).
- **Shared wallet cocoon** (`WalletCocoon` 0x66): on death the wallet goes into a cocoon every
  player sees and anyone can break; shops stay bought once for everyone (incl.
  `CaravanTroupeHunter` pins); quest rewards verified as paid once for everyone.
- **Waiting Room and synchronised start** (`SessionFlow` 0x64): the host waits in a waiting
  room overlay listing joined players and presses Start; every game starts at the same moment
  (`StartAtMs`); late joiners and reconnects go straight into the game; a new save starts the
  shared opening on every client.
- **Host auto-save**: the host saves every `[Host] AutoSaveMinutes` (default 5) and whenever a
  friend leaves; a friend's own save slots are never written during a session (Harmony guard on
  `GameManager.SaveGame(int,…)`, `CreateRestorePoint`, `SaveGameData`).
- **Player look** (`PlayerLook` 0x65): `[Look] DressColor` (`#RRGGBB`, hue shift) and
  `[Identity] Name` / `ShowNames`; name tags above partner clones; the owner's dress colour is
  applied to the partner clone and the local hero; slot colours remain the default.
- **Act 1 shared cutscenes and personal rides** (`CutsceneRide` 0x67): Act 1 cutscene catalog
  (greetings, Greymoor fall, crests, skill shrines, memory scenes); players in the room follow
  the leader's FSM state and return together; shared skip; Bellway, caravan and submersible
  rides stay personal.
- **Shared progress**: story/world flag allow-list extended with visited zones, mapper,
  Belltown, fixer, Nuu and related flags (names verified in `PlayerData`).
- **Personal loadout guard**: a remote tool unlock no longer rewrites the local equipped
  crest/extra tool slots (the upgrade-tool `getReplaces` side effect is rolled back).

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
| `0x5F` | `CoopSignal` | coopfix30 (removed in coopfix32 — F8 partner ping cut) |
| `0x60` | `WorldUnlockSync` | coopfix31 |
| `0x61` | `ChatMessage` | coopfix32 |
| `0x62` | `BossCoop` | coopfix32 |
| `0x63` | `RebindCocoon` | coopfix32 |
| `0x64` | `SessionFlow` | coopfix32 |
| `0x65` | `PlayerLook` | coopfix32 |
| `0x66` | `WalletCocoon` | coopfix32 |
| `0x67` | `CutsceneRide` | coopfix32 |
| `0x68` | `HostRules` | coopfix32 |

## License and credits

- Upstream mod: [Nirok85/silksong-coop-mod](https://github.com/Nirok85/silksong-coop-mod),
  MIT License, Copyright (c) 2026 Nirok85 and contributors.
- Fork changes since 4.0.4-beta: Copyright (c) 2026 Mistic3131, same MIT License (see `LICENSE`).
