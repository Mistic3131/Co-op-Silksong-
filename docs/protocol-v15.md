# Co-op wire protocol v15

Mod 4.0.4 uses wire protocol v15 and the session-key domain `SilksongCoop-Session-v15`. Use the same mod release on every client. UDP and Steam compare the wire revision and Unity `Application.version`. Steam lobby entry also compares the advertised mod version. Steam Build ID is recorded for diagnostics.

`PeerReady` appends one byte after the save-instance GUID. Bit 0 opts into currency and currency pickups, bit 1 opts into inventory and permanent upgrades, and bit 2 opts into supported quest flags. The default mask is zero. Peers must agree on the mask before the sender begins catch-up. The World channel sends a copy of `PeerReady` before quest batches when quest sharing is enabled, so cross-channel delivery cannot reorder consent and quest state. Unknown bits and trailing bytes are rejected.

The three ordered Currency, Death and World completion markers from [v14](protocol-v14.md) remain. A disabled category has no initial snapshot, retry journal or apply step on that connection. Remote health, silk and needle stats remain available as observations for the HUD and gameplay. Only the inventory option authorizes applying permanent upgrades to the local save. Worlds and checkpoint behavior remain part of co-op gameplay.

Configuration uses `[SaveSharing]`. This new section defaults every category to `false`. A legacy `[Gameplay] SyncQuestFlags` value never authorizes sharing in v15. The first Host or Join requires the player to confirm they checked a backup. The mod stores that confirmation locally and leaves the save files and prior settings in place.

## Additive packets (wire revision stays v15)

Mod 4.1.10–4.1.14 adds twelve packets without bumping the wire revision. They are additive: an older v15 peer rejects an unknown packet type at the framing layer and keeps the session; a newer peer simply never receives them from an older partner.

| Type | Packet | Direction | Sharing gate | Content |
|------|--------|-----------|--------------|---------|
| `0x5C` | `QuestProgress` | both | `SaveSharing.QuestFlags` | Quest-line progress from `PlayerData.QuestCompletionData` / `QuestRumourData`: up to 24 unique named entries per packet (kind, name ≤ 96 UTF-8 bytes, flag bits Seen/Accepted/Completed/EverCompleted, `CompletedCount` 0..100000). Merged monotonically. |
| `0x5D` | `MapProgress` | both | `SaveSharing.Inventory` | `mapAllRooms` flag and `scenesMapped` room names: up to 64 unique scene names per packet (≤ 64 chars and ≤ 64 UTF-8 bytes). Applied as a set union. |
| `0x5E` | `BossProgress` | both | `SaveSharing.Inventory` | `silkRegenMax` ("silk hearts", merged as max) and up to 48 defeated-boss `PlayerData` bool names per packet, restricted to the `SharedBossDefeatPolicy` allowlist (name ≤ 64 chars and ≤ 96 UTF-8 bytes). Flags are only ever set to `true`. |
| `0x60` | `WorldUnlockSync` | both | `SaveSharing.Inventory` | Kind byte + 64-bit flag mask (`WorldUnlockPolicy` allow-list: fast-travel station/tube flags, map pins/markers, shopkeeper discovery flags) or up to 48 scene names per packet (≤ 64 chars and ≤ 64 UTF-8 bytes; ≤ 1500 encoded bytes) for encountered benches, cocoons, or Bay sub-travel discovered locations with per-entry HasAppeared/IsSeen bits. Applied monotonically (flags are only ever set to `true`, sets only grow). |
| `0x61` | `ChatMessage` | both | none | Chat line: kind 0/1 (player/system), sender ≤40 bytes, text ≤240 bytes UTF‑8. System lines are accepted only from the host. |
| `0x62` | `BossCoop` | both | none | Boss fight coordination: arena presence, wait-for-all state, synced `Go`, HP scaling state (`100 + 50` per extra player, or fixed), wave-arena start/wave/end. |
| `0x63` | `RebindCocoon` | both | none | Rebind rescue: down begin/progress/heal/rescue/release/end of a bound player's cocoon's state. |
| `0x64` | `SessionFlow` | both | none | Waiting room: roster (≤8), ready, revision, `Start` with host clock `StartAtMs` (≤500 ms lead), `Entered` ack. |
| `0x65` | `PlayerLook` | both | none | Player look: display name (≤24 chars and ≤32 bytes UTF‑8) and chosen dress colour (RGB, alpha 0 or 255). |
| `0x66` | `WalletCocoon` | both | none | Shared death wallet: cocoon spawn (currency, owner, id, scene, marker, position, amount) and break. |
| `0x67` | `CutsceneRide` | both | none | Shared Act 1 cutscene state following (`State`, scene/object/FSM state) and shared `Skip`. |
| `0x68` | `HostRules` | host→all | none | Host rules broadcast: 6 rule fields of `CoopRules` plus revision byte; guests ack by echoing the revision. |

All are sent on the Currency or World channel as `ReliableOrdered`, are size-bounded to one UDP datagram (1500 encoded bytes), and are validated on receive (`PacketValidator.ValidateQuestProgress`, `ValidateMapProgress`, `ValidateBossProgress`, `ValidateWorldUnlock`). A disabled sharing category neither sends nor applies the packets.

## Update and rollback

Close the game on all clients. Use one matching set of plugin DLLs from the same release. The v15 client rejects older protocol revisions. To roll back, reinstall the same earlier release on every client and restore the matching pre-session backup if needed. The v15 settings do not change sharing behavior in an older release.
