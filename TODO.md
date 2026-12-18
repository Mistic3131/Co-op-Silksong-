# Environment & Visual Work Checklist

This file replaces the Russian checklist dated 2026-11-14 (previously
`План переработки визуальных объектов`). The old list mixed already-implemented
tasks with genuinely open ones, which made it misleading.

Status is split into two sections:

- **Resolved in code** — the change is present and reviewed statically. Kept here
  so the history is traceable, but no work is outstanding.
- **Needs in-game verification** — cannot be proven from source; requires running
  two clients in Unity. Each item has a reproducible scenario and an acceptance
  criterion.

Verification date of this revision: 2026-12-10, protocol v15, working tree
`4.0.4` (HEAD `dac3359c` plus local changes).

---

## Resolved in code (no action outstanding)

- [x] **Rim-light fade leaves no residual glow.**
  `DashTrailController.UpdateLifecycle` decays intensity while `> 0f` and calls
  `_rimLightObject.SetActive(false)` once it reaches `0f`
  (`src/SilksongCoop.Mod/Visuals/DashTrailController.cs`). The old `0.1/0.05`
  hysteresis that the previous checklist described is gone.

- [x] **Dash-trail pool has a budget.**
  `GhostBudget` is derived from the quality preset (Low 4 / High 12 / default 8),
  the pool is trimmed in `UpdateLifecycle`, and `EmitGhostAfterImage` refuses to
  spawn beyond the budget (`src/SilksongCoop.Mod/Visuals/DashTrailController.cs`).

- [x] **Ground-probe buffers no longer silently truncate.**
  `UnityGroundProber` grows the raycast and overlap buffers up to
  `MaxRayBufferSize` / `MaxOverlapBufferSize` and rejects the candidate as unsafe
  when the cap is exceeded, instead of treating a saturated buffer as clear
  (`src/SilksongCoop.Mod/Revive/UnityGroundProber.cs`).

- [x] **Palette cache invalidates on child changes.**
  `PaletteSwapController.OnTransformChildrenChanged` sets `_componentCacheDirty`,
  so equipment/animation changes are picked up without a full per-frame rescan
  (`src/SilksongCoop.Mod/Visuals/PaletteSwapController.cs`).

---

## Needs in-game verification

- [ ] **1. Remote clone hierarchy and geometry.**
  Files: `src/SilksongCoop.Mod/Clones/RemoteHornetSpawner.cs`,
  `src/SilksongCoop.Mod/Clones/RemotePlayerController.cs`.
  Scenario: spawn a remote clone, compare its component set with the source
  hierarchy. Acceptance: the clone drives no camera, fires no local events, and
  carries no extra active control components.

- [ ] **2. Clone and dash-trail sorting against decor.**
  Files: `src/SilksongCoop.Mod/Clones/RemotePlayerController.cs`,
  `src/SilksongCoop.Mod/Visuals/DashTrailController.cs`.
  Scenario: foreground passages and overlapping props in a real room.
  Acceptance: clone and trail layering matches the local hero in both directions.

- [ ] **3. Rim-light scope and cost.**
  Files: `src/SilksongCoop.Mod/Visuals/DashTrailController.cs`.
  Scenario: dark and bright rooms, with a spy (rim) light attached.
  Acceptance: silhouette readable, background not over-lit, light cost measured
  and bounded.

- [ ] **4. Palette material ownership under repeated connect/disconnect.**
  Files: `src/SilksongCoop.Mod/Visuals/PaletteSwapController.cs`
  (`CacheComponents`, `OnDestroy`, `LateUpdate`).
  Scenario: reconnect N times and change equipment; the periodic re-cache runs
  every `EnforceIntervalFrames` for Player 2 only.
  Acceptance: created-material count returns to baseline after teardown, ambient
  palette unchanged, and the 30-frame re-traversal does not grow over time
  (measure `CacheComponents` allocations).

- [ ] **5. Safe-ground geometry for revive.**
  Files: `src/SilksongCoop.Mod/Revive/UnityGroundProber.cs`,
  `src/SilksongCoop.Core/Revive/SafeGroundSolver.cs`.
  Scenario: slopes, one-way platforms, moving platforms, and tight passages.
  Acceptance: the chosen point fits the full hero collider and is not inside a
  wall or under a platform.

- [ ] **6. Prop identity when the hierarchy changes.**
  Files: `src/SilksongCoop.Mod/State/WorldObjectMatch.cs`,
  `src/SilksongCoop.Core/State/StableObjectKey.cs`,
  `src/SilksongCoop.Mod/State/EnemySyncController.cs`.
  Scenario: rename, reparent, destroy a sibling, and reuse an object.
  Acceptance: a hierarchy change applies state to the intended prop and never to
  a neighbour, and no persistent event is lost.

- [ ] **7. Dynamic spawn/despawn of physical items.**
  Files: `src/SilksongCoop.Mod/State/EnemySyncController.Pickups.cs`,
  `src/SilksongCoop.Mod/State/WorldObjectMatch.cs`,
  `src/SilksongCoop.Core/State/VitalsSyncService.cs`.
  Scenario: an item appearing inside the cache TTL and a pickup near a positional
  collision.
  Acceptance: only the matching item is removed, a re-pickup never re-credits
  currency, and a neighbour is not deleted.

- [ ] **8. Scene-traversal cost.**
  Files: `src/SilksongCoop.Mod/State/EnemySyncController.World.cs`.
  Scenario: profile index building, proximity fallback, and item scans on the same
  scene before/after.
  Acceptance: recorded CPU time, GC allocations, and traversal counts, with
  existing invalidation used wherever the profile is hot.

- [ ] **9. Repeatable in-game visual check.**
  Files: `tools/SilksongCoop.Probe/Program.cs`,
  `src/SilksongCoop.Mod/UI/NetworkDiagnostics.cs`,
  `tests/SilksongCoop.Tests/DashTrailTests.cs`,
  `tests/SilksongCoop.Tests/PaletteSwapTests.cs`,
  `tests/SilksongCoop.Tests/SafeGroundReviveTests.cs`.
  Scenario: a scripted dark-room run covering dashes, scene transitions,
  reconnects, and a hazard revive.
  Acceptance: in-game screenshots, logs, and object/material counts are produced;
  the pure-Core tests are complemented by the Unity behaviour run.

---

## Notes

- Items 1–2 and 5–8 are also listed in `TODO.md`'s predecessor and are the only
  open environment work. If any of them turns out to need a code change, add it
  back here with the failing scenario attached.
- The `docs/audit-2026-12-08.md` findings (P3.3, P3.7) point at the same two
  areas: the per-30-frame palette re-cache (item 4) and the outdated rim-light /
  pool wording (resolved above).
