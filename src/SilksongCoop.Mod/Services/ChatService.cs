using System;
using System.Collections.Generic;
using SilksongCoop.Core.Chat;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.Coordinators;
using SilksongCoop.Mod.State;
using SilksongCoop.Mod.UI;
using UnityEngine;

namespace SilksongCoop.Mod.Services
{
    /// <summary>
    /// Owns the in-game chat transport and the host rule commands (<c>/set ...</c>).
    /// Player lines are broadcast as <see cref="ChatMessagePacket"/> (kind player) to every
    /// peer; the host broadcasts system lines (kind system) and full <see cref="HostRulesPacket"/>
    /// snapshots after every rule change and until each peer acknowledges the current
    /// revision. Call <see cref="Install"/>, <see cref="Tick"/> and <see cref="Uninstall"/>
    /// from the plugin's Awake, Update and OnDestroy respectively.
    /// </summary>
    public static class ChatService
    {
        private const int MessageBufferSize = 384;
        private const int RulesBufferSize = 64;
        private const float HostRulesResendInterval = 1.5f;

        private static bool _installed;
        private static SilksongCoopPlugin? _plugin;
        private static CoopChatOverlay? _overlay;

        private static byte _hostRulesRevision = 1;
        private static int _lastAppliedRulesRevision = -1;
        private static bool _wasConnected;
        private static bool _tickErrorLogged;
        private static SessionStatus _observedStatus = SessionStatus.Disconnected;
        private static SessionRole _observedRole = SessionRole.None;

        private static readonly ChatSendLimiter _sendLimiter = new ChatSendLimiter();
        private static readonly RateLimiter _incomingLimiter = new RateLimiter(10, 5);

        private static readonly Dictionary<ulong, byte> _peerAckedRevision = new Dictionary<ulong, byte>();
        private static readonly Dictionary<ulong, float> _peerLastRulesSentAt = new Dictionary<ulong, float>();
        private static readonly HashSet<ulong> _knownPeerIds = new HashSet<ulong>();
        private static readonly HashSet<ulong> _currentPeerIds = new HashSet<ulong>();
        private static readonly List<ulong> _addedPeers = new List<ulong>();
        private static readonly List<ulong> _removedPeers = new List<ulong>();

        /// <summary>
        /// Registers the packet handlers, hooks the <see cref="CoopChat"/> sinks to a new
        /// overlay component on the plugin object and resets the sync state.
        /// </summary>
        public static void Install(SilksongCoopPlugin plugin)
        {
            if (_installed) return;
            _plugin = plugin;
            _installed = true;

            try
            {
                _overlay = plugin.gameObject.AddComponent<CoopChatOverlay>();
                _overlay.Initialize(plugin.Keybinds);
                _overlay.SetSendHandler(OnLocalSubmit);
                CoopChat.LocalSystemSink = _overlay.AddSystem;
                CoopChat.LocalPlayerSink = _overlay.AddPlayer;
                CoopChat.BroadcastSystemSink = HandleAnnounceSystem;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Chat] Failed to create chat overlay: {ex.Message}");
            }

            ExtendedPacketRouting.Register(PacketType.ChatMessage, HandleChatMessage);
            ExtendedPacketRouting.Register(PacketType.HostRules, HandleHostRules);

            _hostRulesRevision = 1;
            _wasConnected = false;
            _tickErrorLogged = false;
            ResetSessionState(resetRevision: true, resetRules: true);
            var initialSession = plugin.SessionState;
            _observedStatus = initialSession?.Status ?? SessionStatus.Disconnected;
            _observedRole = initialSession?.Role ?? SessionRole.None;
            SilksongCoopPlugin.LogInfo("[Chat] Chat and host rules sync installed.");
        }

        /// <summary>
        /// Per-frame update. Besides session bookkeeping, the host resends the current
        /// <see cref="HostRulesPacket"/> to any peer that has not acknowledged the current
        /// revision yet (immediately for a peer that just joined, then once per resend interval).
        /// </summary>
        public static void Tick()
        {
            if (!_installed || _plugin == null) return;

            try
            {
                var plugin = _plugin;
                var session = plugin.SessionState;
                if (session != null) TrackSession(session);
                bool connected = session != null && session.IsConnected;

                if (!connected)
                {
                    if (_wasConnected || _peerAckedRevision.Count > 0 || _peerLastRulesSentAt.Count > 0 || _knownPeerIds.Count > 0)
                    {
                        ResetSessionState(resetRevision: false);
                    }
                    _wasConnected = false;
                    return;
                }

                if (!_wasConnected)
                {
                    _wasConnected = true;
                    ResetSessionState(resetRevision: false);
                }

                if (!session!.IsHost) return;

                var transport = plugin.ActiveTransport;
                if (transport == null) return;

                var peers = session.RemotePeerIds;
                if (peers == null || peers.Count == 0)
                {
                    SyncPeerTracking(peers);
                    return;
                }

                SyncPeerTracking(peers);

                float now = Time.unscaledTime;
                for (int i = 0; i < peers.Count; i++)
                {
                    var peer = peers[i];
                    if (_peerAckedRevision.TryGetValue(peer.Value, out byte acked) && acked == _hostRulesRevision)
                        continue;

                    bool hasSent = _peerLastRulesSentAt.TryGetValue(peer.Value, out float lastSent);
                    if (!hasSent || now < lastSent || now - lastSent >= HostRulesResendInterval)
                    {
                        SendHostRulesTo(plugin, transport, peer);
                        _peerLastRulesSentAt[peer.Value] = now;
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_tickErrorLogged)
                {
                    _tickErrorLogged = true;
                    SilksongCoopPlugin.LogWarn($"[Chat] Tick error: {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Removes the packet handlers, clears the <see cref="CoopChat"/> sinks and destroys
        /// the overlay component. Safe to call multiple times.
        /// </summary>
        public static void Uninstall()
        {
            if (!_installed) return;
            _installed = false;

            ExtendedPacketRouting.Unregister(PacketType.ChatMessage);
            ExtendedPacketRouting.Unregister(PacketType.HostRules);

            CoopChat.LocalSystemSink = null;
            CoopChat.LocalPlayerSink = null;
            CoopChat.BroadcastSystemSink = null;

            if (_overlay != null)
            {
                try { UnityEngine.Object.Destroy(_overlay); }
                catch { /* Unity may already be shutting down. */ }
                _overlay = null;
            }

            ResetSessionState(resetRevision: true);
            _wasConnected = false;
            _observedStatus = SessionStatus.Disconnected;
            _observedRole = SessionRole.None;
            _plugin = null;
        }

        private static void ResetSessionState(bool resetRevision, bool resetRules = false)
        {
            _peerAckedRevision.Clear();
            _peerLastRulesSentAt.Clear();
            _knownPeerIds.Clear();
            _currentPeerIds.Clear();
            _addedPeers.Clear();
            _removedPeers.Clear();
            _sendLimiter.Reset();
            _incomingLimiter.Clear();
            _lastAppliedRulesRevision = -1;
            if (resetRules) CoopRules.ResetToDefaults();
            if (resetRevision) _hostRulesRevision = 1;
        }

        /// <summary>
        /// Detects the start of a new session or a role change (disconnected -> hosting or
        /// connecting, or host <-> client) and restores the default co-op rules for it.
        /// Staying in the same active session (hosting while a guest reconnects, first guest
        /// joining a host, spectator/team-wipe transitions) deliberately keeps the rules the
        /// host already configured.
        /// </summary>
        private static void TrackSession(CoopSessionState session)
        {
            SessionStatus status = session.Status;
            SessionRole role = session.Role;

            bool roleChanged = role != _observedRole;
            bool startsSession = status == SessionStatus.Hosting || status == SessionStatus.Connecting;
            if (startsSession && (_observedStatus == SessionStatus.Disconnected || roleChanged))
            {
                ResetSessionState(resetRevision: false, resetRules: true);
            }

            _observedStatus = status;
            _observedRole = role;
        }

        /// <summary>
        /// Keeps the host's per-peer maps in sync with <see cref="CoopSessionState.RemotePeerIds"/>.
        /// A peer that just appeared (or reappeared) loses any stale acknowledgement so the
        /// host sends it a fresh rules snapshot.
        /// </summary>
        private static void SyncPeerTracking(IReadOnlyList<NetworkPeerId>? peers)
        {
            _currentPeerIds.Clear();
            if (peers != null)
            {
                for (int i = 0; i < peers.Count; i++)
                    _currentPeerIds.Add(peers[i].Value);
            }

            if (_knownPeerIds.Count > 0)
            {
                _removedPeers.Clear();
                foreach (ulong id in _knownPeerIds)
                {
                    if (!_currentPeerIds.Contains(id)) _removedPeers.Add(id);
                }
                for (int i = 0; i < _removedPeers.Count; i++)
                {
                    ulong id = _removedPeers[i];
                    _knownPeerIds.Remove(id);
                    _peerAckedRevision.Remove(id);
                    _peerLastRulesSentAt.Remove(id);
                }
            }

            if (_currentPeerIds.Count > 0)
            {
                _addedPeers.Clear();
                foreach (ulong id in _currentPeerIds)
                {
                    if (!_knownPeerIds.Contains(id)) _addedPeers.Add(id);
                }
                for (int i = 0; i < _addedPeers.Count; i++)
                {
                    ulong id = _addedPeers[i];
                    _knownPeerIds.Add(id);
                    _peerAckedRevision.Remove(id);
                    _peerLastRulesSentAt.Remove(id);
                }
            }
        }

        private static void SendHostRulesTo(SilksongCoopPlugin plugin, INetworkTransport transport, NetworkPeerId peer)
        {
            var packet = CoopRules.CreatePacket(_hostRulesRevision);
            PacketSender.SendTo(
                transport,
                peer,
                packet,
                DeliveryMethod.ReliableOrdered,
                NetworkChannels.World,
                RulesBufferSize,
                plugin.MenuUI?.Diagnostics,
                "[Chat]");
        }

        private static void BroadcastHostRules()
        {
            var plugin = _plugin;
            if (plugin == null) return;

            unchecked { _hostRulesRevision++; }
            if (_hostRulesRevision == 0) _hostRulesRevision = 1;

            var session = plugin.SessionState;
            var transport = plugin.ActiveTransport;
            if (session == null || !session.IsHost || transport == null) return;

            bool hosting = session.Status == SessionStatus.Hosting;
            if (!session.IsConnected && !hosting) return;

            var peers = session.RemotePeerIds;
            if (peers == null || peers.Count == 0) return;

            float now = Time.unscaledTime;
            for (int i = 0; i < peers.Count; i++)
            {
                ulong id = peers[i].Value;
                _peerAckedRevision.Remove(id);
                _peerLastRulesSentAt[id] = now;
            }

            var packet = CoopRules.CreatePacket(_hostRulesRevision);
            PacketSender.SendToAll(
                transport,
                packet,
                DeliveryMethod.ReliableOrdered,
                NetworkChannels.World,
                RulesBufferSize,
                plugin.MenuUI?.Diagnostics,
                "[Chat]");
        }

        private static bool HandleChatMessage(NetworkPeerId peer, PacketHeader header, ref PacketReader reader)
        {
            ChatMessagePacket packet;
            try
            {
                packet = ChatMessagePacket.Deserialize(ref reader);
            }
            catch (FormatException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }

            if (reader.Remaining != 0 || !ChatMessagePacket.Validate(packet)) return true;

            var session = _plugin?.SessionState;
            if (session == null || !session.IsConnected) return true;

            if (packet.Kind == ChatMessagePacket.KindSystem)
            {
                if (!IsHostPeer(session, peer)) return true;
                CoopChat.ShowSystem(packet.Text.Trim());
                return true;
            }

            if (!_incomingLimiter.TryConsume(peer)) return true;
            string sender = string.IsNullOrWhiteSpace(peer.DisplayName)
                ? packet.Sender.Trim()
                : SanitizeSender(peer.DisplayName);
            if (sender.Length == 0) sender = packet.Sender.Trim();
            CoopChat.ShowPlayer(sender, packet.Text.Trim());
            return true;
        }

        private static bool HandleHostRules(NetworkPeerId peer, PacketHeader header, ref PacketReader reader)
        {
            HostRulesPacket packet;
            try
            {
                packet = HostRulesPacket.Deserialize(ref reader);
            }
            catch (FormatException)
            {
                return true;
            }
            catch (InvalidOperationException)
            {
                return true;
            }

            if (reader.Remaining != 0 || !HostRulesPacket.Validate(packet)) return true;

            var plugin = _plugin;
            var session = plugin?.SessionState;
            if (plugin == null || session == null || !session.IsConnected) return true;

            if (session.IsHost)
            {
                if (packet.Revision == _hostRulesRevision && IsRemotePeer(session, peer))
                {
                    _peerAckedRevision[peer.Value] = packet.Revision;
                }
                return true;
            }

            var host = session.RemotePeerId;
            if (!host.HasValue || host.Value.Value != peer.Value) return true;

            if (CoopRules.ApplyPacket(packet))
            {
                if (_lastAppliedRulesRevision != packet.Revision)
                {
                    _lastAppliedRulesRevision = packet.Revision;
                    SilksongCoopPlugin.LogInfo(
                        $"[Chat] Host rules applied (rev {packet.Revision}): boss +{CoopRules.BossHpPerExtraPlayerPercent}%/extra, " +
                        $"fixed {CoopRules.BossHpFixedPercent}%, wait={CoopRules.BossWaitForAll}, rebind={CoopRules.RebindEnabled}, " +
                        $"bindTime={CoopRules.RebindTimeSeconds:F0}s, rescues={CoopRules.RebindPerFight}");
                }
                SendHostRulesAck(plugin, host.Value, packet.Revision);
            }
            return true;
        }

        private static void SendHostRulesAck(SilksongCoopPlugin plugin, NetworkPeerId host, byte revision)
        {
            var transport = plugin.ActiveTransport;
            if (transport == null) return;
            var ack = CoopRules.CreatePacket(revision);
            PacketSender.SendTo(
                transport,
                host,
                ack,
                DeliveryMethod.ReliableOrdered,
                NetworkChannels.World,
                RulesBufferSize,
                plugin.MenuUI?.Diagnostics,
                "[Chat]");
        }

        private static bool IsHostPeer(CoopSessionState session, NetworkPeerId peer)
        {
            if (session.IsHost) return false;
            var host = session.RemotePeerId;
            return host.HasValue && host.Value.Value == peer.Value;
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

        /// <summary>
        /// Host-only: broadcasts a system line to every peer and shows it locally.
        /// Non-hosts (or a not-yet-sent state) show the line locally only.
        /// </summary>
        private static void HandleAnnounceSystem(string text)
        {
            try
            {
                if (string.IsNullOrEmpty(text)) return;
                string cleaned = SanitizeText(text);
                if (cleaned.Length == 0) return;
                string outgoing = ChatMessagePacket.TruncateUtf8(cleaned, ChatMessagePacket.MaxTextBytes);
                if (outgoing.Length == 0) return;

                CoopChat.ShowSystem(outgoing);

                var plugin = _plugin;
                var session = plugin?.SessionState;
                var transport = plugin?.ActiveTransport;
                if (plugin == null || session == null || !session.IsConnected || !session.IsHost || transport == null)
                    return;

                var packet = new ChatMessagePacket
                {
                    Header = new PacketHeader(PacketType.ChatMessage, NetworkChannels.World, 0, NetworkClock.NowMs),
                    Kind = ChatMessagePacket.KindSystem,
                    Sender = string.Empty,
                    Text = outgoing
                };
                if (!ChatMessagePacket.Validate(packet)) return;

                PacketSender.SendToAll(
                    transport,
                    packet,
                    DeliveryMethod.ReliableOrdered,
                    NetworkChannels.World,
                    MessageBufferSize,
                    plugin.MenuUI?.Diagnostics,
                    "[Chat]");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Chat] Failed announcing system message: {ex.Message}");
            }
        }

        private static void OnLocalSubmit(string raw)
        {
            try
            {
                string text = (raw ?? string.Empty).Trim();
                if (text.Length == 0) return;

                var plugin = _plugin;
                var session = plugin?.SessionState;
                if (plugin == null || session == null)
                {
                    CoopChat.ShowSystem(Loc.T("Not connected"));
                    return;
                }

                bool hosting = session.IsHost && session.Status == SessionStatus.Hosting;
                if (!session.IsConnected && !hosting)
                {
                    CoopChat.ShowSystem(Loc.T("Not connected"));
                    return;
                }

                if (ChatCommands.IsCommand(text))
                {
                    HandleCommand(session, text);
                    return;
                }

                // A pending "move to the host?" question consumes a plain yes/no answer here
                // instead of broadcasting it as a player chat line.
                if (SilksongCoop.Mod.State.LateJoinTeleport.TryHandleChatInput(text))
                {
                    return;
                }

                if (!session.IsConnected)
                {
                    CoopChat.ShowSystem(Loc.T("Not connected"));
                    return;
                }

                string outgoing = ChatMessagePacket.TruncateUtf8(SanitizeText(text), ChatMessagePacket.MaxTextBytes);
                if (outgoing.Length == 0) return;

                if (!_sendLimiter.TrySend(Time.unscaledTime))
                {
                    CoopChat.ShowSystem(Loc.T("Too fast — slow down."));
                    return;
                }

                var transport = plugin.ActiveTransport;
                if (transport == null)
                {
                    CoopChat.ShowSystem(Loc.T("Not connected"));
                    return;
                }

                string sender = SanitizeSender(session.LocalPeerId.HasValue
                    ? session.LocalPeerId.Value.DisplayName
                    : null);
                var packet = new ChatMessagePacket
                {
                    Header = new PacketHeader(PacketType.ChatMessage, NetworkChannels.World, 0, NetworkClock.NowMs),
                    Kind = ChatMessagePacket.KindPlayer,
                    Sender = sender,
                    Text = outgoing
                };
                if (!ChatMessagePacket.Validate(packet)) return;

                bool sent = PacketSender.SendToAll(
                    transport,
                    packet,
                    DeliveryMethod.ReliableOrdered,
                    NetworkChannels.World,
                    MessageBufferSize,
                    plugin.MenuUI?.Diagnostics,
                    "[Chat]");
                if (sent)
                {
                    CoopChat.ShowPlayer(packet.Sender, packet.Text);
                }
                else
                {
                    CoopChat.ShowSystem(Loc.T("Message could not be sent."));
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Chat] Failed sending chat message: {ex.Message}");
            }
        }

        private static void HandleCommand(CoopSessionState session, string text)
        {
            var command = ChatCommands.Parse(text);
            if (command.Kind == ChatCommandKind.None) return;

            if (!session.IsHost)
            {
                if (command.IsSetRule)
                {
                    CoopChat.ShowSystem(Loc.T("Only the host can change rules."));
                }
                else
                {
                    ShowCommandUsage(command.Kind);
                }
                return;
            }

            string? confirmation = ApplyHostCommand(command);
            if (confirmation == null)
            {
                ShowCommandUsage(command.Kind);
                return;
            }

            CoopRules.RaiseChanged();
            BroadcastHostRules();
            CoopChat.AnnounceSystem(confirmation);
            SilksongCoopPlugin.LogInfo($"[Chat] Host rule change '{text}' -> {confirmation}");
        }

        private static void ShowCommandUsage(ChatCommandKind kind)
        {
            string usage = Loc.Translate(Loc.Current, ChatCommands.UsageHint);
            if (kind == ChatCommandKind.UnknownCommand)
            {
                CoopChat.ShowSystem(Loc.T("Unknown command. {0}", usage));
            }
            else if (kind == ChatCommandKind.InvalidArguments)
            {
                CoopChat.ShowSystem(Loc.T("Invalid arguments. {0}", usage));
            }
            else
            {
                CoopChat.ShowSystem(usage);
            }
        }

        private static string? ApplyHostCommand(in ChatCommand command)
        {
            switch (command.Kind)
            {
                case ChatCommandKind.SetBossHp:
                    CoopRules.BossHpPerExtraPlayerPercent = command.IntValue;
                    return Loc.T("Boss HP per extra player: +{0}%", command.IntValue);
                case ChatCommandKind.SetBossHpFixed:
                    CoopRules.BossHpFixedPercent = command.IntValue;
                    return Loc.T("Boss HP fixed: {0}%", command.IntValue);
                case ChatCommandKind.SetBossWait:
                    CoopRules.BossWaitForAll = command.BoolValue;
                    return command.BoolValue
                        ? Loc.T("Boss fights wait for all players: ON")
                        : Loc.T("Boss fights wait for all players: OFF");
                case ChatCommandKind.SetRebind:
                    CoopRules.RebindEnabled = command.BoolValue;
                    return command.BoolValue
                        ? Loc.T("Cocoon rescue (rebind): ON")
                        : Loc.T("Cocoon rescue (rebind): OFF");
                case ChatCommandKind.SetRebindTime:
                    CoopRules.RebindTimeSeconds = command.FloatValue;
                    return command.IntValue <= 0
                        ? Loc.T("Rebind time limit: off")
                        : Loc.T("Rebind time limit: {0} s", command.IntValue);
                case ChatCommandKind.SetRebindPerFight:
                    CoopRules.RebindPerFight = command.IntValue;
                    return Loc.T("Rebinds per fight: {0}", command.IntValue);
                default:
                    return null;
            }
        }

        private static string SanitizeText(string value)
        {
            char[]? buffer = null;
            for (int i = 0; i < value.Length; i++)
            {
                if (char.IsControl(value[i]))
                {
                    buffer ??= value.ToCharArray();
                    buffer[i] = ' ';
                }
            }
            return (buffer != null ? new string(buffer) : value).Trim();
        }

        private static string SanitizeSender(string? name)
        {
            string cleaned = string.IsNullOrWhiteSpace(name) ? "Player" : SanitizeText(name!);
            if (cleaned.Length == 0) cleaned = "Player";
            return ChatMessagePacket.TruncateUtf8(cleaned, ChatMessagePacket.MaxSenderBytes);
        }
    }
}
