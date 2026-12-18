using System;
using System.Collections.Generic;
using UnityEngine;

namespace SilksongCoop.Mod.UI
{
    /// <summary>
    /// Non-MonoBehaviour toast notification system that displays ephemeral glass cards
    /// in the lower-right corner of the screen. Drawn from any OnGUI pass — call
    /// <see cref="Draw"/> from the owning MonoBehaviour's OnGUI. Toasts slide in, hold,
    /// and fade out automatically; duplicates of a visible toast are suppressed.
    /// </summary>
    public class ToastNotifier
    {
        #region Nested Types

        /// <summary>
        /// Types of toast notifications.
        /// </summary>
        public enum ToastKind
        {
            Info,
            Success,
            Warning,
            Error,
            Copy
        }

        private struct Toast
        {
            public string Message;
            public GUIContent Content;
            public ToastKind Kind;
            public float CreatedAt;
            public float HoldDuration;
        }

        #endregion

        #region Constants and Fields

        private const int MaxVisible = 4;
        private const int MaxPending = 12;
        private const float ToastWidth = 340f;
        private const float MinToastHeight = 48f;
        private const float ToastSpacing = 10f;
        private const float RightMargin = 18f;
        private const float BottomMargin = 20f; // Above the bottom screen edge
        private const float FadeInDuration = 0.18f;
        private const float FadeOutDuration = 0.26f;
        private const float SlideDistance = 20f;

        private const float AccentInset = 8f;
        private const float AccentWidth = 4f;
        private const float BadgeInset = 18f;
        private const float BadgeSize = 24f;
        private const float BadgeGap = 10f;
        private const float TextInset = BadgeInset + BadgeSize + BadgeGap; // 52
        private const float RightInset = 14f;
        private const float PadTop = 9f;
        private const float PadBottom = 11f;

        private readonly LinkedList<Toast> _pending = new LinkedList<Toast>();
        private readonly List<Toast> _active = new List<Toast>(MaxVisible);

        // BUG-N15: Draw() runs several times per frame (Layout/Repaint/events) and allocated
        // a fresh GUIStyle per visible toast on every call — the same GC churn class as
        // BUG-P2 in DiagnosticsOverlay. Build it once and reuse it.
        private GUIStyle? _textStyle;
        private GUIStyle? _badgeStyle;
        private GUISkin? _cachedSkin;

        #endregion

        #region Public Methods

        /// <summary>
        /// Enqueue a new toast message. If too many toasts are queued, oldest are dropped.
        /// A duplicate of a toast that is already visible or queued is ignored.
        /// </summary>
        public void Show(string message, ToastKind kind = ToastKind.Info, float holdSeconds = 2.5f)
        {
            if (string.IsNullOrEmpty(message)) return;
            if (IsDuplicate(message, kind)) return;

            var toast = new Toast
            {
                Message = message,
                Content = new GUIContent(EscapeRichText(message)),
                Kind = kind,
                CreatedAt = Time.unscaledTime,
                HoldDuration = float.IsFinite(holdSeconds) ? Math.Clamp(holdSeconds, 0f, 60f) : 2.5f,
            };

            _pending.AddLast(toast);

            // Limit queue depth
            while (_pending.Count > MaxPending)
            {
                _pending.RemoveFirst();
            }
        }

        /// <summary>
        /// Shows a success toast message.
        /// </summary>
        /// <param name="message">The message to display.</param>
        /// <param name="holdSeconds">How long to hold the toast (default 2.5s).</param>
        public void ShowSuccess(string message, float holdSeconds = 2.5f) => Show(message, ToastKind.Success, holdSeconds);
        /// <summary>
        /// Shows a warning toast message.
        /// </summary>
        /// <param name="message">The message to display.</param>
        /// <param name="holdSeconds">How long to hold the toast (default 3.5s).</param>
        public void ShowWarning(string message, float holdSeconds = 3.5f) => Show(message, ToastKind.Warning, holdSeconds);
        /// <summary>
        /// Shows an error toast message.
        /// </summary>
        /// <param name="message">The message to display.</param>
        /// <param name="holdSeconds">How long to hold the toast (default 4.0s).</param>
        public void ShowError(string message, float holdSeconds = 4.0f)   => Show(message, ToastKind.Error, holdSeconds);
        /// <summary>
        /// Shows an info toast message.
        /// </summary>
        /// <param name="message">The message to display.</param>
        /// <param name="holdSeconds">How long to hold the toast (default 2.5s).</param>
        public void ShowInfo(string message, float holdSeconds = 2.5f)    => Show(message, ToastKind.Info, holdSeconds);

        /// <summary>
        /// Call this from OnGUI every frame. Draws all active toasts and manages lifecycle.
        /// </summary>
        public void Draw()
        {
            if (Event.current.type != EventType.Repaint) return;

            float now = Time.unscaledTime;

            // Promote pending toasts into active slots
            while (_active.Count < MaxVisible && _pending.Count > 0)
            {
                // Start the lifetime when the toast actually becomes visible. Timestamping
                // at Show() meant queued toasts could be culled instantly (or fade in
                // already half-expired) after a burst of messages.
                var toast = _pending.First!.Value;
                toast.CreatedAt = now;
                _active.Add(toast);
                _pending.RemoveFirst();
            }

            // Cull finished toasts
            for (int i = _active.Count - 1; i >= 0; i--)
            {
                var t = _active[i];
                float age = now - t.CreatedAt;
                float total = FadeInDuration + t.HoldDuration + FadeOutDuration;
                if (age >= total)
                {
                    _active.RemoveAt(i);
                }
            }

            if (_active.Count == 0) return;

            var skin = SilksongSkin.GetSkin();
            if (!ReferenceEquals(_cachedSkin, skin))
            {
                _textStyle = null;
                _badgeStyle = null;
                _cachedSkin = skin;
            }

            var textStyle = _textStyle ??= new GUIStyle(skin.label)
            {
                fontSize = 13,
                fontStyle = FontStyle.Normal,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 0, 0),
                richText = true,
                wordWrap = true,
                clipping = TextClipping.Clip,
            };
            var badgeStyle = _badgeStyle ??= new GUIStyle(skin.label)
            {
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 0, 0),
                richText = false,
                wordWrap = false,
                clipping = TextClipping.Clip,
                normal = { textColor = Color.white },
            };

            // Position: lower-right corner, stacked upwards (newest toast sits at the bottom).
            // Shrink on narrow screens so the toast never starts off-screen; the text wraps
            // inside the reduced width.
            float availableWidth = Mathf.Max(1f, Screen.width - RightMargin * 2f);
            float toastWidth = Mathf.Min(ToastWidth, availableWidth);
            float textWidth = Mathf.Max(1f, toastWidth - TextInset - RightInset);
            float baseX = Mathf.Max(0f, Screen.width - toastWidth - RightMargin);
            float cursorY = Screen.height - BottomMargin;

            for (int i = _active.Count - 1; i >= 0; i--)
            {
                var t = _active[i];
                float age = now - t.CreatedAt;
                float total = FadeInDuration + t.HoldDuration + FadeOutDuration;

                float alpha = 1f;
                if (age < FadeInDuration)
                {
                    alpha = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(age / FadeInDuration));
                }
                else if (age > FadeInDuration + t.HoldDuration)
                {
                    float fadeOutProgress = (age - FadeInDuration - t.HoldDuration) / FadeOutDuration;
                    alpha = 1f - Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(fadeOutProgress));
                }

                // Slide in 20px from the right edge while fading in.
                float slide = 0f;
                if (age < FadeInDuration)
                {
                    float slideProgress = Mathf.Clamp01(age / FadeInDuration);
                    slide = (1f - Mathf.SmoothStep(0f, 1f, slideProgress)) * SlideDistance;
                }

                float contentHeight = textStyle.CalcHeight(t.Content, textWidth);
                float desiredHeight = Mathf.Max(MinToastHeight, contentHeight + PadTop + PadBottom);
                float remainingHeight = cursorY;
                if (remainingHeight < MinToastHeight) break;
                float toastHeight = Mathf.Min(desiredHeight, remainingHeight);

                float x = baseX + slide;
                float y = cursorY - toastHeight;
                cursorY = y - ToastSpacing;

                (Color accent, string glyph) = GetKindStyle(t.Kind);
                var panelRect = new Rect(x, y, toastWidth, toastHeight);

                // Soft drop shadow + rounded glass panel
                SilksongSkin.DrawShadow(panelRect, 11f, 3f, alpha * 0.9f);
                SilksongSkin.DrawPanel(panelRect, alpha);

                // Left accent pill
                var accentRect = new Rect(x + AccentInset, y + 10f, AccentWidth, Mathf.Max(4f, toastHeight - 20f));
                SilksongSkin.DrawPill(accentRect, new Color(accent.r, accent.g, accent.b, accent.a * alpha));

                // Circular badge with type glyph
                var badgeRect = new Rect(x + BadgeInset, y + (toastHeight - BadgeSize) * 0.5f, BadgeSize, BadgeSize);
                SilksongSkin.DrawCircle(badgeRect, new Color(accent.r, accent.g, accent.b, 0.22f * alpha));

                // Text
                GUI.color = new Color(SilksongSkin.TextCream.r, SilksongSkin.TextCream.g, SilksongSkin.TextCream.b, alpha);
                var textRect = new Rect(x + TextInset, y + PadTop, textWidth, toastHeight - PadTop - PadBottom);
                GUI.Label(textRect, t.Content, textStyle);

                // Glyph on the badge (tinted via GUI.color)
                GUI.color = new Color(accent.r, accent.g, accent.b, alpha);
                GUI.Label(badgeRect, glyph, badgeStyle);

                // Remaining-time progress line
                float remainingProgress = Mathf.Clamp01(1f - age / total);
                if (remainingProgress > 0f)
                {
                    float lineWidth = (toastWidth - TextInset - RightInset) * remainingProgress;
                    if (lineWidth > 1f)
                    {
                        SilksongSkin.DrawPill(
                            new Rect(x + TextInset, y + toastHeight - 5.5f, lineWidth, 2f),
                            new Color(accent.r, accent.g, accent.b, 0.55f * alpha));
                    }
                }
            }

            GUI.color = Color.white;
        }

        #endregion

        #region Private Methods

        private bool IsDuplicate(string message, ToastKind kind)
        {
            for (int i = 0; i < _active.Count; i++)
            {
                if (_active[i].Kind == kind && string.Equals(_active[i].Message, message, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            for (var node = _pending.First; node != null; node = node.Next)
            {
                if (node.Value.Kind == kind && string.Equals(node.Value.Message, message, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            return false;
        }

        private static (Color accent, string glyph) GetKindStyle(ToastKind kind)
        {
            return kind switch
            {
                ToastKind.Success => (SilksongSkin.GreenOk, "✓"),
                ToastKind.Warning => (SilksongSkin.YellowWarn, "!"),
                ToastKind.Error => (SilksongSkin.RedError, "×"),
                ToastKind.Copy => (SilksongSkin.Gold, "✓"),
                _ => (SilksongSkin.BlueInfo, "i"),
            };
        }

        /// <summary>
        /// Escape rich-text angle brackets in user-supplied message text so they render literally.
        /// </summary>
        private static string EscapeRichText(string s)
        {
            return s.Replace("<", "<\u200B").Replace(">", "\u200B>");
        }

        #endregion
    }
}
