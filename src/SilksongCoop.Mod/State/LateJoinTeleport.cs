using System;
using GlobalEnums;
using SilksongCoop.Core.Chat;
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
    /// Brings a late-joining guest to the host: once the guest has loaded its save (and, for
    /// a fresh save, finished the opening), the chat asks whether it wants to move to the
    /// host. Only a "yes" (see <see cref="YesNoAnswerParser"/>) arms the move; a "no" leaves
    /// the guest where it is. The host keeps announcing its current scene name
    /// (<see cref="HostScenePacket"/>, additive 0x69): when the host is in another room, the
    /// guest goes there with the game's own scene transition first and is placed on safe
    /// ground next to the host once both share the room. A cutscene, a room change or a
    /// pending opening only postpones the move. Nothing is done while the guest is dead,
    /// downed, watching or in spectator mode, and a solo host is never touched.
    /// </summary>
    internal static class LateJoinTeleport
    {
        private enum Stage
        {
            Idle,
            PromptPending,
            Armed,
            Done
        }

        private const float GiveUpSeconds = 180f;
        private const float RetryInterval = 0.25f;
        private const float HostSceneFreshSeconds = 4f;
        private const float HostSceneSendInterval = 1.5f;
        private const float PromptReminderSeconds = 20f;
        private const float PromptTimeoutSeconds = 180f;
        private const int MaxSceneJumps = 8;

        private static bool _installed;
        private static bool _connectedLast;
        private static Stage _stage = Stage.Idle;
        private static float _armedAt;
        private static float _nextAttemptAt;
        private static float _lastPromptAt = -100f;
        private static float _promptStartedAt = -100f;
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
            _stage = Stage.Idle;
            _nextAttemptAt = 0f;
            _lastPromptAt = -100f;
            _promptStartedAt = -100f;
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
                    _stage = Stage.Idle;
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

        /// <summary>
        /// Consumes a plain chat line ("yes" / "no" and their short forms) while the guest is
        /// being asked whether to move to the host. Returns true when the line was the answer
        /// (so the chat does not broadcast it as a player message).
        /// </summary>
        internal static bool TryHandleChatInput(string? raw)
        {
            if (_stage != Stage.PromptPending) return false;

            var answer = YesNoAnswerParser.Parse(raw);
            if (answer == YesNoAnswer.None) return false;

            var session = SilksongCoopPlugin.Instance?.SessionState;
            if (session == null || session.IsConnected != true || session.IsHost == true) return false;
            if (!session.RemotePeerId.HasValue) return false;

            if (answer == YesNoAnswer.Yes)
            {
                _stage = Stage.Armed;
                _armedAt = Time.unscaledTime;
                _nextAttemptAt = 0f;
                _nextSceneJumpAt = 0f;
                SilksongCoopPlugin.LogInfo("[LateJoin] guest accepted the move to the host");
                try { CoopChat.ShowSystem(Loc.T("Moving to the host...")); } catch { }
            }
            else
            {
                _stage = Stage.Done;
                SilksongCoopPlugin.LogInfo("[LateJoin] guest declined the move to the host");
                try { CoopChat.ShowSystem(Loc.T("Staying where you are")); } catch { }
            }
            return true;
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
                _stage = Stage.Idle;
                return;
            }

            if (!_connectedLast)
            {
                _connectedLast = true;
                _stage = Stage.Idle;
                _armedAt = Time.unscaledTime;
                _nextAttemptAt = 0f;
                _lastPromptAt = -100f;
                _promptStartedAt = -100f;
                _hostScene = string.Empty;
                _hostSceneAt = -100f;
                _nextSceneJumpAt = 0f;
                _sceneJumps = 0;
                _jumpScene = string.Empty;
                _fadeInPending = false;
            }

            if (_stage == Stage.Done) return;

            if (_stage == Stage.Armed && Time.unscaledTime - _armedAt > GiveUpSeconds)
            {
                _stage = Stage.Done;
                SilksongCoopPlugin.LogInfo("[LateJoin] teleport to host gave up (timeout)");
                return;
            }

            // No answer in three minutes: the move is cancelled for good — a late "yes" no
            // longer arms it (TryHandleChatInput only accepts answers while PromptPending).
            if (_stage == Stage.PromptPending && Time.unscaledTime - _promptStartedAt >= PromptTimeoutSeconds)
            {
                _stage = Stage.Done;
                SilksongCoopPlugin.LogInfo("[LateJoin] no answer in 3 minutes — move to host cancelled");
                try { CoopChat.ShowSystem(Loc.T("No answer — move to the host cancelled")); } catch { }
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

            float now = Time.unscaledTime;

            // Ask first: the guest decides in chat whether to move to the host.
            if (_stage == Stage.Idle)
            {
                _stage = Stage.PromptPending;
                _lastPromptAt = now;
                _promptStartedAt = now;
                SilksongCoopPlugin.LogInfo($"[LateJoin] asking guest whether to move to the host (room '{scene}')");
                try { CoopChat.ShowSystem(Loc.T("Move to the host? Type yes or no in chat")); } catch { }
                return;
            }

            if (_stage == Stage.PromptPending)
            {
                if (now - _lastPromptAt >= PromptReminderSeconds)
                {
                    _lastPromptAt = now;
                    try { CoopChat.ShowSystem(Loc.T("Move to the host? Type yes or no in chat")); } catch { }
                }
                return;
            }

            // _stage == Stage.Armed: the guest answered yes — the move itself follows.
            // The host is in another room: go there with the game's own scene transition; the
            // placement next to the host happens on the next ticks once this room is shared.
            bool haveHostScene = !string.IsNullOrEmpty(_hostScene) && now - _hostSceneAt <= HostSceneFreshSeconds;
            if (haveHostScene && !string.Equals(_hostScene, scene, StringComparison.Ordinal))
            {
                if (now < _nextSceneJumpAt) return;
                if (_sceneJumps >= MaxSceneJumps)
                {
                    _stage = Stage.Done;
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
                _stage = Stage.Done;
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

            _stage = Stage.Done;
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
