# Game compatibility checks

## Implemented today

Stable `v4.0.1` uses [protocol v12](protocol-v12.md). Beta `v4.0.4-beta.1` and development `4.0.4` use [v15](protocol-v15.md). See [verification by build and layer](../README.md#verification-by-layer).

- The mod targets the installed game via `ManagedDir` at build time: the Mod
  project references the game assemblies (`Assembly-CSharp`, `UnityEngine`,
  `TeamCherry.TK2D`, Steamworks and others), so it cannot be compiled without them.
- Steam and UDP compare the Unity game version (`Application.version`) and wire protocol revision.
  Steam also checks the full mod version on lobby entry.
- The Steam Build ID is diagnostic metadata and a stable CI input. Connections use the Unity game version above.
- The startup log and diagnostic bundle record the Unity game version, mod version, protocol revision and Steam Build ID. An unavailable Steam API reports the Build ID as `unavailable`. Stable CI records the configured Build ID and the game assembly SHA-256.
- Missing Steamworks → the Steam transport reports itself unavailable and logs why;
  UDP remains usable.

## Game bindings

Development builds validate the declared method signatures and fields before
applying Harmony patches. A missing required binding disables co-op. A failure
while patching a required binding removes this plugin's installed Harmony
patches. Optional failures appear in the startup log under the affected feature.

BindingCheck verified 41 method signatures and 7 fields against Steam build
22479045. Record the compatibility banner and a two-client smoke result when
validating a game update. BindingCheck reads the installed assemblies. In-game
validation also exercises Harmony patch installation and the Unity call paths.

## Compatibility matrix

| Candidate | Game version / Steam Build ID | Operating system and loader | Evidence |
| --- | --- | --- | --- |
| `v4.0.4-beta.1` · `2603463b5d46` | Build `22479045` | Linux, BepInEx `5.4.21` available for packaging | Release preflight reported in the [beta notes](https://github.com/Nirok85/silksong-coop-mod/releases/tag/v4.0.4-beta.1). Two-client and platform-specific loader checks pending. |
| `4.0.4` audit working tree based on `dac3359` | `1.0.30000` / `22479045` | Windows x64 25H2 (`26200.9711`), BepInEx `5.4.21.0` | BindingCheck verified 41 methods and 7 fields. The plugin initialized in one isolated Windows game client. Steamworks was unavailable during direct launch and BepInEx reported a Unity log writer error. In-game UI and multiplayer remain pending. |
| `4.0.4` | Pending | macOS with platform-specific BepInEx | Install, UI and two-client verification pending. |

Dedicated servers and headless hosts are unsupported. Hosting requires a
running Unity game client with a loaded save.

### Modpack compatibility

There are no verified modpack combinations or confirmed conflicts for this
candidate. Mods that patch the same methods through Harmony need a combined
test. The [release checklist](release-checklist.md#harmony-and-performance) describes
what to record for each tested mod and load order.
