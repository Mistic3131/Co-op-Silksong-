using System;
using System.Collections.Generic;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.State;
using SilksongCoop.Mod.UI;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.Coordinators
{
    /// <summary>
    /// Waiting Room and synchronised start coordinator (packet 0x64, <c>SessionFlow</c>).
    /// The host keeps a waiting room open until Start is pressed; guests see the roster and
    /// wait with their gameplay input held. When the host presses Start every player's gate
    /// lifts at the same moment, computed from the host's start timestamp and the send
    /// timestamp carried in the packet header (no wall-clock synchronisation needed).
    /// Late joiners and reconnects receive a Start whose moment already passed and enter
    /// immediately; a lone host is never gated so solo play is not obstructed.
    /// </summary>
    public sealed class SessionFlowCoordinator : IDisposable
    {
        private static SessionFlowCoordinator? _instance;

        /// <summary>The active coordinator instance, or null before installation.</summary>
        public static SessionFlowCoordinator? Instance => _instance;

        private readonly CoopSessionState _sessionState;
        private readonly SessionFlowState _state = new SessionFlowState();
        private readonly HashSet<ulong> _enteredPeers = new HashSet<ulong>();
        private readonly Dictionary<ulong, float> _pendingStartAcks = new Dictionary<ulong, float>();
        private readonly HashSet<ulong> _knownPeerValues = new HashSet<ulong>();

        private int _lastTickFrame = -1;
        private float _nextWaitingBroadcast;
        private float _nextPresenceSend;
        private bool _forceBroadcast;
        private bool _startAnnounced;
        private bool _enteredAcked;
        private bool _newGameHandled;
        private bool _guestInitialized;
        private bool _guestWasWaiting;
        private bool _gateApplied;
        private bool _controlRelinquishedByGate;
        private int _gateSceneHandle = -1;
        private bool _overlayVisible;
        private bool _gateActive;
        private bool _sessionActive;
        private bool _localInGameplay;
        private bool _disposed;

        private static float NowSeconds => Time.unscaledTime;
        private static long LocalNowMs => (long)(Time.unscaledTime * 1000.0);

        private INetworkTransport? Transport => SilksongCoopPlugin.Instance?.ActiveTransport;

        private INetworkDiagnostics? Diagnostics => SilksongCoopPlugin.Instance?.MenuUI?.Diagnostics;

        // ── Public UI surface ──────────────────────────────────────────────────

        /// <summary>True when a host is hosting/connected or a guest is connected.</summary>
        public bool IsSessionActive => _sessionActive;

        /// <summary>True when the waiting room overlay should be shown.</summary>
        public bool IsOverlayVisible => _overlayVisible;

        /// <summary>True when the local player is the host.</summary>
        public bool IsHost => _state.IsHost;

        /// <summary>Current flow phase.</summary>
        public SessionFlowPhase Phase => _state.Phase;

        /// <summary>True while the start moment is scheduled or already passed.</summary>
        public bool HasStarted => _state.Phase == SessionFlowPhase.Started;

        /// <summary>True while the host may press Start.</summary>
        public bool CanStart => _state.IsHost && _state.Phase == SessionFlowPhase.Waiting && _sessionActive;

        /// <summary>Current waiting room roster.</summary>
        public IReadOnlyList<SessionFlowRosterItem> Roster => _state.Roster;

        /// <summary>True when the host is playing a new save opening.</summary>
        public bool NewGame => _state.NewGame;

        /// <summary>True while the waiting-room gate holds gameplay input.</summary>
        public bool IsGateActive => _gateActive;

        /// <summary>True when the local game currently stands in a loaded save.</summary>
        public bool IsLocalInGameplay => _localInGameplay;

        /// <summary>Seconds left until the scheduled start moment (0 when none).</summary>
        public float SecondsUntilStart
        {
            get
            {
                if (_state.Phase != SessionFlowPhase.Starting) return 0f;
                long remaining = _state.GateLiftAtLocalMs - LocalNowMs;
                return remaining <= 0 ? 0f : remaining / 1000f;
            }
        }

        /// <summary>Creates a coordinator bound to the shared session state.</summary>
        public SessionFlowCoordinator(CoopSessionState sessionState)
        {
            _sessionState = sessionState ?? throw new ArgumentNullException(nameof(sessionState));
        }

        /// <summary>
        /// Ensures a single installed coordinator for <paramref name="sessionState"/>.
        /// Safe to call from both the menu and the plugin startup.
        /// </summary>
        public static SessionFlowCoordinator EnsureInstalled(CoopSessionState sessionState)
        {
            if (sessionState == null) throw new ArgumentNullException(nameof(sessionState));
            var existing = _instance;
            if (existing != null && !existing._disposed && ReferenceEquals(existing._sessionState, sessionState))
                return existing;

            existing?.Dispose();
            var created = new SessionFlowCoordinator(sessionState);
            _instance = created;
            created.Install();
            return created;
        }

        /// <summary>Registers the 0x64 packet handler (idempotent).</summary>
        public void Install()
        {
            try
            {
                ExtendedPacketRouting.Register(PacketType.SessionFlow, HandlePacket);
                SilksongCoopPlugin.LogInfo("[SessionFlow] Waiting room coordinator installed");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] Install failed: {ex.Message}");
            }
        }

        /// <summary>Removes the active coordinator and releases the gate.</summary>
        public static void Uninstall()
        {
            var instance = _instance;
            _instance = null;
            if (instance == null) return;
            try
            {
                instance.Dispose();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] Uninstall failed: {ex.Message}");
            }
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try
            {
                if (ReferenceEquals(_instance, this))
                {
                    _instance = null;
                    ExtendedPacketRouting.Unregister(PacketType.SessionFlow);
                }
                ApplyGate(false);
                _state.Reset();
                _enteredPeers.Clear();
                _pendingStartAcks.Clear();
                _knownPeerValues.Clear();
                _overlayVisible = false;
                _gateActive = false;
                _sessionActive = false;
                SessionFlowRuntime.Reset();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] Dispose error: {ex.Message}");
            }
        }

        /// <summary>
        /// Optional transport-event hook: a new peer connected. Tick also detects this by
        /// polling the peer list; the hook only makes the reaction immediate.
        /// </summary>
        public void OnPeerConnected(NetworkPeerId peer)
        {
            _forceBroadcast = true;
            if (_state.IsHost && (_state.Phase == SessionFlowPhase.Starting || _state.Phase == SessionFlowPhase.Started))
            {
                if (!_enteredPeers.Contains(peer.Value) && !_pendingStartAcks.ContainsKey(peer.Value))
                    _pendingStartAcks[peer.Value] = NowSeconds;
            }
        }

        /// <summary>Optional transport-event hook: a peer disconnected.</summary>
        public void OnPeerDisconnected(NetworkPeerId peer)
        {
            _enteredPeers.Remove(peer.Value);
            _pendingStartAcks.Remove(peer.Value);
            _knownPeerValues.Remove(peer.Value);
            _forceBroadcast = true;
        }

        /// <summary>
        /// Host action: press Start. Broadcasts the go signal to every connected player and
        /// schedules the local lift. Ignored on guests and once the session started.
        /// </summary>
        public bool RequestStart()
        {
            try
            {
                if (_disposed) return false;
                var session = _sessionState;
                if (session == null || !session.IsHost) return false;
                bool active = session.IsConnected || session.Status == SessionStatus.Hosting;
                if (!active) return false;

                if (!_state.IsHost)
                {
                    var local = LocalPeer();
                    _state.BeginHost(local.Value, CleanLocalName(local));
                    _startAnnounced = false;
                    _enteredPeers.Clear();
                    _pendingStartAcks.Clear();
                }

                bool opening = IsOpeningScene(out string sceneName);
                if (opening) _state.SetNewGame(true, sceneName);
                if (!_state.TryPressStart(NetworkClock.NowMs, LocalNowMs,
                        SessionFlowState.DefaultStartLeadMs, _state.NewGame, _state.TargetScene))
                {
                    return false;
                }

                SilksongCoopPlugin.LogInfo($"[SessionFlow] Host pressed Start (lead {SessionFlowState.DefaultStartLeadMs} ms)");
                var transport = Transport;
                if (transport != null && session.IsConnected)
                {
                    var peers = session.RemotePeerIds;
                    for (int i = 0; i < peers.Count; i++)
                    {
                        ulong value = peers[i].Value;
                        if (_enteredPeers.Contains(value)) continue;
                        _pendingStartAcks[value] = NowSeconds + 1f;
                        SendStartTo(transport, peers[i]);
                    }
                }
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] RequestStart failed: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// Per-frame update: polls the session state, drives the host waiting room or guest
        /// timers, applies the gameplay gate and publishes <see cref="SessionFlowRuntime"/>.
        /// Frame-idempotent: safe to call from both the plugin and the menu.
        /// </summary>
        public void Tick()
        {
            if (_disposed) return;
            int frame = Time.frameCount;
            if (frame == _lastTickFrame) return;
            _lastTickFrame = frame;
            try
            {
                TickCore();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] Tick error: {ex.Message}");
            }
        }

        private void TickCore()
        {
            var session = _sessionState;
            if (session == null) return;

            bool isHost = session.IsHost;
            bool connected = session.IsConnected;
            bool active = connected || (isHost && session.Status == SessionStatus.Hosting);
            var peers = session.RemotePeerIds;
            int peerCount = connected && peers != null ? peers.Count : 0;
            IReadOnlyList<NetworkPeerId> peerList = peers ?? Array.Empty<NetworkPeerId>();

            _sessionActive = active;
            _localInGameplay = IsLocalInGameplayScene();

            if (!active)
            {
                if (_state.Phase != SessionFlowPhase.Inactive || _gateApplied || _controlRelinquishedByGate || _guestInitialized)
                    ResetLocalFlow();
                _overlayVisible = false;
                _gateActive = false;
                SessionFlowRuntime.Update(false, false, false);
                return;
            }

            if (isHost) TickHost(session, peerList, peerCount);
            else TickGuest(session, peerList, peerCount);

            long localNowMs = LocalNowMs;
            _overlayVisible = _state.ShouldShowOverlay(active, localNowMs, peerCount);
            _gateActive = _state.IsGateDown(localNowMs, peerCount);
            ApplyGate(_gateActive);
            SessionFlowRuntime.Update(_overlayVisible, _state.Phase == SessionFlowPhase.Started, _gateActive);
        }

        private void TickHost(CoopSessionState session, IReadOnlyList<NetworkPeerId> peers, int peerCount)
        {
            var local = LocalPeer();
            string localName = CleanLocalName(local);

            if (!_state.IsHost || _state.Phase == SessionFlowPhase.Inactive)
            {
                _state.BeginHost(local.Value, localName);
                _startAnnounced = false;
                _enteredPeers.Clear();
                _pendingStartAcks.Clear();
                _knownPeerValues.Clear();
                _forceBroadcast = true;
                SilksongCoopPlugin.LogInfo($"[SessionFlow] Host waiting room opened (local peer {local.Value})");
            }

            bool opening = IsOpeningScene(out string sceneName);
            bool newGameChanged = _state.SetNewGame(opening, sceneName);
            bool rosterChanged = _state.ObservePeers(peers, local.Value, localName);

            if (peers != null)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    if (_knownPeerValues.Add(peers[i].Value)) _forceBroadcast = true;
                }
                if (_knownPeerValues.Count > 0)
                    _knownPeerValues.RemoveWhere(value => !ContainsPeer(peers, value));
            }
            CleanupPendingAcks(peers);

            if (_state.Phase == SessionFlowPhase.Waiting)
            {
                bool due = NowSeconds >= _nextWaitingBroadcast;
                if (rosterChanged || newGameChanged || _forceBroadcast || (due && peerCount > 0))
                {
                    _forceBroadcast = false;
                    _nextWaitingBroadcast = NowSeconds + 1f;
                    BroadcastWaiting(session);
                }
            }
            else if (_state.Phase == SessionFlowPhase.Starting || _state.Phase == SessionFlowPhase.Started)
            {
                if (newGameChanged) SendStartToAll(session);
                if (peers != null)
                {
                    for (int i = 0; i < peers.Count; i++)
                    {
                        ulong value = peers[i].Value;
                        if (_enteredPeers.Contains(value)) continue;
                        if (!_pendingStartAcks.ContainsKey(value)) _pendingStartAcks[value] = NowSeconds;
                    }
                }
                SendPendingStarts(peers);
            }

            _state.Advance(LocalNowMs);
            if (_state.Phase == SessionFlowPhase.Started && !_startAnnounced)
            {
                _startAnnounced = true;
                SilksongCoopPlugin.LogInfo("[SessionFlow] Start moment reached on host; gate lifted");
                CoopChat.AnnounceSystem(Loc.T("The co-op session has started - let's go!"));
            }
        }

        private void TickGuest(CoopSessionState session, IReadOnlyList<NetworkPeerId> peers, int peerCount)
        {
            var local = LocalPeer();
            string localName = CleanLocalName(local);

            if (!_guestInitialized)
            {
                _guestInitialized = true;
                if (_state.IsHost || (_state.Phase == SessionFlowPhase.Inactive && _state.LocalPeerValue == 0))
                    _state.BeginGuest(local.Value, localName);
                else
                    _state.EnsureGuestIdentity(local.Value, localName);
                _enteredAcked = false;
                _newGameHandled = false;
                _guestWasWaiting = false;
                _nextPresenceSend = 0f;
            }

            if (_state.Phase == SessionFlowPhase.Waiting || _state.Phase == SessionFlowPhase.Starting)
                _guestWasWaiting = true;

            if (_state.Phase == SessionFlowPhase.Inactive || _state.Phase == SessionFlowPhase.Waiting)
            {
                if (NowSeconds >= _nextPresenceSend)
                {
                    _nextPresenceSend = NowSeconds + 1f;
                    SendPresence(session, local);
                }
            }

            _state.Advance(LocalNowMs);

            if (_state.Phase == SessionFlowPhase.Started && !_enteredAcked)
            {
                _enteredAcked = true;
                if (_guestWasWaiting)
                {
                    SilksongCoopPlugin.LogInfo("[SessionFlow] Start moment reached on guest; gate lifted");
                    CoopChat.ShowSystem(Loc.T("The host started the session - go!"));
                }
                else
                {
                    SilksongCoopPlugin.LogInfo("[SessionFlow] Session already started; entering immediately");
                }
                SendEntered(session, local);
            }

            if (_state.Phase == SessionFlowPhase.Started && _state.NewGame)
                TryStartNewGameOnGuest();
        }

        // ── Gate ───────────────────────────────────────────────────────────────

        private void ApplyGate(bool shouldGate)
        {
            if (shouldGate)
            {
                _gateApplied = true;
                try
                {
                    var hero = HeroController.instance;
                    if (hero == null || hero.gameObject == null) return;
                    if (!IsCoopGameplayScene()) return;
                    if (hero.cState == null || hero.cState.dead || hero.cState.transitioning || hero.cState.hazardRespawning)
                        return;
                    if (hero.acceptingInput)
                    {
                        hero.RelinquishControl();
                        _controlRelinquishedByGate = true;
                        _gateSceneHandle = SceneManager.GetActiveScene().handle;
                    }
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[SessionFlow] Gate hold failed: {ex.Message}");
                }
                return;
            }

            if (!_gateApplied && !_controlRelinquishedByGate) return;
            _gateApplied = false;
            if (!_controlRelinquishedByGate) return;
            _controlRelinquishedByGate = false;

            try
            {
                if (_gateSceneHandle != -1 && SceneManager.GetActiveScene().handle != _gateSceneHandle)
                    return;
                var hero = HeroController.instance;
                if (hero == null || hero.gameObject == null) return;
                if (hero.cState != null && (hero.cState.dead || hero.cState.transitioning || hero.cState.hazardRespawning))
                    return;
                if (hero.controlReqlinquished) hero.RegainControl();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] Gate release failed: {ex.Message}");
            }
            finally
            {
                _gateSceneHandle = -1;
            }
        }

        private static bool IsCoopGameplayScene()
        {
            var gm = GameManager.instance;
            if (gm == null) return false;
            if (gm.IsGameplayScene()) return true;
            return InGameCutsceneInfo.IsInCutscene && !gm.IsMenuScene() && !gm.IsCinematicScene();
        }

        private static bool IsLocalInGameplayScene()
        {
            try
            {
                var gm = GameManager.instance;
                if (gm == null || gm.profileID <= 0) return false;
                return IsCoopGameplayScene();
            }
            catch
            {
                return false;
            }
        }

        // ── New game opening ───────────────────────────────────────────────────

        private void TryStartNewGameOnGuest()
        {
            if (_newGameHandled) return;
            if (_state.Phase != SessionFlowPhase.Started || !_state.NewGame) return;
            _newGameHandled = true;

            try
            {
                CoopChat.ShowSystem(Loc.T("The host started a new game - the opening plays together!"));
                var gm = GameManager.instance;
                if (gm == null) return;

                string activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
                if (activeScene == "Opening_Sequence" || activeScene == "Opening_Sequence_Act3") return;

                if (!gm.IsMenuScene())
                {
                    SilksongCoopPlugin.LogInfo("[SessionFlow] New-game start: guest is in a save; leaving it untouched");
                    return;
                }
                if (gm.profileID <= 0)
                {
                    SilksongCoopPlugin.LogWarn("[SessionFlow] New-game start: no profile slot selected; start a New Game manually");
                    return;
                }

                SilksongCoopPlugin.LogInfo($"[SessionFlow] New-game start: starting a new game on slot {gm.profileID} for the shared opening");
                // StartNewGame replaces PlayerData in place: do not let the save-scope tracker read
                // that as a save switch (it would disconnect the guest from the party).
                try { SilksongCoopPlugin.Instance?.ResetSaveScopeTrackingForNewGame(); } catch { }
                gm.StartNewGame(false, false);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] New-game start failed: {ex.Message}");
            }
        }

        // ── Sending ────────────────────────────────────────────────────────────

        private void BroadcastWaiting(CoopSessionState session)
        {
            var transport = Transport;
            if (transport == null || !session.IsConnected) return;
            try
            {
                var packet = _state.BuildWaitingPacket();
                packet.Header = new PacketHeader(PacketType.SessionFlow, NetworkChannels.World, 0, NetworkClock.NowMs);
                PacketSender.SendToAll(transport, packet, DeliveryMethod.ReliableOrdered,
                    NetworkChannels.World, SessionFlowPacket.MaxWireSize, Diagnostics, "[SessionFlow]");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] BroadcastWaiting failed: {ex.Message}");
            }
        }

        private void SendStartTo(INetworkTransport transport, NetworkPeerId peer)
        {
            try
            {
                var packet = _state.BuildStartPacket();
                packet.Header = new PacketHeader(PacketType.SessionFlow, NetworkChannels.World, 0, NetworkClock.NowMs);
                PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered,
                    NetworkChannels.World, SessionFlowPacket.MaxWireSize, Diagnostics, "[SessionFlow]");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] SendStart failed: {ex.Message}");
            }
        }

        private void SendStartToAll(CoopSessionState session)
        {
            var transport = Transport;
            if (transport == null || !session.IsConnected) return;
            var peers = session.RemotePeerIds;
            for (int i = 0; i < peers.Count; i++) SendStartTo(transport, peers[i]);
        }

        private void SendPendingStarts(IReadOnlyList<NetworkPeerId>? peers)
        {
            if (peers == null || peers.Count == 0) return;
            if (_state.Phase != SessionFlowPhase.Starting && _state.Phase != SessionFlowPhase.Started) return;
            var transport = Transport;
            if (transport == null || !_sessionState.IsConnected) return;

            float now = NowSeconds;
            for (int i = 0; i < peers.Count; i++)
            {
                ulong value = peers[i].Value;
                if (_enteredPeers.Contains(value)) continue;
                if (_pendingStartAcks.TryGetValue(value, out float next) && now < next) continue;
                _pendingStartAcks[value] = now + 1f;
                SendStartTo(transport, peers[i]);
            }
        }

        private void SendPresence(CoopSessionState session, NetworkPeerId local)
        {
            var hostPeer = session.RemotePeerId;
            if (!hostPeer.HasValue) return;
            if (hostPeer.Value.Value == local.Value) return;
            var transport = Transport;
            if (transport == null || !session.IsConnected) return;

            try
            {
                var packet = new SessionFlowPacket
                {
                    Header = new PacketHeader(PacketType.SessionFlow, NetworkChannels.World, 0, NetworkClock.NowMs),
                    Kind = SessionFlowKind.Presence,
                    Flags = SessionFlowFlags.Ready,
                    PeerValue = local.Value,
                    Revision = _state.Revision,
                    StartAtMs = 0,
                    Name = CleanLocalName(local),
                    Scene = string.Empty,
                    PlayerCount = 0,
                    Players = null
                };
                PacketSender.SendTo(transport, hostPeer.Value, packet, DeliveryMethod.ReliableOrdered,
                    NetworkChannels.World, SessionFlowPacket.MaxWireSize, Diagnostics, "[SessionFlow]");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] SendPresence failed: {ex.Message}");
            }
        }

        private void SendEntered(CoopSessionState session, NetworkPeerId local)
        {
            var hostPeer = session.RemotePeerId;
            if (!hostPeer.HasValue) return;
            var transport = Transport;
            if (transport == null || !session.IsConnected) return;

            try
            {
                var packet = new SessionFlowPacket
                {
                    Header = new PacketHeader(PacketType.SessionFlow, NetworkChannels.World, 0, NetworkClock.NowMs),
                    Kind = SessionFlowKind.Entered,
                    Flags = SessionFlowFlags.None,
                    PeerValue = local.Value,
                    Revision = _state.Revision,
                    StartAtMs = 0,
                    Name = CleanLocalName(local),
                    Scene = string.Empty,
                    PlayerCount = 0,
                    Players = null
                };
                PacketSender.SendTo(transport, hostPeer.Value, packet, DeliveryMethod.ReliableOrdered,
                    NetworkChannels.World, SessionFlowPacket.MaxWireSize, Diagnostics, "[SessionFlow]");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] SendEntered failed: {ex.Message}");
            }
        }

        // ── Receiving ──────────────────────────────────────────────────────────

        private bool HandlePacket(NetworkPeerId peer, PacketHeader header, ref PacketReader reader)
        {
            try
            {
                if (header.ChannelId != NetworkChannels.World) return false;

                SessionFlowPacket packet;
                try
                {
                    packet = SessionFlowPacket.Deserialize(ref reader);
                }
                catch (FormatException)
                {
                    return false;
                }
                catch (InvalidOperationException)
                {
                    return false;
                }

                if (reader.Remaining != 0) return false;
                if (!SessionFlowPacket.Validate(in packet)) return false;

                var session = _sessionState;
                if (session == null || !session.IsConnected) return true;

                if (session.IsHost)
                {
                    if (!IsRemotePeer(session, peer)) return false;

                    if (packet.Kind == SessionFlowKind.Presence)
                    {
                        string name = SessionFlowPacket.SanitizeName(packet.Name, peer.DisplayName);
                        bool ready = (packet.Flags & SessionFlowFlags.Ready) != 0;
                        if (_state.HandlePresence(peer.Value, name, ready) && _state.Phase == SessionFlowPhase.Waiting)
                        {
                            BroadcastWaiting(session);
                            _nextWaitingBroadcast = NowSeconds + 1f;
                        }
                        return true;
                    }

                    if (packet.Kind == SessionFlowKind.Entered)
                    {
                        if (_enteredPeers.Add(peer.Value))
                        {
                            _pendingStartAcks.Remove(peer.Value);
                            SilksongCoopPlugin.LogInfo($"[SessionFlow] Peer {peer.DisplayName} entered the game");
                        }
                        return true;
                    }

                    // A guest may not send host-authoritative waiting room / start packets.
                    return false;
                }

                var hostPeer = session.RemotePeerId;
                if (!hostPeer.HasValue || hostPeer.Value.Value != peer.Value) return false;

                // A packet can arrive before the first guest tick initialised the state.
                if (!_state.IsHost)
                {
                    var localGuest = LocalPeer();
                    _state.EnsureGuestIdentity(localGuest.Value, CleanLocalName(localGuest));
                }

                if (packet.Kind == SessionFlowKind.Waiting)
                {
                    if (_state.ApplyWaiting(in packet, LocalNowMs))
                    {
                        SilksongCoopPlugin.LogInfo($"[SessionFlow] Waiting room roster updated: {packet.PlayerCount} player(s), revision {packet.Revision}");
                    }
                    return true;
                }

                if (packet.Kind == SessionFlowKind.Start)
                {
                    var outcome = _state.ApplyStart(in packet, header.Timestamp, LocalNowMs);
                    if (outcome == SessionFlowStartOutcome.Scheduled)
                    {
                        long remaining = Math.Max(0, _state.GateLiftAtLocalMs - LocalNowMs);
                        SilksongCoopPlugin.LogInfo($"[SessionFlow] Start received; gate lifts in {remaining} ms");
                    }
                    else if (outcome == SessionFlowStartOutcome.StartedNow)
                    {
                        SilksongCoopPlugin.LogInfo("[SessionFlow] Start received; entering immediately");
                    }
                    return true;
                }

                return false;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] Packet handler error: {ex.Message}");
                return false;
            }
        }

        private static bool IsRemotePeer(CoopSessionState session, NetworkPeerId peer)
        {
            var peers = session.RemotePeerIds;
            if (peers == null) return false;
            for (int i = 0; i < peers.Count; i++)
            {
                if (peers[i].Value == peer.Value) return true;
            }
            return false;
        }

        private static bool ContainsPeer(IReadOnlyList<NetworkPeerId> peers, ulong value)
        {
            for (int i = 0; i < peers.Count; i++)
            {
                if (peers[i].Value == value) return true;
            }
            return false;
        }

        private void CleanupPendingAcks(IReadOnlyList<NetworkPeerId>? peers)
        {
            if (_pendingStartAcks.Count == 0) return;
            if (peers == null || peers.Count == 0)
            {
                _pendingStartAcks.Clear();
                _enteredPeers.Clear();
                return;
            }
            List<ulong>? gone = null;
            foreach (var pair in _pendingStartAcks)
            {
                if (!ContainsPeer(peers, pair.Key))
                {
                    gone ??= new List<ulong>();
                    gone.Add(pair.Key);
                }
            }
            if (gone != null)
            {
                foreach (ulong value in gone)
                {
                    _pendingStartAcks.Remove(value);
                    _enteredPeers.Remove(value);
                }
            }
            if (_enteredPeers.Count > 0)
            {
                var stale = new List<ulong>();
                foreach (ulong value in _enteredPeers)
                {
                    if (!ContainsPeer(peers, value)) stale.Add(value);
                }
                foreach (ulong value in stale) _enteredPeers.Remove(value);
            }
        }

        // ── Helpers ────────────────────────────────────────────────────────────

        private void ResetLocalFlow()
        {
            ApplyGate(false);
            _state.Reset();
            _enteredPeers.Clear();
            _pendingStartAcks.Clear();
            _knownPeerValues.Clear();
            _forceBroadcast = false;
            _startAnnounced = false;
            _enteredAcked = false;
            _newGameHandled = false;
            _guestInitialized = false;
            _guestWasWaiting = false;
            _overlayVisible = false;
            _gateActive = false;
        }

        private NetworkPeerId LocalPeer()
        {
            var local = _sessionState.LocalPeerId;
            if (local.HasValue) return local.Value;
            var transport = Transport;
            return transport?.LocalPeerId ?? new NetworkPeerId(1, "Host");
        }

        private static string CleanLocalName(NetworkPeerId local) =>
            SessionFlowPacket.SanitizeName(local.DisplayName, "Player " + local.Value);

        private static bool IsOpeningScene(out string sceneName)
        {
            sceneName = SceneManager.GetActiveScene().name ?? string.Empty;
            return sceneName == "Opening_Sequence" || sceneName == "Opening_Sequence_Act3";
        }
    }
}
