using System;
using GlobalEnums;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Coordinators;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.UI;
using UnityEngine;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Brings a late-joining guest to the host: once the guest has loaded its save
    /// (and, for a fresh save, finished the opening), it is moved next to the host.
    /// The host keeps announcing its current scene name (<see cref="HostScenePacket"/>,
    /// additive 0x69): when the host is in another room, the guest goes there with the
    /// game's own scene transition first and is placed on safe ground next to the host
    /// once both share the room. Runs once per connection; a cutscene, a room change or
    /// a pending opening only postpones it. Nothing is done while the guest is dead,
    /// downed, watching or in spectator mode, and a solo host is never touched.
    /// </summary>
    internal static class LateJoinTeleport
    {
        private const float GiveUpSeconds = 180f;
        private const float RetryInterval = 0.25f;
        private const float HostSceneFreshSeconds = 4f;
        private const float HostSceneSendInterval = 1.5f;
        private const int MaxSceneJumps = 8;

        private static bool _installed;
        private static bool _connectedLast;
        private static bool _armed;
        private static float _armedAt;
        private static float _nextAttemptAt;
        private static bool _done;
        private static float _lastLogAt = -10f;

        // Guest: where the host is right now (from HostScenePacket).
        private static string _hostScene = string.Empty;
        private static float _hostSceneAt = -100f;
        private static float _nextSceneJumpAt;
        private static int _sceneJumps;
        private static string _jumpScene = string.Empty;
        private static bool _fadeInPending;

        // Host: last announced scene.
        private static string _lastSentScene = string.Empty;
        private static float _lastSentAt = -100f;
        private static uint _sequence;

        /// <summary>Registers the HostScene packet handler. Idempotent.</summary>
        public static void Install()
        {
            if (_installed) return;
            _installed = true;
            try
            {
                ExtendedPacketRouting.Register(PacketType.HostScene, HandlePacket);
            }
            catch (Exception ex)
            {
                _installed = false;
                SilksongCoopPlugin.LogWarn($"[LateJoin] Install failed: {ex.Message}");
            }
        }

        /// <summary>Removes the packet handler and forgets the current run.</summary>
        public static void Uninstall()
        {
            try { ExtendedPacketRouting.Unregister(PacketType.HostScene); } catch { }
            _installed = false;
            Reset();
        }

        /// <summary>Forget the current run (new session / disconnect / plugin unload).</summary>
        public static void Reset()
        {
            _connectedLast = false;
            _armed = false;
            _done = false;
            _nextAttemptAt = 0f;
            _hostScene = string.Empty;
            _hostSceneAt = -100f;
            _nextSceneJumpAt = 0f;
            _sceneJumps = 0;
            _jumpScene = string.Empty;
            _fadeInPending = false;
            _lastSentScene = string.Empty;
            _lastSentAt = -100f;
        }

        public static void Tick()
        {
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                var session = plugin?.SessionState;
                if (plugin == null || session == null) return;

                if (session.IsConnected == true && session.IsHost == true)
                {
                    _connectedLast = false;
                    _armed = false;
                    PumpHostBroadcast(plugin, session);
                    return;
                }

                Pump(plugin, session);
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

        /// <summary>Host: announces the current gameplay scene name (on change and as a keep-alive).</summary>
        private static void PumpHostBroadcast(SilksongCoopPlugin plugin, CoopSessionState session)
        {
            if (session.RemotePeerIds.Count == 0) return;
            if (!plugin.IsSaveReady) return;
            var gm = GameManager.instance;
            if (gm == null || gm.IsInSceneTransition) return;
            if (gm.GameState != GameState.PLAYING) return;

            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? string.Empty;
            if (!HostScenePacket.IsValidSceneName(scene)) return;

            float now = Time.unscaledTime;
            if (string.Equals(scene, _lastSentScene, StringComparison.Ordinal) &&
                now - _lastSentAt < HostSceneSendInterval) return;

            var transport = plugin.ActiveTransport;
            if (transport == null) return;
            var packet = new HostScenePacket
            {
                Header = new PacketHeader(PacketType.HostScene, NetworkChannels.World, ++_sequence, NetworkClock.NowMs),
                Scene = scene
            };
            if (!HostScenePacket.Validate(packet)) return;
            if (!PacketSender.SendToAll(transport, packet, DeliveryMethod.Unreliable, NetworkChannels.World,
                    HostScenePacket.MaxEncodedBytes, plugin.MenuUI?.Diagnostics, "[LateJoin]"))
                return;

            _lastSentScene = scene;
            _lastSentAt = now;
        }

        private static bool HandlePacket(NetworkPeerId peer, PacketHeader header, ref PacketReader reader)
        {
            HostScenePacket packet;
            try
            {
                packet = HostScenePacket.Deserialize(ref reader);
            }
            catch (Exception)
            {
                return false;
            }

            if (reader.Remaining != 0) return false;
            if (packet.Header.PacketId != PacketType.HostScene || !packet.Header.IsValidMagic) return false;
            if (!HostScenePacket.Validate(packet)) return false;

            var session = SilksongCoopPlugin.Instance?.SessionState;
            if (session == null || session.IsConnected != true || session.IsHost == true) return true;
            var host = session.RemotePeerId;
            if (!host.HasValue || host.Value != peer) return true;

            _hostScene = packet.Scene;
            _hostSceneAt = Time.unscaledTime;
            return true;
        }

        private static void Pump(SilksongCoopPlugin plugin, CoopSessionState session)
        {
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
                _hostScene = string.Empty;
                _hostSceneAt = -100f;
                _sceneJumps = 0;
                _jumpScene = string.Empty;
                _fadeInPending = false;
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

            string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? string.Empty;

            // Arrived in the host's room by our own jump: an empty entry gate skips the fade-in,
            // so bring the picture back as soon as the room has loaded.
            if (_fadeInPending && string.Equals(_jumpScene, scene, StringComparison.Ordinal))
            {
                try { gm.FadeSceneIn(); } catch { }
                _fadeInPending = false;
            }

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
            if (IsOpeningScene(scene)) return;
            if (!hero.acceptingInput || hero.controlReqlinquished) return;

            // The host is in another room: go there with the game's own scene transition; the
            // placement next to the host happens on the next ticks once this room is shared.
            float now = Time.unscaledTime;
            bool haveHostScene = !string.IsNullOrEmpty(_hostScene) && now - _hostSceneAt <= HostSceneFreshSeconds;
            if (haveHostScene && !string.Equals(_hostScene, scene, StringComparison.Ordinal))
            {
                if (now < _nextSceneJumpAt) return;
                if (_sceneJumps >= MaxSceneJumps)
                {
                    _armed = false;
                    SilksongCoopPlugin.LogInfo($"[LateJoin] gave up moving to host room after {_sceneJumps} tries");
                    return;
                }
                if (TryJumpToScene(gm, _hostScene))
                {
                    _nextSceneJumpAt = now + 3f;
                    _nextAttemptAt = now + 2f;
                    return;
                }
                _nextSceneJumpAt = now + 1f;
                return;
            }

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

        /// <summary>
        /// Loads the host's room through the game's own scene transition. The entry gate name
        /// is left empty: the game then places the hero at the room's first transition point
        /// (or leaves it to us when the room has none) and skips the entry walk; the fade-in
        /// that the empty gate skips is issued by <see cref="Pump"/> once the room is loaded.
        /// </summary>
        private static bool TryJumpToScene(GameManager gm, string hostScene)
        {
            try
            {
                if (gm == null || !HostScenePacket.IsValidSceneName(hostScene)) return false;
                if (string.Equals(gm.sceneName, hostScene, StringComparison.Ordinal)) return false;
                if (gm.IsInSceneTransition) return false;

                gm.BeginSceneTransition(new GameManager.SceneLoadInfo
                {
                    SceneName = hostScene,
                    EntryGateName = string.Empty,
                    EntrySkip = true,
                    PreventCameraFadeOut = false,
                    WaitForSceneTransitionCameraFade = false,
                    Visualization = GameManager.SceneLoadVisualizations.Default,
                    AlwaysUnloadUnusedAssets = true
                });
                _sceneJumps++;
                _jumpScene = hostScene;
                _fadeInPending = true;
                SilksongCoopPlugin.LogInfo($"[LateJoin] guest moves to the host's room '{hostScene}' (try {_sceneJumps})");
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[LateJoin] move to host room '{hostScene}' failed: {ex.Message}");
                return false;
            }
        }

        private static bool IsOpeningScene(string scene) =>
            string.Equals(scene, "Opening_Sequence", StringComparison.Ordinal) ||
            string.Equals(scene, "Opening_Sequence_Act3", StringComparison.Ordinal);
    }
}
