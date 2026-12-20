using System;
using System.Reflection;
using BepInEx.Configuration;
using GlobalEnums;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;
using UnityEngine;

namespace SilksongCoop.Mod.Services
{
    /// <summary>
    /// Host auto-save and guest post-session save ("the host's game saves by itself every few
    /// minutes and whenever a friend leaves; a friend's own slot is saved by its own game and
    /// once more when the co-op session ends").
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
    /// <b>Guest.</b> The game saves to disk by itself at a bench, on death, on a quest end and when leaving
    /// to the menu, using the guest's own <c>profileID</c>. That slot is the guest's own loaded save: co-op
    /// only applies shared progression to its <c>PlayerData</c>, so those saves are allowed. A previous
    /// Harmony guard that suppressed every guest save while connected left the friend's slot at the
    /// pre-session state after a crash or a normal game exit and has been removed. In addition, when a
    /// guest's session ends (host left, timeout, disconnect) the guest saves its own slot once more as soon
    /// as the hero is back in control, so progress from the last moments of the session reaches disk even
    /// without a bench.
    /// </para>
    /// </remarks>
    public static class HostAutoSave
    {
        private const int DefaultIntervalMinutes = 5;
        private const float CheckIntervalSeconds = 0.5f;
        private const double SaveTimeoutSeconds = 20.0;

        private static ConfigEntry<int>? _intervalMinutes;
        private static bool _installed;
        private static bool _eventsBound;
        private static Action? _saveEventHandler;
        private static double _nextBindEventsAt;
        private static bool _saveEventMissingLogged;

        // Host schedule state.
        private static double _lastSaveAt;
        private static double _lastWorldChangeAt;
        private static double _pendingSince;
        private static double _nextCheckAt;
        private static bool _saving;

        // Guest session tracking: the save the guest played on, saved once after the session ends.
        private static PlayerData? _guestSessionSave;
        private static int _guestSessionProfileId;
        private static bool _guestSavePending;
        private static double _guestSavePendingSince;
        private static double _guestSaveRetryAt;

        /// <summary>True while a host auto-save or a guest post-session save is in flight.</summary>
        public static bool IsSaving => _saving;

        /// <summary>The currently configured interval in minutes (0 = periodic save off).</summary>
        public static int IntervalMinutes => _intervalMinutes?.Value ?? DefaultIntervalMinutes;

        /// <summary>
        /// Binds configuration and hooks the game's save events. Safe to call more than once;
        /// failures are logged and never throw.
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

            ResetForNewSession();
            LogInfo($"[AutoSave] Host auto-save every {IntervalMinutes} min (0 = off); guest keeps its own saves and saves once after the session");
        }

        /// <summary>Removes the game save-event subscription. Called from OnDestroy.</summary>
        public static void Uninstall()
        {
            UnbindSaveEvents();
            _installed = false;
            ResetForNewSession();
        }

        /// <summary>
        /// Resets the session timing: the first periodic save waits a full interval and any pending
        /// peer-leave or guest post-session request is cleared. Called by <see cref="Install"/>.
        /// </summary>
        public static void ResetForNewSession()
        {
            _lastSaveAt = Now();
            _lastWorldChangeAt = 0.0;
            _pendingSince = 0.0;
            _nextCheckAt = 0.0;
            _saving = false;
            _guestSessionSave = null;
            _guestSessionProfileId = 0;
            _guestSavePending = false;
            _guestSavePendingSince = 0.0;
            _guestSaveRetryAt = 0.0;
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
            if (!plugin.SessionState.IsHost) return; // a guest's own save is written by its game / post-session save
            if (!IsInGameplayWithSave()) return;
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
                if (session == null)
                {
                    _saving = false;
                    _pendingSince = 0.0;
                    return;
                }

                if (!_eventsBound && Now() >= _nextBindEventsAt) TryBindSaveEvents();

                double now = Now();
                if (_saving && now - _lastSaveAt > SaveTimeoutSeconds)
                {
                    _saving = false;
                    LogWarn("[AutoSave] Save callback did not arrive in time; allowing the next attempt.");
                }

                if (session.IsHost)
                {
                    // Host mode: a guest settlement never belongs to this machine.
                    _guestSavePending = false;
                    _guestSessionSave = null;
                    _guestSessionProfileId = 0;
                    TickHost(session, now);
                    return;
                }

                // Not hosting: no periodic save here (the guest's own game saves its slot).
                _pendingSince = 0.0;
                TickGuest(session, now);
            }
            catch (Exception ex)
            {
                LogWarn($"[AutoSave] Tick error: {ex.Message}");
            }
        }

        private static void TickHost(CoopSessionState session, double now)
        {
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
                    inControl: LocalInControl()))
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

        private static void TickGuest(CoopSessionState session, double now)
        {
            var gm = GameManager.instance;
            var pd = PlayerData.HasInstance ? PlayerData.instance : null;
            bool guestConnected = session.IsConnected && session.IsClient;

            if (guestConnected && _guestSavePending)
            {
                // Reconnected before the post-session save ran: the save continues in the
                // session and will be settled when the session ends again.
                _guestSavePending = false;
                _guestSessionSave = null;
                _guestSessionProfileId = 0;
            }

            if (guestConnected)
            {
                // The guest's own game saves its slot while connected (no suppression). Remember
                // the save it is playing so the end of the session can save that same save once.
                if (IsLoadedSave(gm, pd) && (gm!.profileID != _guestSessionProfileId || !ReferenceEquals(_guestSessionSave, pd)))
                {
                    _guestSessionSave = pd;
                    _guestSessionProfileId = gm.profileID;
                }
                return;
            }

            if (_guestSessionSave != null && _guestSessionProfileId > 0 && !_guestSavePending)
            {
                // The guest session just ended: save the guest's own slot once the hero is in control.
                _guestSavePending = true;
                _guestSavePendingSince = now;
                _guestSaveRetryAt = 0.0;
                LogInfo($"[AutoSave] Guest session ended; will save profile {_guestSessionProfileId} once in control");
            }

            if (!_guestSavePending) return;

            // The game loaded another save or moved to another slot: the request was for the old save.
            if (_guestSessionSave != null && pd != null && !ReferenceEquals(pd, _guestSessionSave) ||
                gm != null && gm.profileID > 0 && gm.profileID != _guestSessionProfileId)
            {
                LogInfo("[AutoSave] Guest pending save dropped: the loaded save changed");
                _guestSavePending = false;
                _guestSessionSave = null;
                _guestSessionProfileId = 0;
                return;
            }

            if (now < _guestSaveRetryAt) return;
            _guestSaveRetryAt = now + CheckIntervalSeconds;

            bool sameLoadedSave = IsLoadedSave(gm, pd) && gm!.profileID == _guestSessionProfileId &&
                                  ReferenceEquals(pd, _guestSessionSave);
            if (!HostAutoSaveSchedule.ShouldSaveGuestAfterSession(
                    now,
                    pendingSince: _guestSavePendingSince,
                    saving: _saving,
                    sameLoadedSave: sameLoadedSave,
                    inControl: LocalInControl()))
            {
                if (HostAutoSaveSchedule.PendingExpired(now, _guestSavePendingSince))
                {
                    LogInfo("[AutoSave] Pending guest save after session end expired before the hero was in control; dropped.");
                    _guestSavePending = false;
                    _guestSessionSave = null;
                    _guestSessionProfileId = 0;
                }
                return;
            }

            _guestSavePending = false;
            _guestSessionSave = null;
            _guestSessionProfileId = 0;
            RequestGuestSave(gm!);
        }

        private static bool IsLoadedSave(GameManager? gm, PlayerData? pd)
            => gm != null && gm.profileID > 0 && gm.playerData != null && pd != null &&
               ReferenceEquals(gm.playerData, pd);

        private static bool RequestHostSave()
        {
            if (!IsInGameplayWithSave()) return false;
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

        private static bool RequestGuestSave(GameManager gm)
        {
            if (!IsInGameplayWithSave()) return false;

            _saving = true;
            _lastSaveAt = Now();
            try
            {
                LogInfo($"[AutoSave] Guest save after session end (profile {gm.profileID})");
                gm.SaveGame(didSave =>
                {
                    _saving = false;
                    if (!didSave) LogWarn("[AutoSave] Guest save after session end reported a failure");
                });
                return true;
            }
            catch (Exception ex)
            {
                _saving = false;
                LogWarn($"[AutoSave] Guest save after session end failed: {ex.Message}");
                return false;
            }
        }

        private static bool IsInGameplayWithSave()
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
        /// The local hero must be under the player's control: not dead, not in a cutscene, not between
        /// rooms, not hazard-respawning, not paused. Matches SSMP's <c>inControl</c> check.
        /// </summary>
        private static bool LocalInControl()
        {
            if (!IsInGameplayWithSave()) return false;
            var hero = HeroController.instance;
            if (hero == null) return false;
            var cState = hero.cState;
            if (cState == null) return false;
            if (cState.dead || cState.transitioning || cState.hazardRespawning) return false;
            if (!hero.acceptingInput || hero.controlReqlinquished) return false;
            return true;
        }

        /// <summary>Hooks the game's save events so the periodic timer restarts after the game itself saves.</summary>
        private static void TryBindSaveEvents()
        {
            try
            {
                if (_eventsBound) return;
                // Tick calls this every frame: retry the binding at most every 30 s and warn once,
                // otherwise a missing event logged a warning 60 times a second forever.
                _nextBindEventsAt = Now() + 30.0;
                var gm = GameManager.instance;
                if (gm == null) return;
                var eventInfo = typeof(GameManager).GetEvent("SavePersistentObjects", BindingFlags.Instance | BindingFlags.Public);
                if (eventInfo == null)
                {
                    if (!_saveEventMissingLogged)
                    {
                        _saveEventMissingLogged = true;
                        LogWarn("[AutoSave] GameManager.SavePersistentObjects event not found; periodic timer will not observe manual saves.");
                    }
                    return;
                }
                var handler = new Action(OnGameSavePersistent);
                eventInfo.AddEventHandler(gm, handler);
                _saveEventHandler = handler;
                _eventsBound = true;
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
                if (!_eventsBound || _saveEventHandler == null) return;
                var gm = GameManager.instance;
                var eventInfo = typeof(GameManager).GetEvent("SavePersistentObjects", BindingFlags.Instance | BindingFlags.Public);
                eventInfo?.RemoveEventHandler(gm, _saveEventHandler);
            }
            catch (Exception ex)
            {
                LogWarn($"[AutoSave] Could not unbind save events: {ex.Message}");
            }
            _saveEventHandler = null;
            _eventsBound = false;
            _nextBindEventsAt = 0.0;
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
