using System;
using GlobalEnums;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.UI;
using UnityEngine;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Brings a late-joining guest to the host: once the guest has loaded its save
    /// (and, for a fresh save, finished the opening), it is moved to safe ground next to
    /// the host if both are in the same room. Runs once per connection; a room change or
    /// a cutscene only postpones it. Nothing is done while the guest is dead, downed,
    /// watching or in spectator mode, and a solo host is never touched.
    /// </summary>
    internal static class LateJoinTeleport
    {
        private const float GiveUpSeconds = 180f;
        private const float RetryInterval = 0.25f;

        private static bool _connectedLast;
        private static bool _armed;
        private static float _armedAt;
        private static float _nextAttemptAt;
        private static bool _done;
        private static float _lastLogAt = -10f;

        /// <summary>Forget the current run (new session / disconnect / plugin unload).</summary>
        public static void Reset()
        {
            _connectedLast = false;
            _armed = false;
            _done = false;
            _nextAttemptAt = 0f;
        }

        public static void Tick()
        {
            try
            {
                Pump();
            }
            catch (Exception ex)
            {
                if (Time.unscaledTime - _lastLogAt > 5f)
                {
                    _lastLogAt = Time.unscaledTime;
                    SilksongCoopPlugin.LogWarn($"[LateJoin] teleport tick error: {ex.Message}");
                }
            }
        }

        private static void Pump()
        {
            var plugin = SilksongCoopPlugin.Instance;
            var session = plugin?.SessionState;
            if (plugin == null || session == null)
                return;

            if (session.IsConnected != true || session.IsHost == true)
            {
                _connectedLast = false;
                _armed = false;
                return;
            }

            if (!_connectedLast)
            {
                _connectedLast = true;
                _armed = true;
                _done = false;
                _armedAt = Time.unscaledTime;
                _nextAttemptAt = 0f;
            }

            if (!_armed || _done) return;

            if (Time.unscaledTime - _armedAt > GiveUpSeconds)
            {
                _armed = false;
                SilksongCoopPlugin.LogInfo("[LateJoin] teleport to host gave up (timeout)");
                return;
            }

            if (Time.unscaledTime < _nextAttemptAt) return;
            _nextAttemptAt = Time.unscaledTime + RetryInterval;

            if (!plugin.IsSaveReady) return;
            var gm = GameManager.instance;
            if (gm == null || gm.IsInSceneTransition) return;
            if (gm.GameState != GameState.PLAYING) return;

            if (!session.RemotePeerId.HasValue) return;
            NetworkPeerId host = session.RemotePeerId.Value;
            if (plugin.HandshakeCoordinator == null || !plugin.HandshakeCoordinator.IsPeerReady(host)) return;

            // Nothing to do while the local player is dead, downed, watching or a spectator.
            var death = plugin.DeathCoordinator;
            if (death != null && death.CurrentState != DeathState.Alive) return;
            if (plugin.ReviveCoordinator?.Spectator.IsActive == true) return;
            var rebind = plugin.RebindCoordinator;
            if (rebind != null && (rebind.IsDowned || rebind.IsWatching)) return;

            var hero = HeroController.SilentInstance;
            if (hero == null || hero.gameObject == null || hero.cState == null) return;
            if (hero.cState.dead || hero.cState.transitioning || hero.cState.hazardRespawning) return;
            if (CutsceneFollower.Playing) return;

            // The opening (Opening_Sequence*) and the first tutorial cinematics keep
            // control away or hold the player in their own scene: wait until the hero is
            // back in control (the game gives it after the opening finishes).
            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? string.Empty;
            if (IsOpeningScene(scene)) return;
            if (!hero.acceptingInput || hero.controlReqlinquished) return;

            // Host must be alive and in the same room; otherwise wait (the tick retries).
            if (death != null && !death.IsRemotePeerAlive(host)) return;
            var spawner = plugin.CloneSpawner;
            if (spawner == null || !spawner.IsRemoteInSameScene(host)) return;
            if (!spawner.TryGetRemotePosition(host, out float hostX, out float hostY)) return;
            if (float.IsNaN(hostX) || float.IsNaN(hostY) || float.IsInfinity(hostX) || float.IsInfinity(hostY)) return;
            if (!spawner.TryGetRemoteSceneHash(host, out int hostSceneHash) ||
                hostSceneHash != gm.sceneNameHash) return;

            Vector3 heroPos = hero.transform.position;
            float dx = heroPos.x - hostX;
            float dy = heroPos.y - hostY;
            if (dx * dx + dy * dy < 9f)
            {
                // Already next to the host.
                _done = true;
                _armed = false;
                return;
            }

            var prober = plugin.GroundProber;
            if (prober == null || !prober.TryFindSafeGround(hostX, hostY, out float safeX, out float safeY)) return;

            hero.transform.position = new Vector3(safeX, safeY, heroPos.z);
            try
            {
                var body = hero.Body;
                if (body != null) body.linearVelocity = Vector2.zero;
            }
            catch { }
            try { GameManager.instance?.cameraCtrl?.PositionToHero(forceDirect: false); } catch { }

            _done = true;
            _armed = false;
            SilksongCoopPlugin.LogInfo($"[LateJoin] moved guest to host at ({safeX:F1}, {safeY:F1}) in {scene} (host at {hostX:F1}, {hostY:F1})");
            try { CoopChat.ShowSystem(Loc.T("Moved to the host")); } catch { }
        }

        private static bool IsOpeningScene(string scene) =>
            string.Equals(scene, "Opening_Sequence", StringComparison.Ordinal) ||
            string.Equals(scene, "Opening_Sequence_Act3", StringComparison.Ordinal);
    }
}
