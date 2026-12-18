using System;
using SilksongCoop.Core.Localization;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.State;
using SilksongCoop.Mod;
using SilksongCoop.Mod.Diagnostics;
using SilksongCoop.Mod.Networking;
using SilksongCoop.Mod.Settings;
using UnityEngine;

namespace SilksongCoop.Mod.UI
{
    public partial class CoopMenuUI
    {
        #region HUD and Overlay Drawing

        // ─── Watermark ────────────────────────────────────────────────────────
        private void DrawWatermark()
        {
            GUI.color = _watermarkColor;
            GUI.Label(new Rect(10, 10, 400, 25), _watermarkText, _styleTitle ?? Skin.label);
            GUI.color = Color.white;
        }

        /// <summary>
        /// Public entry point for updating watermark, removing RTT update latency.
        /// </summary>
        public void UpdateWatermark() => RefreshWatermarkIfNeeded();

        /// <summary>
        /// Rebuilds the cached watermark at most four times per second, or immediately
        /// when the connection state/peer/room/rtt changes.
        /// </summary>
        private void RefreshWatermarkIfNeeded()
        {
            float now = Time.unscaledTime;
            bool connected = _sessionState != null && _sessionState.IsConnected;
            SessionStatus status = _sessionState?.Status ?? SessionStatus.Disconnected;
            NetworkPeerId? peerId = _sessionState?.RemotePeerId;
            var remotePeers = _sessionState?.RemotePeerIds;
            int peerCount = remotePeers?.Count ?? 0;
            int rtt = _sessionState?.RoundTripTimeMs ?? 0;
            string menuKey = GetMenuKeyLabel();

            // Partner state suffixes (other room / dead) shown right after the RTT so the
            // watermark tells why a partner is not visible without opening the F10 menu.
            bool sameRoom = true;
            bool partnerAlive = true;
            if (connected && peerId.HasValue)
            {
                var plugin = SilksongCoopPlugin.Instance;
                try { sameRoom = plugin?.CloneSpawner?.IsRemoteInSameScene(peerId.Value) ?? true; } catch { sameRoom = true; }
                try { partnerAlive = plugin?.DeathCoordinator?.IsPartnerAlive ?? true; } catch { partnerAlive = true; }
            }

            bool identityChanged = !_watermarkInitialized ||
                                   connected != _watermarkConnected ||
                                   status != _watermarkStatus ||
                                   peerId != _watermarkPeerId ||
                                   peerCount != _watermarkPeerCount ||
                                   rtt != _watermarkRtt ||
                                   sameRoom != _watermarkSameRoom ||
                                   partnerAlive != _watermarkPartnerAlive ||
                                   !string.Equals(menuKey, _watermarkMenuKey, StringComparison.Ordinal);

            if (!identityChanged && now < _nextWatermarkRefreshTime) return;

            _watermarkInitialized = true;
            _watermarkConnected = connected;
            _watermarkStatus = status;
            _watermarkPeerId = peerId;
            _watermarkPeerCount = peerCount;
            _watermarkRtt = rtt;
            _watermarkSameRoom = sameRoom;
            _watermarkPartnerAlive = partnerAlive;
            _watermarkMenuKey = menuKey;
            _nextWatermarkRefreshTime = now + WatermarkRefreshInterval;

            if (connected)
            {
                string peerName;
                if (remotePeers != null && remotePeers.Count > 0)
                {
                    peerName = remotePeers[0].DisplayName;
                    if (remotePeers.Count > 1) peerName = $"{peerName} +{remotePeers.Count - 1}";
                }
                else
                {
                    peerName = peerId.HasValue ? peerId.Value.DisplayName : Loc.T("Partner");
                }
                string quality = rtt <= 0 ? "–" : rtt < 50 ? "●" : rtt < 150 ? "◐" : "○";
                string stateSuffix = !partnerAlive
                    ? "  · " + Loc.T("dead")
                    : (!sameRoom ? "  · " + Loc.T("other room") : string.Empty);
                _watermarkText = $"[{menuKey}] Co-op  {quality} {peerName}  {(rtt > 0 ? $"{rtt}ms" : Loc.T("n/a"))}{stateSuffix}";
                _watermarkColor = rtt <= 0 ? SilksongSkin.TextCream : rtt < 50 ? SilksongSkin.GreenOk : rtt < 150 ? SilksongSkin.YellowWarn : SilksongSkin.RedError;
            }
            else if (status == SessionStatus.Hosting)
            {
                _watermarkText = Loc.T("Hosting (waiting for partner...)");
                _watermarkColor = SilksongSkin.Gold;
            }
            else if (status == SessionStatus.Connecting)
            {
                _watermarkText = $"[{menuKey}] {Loc.T("Connecting...")}";
                _watermarkColor = SilksongSkin.BlueInfo;
            }
            else
            {
                _watermarkText = $"[{menuKey}] Silksong Co-op";
                _watermarkColor = SilksongSkin.TextCream;
            }
        }

        /// <summary>
        /// Calculates the vitals HUD page using scaled / pause-safe time to prevent auto-flipping while paused.
        /// </summary>
        public static int CalculateHudPage(int pages, float time)
        {
            if (pages <= 1) return 0;
            return (int)(time / 5f) % pages;
        }

        // ─── Partner vitals HUD (top-right) ───────────────────────────────────
        private void DrawPartnerVitalsHud()
        {
            var vitals = SilksongCoopPlugin.Instance?.VitalsSync;
            if (vitals == null) return;

            var peers = vitals.RemotePeers;
            if (peers.Count == 0) return;

            float hudW = Mathf.Min(180f, Mathf.Max(0f, Screen.width - 32f));
            const float hudH = 68f;
            const float gap = 6f;
            if (hudW < 100f) return;
            float x = _diagnosticsOverlay?.IsVisible == true ? 16f : Mathf.Max(0f, Screen.width - hudW - 16f);
            float y = 40f;

            int eligible = 0;
            for (int i = 0; i < peers.Count; i++)
                if (peers[i].MaxHealth > 0 || peers[i].MaxSilkSpools > 0) eligible++;
            int slots = Mathf.FloorToInt((Screen.height - y + gap) / (hudH + gap));
            if (slots <= 0 || eligible == 0) return;
            if (eligible > slots)
                slots = Mathf.FloorToInt((Screen.height - y - 18f + gap) / (hudH + gap));
            if (slots <= 0) return;
            int pages = (eligible + slots - 1) / slots;
            // MED-05: Use scaled time (Time.time / 5f) so the HUD does not flip pages while the game or inventory is paused
            int page = CalculateHudPage(pages, Time.time);
            int first = page * slots;
            int eligibleIndex = 0;
            int shown = 0;
            for (int i = 0; i < peers.Count; i++)
            {
                var peer = peers[i];
                if (peer.MaxHealth <= 0 && peer.MaxSilkSpools <= 0) continue;
                if (eligibleIndex++ < first) continue;
                if (shown >= slots) break;

                DrawPeerVitalsBlock(peer, x, y + shown * (hudH + gap), hudW, hudH);
                shown++;
            }
            if (pages > 1)
            {
                GUI.color = SilksongSkin.TextMuted;
                GUI.Label(new Rect(x, y + shown * (hudH + gap), hudW, 16f),
                    $"{page + 1} / {pages}", _barLabelStyle ?? Skin.label);
                GUI.color = Color.white;
            }
        }

        private void DrawPeerVitalsBlock(SilksongCoop.Core.State.RemotePeerVitals peer, float x, float y, float hudW, float hudH)
        {
            string peerName = string.IsNullOrEmpty(peer.Peer.DisplayName)
                ? Loc.T("Partner")
                : peer.Peer.DisplayName;

            bool alive = SilksongCoopPlugin.Instance?.DeathCoordinator?.IsRemotePeerAlive(peer.Peer) ?? true;

            // Background (dimmed while the partner is dead)
            GUI.color = alive
                ? new Color(SilksongSkin.BgPanel.r, SilksongSkin.BgPanel.g, SilksongSkin.BgPanel.b, 0.88f)
                : new Color(SilksongSkin.BgPanel.r, SilksongSkin.BgPanel.g, SilksongSkin.BgPanel.b, 0.55f);
            GUI.DrawTexture(new Rect(x, y, hudW, hudH), SilksongSkin.WhitePixel);
            SilksongSkin.DrawFrame(new Rect(x, y, hudW, hudH), SilksongSkin.GoldDim);

            // Left accent bar identifies the partner and signals death.
            GUI.color = alive
                ? SilksongSkin.BlueInfo
                : SilksongSkin.RedError;
            GUI.DrawTexture(new Rect(x, y, 3f, hudH), SilksongSkin.WhitePixel);

            // Partner name
            GUI.color = SilksongSkin.BlueInfo;
            GUI.Label(new Rect(x + 8f, y + 2f, hudW - 64f, 16f), peerName, _hudNameStyle ?? Skin.label);

            if (!alive)
            {
                GUI.color = SilksongSkin.RedError;
                GUI.Label(new Rect(x + hudW - 56f, y + 2f, 50f, 16f), Loc.T("DEAD"), _hudNameStyle ?? Skin.label);
            }

            // HP bar
            float barX = x + 8f;
            float barW = hudW - 16f;
            float barH = 8f;
            float barY = y + 31f;

            float hpFrac = peer.MaxHealth > 0 ? (float)peer.Health / peer.MaxHealth : 0f;
            Color hpColor = alive ? SilksongSkin.RedError : new Color(0.42f, 0.29f, 0.34f); // dim rose when dead
            GUI.color = SilksongSkin.TextCream;
            GUI.Label(new Rect(barX, y + 17f, barW, 14f), Loc.T("HP {0}/{1}", peer.Health, peer.MaxHealth), _barLabelStyle ?? Skin.label);
            DrawStatusBar(barX, barY, barW, barH, hpFrac, hpColor);

            // Silk bar
            float silkY = y + 57f;
            float silkFrac = peer.MaxSilkSpools > 0 ? (float)peer.Silk / ((float)peer.MaxSilkSpools) : 0f;
            Color silkColor = alive ? SilksongSkin.BlueInfo : new Color(0.29f, 0.27f, 0.36f); // dim lilac when dead
            GUI.color = SilksongSkin.TextCream;
            GUI.Label(new Rect(barX, y + 43f, barW, 14f), Loc.T("Silk {0}/{1}", peer.Silk, peer.MaxSilkSpools), _barLabelStyle ?? Skin.label);
            DrawStatusBar(barX, silkY, barW, barH, silkFrac, silkColor);

            GUI.color = Color.white;
        }

        private void DrawStatusBar(float x, float y, float w, float h, float fraction, Color fillColor)
        {
            fraction = Mathf.Clamp01(fraction);

            // Background
            GUI.color = SilksongSkin.BgField;
            GUI.DrawTexture(new Rect(x, y, w, h), SilksongSkin.WhitePixel);

            // Fill
            if (fraction > 0f)
            {
                GUI.color = fillColor;
                GUI.DrawTexture(new Rect(x, y, w * fraction, h), SilksongSkin.WhitePixel);
            }

            // Border
            SilksongSkin.DrawFrame(new Rect(x, y, w, h), SilksongSkin.GoldDim);
        }

        // ─── Spectator overlay (death state) ──────────────────────────────────
        /// <summary>
        /// BUG-10: creates the HUD-derived styles exactly once, copying the base styles so
        /// the shared cached styles are never mutated in place.
        /// </summary>
        private void EnsureHudStyles()
        {
            if (_hudNameStyle != null && _barLabelStyle != null && _placeholderStyle != null) return;
            var title = _styleTitle ?? Skin.label;
            var label = Skin.label;
            _hudNameStyle = new GUIStyle(title) { fontSize = 11, wordWrap = false, clipping = TextClipping.Clip };
            _barLabelStyle = new GUIStyle(label) { fontSize = 11, alignment = TextAnchor.MiddleLeft, wordWrap = false, clipping = TextClipping.Clip, padding = new RectOffset(0, 0, 0, 0) };
            _spectTitleStyle = new GUIStyle(title) { fontSize = 16, alignment = TextAnchor.MiddleCenter };
            _spectSubStyle = new GUIStyle(label) { fontSize = 13, alignment = TextAnchor.MiddleCenter };
            _wipeTitleStyle = new GUIStyle(title) { fontSize = 15, alignment = TextAnchor.MiddleCenter };
            _wipeSubStyle = new GUIStyle(label) { fontSize = 12, alignment = TextAnchor.MiddleCenter };
            _placeholderStyle = new GUIStyle(Skin.textField)
            {
                normal = { textColor = SilksongSkin.TextMuted }
            };
        }

        private void DrawSpectatorOverlay()
        {
            var coordinator = SilksongCoopPlugin.Instance?.DeathCoordinator;
            if (coordinator == null) return;

            if (coordinator.CurrentState == DeathState.Spectating)
            {
                float bannerWidth = Mathf.Min(420f, Mathf.Max(1f, Screen.width - 24f));
                float bannerHeight = 75f;
                float x = (Screen.width - bannerWidth) * 0.5f;
                float y = Screen.height * 0.15f;

                GUI.color = new Color(SilksongSkin.BgDeepest.r, SilksongSkin.BgDeepest.g, SilksongSkin.BgDeepest.b, 0.92f);
                GUI.DrawTexture(new Rect(x, y, bannerWidth, bannerHeight), SilksongSkin.WhitePixel);
                GUI.color = SilksongSkin.Gold;
                GUI.DrawTexture(new Rect(x, y, bannerWidth, 2), SilksongSkin.WhitePixel);
                GUI.DrawTexture(new Rect(x, y + bannerHeight - 2, bannerWidth, 2), SilksongSkin.WhitePixel);

                var pluginRef = SilksongCoopPlugin.Instance;
                NetworkPeerId? spectatorPeer = coordinator.ReviveTargetPeer;
                if (!spectatorPeer.HasValue && _sessionState != null)
                {
                    // Pick any living partner in the same scene, otherwise the primary peer.
                    var remotePeers = _sessionState.RemotePeerIds;
                    for (int i = 0; i < remotePeers.Count; i++)
                    {
                        if (pluginRef?.CloneSpawner?.IsRemoteInSameScene(remotePeers[i]) == true &&
                            (pluginRef?.DeathCoordinator?.IsRemotePeerAlive(remotePeers[i]) ?? true))
                        {
                            spectatorPeer = remotePeers[i];
                            break;
                        }
                    }
                    if (!spectatorPeer.HasValue) spectatorPeer = _sessionState.RemotePeerId;
                }
                string partnerName = spectatorPeer.HasValue
                    ? spectatorPeer.Value.DisplayName
                    : Loc.T("Partner");

                GUI.color = SilksongSkin.GoldBright;
                GUI.Label(new Rect(x, y + 8, bannerWidth, 24), Loc.T("SPECTATING {0}", partnerName.ToUpperInvariant()), _spectTitleStyle ?? Skin.label);

                int secondsLeft = Mathf.CeilToInt(coordinator.RemainingSpectatorTime);
                GUI.color = SilksongSkin.TextCream;

                // The revive timer still expires when the partner walked into another
                // room; spell out that the fallback is a local bench respawn instead of
                // silently teleporting (which is impossible across scenes).
                bool partnerInScene = spectatorPeer.HasValue &&
                                      pluginRef?.CloneSpawner?.IsRemoteInSameScene(spectatorPeer.Value) == true;
                string reviveText = partnerInScene
                    ? Loc.T("Reviving beside partner in <color=#A78BFA><b>{0}s</b></color>", secondsLeft)
                    : Loc.T("Partner is in another room — reviving at the last bench in <color=#A78BFA><b>{0}s</b></color>", secondsLeft);
                GUI.Label(new Rect(x, y + 32, bannerWidth, 22), reviveText, _spectSubStyle ?? Skin.label);

                // Progress bar
                float total = Math.Clamp(coordinator.ReviveCooldownDuration, 15f, 30f);
                float progress = Mathf.Clamp01(1f - (coordinator.RemainingSpectatorTime / total));
                float barWidth = bannerWidth - 40f;
                float barY = y + 58f;
                DrawStatusBar(x + 20f, barY, barWidth, 8f, progress, SilksongSkin.Gold);
            }
            else if (coordinator.CurrentState == DeathState.TeamWipe)
            {
                float bannerWidth = Mathf.Min(420f, Mathf.Max(1f, Screen.width - 24f));
                float bannerHeight = 50f;
                float x = (Screen.width - bannerWidth) * 0.5f;
                float y = Screen.height * 0.15f;

                GUI.color = SilksongSkin.BgDeepest;
                GUI.DrawTexture(new Rect(x, y, bannerWidth, bannerHeight), SilksongSkin.WhitePixel);
                GUI.color = SilksongSkin.RedError;
                GUI.DrawTexture(new Rect(x, y, bannerWidth, 2), SilksongSkin.WhitePixel);

                GUI.color = SilksongSkin.RedError;
                GUI.Label(new Rect(x, y + 6, bannerWidth, 22), Loc.T("TEAM WIPE"), _wipeTitleStyle ?? Skin.label);

                GUI.color = SilksongSkin.TextCream;
                GUI.Label(new Rect(x, y + 28, bannerWidth, 18), Loc.T("Both heroes have fallen — Reloading at last bench..."), _wipeSubStyle ?? Skin.label);
            }

            GUI.color = Color.white;
        }

        #endregion // HUD and Overlay Drawing
    }
}
