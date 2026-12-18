using System;
using SilksongCoop.Core.Localization;
using SilksongCoop.Mod.Coordinators;
using UnityEngine;

namespace SilksongCoop.Mod.UI
{
    /// <summary>
    /// IMGUI Waiting Room overlay drawn by <see cref="CoopMenuUI"/> on every OnGUI pass
    /// (so the host's Start button receives mouse events, unlike repaint-only overlays).
    /// The host sees the connected players, a Start button and a hint; guests see the
    /// same roster and a waiting line. Hidden for a lone host and once the session started.
    /// </summary>
    public sealed class WaitingRoomOverlay
    {
        private GUIStyle? _titleStyle;
        private GUIStyle? _subtitleStyle;
        private GUIStyle? _playerStyle;
        private GUIStyle? _playerLocalStyle;
        private GUIStyle? _hintStyle;
        private GUIStyle? _noteStyle;
        private GUIStyle? _startStyle;

        /// <summary>
        /// Draws the overlay when the coordinator says it is visible. Safe to call on any
        /// OnGUI event type; catches its own errors so it never breaks the parent menu.
        /// </summary>
        public void Draw()
        {
            var flow = SessionFlowCoordinator.Instance;
            if (flow == null || !flow.IsOverlayVisible) return;
            try
            {
                DrawInternal(flow);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[SessionFlow] Waiting room overlay error: {ex.Message}");
            }
        }

        private void DrawInternal(SessionFlowCoordinator flow)
        {
            EnsureStyles();

            float screenW = Screen.width;
            float screenH = Screen.height;
            if (screenW < 64f || screenH < 64f) return;

            var savedColor = GUI.color;
            var savedBackground = GUI.backgroundColor;

            // Dim the whole screen so the waiting room clearly owns the view.
            GUI.color = new Color(0.02f, 0.015f, 0.045f, 0.66f);
            GUI.DrawTexture(new Rect(0f, 0f, screenW, screenH), SilksongSkin.WhitePixel);

            bool host = flow.IsHost;
            var roster = flow.Roster;
            int rows = roster != null ? Math.Max(1, roster.Count) : 1;
            bool newGame = flow.NewGame;
            const float pad = 16f;
            const float rowHeight = 26f;

            float width = Mathf.Min(460f, Mathf.Max(240f, screenW - 32f));
            float height = pad + 30f + 26f + 9f + rows * rowHeight + (newGame ? 24f : 0f) + 8f +
                           (host ? 64f : 52f) + pad;
            float x = (screenW - width) * 0.5f;
            float y = Mathf.Max(10f, (screenH - height) * 0.5f);

            // Panel surface, border and accent line.
            GUI.color = SilksongSkin.BgDeepest;
            GUI.DrawTexture(new Rect(x, y, width, height), SilksongSkin.WhitePixel);
            SilksongSkin.DrawFrame(new Rect(x, y, width, height), SilksongSkin.Gold);
            GUI.color = SilksongSkin.Gold;
            GUI.DrawTexture(new Rect(x + 1f, y + 1f, width - 2f, 3f), SilksongSkin.WhitePixel);

            float cy = y + pad;
            float innerWidth = width - pad * 2f;

            GUI.color = SilksongSkin.GoldBright;
            GUI.Label(new Rect(x + pad, cy, innerWidth, 28f), Loc.T("WAITING ROOM"), _titleStyle!);
            cy += 30f;

            GUI.color = SilksongSkin.TextCream;
            string subtitle = host
                ? Loc.T("Press Start when everyone is here")
                : (flow.HasStarted ? Loc.T("Starting...") : Loc.T("Waiting for the host to start..."));
            GUI.Label(new Rect(x + pad, cy, innerWidth, 20f), subtitle, _subtitleStyle!);
            cy += 26f;

            GUI.color = SilksongSkin.GoldDim;
            GUI.DrawTexture(new Rect(x + pad, cy, innerWidth, 1f), SilksongSkin.WhitePixel);
            cy += 9f;

            if (roster == null || roster.Count == 0)
            {
                GUI.color = SilksongSkin.TextMuted;
                GUI.Label(new Rect(x + pad, cy, innerWidth, rowHeight), Loc.T("Waiting for players..."), _playerStyle!);
                cy += rowHeight;
            }
            else
            {
                for (int i = 0; i < roster.Count; i++)
                {
                    var item = roster[i];
                    string name = string.IsNullOrEmpty(item.Name) ? Loc.T("Player") : item.Name;
                    string tags = string.Empty;
                    if (item.IsHost) tags += "  " + Loc.T("(host)");
                    if (item.IsLocal) tags += "  " + Loc.T("(you)");

                    GUI.color = item.IsLocal ? SilksongSkin.GoldBright : SilksongSkin.TextCream;
                    GUI.Label(new Rect(x + pad, cy, innerWidth - 34f, 22f), name + tags,
                        item.IsLocal ? _playerLocalStyle! : _playerStyle!);

                    if (!item.IsHost)
                    {
                        GUI.color = item.IsReady ? SilksongSkin.GreenOk : SilksongSkin.TextMuted;
                        GUI.Label(new Rect(x + width - pad - 28f, cy, 28f, 22f),
                            item.IsReady ? "✓" : "…", _playerStyle!);
                    }
                    cy += rowHeight;
                }
            }

            if (newGame)
            {
                GUI.color = SilksongSkin.YellowWarn;
                GUI.Label(new Rect(x + pad, cy, innerWidth, 20f),
                    Loc.T("New save: you all watch the opening together"), _noteStyle!);
                cy += 24f;
            }

            cy += 8f;

            if (host)
            {
                bool canStart = flow.CanStart;
                bool previousEnabled = GUI.enabled;
                GUI.enabled = previousEnabled && canStart;
                if (GUI.Button(new Rect(x + pad, cy, innerWidth, 38f), Loc.T("Start"), _startStyle!))
                {
                    flow.RequestStart();
                }
                GUI.enabled = previousEnabled;
                cy += 46f;

                GUI.color = SilksongSkin.TextMuted;
                GUI.Label(new Rect(x + pad, cy, innerWidth, 18f),
                    Loc.T("Everyone's game starts at the same moment."), _hintStyle!);
            }
            else
            {
                int dots = 1 + (int)(Time.unscaledTime * 2f) % 3;
                GUI.color = SilksongSkin.TextMuted;
                GUI.Label(new Rect(x + pad, cy, innerWidth, 20f),
                    Loc.T("Waiting for the host") + new string('.', dots), _hintStyle!);
                cy += 24f;

                if (!flow.IsLocalInGameplay && !newGame)
                {
                    GUI.color = SilksongSkin.YellowWarn;
                    GUI.Label(new Rect(x + pad, cy, innerWidth, 20f),
                        Loc.T("Load your save behind this window to be ready."), _noteStyle!);
                }
            }

            GUI.color = savedColor;
            GUI.backgroundColor = savedBackground;
        }

        private void EnsureStyles()
        {
            if (_titleStyle != null && _hintStyle != null && _startStyle != null) return;

            var label = GUI.skin.label;
            var button = GUI.skin.button;
            _titleStyle = new GUIStyle(label)
            {
                fontSize = 16,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = false
            };
            _subtitleStyle = new GUIStyle(label)
            {
                fontSize = 12,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = false
            };
            _playerStyle = new GUIStyle(label)
            {
                fontSize = 13,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = false,
                clipping = TextClipping.Clip,
                padding = new RectOffset(0, 0, 0, 0)
            };
            _playerLocalStyle = new GUIStyle(_playerStyle) { fontStyle = FontStyle.Bold };
            _hintStyle = new GUIStyle(label)
            {
                fontSize = 11,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = false
            };
            _noteStyle = new GUIStyle(label)
            {
                fontSize = 12,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = false
            };

            GUIStyle? primary = null;
            try { primary = SilksongSkin.GetCustomStyle(GUI.skin, "SilksongPrimary"); }
            catch { /* fall back to the skin button */ }
            _startStyle = primary != null
                ? new GUIStyle(primary) { fontSize = 15, fontStyle = FontStyle.Bold, alignment = TextAnchor.MiddleCenter }
                : new GUIStyle(button)
                {
                    fontSize = 15,
                    fontStyle = FontStyle.Bold,
                    alignment = TextAnchor.MiddleCenter,
                    normal = { textColor = SilksongSkin.TextCream }
                };
        }
    }
}
