using System;
using System.Reflection;
using BepInEx.Configuration;
using GlobalEnums;
using HarmonyLib;
using SilksongCoop.Core.Events;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;
using UnityEngine;

namespace SilksongCoop.Mod.Services
{
    /// <summary>
    /// Host auto-save and guest save guard ("the host's game saves by itself every few minutes and whenever a
    /// friend leaves. A friend's own saves are never touched.").
    /// </summary>
    /// <remarks>
    /// <para>
    /// <b>Host.</b> While at least one peer is connected the host calls the game's own public
    /// <c>GameManager.SaveGame(Action&lt;bool&gt;)</c> (which routes through <c>SaveGame(profileID, ...)</c>) on a
    /// timer (config <c>[Host] AutoSaveMinutes</c>, default 5, 0 = off) and out of schedule when a peer leaves
    /// (<see cref="OnPeerLeft"/>). It only fires while the host's hero is in a safe, controllable gameplay state;
    /// a request waits until it is and is dropped after <see cref="HostAutoSaveSchedule.MaxPendingSeconds"/>.
    /// </para>
    /// <para>
    /// <b>Guest.</b> The game saves to disk by itself at a bench, on death and when a quest ends, using the
    /// game's <c>profileID</c> — on a guest that is its own slot. In co-op the guest lives in the host's
    /// <c>PlayerData</c>, so that write would overwrite the guest's own save with the host's world. A Harmony
    /// prefix on the private disk-writing overload <c>GameManager.SaveGame(int, Action&lt;bool&gt;, bool,
    /// AutoSaveName)</c> skips it only when a guest is connected with a loaded save; the callback is answered
    /// <c>true</c> so game flows waiting on it continue (the same approach as SSMP's <c>SaveGameUnlessFriend</c>).
    /// The host and solo play are never affected. Purely config/tutorial writes the game prefixes with
    /// <c>user://</c> or <c>user:/</c> are not suppressed.
    /// </para>
    /// </remarks>
    public static class HostAutoSave
    {
        private const int DefaultIntervalMinutes = 5;
        private const float CheckIntervalSeconds = 0.5f;
        private const float GuestLogThrottleSeconds = 10f;
        private const double SaveTimeoutSeconds = 20.0;
        private const string HarmonyId = "silksongcoop.hostautosave";

        private static ConfigEntry<int>? _intervalMinutes;
        private static Harmony? _harmony;
        private static bool _installed;
        private static Action? _saveEventHandler;

        private static double _lastSaveAt;
        private static double _lastWorldChangeAt;
        private static double _pendingSince;
        private static double _nextCheckAt;
        private static bool _saving;
        private static float _nextGuestSuppressLogAt;

        /// <summary>True while a host auto-save is in flight (exposed for diagnostics/tests).</summary>
        public static bool IsSaving => _saving;

        /// <summary>The currently configured interval in minutes (0 = periodic save off).</summary>
        public static int IntervalMinutes => _intervalMinutes?.Value ?? DefaultIntervalMinutes;

        /// <summary>
        /// Binds configuration, installs the guest save guard and hooks the game's save events. Safe to call
        /// more than once; failures are logged and never throw.
        /// </summary>
        /// <param name="config">The plugin's BepInEx config file (may be null; then the default interval is used).</param>
        public static void Install(ConfigFile? config)
        {
            if (_installed) return;
            _installed = true;
            try
            {
                if (config != null)
                {
                    _intervalMinutes = config.Bind("Host", "AutoSaveMinutes", DefaultIntervalMinutes,
                        "On the host: save the game by itself every N minutes while a friend is connected, and " +
                        "whenever a friend leaves. 0 disables the periodic save (the save on friend-leave still fires).");
                }
            }
            catch (Exception ex)
            {
                LogWarn($"[AutoSave] Failed to bind config: {ex.Message}");
            }

            try
            {
                _harmony = new Harmony(HarmonyId);

                // SaveGame(int, Action<bool>, bool, AutoSaveName) — the single disk-writing save overload
                // (public SaveGame / SaveGameWithAutoSave route here).
                PatchTarget(
                    typeof(GameManager).GetMethod(
                        nameof(GameManager.SaveGame),
                        BindingFlags.Instance | BindingFlags.NonPublic,
                        null,
                        new[] { typeof(int), typeof(Action<bool>), typeof(bool), typeof(AutoSaveName) },
                        null),
                    nameof(PrefixSaveGame),
                    "GameManager.SaveGame(int, Action<bool>, bool, AutoSaveName)");

                // CreateRestorePoint(int, AutoSaveName, Action<bool>) — writes a restore point into the slot.
                PatchTarget(
                    typeof(GameManager).GetMethod(
                        nameof(GameManager.CreateRestorePoint),
                        BindingFlags.Instance | BindingFlags.Public,
                        null,
                        new[] { typeof(int), typeof(AutoSaveName), typeof(Action<bool>) },
                        null),
                    nameof(PrefixCreateRestorePoint),
                    "GameManager.CreateRestorePoint(int, AutoSaveName, Action<bool>)");

                // SaveGameData(int, SaveGameData, bool, Action<bool>) — public direct slot write.
                PatchTarget(
                    typeof(GameManager).GetMethod(
                        nameof(GameManager.SaveGameData),
                        BindingFlags.Instance | BindingFlags.Public,
                        null,
                        new[] { typeof(int), typeof(SaveGameData), typeof(bool), typeof(Action<bool>) },
                        null),
                    nameof(PrefixSaveGameData),
                    "GameManager.SaveGameData(int, SaveGameData, bool, Action<bool>)");

                LogInfo($"[AutoSave] Guest save guard installed; host auto-save every {IntervalMinutes} min (0 = off)");
            }
            catch (Exception ex)
            {
                LogWarn($"[AutoSave] Hook install failed: {ex.Message}");
            }

            ResetForNewSession();
            TryBindSaveEvents();
        }

        /// <summary>Removes the Harmony patch and the game save-event subscription. Called from OnDestroy.</summary>
        public static void Uninstall()
        {
            try { _harmony?.UnpatchSelf(); }
            catch (Exception ex) { LogWarn($"[AutoSave] Hook uninstall failed: {ex.Message}"); }
            _harmony = null;
            UnbindSaveEvents();
            _installed = false;
            _saving = false;
        }

        /// <summary>
        /// Resets the session timing: the first periodic save waits a full interval and any pending
        /// peer-leave request is cleared. Called by <see cref="Install"/> and when a session starts/ends (optional).
        /// </summary>
        public static void ResetForNewSession()
        {
            _lastSaveAt = Now();
            _lastWorldChangeAt = 0.0;
            _pendingSince = 0.0;
            _nextCheckAt = 0.0;
            _saving = false;
        }

        /// <summary>
        /// Records that the shared world state changed (host side). The next periodic save waits
        /// <see cref="HostAutoSaveSchedule.SettleSeconds"/> so the write is not half-applied.
        /// Call from handlers that apply incoming inventory/currency/world-unlock packets.
        /// </summary>
        public static void NotifyWorldChanged()
        {
            if (SilksongCoopPlugin.Instance?.SessionState?.IsHost != true) return;
            _lastWorldChangeAt = Now();
        }

        /// <summary>
        /// Requests an out-of-schedule host save because a peer left. The save runs on a later tick once the
        /// host's hero is in control (see <see cref="HostAutoSaveSchedule.ShouldRequest"/>).
        /// Call from the "peer disconnected" handler in SilksongCoopPlugin.TransportEvents.cs.
        /// </summary>
        public static void OnPeerLeft(NetworkPeerId peer)
        {
            _ = peer;
            OnPeerLeft();
        }

        /// <summary>Requests an out-of-schedule host save because a peer left.</summary>
        public static void OnPeerLeft()
        {
            if (!_installed) return;
            var plugin = SilksongCoopPlugin.Instance;
            if (plugin?.SessionState == null) return;
            if (!plugin.SessionState.IsHost) return; // a guest's own save is blocked by PrefixSaveGame instead
            if (!IsHostInGameplayWithSave()) return;
            _pendingSince = Now();
            _nextCheckAt = 0.0; // re-check on the next Update
        }

        /// <summary>Per-frame pump. Cheap; call it once per Update from the plugin.</summary>
        public static void Tick()
        {
            if (!_installed) return;

            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                var session = plugin?.SessionState;
                if (session == null || session.IsHost != true)
                {
                    _saving = false;
                    _pendingSince = 0.0;
                    return;
                }

                if (_saveEventHandler == null) TryBindSaveEvents();

                double now = Now();
                if (_saving && now - _lastSaveAt > SaveTimeoutSeconds)
                {
                    _saving = false;
                    LogWarn("[AutoSave] Host auto-save callback did not arrive in time; allowing the next attempt.");
                }
                if (HostAutoSaveSchedule.PendingExpired(now, _pendingSince))
                {
                    LogInfo("[AutoSave] Pending host save (peer left) expired before the hero was in control; dropped.");
                    _pendingSince = 0.0;
                }

                if (now < _nextCheckAt) return;
                _nextCheckAt = now + CheckIntervalSeconds;

                bool friendsPresent = session.IsConnected && session.RemotePeerIds.Count > 0;
                double intervalSeconds = HostAutoSaveSchedule.IntervalSecondsFromMinutes(IntervalMinutes);

                if (!HostAutoSaveSchedule.ShouldRequest(
                        enabled: intervalSeconds > 0.0,
                        intervalSeconds: intervalSeconds,
                        now: now,
                        lastSaveAt: _lastSaveAt,
                        lastWorldChangeAt: _lastWorldChangeAt,
                        pendingSince: _pendingSince,
                        saving: _saving,
                        friendsPresent: friendsPresent,
                        inControl: HostInControl()))
                {
                    return;
                }

                bool wasPending = _pendingSince > 0.0;
                if (RequestHostSave())
                {
                    _pendingSince = 0.0;
                    if (wasPending) LogInfo("[AutoSave] Host saved after a friend left");
                }
            }
            catch (Exception ex)
            {
                LogWarn($"[AutoSave] Tick error: {ex.Message}");
            }
        }

        private static bool RequestHostSave()
        {
            if (!IsHostInGameplayWithSave()) return false;
            var gm = GameManager.instance;
            if (gm == null || gm.profileID <= 0 || gm.playerData == null) return false;

            _saving = true;
            _lastSaveAt = Now();
            try
            {
                LogInfo($"[AutoSave] Host auto-save (profile {gm.profileID})");
                // The public overload routes through SaveGame(profileID, ...) — the same disk path as the
                // game's own bench/quit save. The game serializes and writes asynchronously.
                gm.SaveGame(didSave =>
                {
                    _saving = false;
                    if (!didSave) LogWarn("[AutoSave] Host auto-save reported a failure");
                });
                return true;
            }
            catch (Exception ex)
            {
                _saving = false;
                LogWarn($"[AutoSave] Host auto-save failed: {ex.Message}");
                return false;
            }
        }

        private static bool IsHostInGameplayWithSave()
        {
            var gm = GameManager.instance;
            if (gm == null || gm.profileID <= 0) return false;
            if (!PlayerData.HasInstance) return false;
            var pd = PlayerData.instance;
            if (pd == null || gm.playerData == null || !ReferenceEquals(gm.playerData, pd)) return false;
            if (gm.IsInSceneTransition) return false;
            if (gm.IsMenuScene() || gm.IsCinematicScene()) return false;
            if (!gm.IsGameplayScene()) return false;
            if (gm.GameState != GameState.PLAYING) return false;
            if (gm.isPaused) return false;
            return pd.health > 0;
        }

        /// <summary>
        /// The host's hero must be under the player's control: not dead, not in a cutscene, not between rooms,
        /// not hazard-respawning, not paused. Matches SSMP's <c>inControl</c> check.
        /// </summary>
        private static bool HostInControl()
        {
            if (!IsHostInGameplayWithSave()) return false;
            var hero = HeroController.instance;
            if (hero == null) return false;
            var cState = hero.cState;
            if (cState == null) return false;
            if (cState.dead || cState.transitioning || cState.hazardRespawning) return false;
            if (!hero.acceptingInput || hero.controlReqlinquished) return false;
            return true;
        }

        private static void PatchTarget(MethodInfo? target, string prefixName, string label)
        {
            if (target == null)
            {
                LogWarn($"[AutoSave] {label} not found; that save path is not guarded on a guest.");
                return;
            }
            var prefix = typeof(HostAutoSave).GetMethod(prefixName, BindingFlags.Static | BindingFlags.NonPublic);
            _harmony!.Patch(target, prefix: new HarmonyMethod(prefix));
        }

        /// <summary>
        /// True when the local session is a connected guest with a loaded save and the write targets a
        /// real save slot. Host, solo play, the menu and the game's <c>user://</c> pseudo-slot pass through.
        /// </summary>
        private static bool ShouldSuppressOnGuest(GameManager? gm, int saveSlot)
        {
            var session = SilksongCoopPlugin.Instance?.SessionState;
            bool connected = session?.IsConnected == true;
            bool isGuest = session?.IsClient == true;
            // gm.playerData == PlayerData.instance only while a loaded save is in use (it is not reset when
            // the game returns to the menu, so profileID > 0 alone would still be true there).
            bool hasLoadedSave = gm != null && gm.profileID > 0 &&
                                 PlayerData.HasInstance && gm.playerData != null &&
                                 ReferenceEquals(gm.playerData, PlayerData.instance);
            return HostAutoSaveSchedule.ShouldSuppressGuestSave(connected, isGuest, hasLoadedSave, saveSlot);
        }

        private static void LogGuestSuppressedOnce()
        {
            float now = Time.unscaledTime;
            if (now < _nextGuestSuppressLogAt) return;
            _nextGuestSuppressLogAt = now + GuestLogThrottleSeconds;
            LogInfo("[AutoSave] Guest: skipped the game's own save (co-op plays in the host's world; own save untouched)");
        }

        private static int ReadIntArg(object[]? args, int index)
            => args != null && args.Length > index && args[index] is int value ? value : -1;

        private static Action<bool>? ReadCallbackArg(object[]? args, int index)
            => args != null && args.Length > index ? args[index] as Action<bool> : null;

        /// <summary>
        /// Harmony prefix for the guest save guard on <c>GameManager.SaveGame(int, Action&lt;bool&gt;, bool,
        /// AutoSaveName)</c>. Skips the game's disk save when the local session is a connected guest with a
        /// loaded save; otherwise runs the original unchanged (host, solo, menu).
        /// </summary>
        /// <param name="__instance">The GameManager.</param>
        /// <param name="__args">The original arguments: [0] saveSlot, [1] callback, [2] withAutoSave, [3] autoSaveName.</param>
        /// <returns>False to skip the original save; true to run it.</returns>
        private static bool PrefixSaveGame(GameManager __instance, object[] __args)
        {
            try
            {
                if (!ShouldSuppressOnGuest(__instance, ReadIntArg(__args, 0))) return true;
                ReadCallbackArg(__args, 1)?.Invoke(true);
                LogGuestSuppressedOnce();
                return false;
            }
            catch (Exception ex)
            {
                LogWarn($"[AutoSave] Guest save guard error: {ex.Message}");
                return true;
            }
        }

        /// <summary>
        /// Harmony prefix for the guest save guard on <c>GameManager.CreateRestorePoint(int, AutoSaveName,
        /// Action&lt;bool&gt;)</c>: a guest's game must not write restore points into its own slot either.
        /// </summary>
        /// <param name="__instance">The GameManager.</param>
        /// <param name="__args">The original arguments: [0] saveSlot, [1] autoSaveName, [2] callback.</param>
        /// <returns>False to skip the original save; true to run it.</returns>
        private static bool PrefixCreateRestorePoint(GameManager __instance, object[] __args)
        {
            try
            {
                if (!ShouldSuppressOnGuest(__instance, ReadIntArg(__args, 0))) return true;
                ReadCallbackArg(__args, 2)?.Invoke(true);
                LogGuestSuppressedOnce();
                return false;
            }
            catch (Exception ex)
            {
                LogWarn($"[AutoSave] Guest save guard (restore point) error: {ex.Message}");
                return true;
            }
        }

        /// <summary>
        /// Harmony prefix for the guest save guard on <c>GameManager.SaveGameData(int, SaveGameData, bool,
        /// Action&lt;bool&gt;)</c>: a guest's game must not write its own save slot while connected.
        /// </summary>
        /// <param name="__instance">The GameManager.</param>
        /// <param name="__args">The original arguments: [0] saveSlot, [1] saveData, [2] showSaveIcon, [3] callback.</param>
        /// <returns>False to skip the original save; true to run it.</returns>
        private static bool PrefixSaveGameData(GameManager __instance, object[] __args)
        {
            try
            {
                if (!ShouldSuppressOnGuest(__instance, ReadIntArg(__args, 0))) return true;
                ReadCallbackArg(__args, 3)?.Invoke(true);
                LogGuestSuppressedOnce();
                return false;
            }
            catch (Exception ex)
            {
                LogWarn($"[AutoSave] Guest save guard (slot write) error: {ex.Message}");
                return true;
            }
        }

        /// <summary>Hooks the game's save events so the periodic timer restarts after the game itself saves.</summary>
        private static void TryBindSaveEvents()
        {
            try
            {
                if (_saveEventHandler != null) return;
                var gm = GameManager.instance;
                if (gm == null) return;
                var eventInfo = typeof(GameManager).GetEvent("SavePersistentObjects", BindingFlags.Instance | BindingFlags.Public);
                if (eventInfo == null)
                {
                    LogWarn("[AutoSave] GameManager.SavePersistentObjects event not found; periodic timer will not observe manual saves.");
                    return;
                }
                var handler = new Action(OnGameSavePersistent);
                eventInfo.AddEventHandler(gm, handler);
                _saveEventHandler = handler;
            }
            catch (Exception ex)
            {
                LogWarn($"[AutoSave] Could not bind save events: {ex.Message}");
            }
        }

        private static void UnbindSaveEvents()
        {
            try
            {
                if (_saveEventHandler == null) return;
                var gm = GameManager.instance;
                var eventInfo = typeof(GameManager).GetEvent("SavePersistentObjects", BindingFlags.Instance | BindingFlags.Public);
                eventInfo?.RemoveEventHandler(gm, _saveEventHandler);
            }
            catch (Exception ex)
            {
                LogWarn($"[AutoSave] Could not unbind save events: {ex.Message}");
            }
            _saveEventHandler = null;
        }

        private static void OnGameSavePersistent()
        {
            try
            {
                var session = SilksongCoopPlugin.Instance?.SessionState;
                if (session?.IsHost != true) return;
                _lastSaveAt = Now();       // the game just saved: restart the periodic timer
                NotifyWorldChanged();      // world objects were just flushed to SceneData
            }
            catch (Exception ex)
            {
                LogWarn($"[AutoSave] Save event handler error: {ex.Message}");
            }
        }

        private static double Now() => Time.unscaledTimeAsDouble;

        private static void LogInfo(string message) => SilksongCoopPlugin.LogInfo(message);
        private static void LogWarn(string message) => SilksongCoopPlugin.LogWarn(message);
    }
}
