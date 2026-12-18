using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Core.State
{
    /// <summary>
    /// Coordinates the death lifecycle, spectator mode, and revive mechanics for co-op players.
    /// </summary>
    public partial class DeathLifecycleCoordinator : IDeathLifecycleCoordinator
    {
        #region Fields

        private static void Log(string msg) => CoopLog.Warn(msg);

        private readonly object _lock = new object();

        private DeathState _currentState = DeathState.Alive;
        private bool _isPartnerAlive = true;
        private float _remainingSpectatorTime;
        private (float X, float Y) _lastPartnerPosition = (0f, 0f);
        private uint _currentEpoch = 1;
        private readonly Dictionary<NetworkPeerId, uint> _peerEpochs = new();

        // True when a higher epoch was adopted from a peer while this player was still in
        // its own respawn cycle. Finishing that cycle must NOT advance the epoch again:
        // the peer already advanced it for the same wipe, and double-advancing made the
        // receiver discard the peer's genuine deaths as stale until the next sync.
        private bool _adoptedEpochDuringRespawn;

        // The peer selected for the current revive attempt. Kept separate from
        // LastPartnerPosition so the plugin can verify that the scene it is about to
        // revive into belongs to the same player the coordinator picked.
        private NetworkPeerId? _reviveTargetPeer;
        private (float X, float Y) _reviveTargetPosition = (0f, 0f);

        // Local death position is used to pick the nearest living partner when a
        // session has more than one. Without it the selection depended on dictionary
        // order and could target a player on the other side of the room.
        private (float X, float Y) _localDeathPosition = (0f, 0f);

        private sealed class PartnerState
        {
            public bool Alive;
            public float X;
            public float Y;
            // True while the peer is bound in a Rebind cocoon: not up (cannot fight, rescue
            // or be a revive target) but not gone either; a friend's Bind frees them.
            public bool Downed;
        }

        // Set while a fight-watch or Rebind cocoon holds the spectator countdown: the timer
        // must not run out and request a partner revive while the fight outcome / rescue is
        // still pending. Cleared by every normal exit from the spectator state.
        private bool _holdSpectatingCountdown;

        // Set when a held death (downed/weekly watch) is being turned into a real death:
        // the next PlayerDead hook must not suppress it back into spectator mode.
        private bool _forceRealDeath;

        private readonly Dictionary<NetworkPeerId, PartnerState> _partners =
            new Dictionary<NetworkPeerId, PartnerState>();

        // Peers explicitly registered by the plugin. Packets from a legacy 2-player peer
        // also create _partners entries lazily, so a non-empty _partners dictionary alone
        // cannot tell a real 3+ session from the legacy single-partner path.
        private readonly HashSet<NetworkPeerId> _explicitPeers =
            new HashSet<NetworkPeerId>();

        // Peers whose clone is currently in the local scene. Revive and spectator-camera
        // selection prefer these so a nearby player in another room is not chosen over a
        // reachable one. An empty set means "unknown" and preserves legacy behaviour.
        private readonly HashSet<NetworkPeerId> _sameScenePeers =
            new HashSet<NetworkPeerId>();

        // A solo bench fallback must not announce success before the reload finishes.
        // The plugin uses BeginSoloBenchRespawn; the legacy ForceBenchRespawn(false)
        // overload keeps its immediate packet for existing callers/tests.
        private bool _pendingSoloBenchRespawn;

        #endregion

        #region Properties

        public DeathState CurrentState
        {
            get { lock (_lock) { return _currentState; } }
            private set { lock (_lock) { _currentState = value; } }
        }

        public bool IsPartnerAlive
        {
            get
            {
                lock (_lock)
                {
                    if (_partners.Count > 0)
                    {
                        return AnyPartnerAliveLocked();
                    }
                    return _isPartnerAlive;
                }
            }
            set
            {
                lock (_lock)
                {
                    _isPartnerAlive = value;
                    // Legacy callers/tests set the aggregate directly. Keep per-peer
                    // entries consistent with that explicit override.
                    foreach (var partner in _partners.Values)
                    {
                        partner.Alive = value;
                    }
                }
            }
        }

        public float RemainingSpectatorTime
        {
            get { lock (_lock) { return _remainingSpectatorTime; } }
            private set { lock (_lock) { _remainingSpectatorTime = value; } }
        }

        /// <summary>
        /// True while a fight-watch or Rebind flow holds the spectator countdown: the timer does
        /// not tick and does not request a partner revive until the flow releases it.
        /// </summary>
        public bool HoldSpectatingCountdown
        {
            get { lock (_lock) { return _holdSpectatingCountdown; } }
            set { lock (_lock) { _holdSpectatingCountdown = value; } }
        }

        /// <summary>True when the local player is bound in a Rebind cocoon (waiting for a friend's Bind).</summary>
        public bool IsDowned
        {
            get { lock (_lock) { return _currentState == DeathState.Downed; } }
        }

        private float _reviveCooldownDuration = 20.0f;

        public float ReviveCooldownDuration
        {
            get => _reviveCooldownDuration;
            set => _reviveCooldownDuration = Math.Clamp(value, 15f, 30f);
        }

        /// <summary>
        /// Gets or sets the last known position of the remote partner for revive targeting.
        /// </summary>
        public (float X, float Y) LastPartnerPosition
        {
            get
            {
                lock (_lock)
                {
                    if (_partners.Count > 0)
                    {
                        // Prefer the nearest living partner in the local scene; then any
                        // living partner; then same-scene dead; then any dead. This keeps
                        // both the revive target and the spectator camera from jumping to
                        // a player in another room while a reachable one exists.
                        PartnerState? bestSameSceneAlive = null;
                        PartnerState? bestAnyAlive = null;
                        PartnerState? bestSameSceneDead = null;
                        PartnerState? bestAnyDead = null;
                        float sameSceneAliveDistance = float.MaxValue;
                        float anyAliveDistance = float.MaxValue;
                        float sameSceneDeadDistance = float.MaxValue;
                        float anyDeadDistance = float.MaxValue;

                        foreach (var pair in _partners)
                        {
                            var partner = pair.Value;
                            bool sameScene = _sameScenePeers.Contains(pair.Key);
                            float dx = partner.X - _localDeathPosition.X;
                            float dy = partner.Y - _localDeathPosition.Y;
                            float distanceSq = dx * dx + dy * dy;

                            if (partner.Alive && !partner.Downed)
                            {
                                if (distanceSq < anyAliveDistance)
                                {
                                    anyAliveDistance = distanceSq;
                                    bestAnyAlive = partner;
                                }
                                if (sameScene && distanceSq < sameSceneAliveDistance)
                                {
                                    sameSceneAliveDistance = distanceSq;
                                    bestSameSceneAlive = partner;
                                }
                            }
                            else
                            {
                                if (distanceSq < anyDeadDistance)
                                {
                                    anyDeadDistance = distanceSq;
                                    bestAnyDead = partner;
                                }
                                if (sameScene && distanceSq < sameSceneDeadDistance)
                                {
                                    sameSceneDeadDistance = distanceSq;
                                    bestSameSceneDead = partner;
                                }
                            }
                        }

                        var chosen = bestSameSceneAlive ?? bestAnyAlive ?? bestSameSceneDead ?? bestAnyDead;
                        if (chosen != null) return (chosen.X, chosen.Y);
                    }
                    return _lastPartnerPosition;
                }
            }
            set
            {
                lock (_lock)
                {
                    _lastPartnerPosition = value;
                    if (_partners.Count == 1)
                    {
                        foreach (var partner in _partners.Values)
                        {
                            partner.X = value.X;
                            partner.Y = value.Y;
                        }
                    }
                }
            }
        }

        public uint CurrentEpoch
        {
            get { lock (_lock) { return _currentEpoch; } }
            private set
            {
                lock (_lock)
                {
                    if (unchecked((int)(value - _currentEpoch)) > 0)
                    {
                        _currentEpoch = value;
                    }
                }
            }
        }

        #endregion

        #region Events

        public event Action<float, float>? OnSoloDeathSuppressed;
        public event Action? OnTeamWipeTriggered;
        public event Action<float, float>? OnReviveAtPartnerRequested;
        public event Action<DeathLifecyclePacket>? OnOutgoingDeathPacket;

        #endregion

        #region Public Methods

        /// <summary>
        /// Handles local player death, determining whether to enter spectator mode or trigger team wipe.
        /// </summary>
        /// <param name="deathX">X coordinate where the player died.</param>
        /// <param name="deathY">Y coordinate where the player died.</param>
        /// <returns>True if death should be suppressed (spectator mode); false to allow bench reload.</returns>
        public bool OnLocalPlayerDied(float deathX, float deathY)
        {
            try
            {
                // BUG-05: the post-bench stale-packet guard must not be cleared before we
                // know the death is legitimate. A stale SoloDeathOccurred / TeamWipeOccurred
                // packet that arrives within the 5-second window must still be filterable
                // while the local player is Alive; clearing the guard on entry would let
                // later stale packets slip through for the rest of the window.
                if (CurrentState == DeathState.TeamWipe)
                {
                    return false;
                }

                lock (_lock)
                {
                    if (_forceRealDeath)
                    {
                        _forceRealDeath = false;
                        return false;
                    }

                    // Already dead / downed / being revived: a repeated death hook must not
                    // restart the spectator countdown or announce a second SoloDeathOccurred.
                    if (_currentState == DeathState.Spectating ||
                        _currentState == DeathState.RespawningAtPartner ||
                        _currentState == DeathState.Downed)
                    {
                        return true;
                    }

                    _localDeathPosition = (deathX, deathY);
                    _reviveTargetPeer = null;
                }

                if (IsPartnerAlive)
                {
                    // Solo death while partner is alive: suppress bench reload and enter spectator
                    CurrentState = DeathState.Spectating;
                    RemainingSpectatorTime = Math.Clamp(ReviveCooldownDuration, 15f, 30f);

                    OnSoloDeathSuppressed?.Invoke(deathX, deathY);

                    var packet = new DeathLifecyclePacket
                    {
                        Header = new PacketHeader(PacketType.PlayerDeath, 4, 0, NetworkClock.NowMs),
                        EventType = DeathEventType.SoloDeathOccurred,
                        CoordinateX = deathX,
                        CoordinateY = deathY,
                        RemainingSeconds = RemainingSpectatorTime,
                        Epoch = CurrentEpoch
                    };
                    OnOutgoingDeathPacket?.Invoke(packet);

                    return true; // Suppress bench reload
                }
                else
                {
                    // Dual wipe: both players are dead
                    CurrentState = DeathState.TeamWipe;
                    OnTeamWipeTriggered?.Invoke();

                    var packet = new DeathLifecyclePacket
                    {
                        Header = new PacketHeader(PacketType.PlayerDeath, 4, 0, NetworkClock.NowMs),
                        EventType = DeathEventType.TeamWipeOccurred,
                        CoordinateX = deathX,
                        CoordinateY = deathY,
                        RemainingSeconds = 0f,
                        Epoch = CurrentEpoch
                    };
                    OnOutgoingDeathPacket?.Invoke(packet);

                    return false; // Allow standard bench reload
                }
            }
            catch (Exception ex)
            {
                Log($"[DeathLifecycleCoordinator] OnLocalPlayerDied error: {ex.Message}");
                return false; // Allow bench reload on error
            }
        }

        /// <summary>
        /// Handles remote partner death, potentially triggering team wipe if both players are dead.
        /// This legacy aggregate overload marks every registered peer dead and is kept for
        /// the single-partner callers/tests. Multi-peer packet handling uses the
        /// <see cref="NetworkPeerId"/> overload below.
        /// </summary>
        /// <param name="partnerDeathX">X coordinate where the partner died.</param>
        /// <param name="partnerDeathY">Y coordinate where the partner died.</param>
        public void OnRemotePartnerDied(float partnerDeathX, float partnerDeathY)
        {
            try
            {
                bool enterWipe;
                lock (_lock)
                {
                    _isPartnerAlive = false;
                    _lastPartnerPosition = (partnerDeathX, partnerDeathY);
                    foreach (var partner in _partners.Values)
                    {
                        partner.Alive = false;
                        partner.X = partnerDeathX;
                        partner.Y = partnerDeathY;
                    }

                    enterWipe = _currentState == DeathState.Spectating ||
                                _currentState == DeathState.RespawningAtPartner ||
                                _currentState == DeathState.Downed;
                }

                if (enterWipe)
                {
                    EnterTeamWipe(partnerDeathX, partnerDeathY);
                }
            }
            catch (Exception ex)
            {
                Log($"[DeathLifecycleCoordinator] OnRemotePartnerDied error: {ex.Message}");
            }
        }

        /// <summary>
        /// Handles an incoming death for one specific peer. Other peers keep their own
        /// alive/dead state, so a third player dying does not kill the session when a
        /// different partner is still available for the revive.
        /// </summary>
        public void OnRemotePartnerDied(NetworkPeerId peer, float partnerDeathX, float partnerDeathY)
        {
            try
            {
                bool enterWipe;
                lock (_lock)
                {
                    var partner = GetOrCreatePartnerLocked(peer);
                    partner.Alive = false;
                    partner.X = partnerDeathX;
                    partner.Y = partnerDeathY;

                    bool anyAlive = AnyPartnerAliveLocked();
                    _isPartnerAlive = anyAlive;
                    enterWipe = !anyAlive &&
                                (_currentState == DeathState.Spectating ||
                                 _currentState == DeathState.RespawningAtPartner ||
                                 _currentState == DeathState.Downed);
                }

                if (enterWipe)
                {
                    EnterTeamWipe(partnerDeathX, partnerDeathY);
                }
            }
            catch (Exception ex)
            {
                Log($"[DeathLifecycleCoordinator] OnRemotePartnerDied(peer) error: {ex.Message}");
            }
        }

        /// <summary>
        /// Handles remote partner revival, marking them as alive and updating their position.
        /// Legacy aggregate overload: every registered peer becomes alive.
        /// </summary>
        /// <param name="partnerX">X coordinate of the revived partner.</param>
        /// <param name="partnerY">Y coordinate of the revived partner.</param>
        public void OnRemotePartnerRevived(float partnerX, float partnerY)
        {
            lock (_lock)
            {
                if (_currentState == DeathState.TeamWipe)
                {
                    return;
                }

                _isPartnerAlive = true;
                _lastPartnerPosition = (partnerX, partnerY);
                foreach (var partner in _partners.Values)
                {
                    partner.Alive = true;
                    partner.Downed = false;
                    partner.X = partnerX;
                    partner.Y = partnerY;
                }
            }
        }

        /// <summary>
        /// Handles a revive for one specific peer without touching the others.
        /// </summary>
        public void OnRemotePartnerRevived(NetworkPeerId peer, float partnerX, float partnerY)
        {
            lock (_lock)
            {
                if (_currentState == DeathState.TeamWipe)
                {
                    return;
                }

                var partner = GetOrCreatePartnerLocked(peer);
                partner.Alive = true;
                partner.Downed = false;
                partner.X = partnerX;
                partner.Y = partnerY;
                _isPartnerAlive = true;
                if (_partners.Count == 1)
                {
                    _lastPartnerPosition = (partnerX, partnerY);
                }
            }
        }

        /// <summary>
        /// Registers a peer for per-peer death/revive tracking. New peers start alive.
        /// </summary>
        public void RegisterRemotePeer(NetworkPeerId peer)
        {
            lock (_lock)
            {
                _explicitPeers.Add(peer);
                if (_partners.ContainsKey(peer)) return;
                _partners[peer] = new PartnerState
                {
                    Alive = true,
                    X = _lastPartnerPosition.X,
                    Y = _lastPartnerPosition.Y
                };
            }
        }

        /// <summary>
        /// Updates whether the peer's clone is currently in the local scene. Revive and
        /// camera selection prefer same-scene peers; removing the flag on scene exit keeps
        /// a player in another room from being chosen over a reachable one.
        /// </summary>
        public void SetRemotePeerInSameScene(NetworkPeerId peer, bool sameScene)
        {
            lock (_lock)
            {
                if (sameScene)
                {
                    _sameScenePeers.Add(peer);
                }
                else
                {
                    _sameScenePeers.Remove(peer);
                }
            }
        }

        /// <summary>
        /// Removes a disconnected peer. The legacy aggregate falls back to "alive" once no
        /// peers remain so a future session does not inherit a dead-partner latch.
        /// </summary>
        public void RemoveRemotePeer(NetworkPeerId peer)
        {
            bool enterWipe = false;
            float wipeX = 0f;
            float wipeY = 0f;
            lock (_lock)
            {
                _partners.Remove(peer);
                _peerEpochs.Remove(peer);
                _explicitPeers.Remove(peer);
                _sameScenePeers.Remove(peer);
                if (_partners.Count == 0)
                {
                    _isPartnerAlive = true;
                }
                else
                {
                    _isPartnerAlive = AnyPartnerAliveLocked();
                    if (!_isPartnerAlive &&
                        (_currentState == DeathState.Spectating ||
                         _currentState == DeathState.RespawningAtPartner ||
                         _currentState == DeathState.Downed))
                    {
                        enterWipe = true;
                        wipeX = _lastPartnerPosition.X;
                        wipeY = _lastPartnerPosition.Y;
                    }
                }
            }
            if (enterWipe) EnterTeamWipe(wipeX, wipeY);
        }

        /// <summary>Clears every per-peer entry (session teardown / new session).</summary>
        public void ClearRemotePeers()
        {
            lock (_lock)
            {
                _partners.Clear();
                _peerEpochs.Clear();
                _explicitPeers.Clear();
                _sameScenePeers.Clear();
                _reviveTargetPeer = null;
                _pendingSoloBenchRespawn = false;
                _isPartnerAlive = true;
            }
        }

        /// <summary>
        /// Session teardown: drops any local death / spectator / revive state without sending
        /// packets, so a leftover spectator countdown can never fire a revive request outside
        /// the session later (e.g. leaving the save from a spectator view or a Rebind watch).
        /// </summary>
        public void AbandonForSessionEnd()
        {
            lock (_lock)
            {
                _currentState = DeathState.Alive;
                _remainingSpectatorTime = 0f;
                _reviveTargetPeer = null;
                _holdSpectatingCountdown = false;
                _forceRealDeath = false;
                _pendingSoloBenchRespawn = false;
                _adoptedEpochDuringRespawn = false;
                _isPartnerAlive = true;
            }
        }

        /// <summary>True when the given registered peer is alive.</summary>
        public bool IsRemotePeerAlive(NetworkPeerId peer)
        {
            lock (_lock)
            {
                if (_partners.TryGetValue(peer, out var partner)) return partner.Alive && !partner.Downed;
                // Unknown peer on the legacy single-partner path: fall back to the
                // aggregate flag so existing callers keep their behaviour.
                return _isPartnerAlive;
            }
        }

        /// <summary>Last known position of one registered peer.</summary>
        public bool TryGetRemotePeerPosition(NetworkPeerId peer, out float x, out float y)
        {
            lock (_lock)
            {
                if (_partners.TryGetValue(peer, out var partner))
                {
                    x = partner.X;
                    y = partner.Y;
                    return true;
                }
            }

            x = 0f;
            y = 0f;
            return false;
        }

        /// <summary>
        /// Nearest living, non-downed partner registered in the local scene. Used by the
        /// spectator camera so it never chases a peer from another room or a stale clone.
        /// </summary>
        public bool TryGetSameSceneLivingPartnerPosition(out float x, out float y)
        {
            lock (_lock)
            {
                PartnerState? best = null;
                float bestDistance = float.MaxValue;
                foreach (var pair in _partners)
                {
                    if (!_sameScenePeers.Contains(pair.Key)) continue;
                    var partner = pair.Value;
                    if (!partner.Alive || partner.Downed) continue;
                    float dx = partner.X - _localDeathPosition.X;
                    float dy = partner.Y - _localDeathPosition.Y;
                    float distanceSq = dx * dx + dy * dy;
                    if (distanceSq < bestDistance)
                    {
                        bestDistance = distanceSq;
                        best = partner;
                    }
                }
                if (best != null)
                {
                    x = best.X;
                    y = best.Y;
                    return true;
                }
                x = 0f;
                y = 0f;
                return false;
            }
        }

        /// <summary>Updates the cached position used as a revive target for one peer.</summary>
        public void UpdatePartnerPosition(NetworkPeerId peer, float x, float y)
        {
            lock (_lock)
            {
                if (_partners.TryGetValue(peer, out var partner))
                {
                    partner.X = x;
                    partner.Y = y;
                }
                else if (_partners.Count == 0)
                {
                    // Legacy single-partner path without explicit registration.
                    _lastPartnerPosition = (x, y);
                }
            }
        }

        private PartnerState GetOrCreatePartnerLocked(NetworkPeerId peer)
        {
            if (_partners.TryGetValue(peer, out var partner)) return partner;

            partner = new PartnerState
            {
                Alive = true,
                X = _lastPartnerPosition.X,
                Y = _lastPartnerPosition.Y
            };
            _partners[peer] = partner;
            return partner;
        }

        private bool AnyPartnerAliveLocked()
        {
            foreach (var partner in _partners.Values)
            {
                if (partner.Alive && !partner.Downed) return true;
            }
            return false;
        }

        /// <summary>
        /// True when a living partner exists who is not bound in a cocoon and not watching: the
        /// condition under which a lethal death becomes a Rebind down.
        /// </summary>
        private bool AnyPartnerUpLocked()
        {
            if (_partners.Count == 0) return _isPartnerAlive;
            foreach (var partner in _partners.Values)
            {
                if (partner.Alive && !partner.Downed) return true;
            }
            return false;
        }

        private void EnterTeamWipe(float x, float y)
        {
            lock (_lock)
            {
                _currentState = DeathState.TeamWipe;
                _holdSpectatingCountdown = false;
                _reviveTargetPeer = null;
                foreach (var partner in _partners.Values)
                {
                    partner.Downed = false;
                }
            }
            OnTeamWipeTriggered?.Invoke();

            var packet = new DeathLifecyclePacket
            {
                Header = new PacketHeader(PacketType.PlayerDeath, 4, 0, NetworkClock.NowMs),
                EventType = DeathEventType.TeamWipeOccurred,
                CoordinateX = x,
                CoordinateY = y,
                RemainingSeconds = 0f,
                Epoch = CurrentEpoch
            };
            OnOutgoingDeathPacket?.Invoke(packet);
        }

        /// <summary>
        /// Updates the spectator countdown and handles revive logic when timer expires.
        /// </summary>
        /// <param name="deltaTime">Time elapsed since last update in seconds.</param>
        public void UpdateTick(float deltaTime)
        {
            try
            {
                bool holdCountdown;
                lock (_lock) holdCountdown = _holdSpectatingCountdown;
                if (CurrentState == DeathState.Spectating && !holdCountdown)
                {
                    RemainingSpectatorTime -= deltaTime;
                    if (RemainingSpectatorTime <= 0f)
                    {
                        NetworkPeerId? targetPeer;
                        float targetX;
                        float targetY;
                        bool hasTarget;
                        lock (_lock)
                        {
                            hasTarget = TrySelectReviveTargetLocked(out targetPeer, out targetX, out targetY);
                            if (hasTarget)
                            {
                                _reviveTargetPeer = targetPeer;
                                _reviveTargetPosition = (targetX, targetY);
                            }
                        }

                        if (hasTarget)
                        {
                            // The revive request is only a request: the plugin may still
                            // fall back to a bench respawn (different scene, missing hero,
                            // target disconnected). PartnerReviveTrigger is sent from
                            // ConfirmReviveAtPartner after the local revive actually
                            // succeeded, so other peers never mark us alive too early.
                            CurrentState = DeathState.RespawningAtPartner;
                            try
                            {
                                OnReviveAtPartnerRequested?.Invoke(targetX, targetY);
                            }
                            catch (Exception invokeEx)
                            {
                                // A throwing handler used to leave the coordinator stuck in
                                // RespawningAtPartner forever. Retry shortly instead.
                                Log($"[DeathLifecycleCoordinator] Revive request failed: {invokeEx.Message}");
                                lock (_lock)
                                {
                                    _reviveTargetPeer = null;
                                }
                                CurrentState = DeathState.Spectating;
                                RemainingSpectatorTime = 1f;
                            }
                        }
                        else
                        {
                            // No living partner is left to revive at: this is a team wipe.
                            var (wipeX, wipeY) = LastPartnerPosition;
                            EnterTeamWipe(wipeX, wipeY);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log($"[DeathLifecycleCoordinator] UpdateTick error: {ex.Message}");
            }
        }

        /// <summary>
        /// Completes the revive process and returns the player to alive state.
        /// </summary>
        public void CompleteRevival()
        {
            bool wasRespawning;
            float x;
            float y;
            lock (_lock)
            {
                wasRespawning = _currentState == DeathState.RespawningAtPartner;
                x = _reviveTargetPosition.X;
                y = _reviveTargetPosition.Y;
                _currentState = DeathState.Alive;
                _remainingSpectatorTime = 0f;
                _reviveTargetPeer = null;
                _pendingSoloBenchRespawn = false;
                _holdSpectatingCountdown = false;
            }

            // Legacy completion path (tests and single-partner callers). The plugin now
            // uses ConfirmReviveAtPartner, which carries the real spawn coordinates.
            if (!wasRespawning) return;

            var packet = new DeathLifecyclePacket
            {
                Header = new PacketHeader(PacketType.PlayerDeath, 4, 0, NetworkClock.NowMs),
                EventType = DeathEventType.PartnerReviveTrigger,
                CoordinateX = x,
                CoordinateY = y,
                RemainingSeconds = 0f,
                Epoch = CurrentEpoch
            };
            OnOutgoingDeathPacket?.Invoke(packet);
        }

        /// <summary>
        /// Confirms that the local player was actually revived at the selected partner.
        /// Only now is <see cref="DeathEventType.PartnerReviveTrigger"/> broadcast, so a
        /// bench fallback or an exception cannot make other peers believe we are alive
        /// at a position we never reached.
        /// </summary>
        /// <param name="x">Actual revive X coordinate.</param>
        /// <param name="y">Actual revive Y coordinate.</param>
        public void ConfirmReviveAtPartner(float x, float y)
        {
            NetworkPeerId? targetPeer;
            lock (_lock)
            {
                targetPeer = _reviveTargetPeer;
                _currentState = DeathState.Alive;
                _remainingSpectatorTime = 0f;
                _holdSpectatingCountdown = false;
                _forceRealDeath = false;

                if (targetPeer.HasValue &&
                    _partners.TryGetValue(targetPeer.Value, out var partner))
                {
                    partner.Alive = true;
                    partner.Downed = false;
                }

                _reviveTargetPeer = null;
                _pendingSoloBenchRespawn = false;
            }

            var packet = new DeathLifecyclePacket
            {
                Header = new PacketHeader(PacketType.PlayerDeath, 4, 0, NetworkClock.NowMs),
                EventType = DeathEventType.PartnerReviveTrigger,
                CoordinateX = x,
                CoordinateY = y,
                RemainingSeconds = 0f,
                Epoch = CurrentEpoch
            };
            OnOutgoingDeathPacket?.Invoke(packet);
        }

        /// <summary>
        /// Abandons the in-progress revive request without emitting a success packet.
        /// The caller is expected to start a bench respawn (solo fallback) instead.
        /// </summary>
        public void FailReviveAtPartner()
        {
            lock (_lock)
            {
                _reviveTargetPeer = null;
                _holdSpectatingCountdown = false;
                if (_currentState == DeathState.RespawningAtPartner)
                {
                    _currentState = DeathState.Alive;
                    _remainingSpectatorTime = 0f;
                }
            }
        }

        public void ForceBenchRespawn()
        {
            ForceBenchRespawn(notifyPartner: true);
        }

        /// <summary>
        /// Forces a bench respawn by triggering team wipe state.
        /// </summary>
        /// <param name="notifyPartner">
        /// True to broadcast <see cref="DeathEventType.TeamWipeOccurred"/> (both players
        /// must reload at a bench). False for a SOLO fallback — the partner is alive and
        /// must not be killed; a <see cref="DeathEventType.SoloBenchRespawn"/> event tells
        /// it that this player is alive again.
        /// </param>
        public void ForceBenchRespawn(bool notifyPartner)
        {
            BeginBenchRespawn(notifyPartner, notifyImmediately: true);
        }

        /// <summary>
        /// Starts a solo bench fallback without announcing success yet. The plugin uses
        /// this path so peers keep treating the player as down until
        /// <see cref="ResetAfterBenchRespawn"/> runs after the actual reload.
        /// </summary>
        public void BeginSoloBenchRespawn()
        {
            BeginBenchRespawn(notifyPartner: false, notifyImmediately: false);
        }

        private void BeginBenchRespawn(bool notifyPartner, bool notifyImmediately)
        {
            bool sendWipeImmediately = false;
            bool triggerWipeCallback = false;

            lock (_lock)
            {
                if (_currentState == DeathState.TeamWipe)
                {
                    if (!notifyPartner) return;

                    // Escalate from solo bench respawn to team wipe
                    _pendingSoloBenchRespawn = false;
                    foreach (var partner in _partners.Values)
                    {
                        partner.Alive = false;
                    }
                    _isPartnerAlive = false;

                    if (notifyImmediately)
                    {
                        sendWipeImmediately = true;
                    }
                }
                else
                {
                    _currentState = DeathState.TeamWipe;
                    _remainingSpectatorTime = 0f;
                    _reviveTargetPeer = null;
                    _adoptedEpochDuringRespawn = false;
                    _holdSpectatingCountdown = false;
                    _pendingSoloBenchRespawn = !notifyPartner && !notifyImmediately;

                    if (notifyPartner)
                    {
                        // A real team wipe: every peer is dead and will reload its own bench.
                        foreach (var partner in _partners.Values)
                        {
                            partner.Alive = false;
                        }
                        _isPartnerAlive = false;
                    }
                    else if (_explicitPeers.Count == 0)
                    {
                        // Legacy single-partner path: a solo fallback leaves the partner
                        // alive in another room, so the aggregate must stay true. Lazy
                        // packet-created entries belong to the same legacy pair.
                        foreach (var partner in _partners.Values)
                        {
                            partner.Alive = true;
                        }
                        _isPartnerAlive = true;
                    }
                    // Multi-peer solo fallback: do not touch other peers. Marking every
                    // registered peer alive resurrected a genuinely dead third player.

                    triggerWipeCallback = true;
                    if (notifyImmediately)
                    {
                        sendWipeImmediately = true;
                    }
                }
            }

            if (triggerWipeCallback)
            {
                OnTeamWipeTriggered?.Invoke();
            }

            if (sendWipeImmediately)
            {
                SendBenchRespawnPacket(notifyPartner);
            }
        }

        private void SendBenchRespawnPacket(bool teamWipe)
        {
            var packet = new DeathLifecyclePacket
            {
                Header = new PacketHeader(PacketType.PlayerDeath, 4, 0, NetworkClock.NowMs),
                EventType = teamWipe
                    ? DeathEventType.TeamWipeOccurred
                    : DeathEventType.SoloBenchRespawn,
                RemainingSeconds = 0f,
                Epoch = CurrentEpoch
            };
            OnOutgoingDeathPacket?.Invoke(packet);
        }

        /// <summary>
        /// Sends the current epoch to the peer after a bench reload. Without this, a peer
        /// that respawned once more than us advances its epoch and then silently ignores
        /// our death packets forever (the receive path only adopts HIGHER epochs).
        /// </summary>
        public void BroadcastEpochSync()
        {
            // A reload confirms actual local life state as well as the epoch. A pure
            // EpochSync packet is reserved for epoch alignment and never resurrects.
            OnOutgoingDeathPacket?.Invoke(CreateLifecycleSnapshot());
        }

        /// <summary>
        /// Resets the coordinator state after a bench respawn, advancing the epoch.
        /// </summary>
        public void ResetAfterBenchRespawn()
        {
            bool notifySoloBenchRespawn;
            lock (_lock)
            {
                // Both peers advance the epoch for the same wipe. If this player adopted
                // the peer's higher epoch while still reloading, advancing again would put
                // the two peers on different epochs and hide genuine deaths.
                if (!_adoptedEpochDuringRespawn)
                {
                    _currentEpoch++;
                }
                _adoptedEpochDuringRespawn = false;

                _currentState = DeathState.Alive;
                _remainingSpectatorTime = 0f;
                _reviveTargetPeer = null;
                _holdSpectatingCountdown = false;
                notifySoloBenchRespawn = _pendingSoloBenchRespawn;
                _pendingSoloBenchRespawn = false;

                if (_explicitPeers.Count == 0)
                {
                    // Legacy behaviour: both players reload the same bench after a wipe,
                    // so lazy packet-created partner entries become alive again too.
                    foreach (var partner in _partners)
                    {
                        partner.Value.Alive = true;
                        _peerEpochs[partner.Key] = _currentEpoch;
                    }
                    _isPartnerAlive = true;
                }
                else
                {
                    // Multi-peer: the local reload says nothing about the other peers.
                    // Each of them re-announces BenchCheckpointUpdate after its own
                    // reload, and only that sender is marked alive.
                    _isPartnerAlive = AnyPartnerAliveLocked();
                }
            }

            // Only now is the solo fallback actually complete. Sending this in
            // ForceBenchRespawn made peers mark the player alive while still reloading.
            if (notifySoloBenchRespawn)
            {
                SendBenchRespawnPacket(teamWipe: false);
            }
        }

        #region Rebind cocoon

        /// <summary>
        /// Enters the local Rebind downed state: the player is bound in a cocoon instead of
        /// dying and waits for a friend's Bind. Requires at least one living partner; the
        /// other peers are told through the same SoloDeathOccurred packet as a normal down
        /// so team-wipe detection and clone visibility stay coherent.
        /// </summary>
        public bool EnterDowned(float x, float y)
        {
            try
            {
                lock (_lock)
                {
                    if (_currentState == DeathState.TeamWipe) return false;
                    if (_currentState == DeathState.Downed) return true;
                    if (!AnyPartnerUpLocked()) return false;

                    _localDeathPosition = (x, y);
                    _reviveTargetPeer = null;
                    _currentState = DeathState.Downed;
                    _remainingSpectatorTime = 0f;
                    _holdSpectatingCountdown = false;
                }

                OnSoloDeathSuppressed?.Invoke(x, y);

                var packet = new DeathLifecyclePacket
                {
                    Header = new PacketHeader(PacketType.PlayerDeath, 4, 0, NetworkClock.NowMs),
                    EventType = DeathEventType.SoloDeathOccurred,
                    CoordinateX = x,
                    CoordinateY = y,
                    RemainingSeconds = 0f,
                    Epoch = CurrentEpoch
                };
                OnOutgoingDeathPacket?.Invoke(packet);
                return true;
            }
            catch (Exception ex)
            {
                Log($"[DeathLifecycleCoordinator] EnterDowned error: {ex.Message}");
                return false;
            }
        }

        /// <summary>
        /// The local down ended without a death (a friend's Bind freed the player, or a won
        /// boss fight brought them back). Only touches a state that is still Downed; the
        /// alive announcement is sent by <see cref="ConfirmReviveAtPartner"/>.
        /// </summary>
        public void LeaveDowned()
        {
            lock (_lock)
            {
                if (_currentState == DeathState.Downed)
                {
                    _currentState = DeathState.Alive;
                    _remainingSpectatorTime = 0f;
                    _reviveTargetPeer = null;
                    _holdSpectatingCountdown = false;
                }
            }
        }

        /// <summary>
        /// The local down ended as a death (window ran out, Jump let go, everyone down):
        /// release the downed latch so the normal death path (game Die / PlayerDead hook)
        /// decides between spectator and bench respawn. A TeamWipe state is kept as is.
        /// </summary>
        public void EndDownedAsDeath()
        {
            lock (_lock)
            {
                if (_currentState == DeathState.Downed)
                {
                    _currentState = DeathState.Alive;
                    _remainingSpectatorTime = 0f;
                    _reviveTargetPeer = null;
                }
                _holdSpectatingCountdown = false;
            }
        }

        /// <summary>
        /// Ends a held death (downed in a cocoon, a boss-fight watch or a pending partner
        /// revive) for good: the state goes back to Alive and the next PlayerDead hook is
        /// let through as a real death (no spectator/revive interception). A TeamWipe state
        /// is kept as is so its single death path still runs.
        /// </summary>
        public void PrepareForRealDeath()
        {
            lock (_lock)
            {
                bool wasHeld = _currentState == DeathState.Downed ||
                               _currentState == DeathState.Spectating ||
                               _currentState == DeathState.RespawningAtPartner;
                if (wasHeld)
                {
                    _currentState = DeathState.Alive;
                    _remainingSpectatorTime = 0f;
                    _reviveTargetPeer = null;
                    _pendingSoloBenchRespawn = false;
                    _forceRealDeath = true;
                }
                _holdSpectatingCountdown = false;
            }
        }

        /// <summary>Marks a peer as bound in a cocoon (host accepted its Down).</summary>
        public void OnRemotePartnerDowned(NetworkPeerId peer, float x, float y, float windowSeconds)
        {
            bool enterWipe = false;
            lock (_lock)
            {
                if (_currentState == DeathState.TeamWipe) return;
                var partner = GetOrCreatePartnerLocked(peer);
                partner.Alive = false;
                partner.Downed = true;
                partner.X = x;
                partner.Y = y;
                _isPartnerAlive = AnyPartnerAliveLocked();
                if (!_isPartnerAlive &&
                    (_currentState == DeathState.Spectating ||
                     _currentState == DeathState.RespawningAtPartner ||
                     _currentState == DeathState.Downed))
                {
                    enterWipe = true;
                }
            }
            if (enterWipe)
            {
                var (wipeX, wipeY) = LastPartnerPosition;
                EnterTeamWipe(wipeX, wipeY);
            }
        }

        /// <summary>True when the peer is bound in a cocoon (downed, not up).</summary>
        public bool IsRemotePeerDowned(NetworkPeerId peer)
        {
            lock (_lock)
            {
                return _partners.TryGetValue(peer, out var partner) && partner.Downed;
            }
        }

        /// <summary>
        /// Host-ordered outcome of a peer's down: Freed (up again with the Bind's heal) or
        /// Ended (a death after all). The peer's own revive/death packets follow separately;
        /// this only clears the cocoon latch so it cannot be counted as alive or as a rescuer.
        /// </summary>
        public void HandleRebindOutcome(NetworkPeerId peer, bool freed, byte heal)
        {
            lock (_lock)
            {
                if (!_partners.TryGetValue(peer, out var partner)) return;
                partner.Downed = false;
                if (freed)
                {
                    partner.Alive = true;
                }
                else
                {
                    partner.Alive = false;
                }
                _isPartnerAlive = AnyPartnerAliveLocked();
            }
        }

        #endregion
        #endregion
    }
}
