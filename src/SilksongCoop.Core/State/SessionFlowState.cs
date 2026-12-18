using System;
using System.Collections.Generic;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Core.State
{
    /// <summary>
    /// Phase of the session flow (waiting room and synchronised start).
    /// </summary>
    public enum SessionFlowPhase : byte
    {
        /// <summary>No co-op session (offline, solo play, or not yet known on a guest).</summary>
        Inactive = 0,

        /// <summary>Waiting room open: the host has not pressed Start yet.</summary>
        Waiting = 1,

        /// <summary>Start was pressed/received; the gate lifts at the scheduled moment.</summary>
        Starting = 2,

        /// <summary>The start moment passed: the gate is lifted and the game is running.</summary>
        Started = 3
    }

    /// <summary>
    /// Result of applying a host Start packet on a guest.
    /// </summary>
    public enum SessionFlowStartOutcome : byte
    {
        /// <summary>The packet was stale, duplicated or not applicable.</summary>
        Ignored = 0,

        /// <summary>The gate will lift after the remaining lead time.</summary>
        Scheduled = 1,

        /// <summary>The start moment already passed; the gate lifts immediately.</summary>
        StartedNow = 2
    }

    /// <summary>
    /// Immutable waiting room roster row shown in the overlay and the F10 menu.
    /// </summary>
    public readonly struct SessionFlowRosterItem
    {
        /// <summary>Numeric peer identifier.</summary>
        public ulong PeerValue { get; }

        /// <summary>Display name.</summary>
        public string Name { get; }

        /// <summary>True for the host entry.</summary>
        public bool IsHost { get; }

        /// <summary>True when the player is ready in the waiting room (the host is always ready).</summary>
        public bool IsReady { get; }

        /// <summary>True for the local player's own entry.</summary>
        public bool IsLocal { get; }

        /// <summary>Creates a roster item.</summary>
        public SessionFlowRosterItem(ulong peerValue, string name, bool isHost, bool isReady, bool isLocal)
        {
            PeerValue = peerValue;
            Name = name ?? string.Empty;
            IsHost = isHost;
            IsReady = isReady;
            IsLocal = isLocal;
        }
    }

    /// <summary>
    /// Pure, Unity-free state machine for the Waiting Room and the synchronised start.
    /// The host builds waiting room snapshots and presses Start; guests mirror the host's
    /// authoritative state, schedule the local gate lift from the host's start moment and
    /// never regress once the start arrived. Late joiners and reconnects receive a Start
    /// whose moment already passed and enter immediately.
    /// </summary>
    public sealed class SessionFlowState
    {
        /// <summary>Lead time between pressing Start and lifting every gate.</summary>
        public const int DefaultStartLeadMs = 500;

        /// <summary>Upper bound for a start lead, protecting against a poisoned start time.</summary>
        public const int MaxStartLeadMs = 5000;

        private readonly List<SessionFlowRosterItem> _roster = new List<SessionFlowRosterItem>();
        private readonly Dictionary<ulong, GuestEntry> _guests = new Dictionary<ulong, GuestEntry>();

        private struct GuestEntry
        {
            public string Name;
            public bool Ready;
        }

        /// <summary>True when this state belongs to the host.</summary>
        public bool IsHost { get; private set; }

        /// <summary>Current flow phase.</summary>
        public SessionFlowPhase Phase { get; private set; } = SessionFlowPhase.Inactive;

        /// <summary>Host-side revision, incremented on every authoritative change.</summary>
        public uint Revision { get; private set; }

        /// <summary>Host clock milliseconds (<see cref="NetworkClock.NowMs"/>) of the gate lift.</summary>
        public uint StartAtHostMs { get; private set; }

        /// <summary>Local monotonic milliseconds when the local gate lifts.</summary>
        public long GateLiftAtLocalMs { get; private set; }

        /// <summary>True when the host is playing a new save opening (watch the opening together).</summary>
        public bool NewGame { get; private set; }

        /// <summary>Opening scene name when <see cref="NewGame"/> is set; otherwise empty.</summary>
        public string TargetScene { get; private set; } = string.Empty;

        /// <summary>Local numeric peer identifier.</summary>
        public ulong LocalPeerValue { get; private set; }

        /// <summary>Local display name.</summary>
        public string LocalName { get; private set; } = string.Empty;

        /// <summary>Current waiting room roster snapshot (host first, then guests sorted by peer id).</summary>
        public IReadOnlyList<SessionFlowRosterItem> Roster => _roster;

        /// <summary>Forgets everything (session ended, disconnect or plugin unload).</summary>
        public void Reset()
        {
            IsHost = false;
            Phase = SessionFlowPhase.Inactive;
            Revision = 0;
            StartAtHostMs = 0;
            GateLiftAtLocalMs = 0;
            NewGame = false;
            TargetScene = string.Empty;
            LocalPeerValue = 0;
            LocalName = string.Empty;
            _roster.Clear();
            _guests.Clear();
        }

        /// <summary>
        /// Opens the host waiting room for a new host session.
        /// </summary>
        /// <param name="localPeerValue">Host numeric peer id.</param>
        /// <param name="localName">Host display name.</param>
        public void BeginHost(ulong localPeerValue, string? localName)
        {
            Reset();
            IsHost = true;
            LocalPeerValue = localPeerValue == 0 ? 1UL : localPeerValue;
            LocalName = SessionFlowPacket.SanitizeName(localName, "Host");
            Phase = SessionFlowPhase.Waiting;
            Revision = 1;
            RebuildHostRoster();
        }

        /// <summary>
        /// Prepares the guest side for a connection. The phase stays <see cref="SessionFlowPhase.Inactive"/>
        /// until the host sends a Waiting snapshot or a Start signal.
        /// </summary>
        /// <param name="localPeerValue">Guest numeric peer id.</param>
        /// <param name="localName">Guest display name.</param>
        public void BeginGuest(ulong localPeerValue, string? localName)
        {
            Reset();
            IsHost = false;
            LocalPeerValue = localPeerValue == 0 ? 2UL : localPeerValue;
            LocalName = SessionFlowPacket.SanitizeName(localName, "Player");
        }

        /// <summary>
        /// Updates the guest's local identity without resetting flow state. Used when a
        /// host packet arrives before the first guest tick initialised the state.
        /// </summary>
        public void EnsureGuestIdentity(ulong localPeerValue, string? localName)
        {
            if (IsHost) return;
            if (localPeerValue != 0) LocalPeerValue = localPeerValue;
            string cleaned = SessionFlowPacket.SanitizeName(localName, LocalName.Length > 0 ? LocalName : "Player");
            if (cleaned.Length > 0) LocalName = cleaned;

            if (_roster.Count > 0 && LocalPeerValue != 0)
            {
                for (int i = 0; i < _roster.Count; i++)
                {
                    var item = _roster[i];
                    bool isLocal = item.PeerValue == LocalPeerValue;
                    if (item.IsLocal != isLocal)
                    {
                        _roster[i] = new SessionFlowRosterItem(item.PeerValue, item.Name, item.IsHost, item.IsReady, isLocal);
                    }
                }
            }
        }

        // ────────────────────────────── Host side ──────────────────────────────

        /// <summary>
        /// Refreshes the host roster from the connected remote peers, keeping the presence
        /// ready flags of guests that stay connected.
        /// </summary>
        /// <returns>True when the roster changed and a new Waiting snapshot should be sent.</returns>
        public bool ObservePeers(IReadOnlyList<NetworkPeerId>? peers, ulong localPeerValue, string? localName)
        {
            if (!IsHost) return false;

            bool changed = false;
            if (localPeerValue != 0 && localPeerValue != LocalPeerValue)
            {
                LocalPeerValue = localPeerValue;
                changed = true;
            }
            string cleanedLocal = SessionFlowPacket.SanitizeName(localName, "Host");
            if (!string.Equals(cleanedLocal, LocalName, StringComparison.Ordinal))
            {
                LocalName = cleanedLocal;
                changed = true;
            }

            var present = new HashSet<ulong>();
            if (peers != null)
            {
                for (int i = 0; i < peers.Count; i++)
                {
                    var peer = peers[i];
                    if (peer.Value == 0 || peer.Value == LocalPeerValue) continue;
                    present.Add(peer.Value);
                    string name = SessionFlowPacket.SanitizeName(peer.DisplayName, "Player " + peer.Value);
                    if (_guests.TryGetValue(peer.Value, out var existing))
                    {
                        if (!string.Equals(existing.Name, name, StringComparison.Ordinal))
                        {
                            existing.Name = name;
                            _guests[peer.Value] = existing;
                            changed = true;
                        }
                    }
                    else
                    {
                        _guests[peer.Value] = new GuestEntry { Name = name, Ready = false };
                        changed = true;
                    }
                }
            }

            if (_guests.Count > 0)
            {
                List<ulong>? gone = null;
                foreach (var pair in _guests)
                {
                    if (!present.Contains(pair.Key))
                    {
                        gone ??= new List<ulong>();
                        gone.Add(pair.Key);
                    }
                }
                if (gone != null)
                {
                    foreach (ulong value in gone) _guests.Remove(value);
                    changed = true;
                }
            }

            if (changed || _roster.Count == 0)
                changed |= RebuildHostRoster();
            if (changed && Revision != 0) Revision++;
            return changed;
        }

        /// <summary>
        /// Applies a guest presence update. Returns true when the roster changed.
        /// </summary>
        public bool HandlePresence(ulong peerValue, string? name, bool ready)
        {
            if (!IsHost || peerValue == 0 || peerValue == LocalPeerValue) return false;
            if (Phase != SessionFlowPhase.Waiting) return false;

            string cleaned = SessionFlowPacket.SanitizeName(name, "Player " + peerValue);
            bool changed = false;
            if (_guests.TryGetValue(peerValue, out var existing))
            {
                if (existing.Ready != ready || !string.Equals(existing.Name, cleaned, StringComparison.Ordinal))
                {
                    existing.Ready = ready;
                    existing.Name = cleaned;
                    _guests[peerValue] = existing;
                    changed = true;
                }
            }
            else
            {
                _guests[peerValue] = new GuestEntry { Name = cleaned, Ready = ready };
                changed = true;
            }

            if (changed)
            {
                RebuildHostRoster();
                if (Revision != 0) Revision++;
            }
            return changed;
        }

        /// <summary>
        /// Sets the host's "new save opening" flag and scene. Returns true when it changed.
        /// </summary>
        public bool SetNewGame(bool newGame, string? sceneName)
        {
            if (!IsHost) return false;
            string scene = newGame ? SessionFlowPacket.SanitizeScene(sceneName) : string.Empty;
            bool effective = newGame && scene.Length > 0;
            if (NewGame == effective && string.Equals(TargetScene, scene, StringComparison.Ordinal))
                return false;

            NewGame = effective;
            TargetScene = effective ? scene : string.Empty;
            if (Revision == 0) Revision = 1;
            else Revision++;
            return true;
        }

        /// <summary>
        /// Host presses Start: locks in the start moment <paramref name="leadMs"/> from now.
        /// A lead of zero enters <see cref="SessionFlowPhase.Started"/> immediately.
        /// </summary>
        /// <param name="hostNowMs">Host clock (<see cref="NetworkClock.NowMs"/>) at the press.</param>
        /// <param name="localNowMs">Local monotonic milliseconds at the press.</param>
        /// <param name="leadMs">Lead time before every gate lifts.</param>
        /// <param name="newGame">True when the host is in the new-game opening.</param>
        /// <param name="targetScene">Opening scene name when <paramref name="newGame"/> is true.</param>
        public bool TryPressStart(uint hostNowMs, long localNowMs, int leadMs, bool newGame, string? targetScene)
        {
            if (!IsHost || Phase != SessionFlowPhase.Waiting) return false;

            leadMs = Math.Max(0, Math.Min(leadMs, MaxStartLeadMs));
            string scene = newGame ? SessionFlowPacket.SanitizeScene(targetScene) : string.Empty;
            NewGame = newGame && scene.Length > 0;
            TargetScene = NewGame ? scene : string.Empty;
            StartAtHostMs = unchecked(hostNowMs + (uint)leadMs);
            GateLiftAtLocalMs = localNowMs + leadMs;
            Revision = Revision == 0 ? 1u : Revision + 1u;
            Phase = leadMs <= 0 ? SessionFlowPhase.Started : SessionFlowPhase.Starting;
            return true;
        }

        /// <summary>Builds the host Waiting snapshot from the current roster.</summary>
        public SessionFlowPacket BuildWaitingPacket()
        {
            var entries = new SessionFlowPlayer[Math.Min(_roster.Count, SessionFlowPacket.MaxPlayers)];
            int count = 0;
            for (int i = 0; i < _roster.Count && count < SessionFlowPacket.MaxPlayers; i++)
            {
                var item = _roster[i];
                // Host always fits first; guest entries carry their presence ready flag.
                SessionFlowFlags flags = SessionFlowFlags.None;
                if (item.IsHost) flags |= SessionFlowFlags.Host;
                else if (IsHost && _guests.TryGetValue(item.PeerValue, out var guest))
                    flags |= guest.Ready ? SessionFlowFlags.Ready : SessionFlowFlags.None;
                else if (item.IsHost == false && !IsHost && item.IsReady)
                    flags |= SessionFlowFlags.Ready;
                entries[count++] = new SessionFlowPlayer(item.PeerValue, item.Name, flags);
            }

            bool newGame = NewGame && TargetScene.Length > 0;
            return new SessionFlowPacket
            {
                Kind = SessionFlowKind.Waiting,
                Flags = newGame ? SessionFlowFlags.NewGame : SessionFlowFlags.None,
                PeerValue = LocalPeerValue,
                Revision = Revision,
                StartAtMs = 0,
                Name = LocalName,
                Scene = newGame ? TargetScene : string.Empty,
                PlayerCount = (byte)count,
                Players = entries
            };
        }

        /// <summary>Builds the host Start signal carrying the already fixed start moment.</summary>
        public SessionFlowPacket BuildStartPacket()
        {
            bool newGame = NewGame && TargetScene.Length > 0;
            return new SessionFlowPacket
            {
                Kind = SessionFlowKind.Start,
                Flags = newGame ? SessionFlowFlags.NewGame : SessionFlowFlags.None,
                PeerValue = LocalPeerValue,
                Revision = Revision,
                StartAtMs = StartAtHostMs,
                Name = LocalName,
                Scene = newGame ? TargetScene : string.Empty,
                PlayerCount = 0,
                Players = null
            };
        }

        // ────────────────────────────── Guest side ─────────────────────────────

        /// <summary>
        /// Applies a host Waiting snapshot. Ignored when the start already arrived or the
        /// packet is older than the current revision.
        /// </summary>
        /// <returns>True when the guest waiting room state changed.</returns>
        public bool ApplyWaiting(in SessionFlowPacket packet, long localNowMs)
        {
            if (IsHost || packet.Kind != SessionFlowKind.Waiting) return false;
            if (Phase != SessionFlowPhase.Inactive && Phase != SessionFlowPhase.Waiting) return false;
            if (packet.Revision < Revision) return false;

            bool newGame = packet.IsNewGame && !string.IsNullOrEmpty(packet.Scene);
            string scene = newGame ? SessionFlowPacket.SanitizeScene(packet.Scene) : string.Empty;
            newGame = newGame && scene.Length > 0;

            var roster = BuildGuestRoster(packet);
            bool changed = Phase != SessionFlowPhase.Waiting ||
                           Revision != packet.Revision ||
                           NewGame != newGame ||
                           !string.Equals(TargetScene, scene, StringComparison.Ordinal) ||
                           !RosterEquals(_roster, roster);
            if (!changed) return false;

            Phase = SessionFlowPhase.Waiting;
            Revision = packet.Revision;
            NewGame = newGame;
            TargetScene = newGame ? scene : string.Empty;
            StartAtHostMs = 0;
            GateLiftAtLocalMs = 0;
            _roster.Clear();
            _roster.AddRange(roster);
            return true;
        }

        /// <summary>
        /// Applies a host Start signal. The local gate lifts at
        /// <paramref name="localNowMs"/> + remaining lead computed from the host's clocks.
        /// </summary>
        /// <param name="packet">Parsed Start packet.</param>
        /// <param name="sendTimestampMs">Host <see cref="NetworkClock.NowMs"/> carried in the packet header.</param>
        /// <param name="localNowMs">Local monotonic milliseconds when the packet was received.</param>
        public SessionFlowStartOutcome ApplyStart(in SessionFlowPacket packet, uint sendTimestampMs, long localNowMs)
        {
            if (IsHost || packet.Kind != SessionFlowKind.Start) return SessionFlowStartOutcome.Ignored;

            bool packetNewGame = packet.IsNewGame && !string.IsNullOrEmpty(packet.Scene);
            string packetScene = packetNewGame ? SessionFlowPacket.SanitizeScene(packet.Scene) : string.Empty;
            packetNewGame = packetNewGame && packetScene.Length > 0;

            if (Phase == SessionFlowPhase.Started || Phase == SessionFlowPhase.Starting)
            {
                // A repeated Start (resend or NewGame announced after the first Start)
                // never moves the start moment backwards; it may only flag the opening.
                if (packetNewGame && !NewGame)
                {
                    NewGame = true;
                    TargetScene = packetScene;
                }
                return SessionFlowStartOutcome.Ignored;
            }

            if (packet.Revision < Revision) return SessionFlowStartOutcome.Ignored;

            Revision = packet.Revision;
            NewGame = packetNewGame;
            TargetScene = packetNewGame ? packetScene : string.Empty;
            StartAtHostMs = packet.StartAtMs;

            int remaining = ComputeStartRemainingMs(packet.StartAtMs, sendTimestampMs);
            if (remaining <= 0)
            {
                Phase = SessionFlowPhase.Started;
                GateLiftAtLocalMs = localNowMs;
                return SessionFlowStartOutcome.StartedNow;
            }

            Phase = SessionFlowPhase.Starting;
            GateLiftAtLocalMs = localNowMs + remaining;
            return SessionFlowStartOutcome.Scheduled;
        }

        // ─────────────────────────────── Shared logic ───────────────────────────

        /// <summary>
        /// Advances a scheduled start to <see cref="SessionFlowPhase.Started"/> once its
        /// local moment arrives.
        /// </summary>
        /// <returns>True on the transition Starting -> Started.</returns>
        public bool Advance(long localNowMs)
        {
            if (Phase != SessionFlowPhase.Starting || localNowMs < GateLiftAtLocalMs) return false;
            Phase = SessionFlowPhase.Started;
            return true;
        }

        /// <summary>
        /// True while gameplay must be held: the waiting room is open (host with at least
        /// one guest, or any guest before Start) or the scheduled start has not fired yet.
        /// A lone host is never gated so single-player play is unaffected.
        /// </summary>
        public bool IsGateDown(long localNowMs, int remotePeerCount)
        {
            if (remotePeerCount < 0) remotePeerCount = 0;
            switch (Phase)
            {
                case SessionFlowPhase.Waiting:
                    return !IsHost || remotePeerCount > 0;
                case SessionFlowPhase.Starting:
                    return localNowMs < GateLiftAtLocalMs && (!IsHost || remotePeerCount > 0);
                default:
                    return false;
            }
        }

        /// <summary>
        /// True when the waiting room overlay and menu block should be shown. Hidden for
        /// an offline session and for a lone host (solo play is never obstructed).
        /// </summary>
        public bool ShouldShowOverlay(bool sessionActive, long localNowMs, int remotePeerCount)
        {
            if (!sessionActive) return false;
            if (remotePeerCount < 0) remotePeerCount = 0;
            switch (Phase)
            {
                case SessionFlowPhase.Waiting:
                case SessionFlowPhase.Starting:
                    return (!IsHost || remotePeerCount > 0) &&
                           (Phase == SessionFlowPhase.Waiting || localNowMs < GateLiftAtLocalMs);
                default:
                    return false;
            }
        }

        /// <summary>
        /// Computes how many milliseconds remain until the host's start moment, clamping
        /// past/far-future values and handling the 32-bit clock wrap.
        /// </summary>
        public static int ComputeStartRemainingMs(uint startAtHostMs, uint sendTimestampMs)
        {
            int diff = unchecked((int)(startAtHostMs - sendTimestampMs));
            if (diff <= 0) return 0;
            return Math.Min(diff, MaxStartLeadMs);
        }

        private List<SessionFlowRosterItem> BuildGuestRoster(in SessionFlowPacket packet)
        {
            var result = new List<SessionFlowRosterItem>(packet.PlayerCount);
            if (packet.Players == null) return result;
            for (int i = 0; i < packet.PlayerCount && i < packet.Players.Length; i++)
            {
                var entry = packet.Players[i];
                result.Add(new SessionFlowRosterItem(
                    entry.PeerValue,
                    entry.Name,
                    entry.IsHost,
                    entry.IsHost || entry.IsReady,
                    entry.PeerValue == LocalPeerValue));
            }
            return result;
        }

        private bool RebuildHostRoster()
        {
            var next = new List<SessionFlowRosterItem>(1 + _guests.Count)
            {
                new SessionFlowRosterItem(LocalPeerValue, LocalName, true, true, true)
            };

            var guestIds = new List<ulong>(_guests.Keys);
            guestIds.Sort();
            for (int i = 0; i < guestIds.Count; i++)
            {
                ulong id = guestIds[i];
                var guest = _guests[id];
                next.Add(new SessionFlowRosterItem(id, guest.Name, false, guest.Ready, false));
            }

            bool changed = !RosterEquals(_roster, next);
            _roster.Clear();
            _roster.AddRange(next);
            return changed;
        }

        private static bool RosterEquals(List<SessionFlowRosterItem> a, List<SessionFlowRosterItem> b)
        {
            if (a.Count != b.Count) return false;
            for (int i = 0; i < a.Count; i++)
            {
                var x = a[i];
                var y = b[i];
                if (x.PeerValue != y.PeerValue || x.IsHost != y.IsHost ||
                    x.IsReady != y.IsReady || x.IsLocal != y.IsLocal ||
                    !string.Equals(x.Name, y.Name, StringComparison.Ordinal))
                {
                    return false;
                }
            }
            return true;
        }
    }
}
