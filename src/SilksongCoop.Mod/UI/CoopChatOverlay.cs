using System;
using System.Collections.Generic;
using SilksongCoop.Core.Chat;
using SilksongCoop.Core.Localization;
using SilksongCoop.Mod.Settings;
using UnityEngine;

namespace SilksongCoop.Mod.UI
{
    /// <summary>
    /// In-game chat overlay: a rolling history of up to 50 lines on the left side above the
    /// game HUD, recent lines stay visible for ~9 seconds and fade out, and a text input
    /// field toggled with <see cref="KeybindManager.ToggleChat"/> (default T). Enter sends
    /// the line and closes the input, Esc cancels; the send callback is supplied by
    /// <see cref="SilksongCoop.Mod.Services.ChatService"/>. Anything that still needs the
    /// hero's controls is parked via <c>HeroController.acceptingInput</c> while typing.
    /// </summary>
    public class CoopChatOverlay : MonoBehaviour
    {
        private const int MaxHistory = 50;
        private const int MaxClosedLines = 8;
        private const int MaxOpenLines = 12;
        private const int MaxInputChars = 240;
        private const float DisplaySeconds = 9f;
        private const float HoldSeconds = 6f;

        private const float LeftMargin = 16f;
        private const float MaxChatWidth = 520f;
        private const float BottomOffset = 170f;
        private const float InputHeight = 32f;
        private const float InputHintHeight = 18f;

        private const float CommandRowHeight = 20f;
        private const float CommandPanelPadding = 6f;
        private const float CommandPanelGap = 4f;
        private const float CommandPanelNarrowWidth = 420f;

        private const string InputControlName = "SilksongCoopChatInput";

        private struct ChatLine
        {
            public string Sender;
            public string Text;
            public bool IsSystem;
            public float ReceivedAt;
        }

        private readonly List<ChatLine> _lines = new List<ChatLine>(MaxHistory);

        private KeybindManager? _keybinds;
        private Action<string>? _sendHandler;

        private bool _inputOpen;
        private string _inputText = string.Empty;
        private bool _focusPending;
        private bool _hadFocus;

        private bool _heroInputBlocked;
        private bool _savedHeroAcceptingInput;
        private bool _inputHandlerBlocked;
        private bool _savedInputHandlerAccepting;
        private bool _guiErrorLogged;

        private GUISkin? _cachedSkin;
        private GUIStyle? _lineStyle;
        private GUIStyle? _hintStyle;
        private GUIStyle? _inputStyle;
        private GUIStyle? _commandStyle;
        private GUIStyle? _commandDescStyle;

        /// <summary>True while the chat input field is open.</summary>
        public bool IsInputOpen => _inputOpen;

        /// <summary>
        /// Supplies the keybind manager (for the ToggleChat key label and key polling).
        /// Called once right after the component is added.
        /// </summary>
        public void Initialize(KeybindManager? keybinds)
        {
            _keybinds = keybinds;
        }

        /// <summary>Sets the callback invoked when the player submits a non-empty line.</summary>
        public void SetSendHandler(Action<string>? handler)
        {
            _sendHandler = handler;
        }

        /// <summary>Appends a local system line to the chat history.</summary>
        public void AddSystem(string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            AddLine(new ChatLine
            {
                IsSystem = true,
                Sender = string.Empty,
                Text = text,
                ReceivedAt = Time.unscaledTime
            });
        }

        /// <summary>Appends a player line to the chat history.</summary>
        public void AddPlayer(string sender, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            AddLine(new ChatLine
            {
                IsSystem = false,
                Sender = sender ?? string.Empty,
                Text = text,
                ReceivedAt = Time.unscaledTime
            });
        }

        /// <summary>Opens the chat input field and parks hero controls until it closes.</summary>
        public void OpenInput()
        {
            if (_inputOpen) return;
            _inputOpen = true;
            _inputText = string.Empty;
            _focusPending = true;
            BlockHeroInput();
        }

        /// <summary>Closes the chat input field, clears the text and restores hero controls.</summary>
        public void CloseInput()
        {
            if (!_inputOpen) return;
            _inputOpen = false;
            _inputText = string.Empty;
            _focusPending = false;
            RestoreHeroInput();
        }

        private void AddLine(ChatLine line)
        {
            _lines.Add(line);
            while (_lines.Count > MaxHistory)
            {
                _lines.RemoveAt(0);
            }
        }

        private void Update()
        {
            try
            {
                if (!_inputOpen)
                {
                    float now = Time.unscaledTime;
                    while (_lines.Count > 0 && now - _lines[0].ReceivedAt >= DisplaySeconds)
                    {
                        _lines.RemoveAt(0);
                    }

                    if (_keybinds != null &&
                        !(SilksongCoopPlugin.Instance?.MenuUI?.IsVisible ?? false) &&
                        _keybinds.IsKeyDown(KeybindManager.ToggleChat))
                    {
                        OpenInput();
                    }
                }
            }
            catch
            {
            }
        }

        private void OnDisable()
        {
            CloseInput();
        }

        private void OnDestroy()
        {
            RestoreHeroInput();
        }

        private void SubmitInput()
        {
            string text = (_inputText ?? string.Empty).Trim();
            CloseInput();
            if (text.Length == 0) return;
            try
            {
                _sendHandler?.Invoke(text);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[CoopChat] Send handler failed: {ex.Message}");
            }
        }

        private void BlockHeroInput()
        {
            try
            {
                var inputHandler = InputHandler.Instance;
                if (inputHandler != null)
                {
                    _savedInputHandlerAccepting = inputHandler.acceptingInput;
                    inputHandler.acceptingInput = false;
                    _inputHandlerBlocked = true;
                }
            }
            catch
            {
            }

            try
            {
                var hero = HeroController.instance;
                if (hero == null) return;
                _savedHeroAcceptingInput = hero.acceptingInput;
                hero.acceptingInput = false;
                _heroInputBlocked = true;
            }
            catch
            {
            }
        }

        private void RestoreHeroInput()
        {
            if (_heroInputBlocked)
            {
                _heroInputBlocked = false;
                try
                {
                    var hero = HeroController.instance;
                    if (hero != null && (hero.cState == null || !hero.cState.dead))
                    {
                        hero.acceptingInput = _savedHeroAcceptingInput;
                    }
                }
                catch
                {
                }
            }

            if (_inputHandlerBlocked)
            {
                _inputHandlerBlocked = false;
                try
                {
                    var inputHandler = InputHandler.Instance;
                    if (inputHandler != null)
                    {
                        inputHandler.acceptingInput = _savedInputHandlerAccepting;
                    }
                }
                catch
                {
                }
            }
        }

        private void EnsureStyles()
        {
            var skin = SilksongSkin.GetSkin();
            if (ReferenceEquals(_cachedSkin, skin) && _lineStyle != null && _hintStyle != null &&
                _inputStyle != null && _commandStyle != null && _commandDescStyle != null)
            {
                return;
            }

            _cachedSkin = skin;

            _lineStyle = new GUIStyle(skin.label)
            {
                fontSize = 14,
                fontStyle = FontStyle.Normal,
                alignment = TextAnchor.UpperLeft,
                wordWrap = true,
                richText = false,
                clipping = TextClipping.Clip,
                padding = new RectOffset(6, 6, 3, 3),
                margin = new RectOffset(0, 0, 0, 0),
                normal = { textColor = Color.white },
            };

            _hintStyle = new GUIStyle(skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Normal,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = false,
                richText = false,
                padding = new RectOffset(2, 2, 0, 0),
                margin = new RectOffset(0, 0, 0, 0),
                normal = { textColor = Color.white },
            };

            _inputStyle = new GUIStyle(skin.textField)
            {
                fontSize = 14,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(10, 10, 4, 4),
            };

            _commandStyle = new GUIStyle(skin.label)
            {
                fontSize = 13,
                fontStyle = FontStyle.Normal,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = false,
                richText = false,
                clipping = TextClipping.Clip,
                padding = new RectOffset(0, 4, 0, 0),
                margin = new RectOffset(0, 0, 0, 0),
                normal = { textColor = Color.white },
            };

            _commandDescStyle = new GUIStyle(skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Normal,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = false,
                richText = false,
                clipping = TextClipping.Clip,
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 0, 0),
                normal = { textColor = Color.white },
            };
        }

        private void OnGUI()
        {
            try
            {
                var current = Event.current;
                if (current == null) return;

                EnsureStyles();

                var previousSkin = GUI.skin;
                var previousColor = GUI.color;
                try
                {
                    if (_cachedSkin != null) GUI.skin = _cachedSkin;

                    if (!_inputOpen && _hadFocus)
                    {
                        GUI.FocusControl(string.Empty);
                        _hadFocus = false;
                    }

                    if (_inputOpen)
                    {
                        if (current.type == EventType.KeyDown)
                        {
                            if (current.keyCode == KeyCode.Return || current.keyCode == KeyCode.KeypadEnter)
                            {
                                current.Use();
                                SubmitInput();
                                return;
                            }
                            if (current.keyCode == KeyCode.Escape)
                            {
                                current.Use();
                                CloseInput();
                                return;
                            }
                        }
                    }

                    bool repaint = current.type == EventType.Repaint;
                    float now = Time.unscaledTime;
                    float width = Mathf.Min(MaxChatWidth, Mathf.Max(120f, Screen.width - LeftMargin * 2f));

                    if (_inputOpen)
                    {
                        float inputY = Screen.height - BottomOffset;
                        float hintY = inputY - InputHintHeight - 2f;

                        if (repaint)
                        {
                            float historyBottom = hintY - 4f;
                            var commandHints = ChatCommandCatalog.Filter(_inputText);
                            if (commandHints.Count > 0)
                            {
                                historyBottom = DrawCommandHints(historyBottom, width, commandHints) - CommandPanelGap;
                            }

                            DrawHistory(historyBottom, width, now, open: true);

                            string keyLabel = _keybinds?.GetKeyLabel(KeybindManager.ToggleChat, "T") ?? "T";
                            string hintText = Loc.T("Chat [{0}] — Enter to send, Esc to close", keyLabel);
                            if (!ChatCommands.IsCommand(_inputText))
                            {
                                hintText = hintText + "  ·  " + Loc.T("Type / for commands");
                            }
                            GUI.color = SilksongSkin.TextMuted;
                            GUI.Label(new Rect(LeftMargin, hintY, width, InputHintHeight),
                                hintText, _hintStyle);
                            GUI.color = Color.white;
                        }

                        var inputRect = new Rect(LeftMargin, inputY, width, InputHeight);
                        GUI.SetNextControlName(InputControlName);
                        _inputText = GUI.TextField(inputRect, _inputText ?? string.Empty, MaxInputChars, _inputStyle);
                        SilksongSkin.DrawFrame(inputRect, SilksongSkin.Gold);

                        if (_focusPending)
                        {
                            GUI.FocusControl(InputControlName);
                            _focusPending = false;
                            _hadFocus = true;
                        }
                    }
                    else if (repaint)
                    {
                        DrawHistory(Screen.height - BottomOffset, width, now, open: false);
                    }
                }
                finally
                {
                    GUI.skin = previousSkin;
                    GUI.color = previousColor;
                }
            }
            catch (Exception ex)
            {
                if (!_guiErrorLogged)
                {
                    _guiErrorLogged = true;
                    SilksongCoopPlugin.LogWarn($"[CoopChat] Overlay OnGUI error: {ex.Message}");
                }
            }
        }

        private float DrawCommandHints(float bottomY, float width, IReadOnlyList<ChatCommandInfo> commands)
        {
            if (commands.Count == 0 || _commandStyle == null || _commandDescStyle == null)
                return bottomY;

            float panelHeight = commands.Count * CommandRowHeight + CommandPanelPadding * 2f;
            var panelRect = new Rect(LeftMargin, bottomY - panelHeight, width, panelHeight);

            Color previousColor = GUI.color;
            GUI.color = new Color(0f, 0f, 0f, 0.72f);
            GUI.DrawTexture(panelRect, SilksongSkin.WhitePixel);
            GUI.color = previousColor;
            SilksongSkin.DrawFrame(panelRect,
                new Color(SilksongSkin.Gold.r, SilksongSkin.Gold.g, SilksongSkin.Gold.b, 0.75f));

            bool showDescriptions = width >= CommandPanelNarrowWidth;
            float innerWidth = Mathf.Max(0f, width - CommandPanelPadding * 2f);
            float usageWidth = showDescriptions ? Mathf.Clamp(width * 0.36f, 140f, 200f) : innerWidth;
            float descGap = 8f;
            float descWidth = showDescriptions ? Mathf.Max(0f, innerWidth - usageWidth - descGap) : 0f;
            float usageX = LeftMargin + CommandPanelPadding;
            float descX = usageX + usageWidth + descGap;

            float rowY = panelRect.y + CommandPanelPadding;
            for (int i = 0; i < commands.Count; i++)
            {
                var info = commands[i];
                GUI.color = SilksongSkin.GoldBright;
                GUI.Label(new Rect(usageX, rowY, usageWidth, CommandRowHeight), info.Usage, _commandStyle);

                if (showDescriptions && descWidth > 0f)
                {
                    GUI.color = SilksongSkin.TextMuted;
                    GUI.Label(new Rect(descX, rowY, descWidth, CommandRowHeight), info.Description, _commandDescStyle);
                }

                rowY += CommandRowHeight;
            }

            GUI.color = Color.white;
            return panelRect.y;
        }

        private void DrawHistory(float bottomY, float width, float now, bool open)
        {
            if (_lines.Count == 0 || _lineStyle == null) return;

            float cursor = bottomY;
            int maxLines = open ? MaxOpenLines : MaxClosedLines;
            int drawn = 0;

            for (int i = _lines.Count - 1; i >= 0 && drawn < maxLines; i--)
            {
                var line = _lines[i];
                float alpha;
                if (open)
                {
                    alpha = 1f;
                }
                else
                {
                    float age = now - line.ReceivedAt;
                    if (age < 0f) age = 0f;
                    if (age >= DisplaySeconds) continue;
                    alpha = age <= HoldSeconds
                        ? 1f
                        : 1f - (age - HoldSeconds) / (DisplaySeconds - HoldSeconds);
                    if (alpha <= 0.02f) continue;
                }

                string text = line.IsSystem
                    ? line.Text
                    : string.IsNullOrEmpty(line.Sender) ? line.Text : $"{line.Sender}: {line.Text}";
                var content = new GUIContent(text);
                float height = _lineStyle.CalcHeight(content, width) + 4f;
                float y = cursor - height;
                if (y < 6f) break;

                GUI.color = new Color(0f, 0f, 0f, 0.42f * alpha);
                GUI.DrawTexture(new Rect(LeftMargin, y, width, height), SilksongSkin.WhitePixel);

                Color textColor = line.IsSystem ? SilksongSkin.BlueInfo : SilksongSkin.TextCream;
                GUI.color = new Color(textColor.r, textColor.g, textColor.b, alpha);
                GUI.Label(new Rect(LeftMargin, y, width, height), content, _lineStyle);

                cursor = y - 2f;
                drawn++;
            }

            GUI.color = Color.white;
        }
    }
}
