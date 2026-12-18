using System;
using System.Collections.Generic;
using BepInEx.Configuration;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Core.Visuals;
using SilksongCoop.Mod.Clones;
using SilksongCoop.Mod.Coordinators;
using SilksongCoop.Mod.Services;
using SilksongCoop.Mod.UI;
using UnityEngine;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Player look sync (additive packet 0x65): each player's dress colour and the nickname shown
    /// above their clone on every other player's screen.
    /// <para>
    /// Config: <c>[Identity] Name</c> (empty = the peer's display name), <c>[Identity] ShowNames</c>
    /// and <c>[Look] DressColor</c> (<c>#RRGGBB</c>, empty = the existing per-slot colour).
    /// Snapshots are broadcast when the session connects, when the local look changes, and every
    /// 2 seconds as a recovery copy. The received colour is applied to the peer's clone through
    /// <see cref="Visuals.PaletteSwapController"/>'s hue shift (the game's native
    /// <c>CAN_HUESHIFT</c> keyword, exactly as Silkbound / SSMP does it). The local hero only gets
    /// a colour when the local player chose one when the host (slot 0 has no slot colour).
    /// </para>
    /// </summary>
    public static class PlayerLookService
    {
        private const float SnapshotIntervalSeconds = 2.0f;
        private const float LocalApplyRetrySeconds = 0.5f;
        private const int MaxTrackedPeers = 16;

        // Incoming limit: snapshots arrive at ~0.5/s per peer, plus one on join/change.
        private static readonly RateLimiter IncomingLimiter = new RateLimiter(8, 4);

        private static bool _installed;
        private static SilksongCoopPlugin? _plugin;
        private static ConfigEntry<string>? _nameConfig;
        private static ConfigEntry<string>? _dressColorConfig;
        private static ConfigEntry<bool>? _showNamesConfig;

        private static bool _wasConnected;
        private static float _nextSnapshotAt;
        private static uint _tick;
        private static float _nextPruneAt;
        private static float _nextAttemptAt;
        private static float _nextLocalApplyAt;
        private static string _lastBadColorRaw = string.Empty;
        private static float _nextBadColorLogAt;

        private static bool _sentValid;
        private static bool _sentHasColor;
        private static LookColor _sentColor;
        private static string _sentName = string.Empty;

        private static bool _localOverridden;
        private static float _localOverriddenHue;

        private sealed class PeerLook
        {
            public LookColor Color;
            public bool HasColor;
            public string Name = string.Empty;
        }

        private static readonly Dictionary<ulong, PeerLook> _peerLooks = new Dictionary<ulong, PeerLook>(MaxTrackedPeers);
        private static readonly HashSet<ulong> _currentPeerValues = new HashSet<ulong>();
        private static readonly List<ulong> _stalePeers = new List<ulong>();

        /// <summary>True when the service is installed and receives 0x65 packets.</summary>
        public static bool IsInstalled => _installed;

        /// <summary>True when name tags above partner clones should be drawn.</summary>
        public static bool ShowNames => _showNamesConfig?.Value ?? true;

        /// <summary>The configured local nickname (empty = fall back to the peer display name).</summary>
        public static string LocalName => PlayerLookPacket.SanitizeName(_nameConfig?.Value);

        /// <summary>The configured local dress colour; <see cref="LookColor.IsEmpty"/> = slot colour.</summary>
        public static LookColor LocalColor
        {
            get
            {
                string raw = _dressColorConfig?.Value ?? string.Empty;
                return LookColor.TryParseHex(raw, out var color) && !color.IsEmpty ? color : default;
            }
        }

        /// <summary>True when the local player picked an explicit dress colour (not empty/invalid).</summary>
        public static bool HasLocalColor => !LocalColor.IsEmpty;

        /// <summary>
        /// Binds the config entries, registers the 0x65 handler and creates the name tag overlay.
        /// Safe to call more than once.
        /// </summary>
        public static void Install(SilksongCoopPlugin plugin)
        {
            if (_installed) return;
            _plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
            _installed = true;

            try
            {
                _nameConfig = plugin.Config.Bind("Identity", "Name", string.Empty,
                    "Nickname shown above your character for the other players. Empty = your default peer name.");
                _dressColorConfig = plugin.Config.Bind("Look", "DressColor", string.Empty,
                    "Your dress colour as #RRGGBB (for example #1E90FF). Empty = the default colour for your player slot.");
                _showNamesConfig = plugin.Config.Bind("Identity", "ShowNames", true,
                    "Show the other players' nicknames above their characters.");

                if (_nameConfig != null) _nameConfig.SettingChanged += OnLocalLookChanged;
                if (_dressColorConfig != null) _dressColorConfig.SettingChanged += OnLocalLookChanged;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[PlayerLook] Failed to bind config: {ex.Message}");
            }

            try
            {
                ExtendedPacketRouting.Register(PacketType.PlayerLook, HandlePacket);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[PlayerLook] Failed to register handler: {ex.Message}");
            }

            NameTagOverlay.EnsureCreated(plugin);
            ResetSessionState(resetSent: true);
            SilksongCoopPlugin.LogInfo(
                $"[PlayerLook] installed (name='{(LocalName.Length > 0 ? LocalName : "<default>")}', " +
                $"dress={(HasLocalColor ? LocalColor.ToHexString() : "<slot default>")})");
        }

        /// <summary>Removes the handler and the overlay and clears the peer look cache.</summary>
        public static void Uninstall()
        {
            if (!_installed) return;
            _installed = false;
            try { ExtendedPacketRouting.Unregister(PacketType.PlayerLook); }
            catch { /* shutdown */ }
            if (_nameConfig != null) _nameConfig.SettingChanged -= OnLocalLookChanged;
            if (_dressColorConfig != null) _dressColorConfig.SettingChanged -= OnLocalLookChanged;
            _nameConfig = null;
            _dressColorConfig = null;
            _showNamesConfig = null;
            ClearLocalOverrideFromHero();
            NameTagOverlay.DestroyInstance();
            ResetSessionState(resetSent: true);
            _plugin = null;
        }

        private static void OnLocalLookChanged(object? sender, EventArgs e) => _sentValid = false;

        private static void WarnIfBadLocalColor(float now)
        {
            string raw = _dressColorConfig?.Value ?? string.Empty;
            if (raw.Trim().Length == 0) return;
            if (LookColor.TryParseHex(raw, out var parsed) && !parsed.IsEmpty) return;
            if (raw == _lastBadColorRaw && now < _nextBadColorLogAt) return;
            _lastBadColorRaw = raw;
            _nextBadColorLogAt = now + 10f;
            SilksongCoopPlugin.LogWarn(
                $"[PlayerLook] [Look] DressColor '{raw}' is not a usable #RRGGBB colour; using the slot colour.");
        }

        private static void ResetSessionState(bool resetSent)
        {
            _peerLooks.Clear();
            _currentPeerValues.Clear();
            _stalePeers.Clear();
            IncomingLimiter.Clear();
            _wasConnected = false;
            _nextSnapshotAt = 0f;
            _nextPruneAt = 0f;
            _nextAttemptAt = 0f;
            if (!resetSent) return;
            _sentValid = false;
            _sentHasColor = false;
            _sentColor = default;
            _sentName = string.Empty;
        }

        /// <summary>
        /// Per-frame update: broadcasts a look snapshot on connect/change/interval (every 2 s),
        /// forgets disconnected peers, and applies the local player's own colour to their hero.
        /// Frame-idempotent; call from the plugin's Update after the session is polled.
        /// </summary>
        public static void Tick()
        {
            if (!_installed) return;
            try
            {
                var plugin = _plugin;
                var session = plugin?.SessionState;
                var transport = plugin?.ActiveTransport;
                if (session == null || !session.IsConnected || transport == null)
                {
                    if (_wasConnected)
                    {
                        ResetSessionState(resetSent: false);
                        ClearLocalOverrideFromHero();
                    }
                    _wasConnected = false;
                    return;
                }

                float now = Time.unscaledTime;
                if (!_wasConnected)
                {
                    _wasConnected = true;
                    _sentValid = false;
                    _nextSnapshotAt = 0f;
                }

                PruneDisconnectedPeers(session, now);
                WarnIfBadLocalColor(now);

                string name = LocalName;
                bool hasColor = HasLocalColor;
                LookColor color = hasColor ? LocalColor : default;
                bool changed = !_sentValid || hasColor != _sentHasColor ||
                               (hasColor && color != _sentColor) ||
                               !string.Equals(name, _sentName, StringComparison.Ordinal);
                bool due = now >= _nextSnapshotAt;
                if (due || (changed && now >= _nextAttemptAt))
                {
                    _nextSnapshotAt = now + SnapshotIntervalSeconds;
                    if (SendLook(transport, name, hasColor ? color : (LookColor?)null))
                        _nextAttemptAt = 0f;
                    else
                        _nextAttemptAt = now + 1f;
                }

                if (now >= _nextLocalApplyAt)
                {
                    _nextLocalApplyAt = now + LocalApplyRetrySeconds;
                    ApplyLocalColor(plugin!);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[PlayerLook] Tick error: {ex.Message}");
            }
        }

        /// <summary>Broadcasts the local look to every connected peer right now.</summary>
        public static void SendLocalLookNow()
        {
            var transport = _plugin?.ActiveTransport;
            if (transport == null || _plugin?.SessionState?.IsConnected != true) return;
            bool hasColor = HasLocalColor;
            if (SendLook(transport, LocalName, hasColor ? LocalColor : (LookColor?)null))
                _nextAttemptAt = 0f;
        }

        private static bool SendLook(INetworkTransport transport, string name, LookColor? color)
        {
            try
            {
                _tick++;
                var packet = new PlayerLookPacket
                {
                    Header = new PacketHeader(PacketType.PlayerLook, NetworkChannels.World, _tick, NetworkClock.NowMs),
                    Name = PlayerLookPacket.SanitizeName(name)
                };
                packet.SetDressColor(color ?? new LookColor(0, 0, 0, 0));

                if (!PacketSender.SendToAll(transport, packet, DeliveryMethod.ReliableOrdered,
                        NetworkChannels.World, PlayerLookPacket.MaxWireSize,
                        _plugin?.MenuUI?.Diagnostics, "[PlayerLook]"))
                {
                    _sentValid = false;
                    return false;
                }

                _sentName = packet.Name;
                _sentHasColor = color.HasValue;
                _sentColor = color ?? default;
                _sentValid = true;
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[PlayerLook] SendLook failed: {ex.Message}");
                return false;
            }
        }

        private static void PruneDisconnectedPeers(CoopSessionState session, float now)
        {
            if ((_peerLooks.Count == 0 && _currentPeerValues.Count == 0) || now < _nextPruneAt) return;
            _nextPruneAt = now + 2f;

            _currentPeerValues.Clear();
            var peers = session.RemotePeerIds;
            if (peers != null)
            {
                for (int i = 0; i < peers.Count; i++) _currentPeerValues.Add(peers[i].Value);
            }

            _stalePeers.Clear();
            foreach (var pair in _peerLooks)
            {
                if (!_currentPeerValues.Contains(pair.Key)) _stalePeers.Add(pair.Key);
            }
            for (int i = 0; i < _stalePeers.Count; i++)
            {
                _peerLooks.Remove(_stalePeers[i]);
                IncomingLimiter.RemovePeer(new NetworkPeerId(_stalePeers[i]));
            }
        }

        // ── Receiving ──────────────────────────────────────────────────────────

        private static bool HandlePacket(NetworkPeerId peer, PacketHeader header, ref PacketReader reader)
        {
            try
            {
                if (header.ChannelId != NetworkChannels.World) return false;

                PlayerLookPacket packet;
                try
                {
                    packet = PlayerLookPacket.Deserialize(ref reader);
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
                if (!PlayerLookPacket.IsValid(in packet)) return false;

                var session = _plugin?.SessionState;
                if (session == null || !session.IsConnected) return true;
                if (!IsRemotePeer(session, peer)) return false;
                if (!IncomingLimiter.TryConsume(peer)) return true;

                var look = GetOrCreatePeerLook(peer.Value);
                look.Name = PlayerLookPacket.SanitizeName(packet.Name);
                var color = packet.DressColor;
                if (!color.IsEmpty)
                {
                    look.Color = color;
                    look.HasColor = true;
                }
                else
                {
                    look.HasColor = false;
                }

                // The owner's colour takes precedence over the slot default on the clone.
                var controller = _plugin?.CloneSpawner?.GetController(peer);
                if (controller != null)
                {
                    float fallbackHue = _plugin!.GetPlayerSlotHueShift(controller.PlayerSlot);
                    controller.SetCustomHueShift(look.HasColor ? look.Color.ComputeDressHueShift() : (float?)null, fallbackHue);
                }
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[PlayerLook] Packet handler error: {ex.Message}");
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

        private static PeerLook GetOrCreatePeerLook(ulong peerValue)
        {
            if (_peerLooks.TryGetValue(peerValue, out var look)) return look;
            look = new PeerLook();
            if (_peerLooks.Count >= MaxTrackedPeers)
            {
                // Drop an arbitrary stale entry so a hostile peer list cannot grow the table.
                foreach (var key in _peerLooks.Keys)
                {
                    _peerLooks.Remove(key);
                    break;
                }
            }
            _peerLooks[peerValue] = look;
            return look;
        }

        // ── Queries ────────────────────────────────────────────────────────────

        /// <summary>
        /// Returns the name to show above the peer's clone: their broadcast nickname, then their
        /// display name, then "Player &lt;id&gt;". Never null.
        /// </summary>
        public static string ResolveDisplayName(NetworkPeerId peer)
        {
            if (_peerLooks.TryGetValue(peer.Value, out var look) && look.Name.Length > 0)
                return look.Name;
            if (!string.IsNullOrWhiteSpace(peer.DisplayName)) return peer.DisplayName;
            return "Player " + peer.Value;
        }

        /// <summary>Returns the peer's known look (empty when nothing was received yet).</summary>
        public static PeerLookSnapshot GetPeerLook(NetworkPeerId peer)
        {
            if (_peerLooks.TryGetValue(peer.Value, out var look))
                return new PeerLookSnapshot(look.HasColor, look.Color, look.Name);
            return default;
        }

        /// <summary>
        /// Applies the local player's chosen colour to the local hero. The local player slot keeps
        /// the mod's slot colour unless they explicitly picked one; a host (slot 0) normally has no
        /// slot colour, so only the picked colour colours the host's own hero.
        /// </summary>
        private static void ApplyLocalColor(SilksongCoopPlugin plugin)
        {
            bool hasColor = HasLocalColor;
            var hero = HeroController.instance;
            if (hero == null || hero.gameObject == null) return;

            var palette = hero.gameObject.GetComponent<Visuals.PaletteSwapController>();
            if (!hasColor)
            {
                if (!_localOverridden) return;
                _localOverridden = false;
                // Put the hero back to the slot colour the mod uses.
                if (palette != null)
                {
                    int slot = plugin.GetLocalPlayerSlot();
                    float slotHue = slot > 0 ? plugin.GetPlayerSlotHueShift(slot) : PaletteSwapMath.Player1HueShift;
                    palette.SetCustomHueShift(null, slotHue);
                }
                else
                {
                    plugin.RefreshLocalVisuals(plugin.GetLocalPlayerSlot());
                }
                return;
            }

            float hue = LocalColor.ComputeDressHueShift();
            if (palette == null)
            {
                // Only a host without a slot colour needs the mod to attach the palette first.
                plugin.RefreshLocalVisuals(plugin.GetLocalPlayerSlot());
                palette = hero.gameObject.GetComponent<Visuals.PaletteSwapController>();
                if (palette == null) return;
            }

            int localSlot = plugin.GetLocalPlayerSlot();
            float fallbackSlotHue = localSlot > 0 ? plugin.GetPlayerSlotHueShift(localSlot) : PaletteSwapMath.Player1HueShift;
            if (_localOverridden && Mathf.Abs(_localOverriddenHue - hue) < 0.001f && palette.CustomHueShift == hue) return;

            palette.SetCustomHueShift(hue, fallbackSlotHue);
            _localOverridden = true;
            _localOverriddenHue = hue;
        }

        /// <summary>Removes our custom hue from the local hero so the normal slot colour (or red) returns.</summary>
        private static void ClearLocalOverrideFromHero()
        {
            _localOverridden = false;
            try
            {
                var hero = HeroController.instance;
                if (hero == null || hero.gameObject == null) return;
                var palette = hero.gameObject.GetComponent<Visuals.PaletteSwapController>();
                if (palette == null || !palette.HasCustomHue) return;
                int slot = _plugin?.GetLocalPlayerSlot() ?? 0;
                float slotHue = slot > 0
                    ? (_plugin?.GetPlayerSlotHueShift(slot) ?? PaletteSwapMath.Player1HueShift)
                    : PaletteSwapMath.Player1HueShift;
                palette.SetCustomHueShift(null, slotHue);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[PlayerLook] ClearLocalOverride error: {ex.Message}");
            }
        }

        /// <summary>Read-only snapshot of a peer's look (struct, no Unity types).</summary>
        public readonly struct PeerLookSnapshot
        {
            /// <summary>True when the peer sent a colour that should replace the slot default.</summary>
            public bool HasColor { get; }
            /// <summary>The peer's chosen colour.</summary>
            public LookColor Color { get; }
            /// <summary>The peer's nickname (empty when none was sent).</summary>
            public string Name { get; }

            /// <summary>Creates a snapshot.</summary>
            public PeerLookSnapshot(bool hasColor, LookColor color, string? name)
            {
                HasColor = hasColor;
                Color = color;
                Name = name ?? string.Empty;
            }
        }
    }
}
