using System;
using System.Collections.Generic;
using UnityEngine;

namespace SilksongCoop.Mod.UI
{
    /// <summary>
    /// "Amethyst Glass" GUISkin factory: violet glass surfaces with lavender accents.
    /// All textures are generated procedurally (anti-aliased rounded 9-slice patches,
    /// pills, circles, soft shadows) so no external assets are required.
    /// The palette constants and the public helper surface are kept source-compatible.
    /// </summary>
    public static class SilksongSkin
    {
        #region Palette Constants

        // ── Palette (amethyst / violet-ink, unchanged hues) ───────────────────
        /// <summary>
        /// Darkest background color for window backgrounds (#12101B).
        /// </summary>
        public static readonly Color BgDeepest   = new Color(0.071f, 0.063f, 0.106f, 0.97f); // window background

        /// <summary>
        /// Panel background color for sections.
        /// </summary>
        public static readonly Color BgPanel     = new Color(0.106f, 0.094f, 0.155f, 0.94f); // section background

        /// <summary>
        /// Input field background color.
        /// </summary>
        public static readonly Color BgField     = new Color(0.086f, 0.075f, 0.129f, 0.96f); // input field bg

        /// <summary>
        /// Subtle background color for hover highlights.
        /// </summary>
        public static readonly Color BgSubtle    = new Color(0.165f, 0.137f, 0.251f, 0.90f); // hover highlight

        /// <summary>
        /// Primary accent color (soft violet/lavender, #A78BFA).
        /// </summary>
        public static readonly Color Gold        = new Color(0.655f, 0.545f, 0.980f, 1.00f); // primary accent

        /// <summary>
        /// Lighter lilac for hover states (#C4B5FD).
        /// </summary>
        public static readonly Color GoldBright  = new Color(0.769f, 0.710f, 0.992f, 1.00f); // hover accent

        /// <summary>
        /// Dimmed violet for pressed or disabled states / subtle borders.
        /// </summary>
        public static readonly Color GoldDim     = new Color(0.290f, 0.243f, 0.420f, 1.00f); // pressed / disabled / borders

        /// <summary>
        /// Near-white lavender-tinted body text (#E6E1F5).
        /// </summary>
        public static readonly Color TextCream   = new Color(0.902f, 0.882f, 0.961f, 1.00f); // body text

        /// <summary>
        /// Muted violet-grey for captions and secondary text (#9A94B3).
        /// </summary>
        public static readonly Color TextMuted   = new Color(0.604f, 0.580f, 0.702f, 1.00f); // captions

        /// <summary>
        /// Lavender title color for section headers.
        /// </summary>
        public static readonly Color TextTitle   = new Color(0.769f, 0.710f, 0.992f, 1.00f); // section headers

        /// <summary>
        /// Soft mint for success/OK states (harmonises with purple, not neon).
        /// </summary>
        public static readonly Color GreenOk     = new Color(0.557f, 0.804f, 0.710f, 1.00f);

        /// <summary>
        /// Soft amber for warning states.
        /// </summary>
        public static readonly Color YellowWarn  = new Color(0.902f, 0.776f, 0.514f, 1.00f);

        /// <summary>
        /// Soft rose for error states.
        /// </summary>
        public static readonly Color RedError    = new Color(0.890f, 0.494f, 0.604f, 1.00f);

        /// <summary>
        /// Lilac for informational messages.
        /// </summary>
        public static readonly Color BlueInfo    = new Color(0.729f, 0.667f, 0.980f, 1.00f);

        #endregion

        #region Cached Textures

        internal const float WindowBorder = 16f;
        internal const float PanelBorder = 12f;
        internal const float SmallBorder = 10f;
        internal const float PillBorder = 8f;
        internal const float ShadowBorder = 26f;

        private static GUISkin? _cached;
        private static readonly List<Texture2D> _ownedTextures = new List<Texture2D>();

        private static Texture2D? _texWindow, _texPanel, _texStrip;
        private static Texture2D? _texField, _texFieldFocused;
        private static Texture2D? _texButton, _texButtonHover, _texButtonActive;
        private static Texture2D? _texPrimary, _texPrimaryHover, _texPrimaryActive;
        private static Texture2D? _texDanger, _texDangerHover;
        private static Texture2D? _texTabActive, _texTabHover, _texGhostHover;
        private static Texture2D? _texSwitchOff, _texSwitchOffHover, _texSwitchOn, _texSwitchOnHover;
        private static Texture2D? _texShadow;
        private static Texture2D? _texScrollTrack, _texScrollThumb, _texScrollThumbHover;
        private static Texture2D? _texSliderTrack, _texSliderThumb, _texSliderThumbHover;
        private static Texture2D? _texWhite, _texPillWhite, _texRoundedWhite, _texCircleWhite, _texDivider;

        /// <summary>
        /// Gets a 1x1 white texture used for drawing solid color bars and backgrounds.
        /// </summary>
        public static Texture2D WhitePixel => _texWhite ??= MakeTex(Color.white);

        /// <summary>Unchecked switch glyph texture (dark pill track with the knob on the left).</summary>
        public static Texture2D CheckOffTexture => _texSwitchOff ??= MakeSwitchTex(false, false);

        /// <summary>Checked switch glyph texture (lavender pill track with the knob on the right).</summary>
        public static Texture2D CheckOnTexture => _texSwitchOn ??= MakeSwitchTex(true, false);

        #endregion

        #region Public Methods

        /// <summary>Returns the cached Silksong skin (created on first call).</summary>
        public static GUISkin GetSkin()
        {
            if (_cached != null) return _cached;
            return BuildSkin();
        }

        /// <summary>
        /// Destroys the cached skin textures. Call from the plugin's OnDestroy.
        /// </summary>
        public static void Release()
        {
            // The cloned skin is a native object and must be destroyed explicitly.
            if (_cached != null)
            {
                UnityEngine.Object.Destroy(_cached);
                _cached = null;
            }

            for (int i = 0; i < _ownedTextures.Count; i++)
            {
                if (_ownedTextures[i] != null)
                {
                    UnityEngine.Object.Destroy(_ownedTextures[i]);
                }
            }
            _ownedTextures.Clear();

            _texWindow = null;
            _texPanel = null;
            _texStrip = null;
            _texField = null;
            _texFieldFocused = null;
            _texButton = null;
            _texButtonHover = null;
            _texButtonActive = null;
            _texPrimary = null;
            _texPrimaryHover = null;
            _texPrimaryActive = null;
            _texDanger = null;
            _texDangerHover = null;
            _texTabActive = null;
            _texTabHover = null;
            _texGhostHover = null;
            _texSwitchOff = null;
            _texSwitchOffHover = null;
            _texSwitchOn = null;
            _texSwitchOnHover = null;
            _texShadow = null;
            _texScrollTrack = null;
            _texScrollThumb = null;
            _texScrollThumbHover = null;
            _texSliderTrack = null;
            _texSliderThumb = null;
            _texSliderThumbHover = null;
            _texWhite = null;
            _texPillWhite = null;
            _texRoundedWhite = null;
            _texCircleWhite = null;
            _texDivider = null;
        }

        #endregion

        #region Texture Generation

        private static Texture2D MakeTex(Color c)
        {
            var t = new Texture2D(1, 1, TextureFormat.ARGB32, false)
            {
                hideFlags = HideFlags.DontSave,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
            };
            t.SetPixel(0, 0, c);
            t.Apply(false);
            _ownedTextures.Add(t);
            return t;
        }

        private static Texture2D FinishTexture(int width, int height, Color[] pixels)
        {
            var texture = new Texture2D(width, height, TextureFormat.ARGB32, false)
            {
                hideFlags = HideFlags.DontSave,
                filterMode = FilterMode.Bilinear,
                wrapMode = TextureWrapMode.Clamp,
            };
            texture.SetPixels(pixels);
            texture.Apply(false);
            _ownedTextures.Add(texture);
            return texture;
        }

        private static float RoundedBoxSdf(float px, float py, float x0, float y0, float w, float h, float radius)
        {
            float r = Mathf.Min(radius, Mathf.Min(w, h) * 0.5f);
            float cx = Mathf.Abs(px - (x0 + w * 0.5f)) - (w * 0.5f - r);
            float cy = Mathf.Abs(py - (y0 + h * 0.5f)) - (h * 0.5f - r);
            float ax = Mathf.Max(cx, 0f);
            float ay = Mathf.Max(cy, 0f);
            return Mathf.Sqrt(ax * ax + ay * ay) + Mathf.Min(Mathf.Max(cx, cy), 0f) - r;
        }

        private static float CircleSdf(float px, float py, float cx, float cy, float radius)
        {
            float dx = px - cx;
            float dy = py - cy;
            return Mathf.Sqrt(dx * dx + dy * dy) - radius;
        }

        /// <summary>
        /// Anti-aliased rounded rectangle texture with optional vertical fill gradient and
        /// a thin inner border. The slice border for 9-slicing must be supplied by the
        /// caller (typically radius + 2).
        /// </summary>
        private static Texture2D MakeRoundedTex(
            int width, int height, float radius, Color fillTop, Color fillBottom,
            Color border, float borderWidth)
        {
            var pixels = new Color[width * height];
            const int ss = 4;
            const float invSamples = 1f / (ss * ss);
            bool hasBorder = border.a > 0.001f && borderWidth > 0f;
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float sr = 0f, sg = 0f, sb = 0f, sa = 0f;
                    for (int sy = 0; sy < ss; sy++)
                    {
                        float py = y + (sy + 0.5f) / ss;
                        for (int sx = 0; sx < ss; sx++)
                        {
                            float px = x + (sx + 0.5f) / ss;
                            float d = RoundedBoxSdf(px, py, 0f, 0f, width, height, radius);
                            if (d > 0f) continue;
                            float t = Mathf.Clamp01((py - 0.5f) / Mathf.Max(1f, height - 1f));
                            Color c = Color.Lerp(fillBottom, fillTop, t);
                            if (hasBorder && d > -borderWidth) c = border;
                            sr += c.r * c.a;
                            sg += c.g * c.a;
                            sb += c.b * c.a;
                            sa += c.a;
                        }
                    }
                    float a = sa * invSamples;
                    pixels[y * width + x] = a > 0.0001f
                        ? new Color(sr / sa, sg / sa, sb / sa, a)
                        : new Color(0f, 0f, 0f, 0f);
                }
            }
            return FinishTexture(width, height, pixels);
        }

        private static Color Over(Color dst, Color src)
        {
            float sa = src.a;
            float dstA = dst.a;
            float outA = sa + dstA * (1f - sa);
            if (outA <= 0.0001f) return new Color(0f, 0f, 0f, 0f);
            float inv = 1f / outA;
            float r = (src.r * sa + dst.r * dstA * (1f - sa)) * inv;
            float g = (src.g * sa + dst.g * dstA * (1f - sa)) * inv;
            float b = (src.b * sa + dst.b * dstA * (1f - sa)) * inv;
            return new Color(r, g, b, outA);
        }

        /// <summary>
        /// 44x24 pill switch: rounded track (lavender when on, dark violet when off) with a
        /// soft-shadowed circular knob. Drawn 1:1 so it needs no 9-slice border.
        /// </summary>
        private static Texture2D MakeSwitchTex(bool isOn, bool hover)
        {
            const int width = 44;
            const int height = 24;
            const float radius = 12f;
            const float knobRadius = 8f;
            const float knobCy = 12f;
            float knobCx = isOn ? 32f : 12f;

            Color trackTop;
            Color trackBottom;
            Color trackBorder;
            if (isOn)
            {
                trackTop = hover ? GoldBright : Color.Lerp(Gold, GoldBright, 0.35f);
                trackBottom = hover ? GoldBright : Gold;
                trackBorder = new Color(0.879f, 0.835f, 1f, 0.95f);
            }
            else
            {
                trackTop = hover ? new Color(0.160f, 0.138f, 0.251f, 0.98f) : new Color(0.118f, 0.102f, 0.184f, 0.98f);
                trackBottom = hover ? new Color(0.137f, 0.118f, 0.220f, 0.98f) : new Color(0.098f, 0.086f, 0.157f, 0.98f);
                trackBorder = hover ? new Color(0.451f, 0.392f, 0.678f, 0.95f) : new Color(0.302f, 0.259f, 0.459f, 0.95f);
            }

            Color knobTop = new Color(0.980f, 0.973f, 1f, 1f);
            Color knobBottom = new Color(0.878f, 0.859f, 0.953f, 1f);
            Color knobShadow = new Color(0f, 0f, 0f, 0.32f);

            var pixels = new Color[width * height];
            const int ss = 4;
            const float invSamples = 1f / (ss * ss);
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    float sr = 0f, sg = 0f, sb = 0f, sa = 0f;
                    for (int sy = 0; sy < ss; sy++)
                    {
                        float py = y + (sy + 0.5f) / ss;
                        for (int sx = 0; sx < ss; sx++)
                        {
                            float px = x + (sx + 0.5f) / ss;
                            Color sample = new Color(0f, 0f, 0f, 0f);
                            float trackD = RoundedBoxSdf(px, py, 0f, 0f, width, height, radius);
                            if (trackD <= 0f)
                            {
                                sample = trackD > -1.1f
                                    ? trackBorder
                                    : Color.Lerp(trackBottom, trackTop, Mathf.Clamp01(py / height));
                            }
                            float shadowD = CircleSdf(px, py, knobCx, knobCy + 1.1f, knobRadius + 0.4f);
                            if (shadowD <= 0f)
                            {
                                sample = Over(sample, knobShadow);
                            }
                            float knobD = CircleSdf(px, py, knobCx, knobCy, knobRadius);
                            if (knobD <= 0f)
                            {
                                float kt = Mathf.Clamp01((py - (knobCy - knobRadius)) / (knobRadius * 2f));
                                sample = Over(sample, Color.Lerp(knobBottom, knobTop, kt));
                            }
                            sr += sample.r * sample.a;
                            sg += sample.g * sample.a;
                            sb += sample.b * sample.a;
                            sa += sample.a;
                        }
                    }
                    float a = sa * invSamples;
                    pixels[y * width + x] = a > 0.0001f
                        ? new Color(sr / sa, sg / sa, sb / sa, a)
                        : new Color(0f, 0f, 0f, 0f);
                }
            }
            return FinishTexture(width, height, pixels);
        }

        /// <summary>
        /// Soft black drop shadow patch (64x64, 26px spread). The opaque plate sits 12px
        /// inside the texture so a matching 9-slice border keeps the plates aligned.
        /// </summary>
        private static Texture2D MakeShadowTex()
        {
            const int size = 64;
            const float inset = 12f;
            const float blur = 14f;
            const float radius = 12f;
            float plate = size - inset * 2f;
            var pixels = new Color[size * size];
            const int ss = 3;
            const float invSamples = 1f / (ss * ss);
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float sa = 0f;
                    for (int sy = 0; sy < ss; sy++)
                    {
                        float py = y + (sy + 0.5f) / ss;
                        for (int sx = 0; sx < ss; sx++)
                        {
                            float px = x + (sx + 0.5f) / ss;
                            float d = RoundedBoxSdf(px, py, inset, inset, plate, plate, radius);
                            float a;
                            if (d <= 0f)
                            {
                                a = 1f;
                            }
                            else
                            {
                                float k = Mathf.Clamp01(1f - d / blur);
                                a = k * k * (3f - 2f * k);
                            }
                            sa += a;
                        }
                    }
                    pixels[y * size + x] = new Color(0f, 0f, 0f, sa * invSamples * 0.55f);
                }
            }
            return FinishTexture(size, size, pixels);
        }

        private static Texture2D EnsurePillTexture() =>
            _texPillWhite ??= MakeRoundedTex(16, 16, 8f, Color.white, Color.white, new Color(1f, 1f, 1f, 0f), 0f);

        private static Texture2D EnsureRoundedTexture() =>
            _texRoundedWhite ??= MakeRoundedTex(28, 28, 8f, Color.white, Color.white, new Color(1f, 1f, 1f, 0f), 0f);

        private static Texture2D EnsureCircleTexture() =>
            _texCircleWhite ??= MakeRoundedTex(32, 32, 16f, Color.white, Color.white, new Color(1f, 1f, 1f, 0f), 0f);

        #endregion

        #region Public Drawing Helpers

        /// <summary>Draws a subtle frame and restores the caller's GUI color.</summary>
        public static void DrawFrame(Rect rect, Color color)
        {
            if (Event.current.type != EventType.Repaint || rect.width < 2f || rect.height < 2f) return;
            Color previous = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(new Rect(rect.x, rect.y, rect.width, 1f), WhitePixel);
            GUI.DrawTexture(new Rect(rect.x, rect.yMax - 1f, rect.width, 1f), WhitePixel);
            GUI.DrawTexture(new Rect(rect.x, rect.y, 1f, rect.height), WhitePixel);
            GUI.DrawTexture(new Rect(rect.xMax - 1f, rect.y, 1f, rect.height), WhitePixel);
            GUI.color = previous;
        }

        /// <summary>
        /// Minimalist accent line kept under the same name/signature for source compatibility.
        /// </summary>
        public static void DrawNeedle(Vector2 center)
        {
            if (Event.current.type != EventType.Repaint) return;
            Color previous = GUI.color;
            GUI.color = new Color(Gold.r, Gold.g, Gold.b, 0.55f);
            GUI.DrawTexture(new Rect(center.x - 14f, center.y, 28f, 1f), WhitePixel);
            GUI.color = previous;
        }

        /// <summary>
        /// Draws a 9-sliced texture into <paramref name="rect"/> with a tint and border size
        /// (in pixels of the texture). Safe for sizes smaller than twice the border.
        /// </summary>
        public static void DrawNineSlice(Rect rect, Texture2D? texture, float border, Color color)
        {
            if (texture == null || Event.current.type != EventType.Repaint) return;
            if (rect.width <= 0f || rect.height <= 0f) return;
            Color previous = GUI.color;
            GUI.color = color;

            float tw = texture.width;
            float th = texture.height;
            float slice = Mathf.Min(border, Mathf.Min(rect.width * 0.5f, rect.height * 0.5f));
            float u = Mathf.Min(border / tw, 0.5f);
            float v = Mathf.Min(border / th, 0.5f);

            float[] xs = { rect.x, rect.x + slice, rect.xMax - slice, rect.xMax };
            float[] ys = { rect.y, rect.y + slice, rect.yMax - slice, rect.yMax };
            float[] us = { 0f, u, 1f - u, 1f };

            // GUI.DrawTextureWithTexCoords uses texture coordinates with the origin in the
            // bottom-left corner, while screen Y grows downwards. Map the destination TOP
            // strip to the texture TOP slice (v near 1), otherwise rounded corners are drawn
            // upside down and the vertical fill gradient is reversed.
            for (int i = 0; i < 3; i++)
            {
                float x0 = xs[i], x1 = xs[i + 1];
                if (x1 - x0 <= 0.001f) continue;
                for (int j = 0; j < 3; j++)
                {
                    float y0 = ys[j], y1 = ys[j + 1];
                    if (y1 - y0 <= 0.001f) continue;
                    float vMin = j == 0 ? 1f - v : j == 1 ? v : 0f;
                    float vMax = j == 0 ? 1f : j == 1 ? 1f - v : v;
                    var dst = new Rect(x0, y0, x1 - x0, y1 - y0);
                    var uv = new Rect(us[i], vMin, us[i + 1] - us[i], vMax - vMin);
                    GUI.DrawTextureWithTexCoords(dst, texture, uv);
                }
            }
            GUI.color = previous;
        }

        /// <summary>Draws a rounded pill (any width/height, corner radius = height/2).</summary>
        public static void DrawPill(Rect rect, Color color)
        {
            if (rect.width <= 0f || rect.height <= 0f) return;
            DrawNineSlice(rect, EnsurePillTexture(), PillBorder, color);
        }

        /// <summary>Draws a softly rounded rectangle (8px corner radius).</summary>
        public static void DrawRounded(Rect rect, Color color)
        {
            if (rect.width <= 0f || rect.height <= 0f) return;
            DrawNineSlice(rect, EnsureRoundedTexture(), SmallBorder, color);
        }

        /// <summary>Draws a filled circle/ellipse using the anti-aliased circle texture.</summary>
        public static void DrawCircle(Rect rect, Color color)
        {
            if (Event.current.type != EventType.Repaint || rect.width <= 0f || rect.height <= 0f) return;
            Color previous = GUI.color;
            GUI.color = color;
            GUI.DrawTexture(rect, EnsureCircleTexture(), ScaleMode.StretchToFill, true);
            GUI.color = previous;
        }

        /// <summary>Draws the standard rounded glass card surface (slightly translucent).</summary>
        public static void DrawPanel(Rect rect, float alpha = 1f)
        {
            if (_texPanel == null) return;
            DrawNineSlice(rect, _texPanel, PanelBorder, new Color(1f, 1f, 1f, Mathf.Clamp01(alpha)));
        }

        /// <summary>Draws a soft drop shadow behind <paramref name="rect"/>.</summary>
        public static void DrawShadow(Rect rect, float spread = 13f, float offsetY = 3f, float alpha = 1f)
        {
            if (Event.current.type != EventType.Repaint) return;
            var shadowTex = _texShadow;
            if (shadowTex == null) return;
            var shadowRect = new Rect(rect.x - spread, rect.y - spread + offsetY,
                rect.width + spread * 2f, rect.height + spread * 2f);
            DrawNineSlice(shadowRect, shadowTex, ShadowBorder, new Color(1f, 1f, 1f, Mathf.Clamp01(alpha)));
        }

        /// <summary>
        /// Custom horizontal slider with a rounded track, filled lavender portion and round
        /// thumb. Handles mouse click/drag; call inside OnGUI with a layout rect.
        /// </summary>
        public static float DrawSlider(Rect rect, float value, float min, float max)
        {
            if (max <= min) return value;
            const float thumbSize = 16f;
            const float trackHeight = 6f;
            float usable = Mathf.Max(1f, rect.width - thumbSize);
            float t = Mathf.Clamp01((value - min) / (max - min));
            int controlId = GUIUtility.GetControlID(FocusType.Passive);
            Event e = Event.current;

            switch (e.type)
            {
                case EventType.MouseDown:
                    if (e.button == 0 && rect.Contains(e.mousePosition))
                    {
                        GUIUtility.hotControl = controlId;
                        GUIUtility.keyboardControl = controlId;
                        t = Mathf.Clamp01((e.mousePosition.x - rect.x - thumbSize * 0.5f) / usable);
                        value = min + t * (max - min);
                        e.Use();
                    }
                    break;
                case EventType.MouseDrag:
                    if (GUIUtility.hotControl == controlId)
                    {
                        t = Mathf.Clamp01((e.mousePosition.x - rect.x - thumbSize * 0.5f) / usable);
                        value = min + t * (max - min);
                        e.Use();
                    }
                    break;
                case EventType.MouseUp:
                    if (GUIUtility.hotControl == controlId)
                    {
                        GUIUtility.hotControl = 0;
                        e.Use();
                    }
                    break;
                case EventType.Repaint:
                    float trackY = rect.y + (rect.height - trackHeight) * 0.5f;
                    float trackX = rect.x + thumbSize * 0.5f;
                    var trackRect = new Rect(trackX, trackY, usable, trackHeight);
                    DrawPill(trackRect, new Color(0.072f, 0.063f, 0.110f, 0.96f));
                    if (t > 0.0005f)
                    {
                        float fillWidth = Mathf.Max(trackHeight, usable * t);
                        DrawPill(new Rect(trackX, trackY, fillWidth, trackHeight), Gold);
                    }
                    float thumbX = rect.x + t * usable;
                    var thumbRect = new Rect(thumbX, rect.y + (rect.height - thumbSize) * 0.5f, thumbSize, thumbSize);
                    bool hovered = rect.Contains(e.mousePosition) || GUIUtility.hotControl == controlId;
                    DrawCircle(new Rect(thumbRect.x, thumbRect.y + 1.2f, thumbSize, thumbSize), new Color(0f, 0f, 0f, 0.35f));
                    DrawCircle(thumbRect, hovered ? Color.Lerp(GoldBright, Color.white, 0.35f) : GoldBright);
                    break;
            }
            return Mathf.Clamp(value, min, max);
        }

        /// <summary>
        /// Retrieve a custom named style from the skin (e.g. "SilksongTitle").
        /// Returns null if the style is not found.
        /// </summary>
        public static GUIStyle? GetCustomStyle(GUISkin skin, string name)
        {
            if (skin?.customStyles == null) return null;
            foreach (var s in skin.customStyles)
            {
                if (s.name == name) return s;
            }
            return null;
        }

        /// <summary>
        /// Draw a 1px-high subtle violet horizontal divider at the current GUILayout position.
        /// </summary>
        public static void DrawDivider(float height = 1f, float marginTop = 6f, float marginBottom = 6f)
        {
            GUILayout.Space(marginTop);
            var rect = GUILayoutUtility.GetRect(0f, 10000f, height, height);
            if (Event.current.type == EventType.Repaint)
            {
                Color previous = GUI.color;
                GUI.color = new Color(GoldDim.r, GoldDim.g, GoldDim.b, 0.55f);
                GUI.DrawTexture(rect, WhitePixel);
                GUI.color = previous;
            }
            GUILayout.Space(marginBottom);
        }

        #endregion

        #region Builder

        private static GUISkin BuildSkin()
        {
            // Start from default skin as base so missing styles still work.
            var skin = UnityEngine.Object.Instantiate(GUI.skin);
            skin.name = "SilksongCoopSkin";

            // ── Generate procedural surface textures ───────────────────────────
            Color windowBorder = new Color(Gold.r, Gold.g, Gold.b, 0.26f);
            _texWindow = MakeRoundedTex(48, 48, 14f,
                new Color(0.102f, 0.088f, 0.153f, 0.985f),
                new Color(0.063f, 0.055f, 0.094f, 0.985f),
                windowBorder, 1.2f);

            Color panelBorder = new Color(0.365f, 0.318f, 0.541f, 0.55f);
            _texPanel = MakeRoundedTex(32, 32, 10f,
                new Color(0.125f, 0.110f, 0.184f, 0.94f),
                new Color(0.094f, 0.083f, 0.141f, 0.94f),
                panelBorder, 1.0f);

            _texStrip = MakeRoundedTex(32, 32, 10f,
                new Color(0.114f, 0.098f, 0.169f, 0.78f),
                new Color(0.090f, 0.079f, 0.133f, 0.78f),
                new Color(0.365f, 0.318f, 0.541f, 0.38f), 1.0f);

            Color fieldBorder = new Color(0.365f, 0.318f, 0.541f, 0.62f);
            _texField = MakeRoundedTex(28, 28, 8f,
                new Color(0.106f, 0.094f, 0.161f, 0.97f),
                new Color(0.078f, 0.069f, 0.118f, 0.97f),
                fieldBorder, 1.0f);
            _texFieldFocused = MakeRoundedTex(28, 28, 8f,
                new Color(0.129f, 0.114f, 0.196f, 0.98f),
                new Color(0.098f, 0.086f, 0.149f, 0.98f),
                new Color(Gold.r, Gold.g, Gold.b, 0.85f), 1.25f);

            _texButton = MakeRoundedTex(28, 28, 8f,
                new Color(0.149f, 0.125f, 0.231f, 0.96f),
                new Color(0.110f, 0.094f, 0.173f, 0.96f),
                new Color(0.384f, 0.333f, 0.561f, 0.62f), 1.0f);
            _texButtonHover = MakeRoundedTex(28, 28, 8f,
                new Color(0.196f, 0.165f, 0.310f, 0.98f),
                new Color(0.145f, 0.122f, 0.227f, 0.98f),
                new Color(Gold.r, Gold.g, Gold.b, 0.65f), 1.0f);
            _texButtonActive = MakeRoundedTex(28, 28, 8f,
                new Color(0.106f, 0.090f, 0.169f, 0.98f),
                new Color(0.086f, 0.075f, 0.133f, 0.98f),
                new Color(GoldDim.r, GoldDim.g, GoldDim.b, 0.90f), 1.0f);

            _texPrimary = MakeRoundedTex(28, 28, 8f,
                Color.Lerp(Gold, GoldBright, 0.35f), Gold,
                new Color(1f, 1f, 1f, 0.25f), 1.0f);
            _texPrimaryHover = MakeRoundedTex(28, 28, 8f,
                Color.Lerp(GoldBright, Color.white, 0.18f), GoldBright,
                new Color(1f, 1f, 1f, 0.45f), 1.0f);
            _texPrimaryActive = MakeRoundedTex(28, 28, 8f,
                Color.Lerp(Gold, BgDeepest, 0.15f), Color.Lerp(Gold, BgDeepest, 0.25f),
                new Color(GoldBright.r, GoldBright.g, GoldBright.b, 0.60f), 1.0f);

            _texDanger = MakeRoundedTex(28, 28, 8f,
                new Color(0.165f, 0.118f, 0.180f, 0.96f),
                new Color(0.118f, 0.090f, 0.133f, 0.96f),
                new Color(RedError.r, RedError.g, RedError.b, 0.52f), 1.0f);
            _texDangerHover = MakeRoundedTex(28, 28, 8f,
                Color.Lerp(BgPanel, RedError, 0.20f),
                Color.Lerp(BgPanel, RedError, 0.12f),
                new Color(RedError.r, RedError.g, RedError.b, 0.85f), 1.0f);

            _texTabActive = MakeRoundedTex(32, 32, 10f,
                new Color(Gold.r, Gold.g, Gold.b, 0.22f),
                new Color(Gold.r, Gold.g, Gold.b, 0.14f),
                new Color(Gold.r, Gold.g, Gold.b, 0.50f), 1.0f);
            _texTabHover = MakeRoundedTex(32, 32, 10f,
                new Color(0.165f, 0.137f, 0.251f, 0.62f),
                new Color(0.165f, 0.137f, 0.251f, 0.52f),
                new Color(1f, 1f, 1f, 0f), 0f);
            _texGhostHover = MakeRoundedTex(28, 28, 8f,
                new Color(0.165f, 0.137f, 0.251f, 0.62f),
                new Color(0.165f, 0.137f, 0.251f, 0.52f),
                new Color(Gold.r, Gold.g, Gold.b, 0.18f), 1.0f);

            _texSwitchOff = MakeSwitchTex(false, false);
            _texSwitchOffHover = MakeSwitchTex(false, true);
            _texSwitchOn = MakeSwitchTex(true, false);
            _texSwitchOnHover = MakeSwitchTex(true, true);
            _texShadow = MakeShadowTex();

            _texScrollTrack = MakeRoundedTex(10, 10, 5f,
                new Color(0.067f, 0.059f, 0.102f, 0.55f),
                new Color(0.067f, 0.059f, 0.102f, 0.55f),
                new Color(1f, 1f, 1f, 0f), 0f);
            _texScrollThumb = MakeRoundedTex(10, 10, 5f,
                new Color(GoldDim.r, GoldDim.g, GoldDim.b, 0.85f),
                new Color(GoldDim.r * 0.85f, GoldDim.g * 0.85f, GoldDim.b * 0.85f, 0.85f),
                new Color(1f, 1f, 1f, 0f), 0f);
            _texScrollThumbHover = MakeRoundedTex(10, 10, 5f,
                Gold, Color.Lerp(Gold, GoldDim, 0.25f),
                new Color(1f, 1f, 1f, 0f), 0f);

            _texSliderTrack = MakeRoundedTex(8, 8, 4f,
                new Color(0.072f, 0.063f, 0.110f, 0.96f),
                new Color(0.072f, 0.063f, 0.110f, 0.96f),
                new Color(1f, 1f, 1f, 0f), 0f);
            _texSliderThumb = MakeRoundedTex(18, 18, 9f,
                Color.Lerp(GoldBright, Color.white, 0.25f), GoldBright,
                new Color(1f, 1f, 1f, 0f), 0f);
            _texSliderThumbHover = MakeRoundedTex(18, 18, 9f,
                Color.white, Color.Lerp(GoldBright, Color.white, 0.35f),
                new Color(1f, 1f, 1f, 0f), 0f);

            _texWhite ??= MakeTex(Color.white);
            _ = EnsurePillTexture();
            _ = EnsureRoundedTexture();
            _ = EnsureCircleTexture();

            // Reuse the game's GUI font for predictable metrics across operating systems.
            // The font belongs to the game and must not be destroyed by this skin.
            var font = skin.font;

            // ── WINDOW ──────────────────────────────────────────────────────────
            skin.window = new GUIStyle(skin.window)
            {
                normal = { background = _texWindow, textColor = TextCream },
                hover  = { background = _texWindow, textColor = TextCream },
                active = { background = _texWindow, textColor = TextCream },
                focused = { background = _texWindow, textColor = TextCream },
                // A GUI.Window switches to its "on" states once it has focus (after the
                // first click inside it). The inherited default-skin textures are a bright
                // white window frame that covers the whole panel and hides the text.
                onNormal = { background = _texWindow, textColor = TextCream },
                onHover  = { background = _texWindow, textColor = TextCream },
                onActive = { background = _texWindow, textColor = TextCream },
                onFocused = { background = _texWindow, textColor = TextCream },
                font = font,
                fontSize = 14,
                fontStyle = FontStyle.Normal,
                border = new RectOffset((int)WindowBorder, (int)WindowBorder, (int)WindowBorder, (int)WindowBorder),
                padding = new RectOffset(16, 16, 14, 14),
                margin = new RectOffset(0, 0, 0, 0),
                alignment = TextAnchor.UpperLeft,
            };

            // ── BOX (rounded glass card) ───────────────────────────────────────
            skin.box = new GUIStyle(skin.box)
            {
                normal = { background = _texPanel, textColor = TextCream },
                font = font,
                fontSize = 13,
                richText = true,
                border = new RectOffset((int)PanelBorder, (int)PanelBorder, (int)PanelBorder, (int)PanelBorder),
                padding = new RectOffset(14, 14, 10, 10),
                margin = new RectOffset(0, 0, 6, 6),
            };

            // ── LABEL ──────────────────────────────────────────────────────────
            skin.label = new GUIStyle(skin.label)
            {
                normal = { textColor = TextCream },
                font = font,
                fontSize = 13,
                richText = true,
                wordWrap = true,
                alignment = TextAnchor.MiddleLeft,
                padding = new RectOffset(1, 1, 1, 1),
            };

            // ── BUTTON (secondary rounded) ─────────────────────────────────────
            skin.button = new GUIStyle(skin.button)
            {
                normal      = { background = _texButton,      textColor = TextCream },
                hover       = { background = _texButtonHover, textColor = GoldBright },
                active      = { background = _texButtonActive, textColor = GoldBright },
                focused     = { background = _texButtonHover, textColor = GoldBright },
                font = font,
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                wordWrap = true,
                border = new RectOffset((int)SmallBorder, (int)SmallBorder, (int)SmallBorder, (int)SmallBorder),
                padding = new RectOffset(12, 12, 7, 7),
                contentOffset = new Vector2(0, 0),
                imagePosition = ImagePosition.TextOnly,
            };

            // ── TEXT FIELD ─────────────────────────────────────────────────────
            skin.textField = new GUIStyle(skin.textField)
            {
                normal = { background = _texField, textColor = TextCream },
                hover  = { background = _texField, textColor = TextCream },
                active = { background = _texField, textColor = TextCream },
                focused = { background = _texFieldFocused, textColor = TextCream },
                font = font,
                fontSize = 13,
                fontStyle = FontStyle.Normal,
                padding = new RectOffset(10, 10, 5, 5),
                border = new RectOffset((int)SmallBorder, (int)SmallBorder, (int)SmallBorder, (int)SmallBorder),
                richText = false,
            };

            // ── TOGGLE (modern pill switch) ────────────────────────────────────
            skin.toggle = new GUIStyle(skin.toggle)
            {
                normal = { background = _texSwitchOff, textColor = TextCream },
                hover  = { background = _texSwitchOffHover, textColor = TextCream },
                active = { background = _texSwitchOn, textColor = TextCream },
                focused = { background = _texSwitchOff, textColor = TextCream },
                onNormal = { background = _texSwitchOn, textColor = TextCream },
                onHover  = { background = _texSwitchOnHover, textColor = TextCream },
                onActive = { background = _texSwitchOn, textColor = TextCream },
                onFocused = { background = _texSwitchOn, textColor = TextCream },
                font = font,
                fontSize = 13,
                border = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0),
                fixedWidth = 44,
                fixedHeight = 24,
            };

            // ── HORIZONTAL SLIDER (rounded track + round thumb) ────────────────
            skin.horizontalSlider = new GUIStyle(skin.horizontalSlider)
            {
                normal = { background = _texSliderTrack },
                border = new RectOffset(4, 4, 4, 4),
                fixedHeight = 8,
                margin = new RectOffset(0, 0, 0, 0),
            };
            skin.horizontalSliderThumb = new GUIStyle(skin.horizontalSliderThumb)
            {
                normal = { background = _texSliderThumb },
                hover  = { background = _texSliderThumbHover },
                active  = { background = _texSliderThumbHover },
                focused = { background = _texSliderThumbHover },
                border = new RectOffset(0, 0, 0, 0),
                fixedWidth = 16,
                fixedHeight = 16,
            };

            // ── VERTICAL SCROLLBAR (rounded) ───────────────────────────────────
            skin.verticalScrollbar = new GUIStyle(skin.verticalScrollbar)
            {
                normal = { background = _texScrollTrack },
                hover = { background = _texScrollTrack },
                active = { background = _texScrollTrack },
                focused = { background = _texScrollTrack },
                border = new RectOffset(5, 5, 5, 5),
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(4, 0, 0, 0),
                fixedWidth = 10,
            };
            skin.verticalScrollbarThumb = new GUIStyle(skin.verticalScrollbarThumb)
            {
                normal = { background = _texScrollThumb },
                hover  = { background = _texScrollThumbHover },
                active  = { background = _texScrollThumbHover },
                focused = { background = _texScrollThumb },
                border = new RectOffset(5, 5, 5, 5),
                fixedWidth = 10,
            };

            // ── Custom named styles ────────────────────────────────────────────

            // "Title" — lavender section header
            var titleStyle = new GUIStyle(skin.label)
            {
                normal = { textColor = TextTitle },
                font = font,
                fontSize = 15,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = true,
                richText = true,
                padding = new RectOffset(1, 1, 0, 4),
            };
            titleStyle.name = "SilksongTitle";

            // "Subtitle" — muted caption (upright, no italics)
            var subtitleStyle = new GUIStyle(skin.label)
            {
                normal = { textColor = TextMuted },
                fontSize = 12,
                fontStyle = FontStyle.Normal,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = true,
                richText = true,
                padding = new RectOffset(1, 1, 0, 3),
            };
            subtitleStyle.name = "SilksongSubtitle";

            // "TabButton" — pill tab, inactive: muted text, subtle rounded hover plate.
            var tabStyle = new GUIStyle(skin.button)
            {
                normal      = { background = null,           textColor = TextMuted },
                hover       = { background = _texTabHover,   textColor = TextCream },
                active      = { background = _texTabHover,   textColor = TextCream },
                focused     = { background = null,           textColor = TextMuted },
                font = font,
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                wordWrap = false,
                padding = new RectOffset(12, 12, 7, 7),
                margin = new RectOffset(2, 2, 0, 0),
                border = new RectOffset(12, 12, 12, 12),
            };
            tabStyle.name = "SilksongTab";

            // "TabActive" — selected pill: translucent lavender plate + light border.
            var tabActiveStyle = new GUIStyle(tabStyle)
            {
                normal      = { background = _texTabActive, textColor = GoldBright },
                hover       = { background = _texTabActive, textColor = GoldBright },
                active      = { background = _texTabActive, textColor = GoldBright },
                focused     = { background = _texTabActive, textColor = GoldBright },
            };
            tabActiveStyle.name = "SilksongTabActive";

            // "StatusGood" / "StatusBad" / "StatusWarn"
            var goodStyle = new GUIStyle(skin.label)
            {
                normal = { textColor = GreenOk },
                font = font,
                fontSize = 13,
                fontStyle = FontStyle.Bold,
            };
            goodStyle.name = "SilksongGood";

            var warnStyle = new GUIStyle(skin.label)
            {
                normal = { textColor = YellowWarn },
                font = font,
                fontSize = 13,
                fontStyle = FontStyle.Bold,
            };
            warnStyle.name = "SilksongWarn";

            var badStyle = new GUIStyle(skin.label)
            {
                normal = { textColor = RedError },
                font = font,
                fontSize = 13,
                fontStyle = FontStyle.Bold,
            };
            badStyle.name = "SilksongBad";

            // "Divider" — a 1-pixel high subtle violet line (via a stretched box)
            _texDivider = MakeTex(new Color(GoldDim.r, GoldDim.g, GoldDim.b, 0.55f));
            var dividerStyle = new GUIStyle(skin.box)
            {
                normal = { background = _texDivider },
                fixedHeight = 1,
                border = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 6, 6),
            };
            dividerStyle.name = "SilksongDivider";

            // "Primary" — filled lavender button with dark text.
            var primaryButton = new GUIStyle(skin.button)
            {
                normal  = { background = _texPrimary,       textColor = BgDeepest },
                hover   = { background = _texPrimaryHover,  textColor = BgDeepest },
                active  = { background = _texPrimaryActive, textColor = BgDeepest },
                focused = { background = _texPrimaryHover,  textColor = BgDeepest },
                font = font,
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                wordWrap = true,
                border = new RectOffset(10, 10, 10, 10),
                padding = new RectOffset(14, 14, 8, 8),
            };
            primaryButton.name = "SilksongPrimary";

            // "CheckLabel" — clickable row label next to a switch (ghost hover plate).
            var checkLabel = new GUIStyle(skin.label)
            {
                normal  = { background = null,           textColor = TextCream },
                hover   = { background = _texGhostHover, textColor = GoldBright },
                active  = { background = _texGhostHover, textColor = GoldBright },
                focused = { background = null,           textColor = TextCream },
                font = font,
                alignment = TextAnchor.MiddleLeft,
                wordWrap = true,
                fontSize = 13,
                fontStyle = FontStyle.Normal,
                border = new RectOffset(10, 10, 10, 10),
                padding = new RectOffset(10, 10, 5, 5),
                margin = new RectOffset(0, 0, 0, 0),
            };
            checkLabel.name = "SilksongCheckLabel";

            // "Switch" — pill switch used with an empty toggle label (44x24).
            var switchStyle = new GUIStyle(skin.toggle)
            {
                normal = { background = _texSwitchOff, textColor = TextCream },
                hover  = { background = _texSwitchOffHover, textColor = TextCream },
                active = { background = _texSwitchOn, textColor = TextCream },
                focused = { background = _texSwitchOff, textColor = TextCream },
                onNormal = { background = _texSwitchOn, textColor = TextCream },
                onHover  = { background = _texSwitchOnHover, textColor = TextCream },
                onActive = { background = _texSwitchOn, textColor = TextCream },
                onFocused = { background = _texSwitchOn, textColor = TextCream },
                font = font,
                border = new RectOffset(0, 0, 0, 0),
                padding = new RectOffset(0, 0, 0, 0),
                margin = new RectOffset(0, 0, 0, 0),
                fixedWidth = 44,
                fixedHeight = 24,
            };
            switchStyle.name = "SilksongSwitch";

            // Legacy state-picked switch styles (kept for source compatibility).
            var checkOffStyle = new GUIStyle(switchStyle)
            {
                normal = { background = _texSwitchOff },
                hover = { background = _texSwitchOffHover },
                active = { background = _texSwitchOffHover },
                focused = { background = _texSwitchOff },
                onNormal = { background = _texSwitchOff },
                onHover = { background = _texSwitchOffHover },
                onActive = { background = _texSwitchOffHover },
                onFocused = { background = _texSwitchOff },
            };
            checkOffStyle.name = "SilksongCheckOff";

            var checkOnStyle = new GUIStyle(switchStyle)
            {
                normal = { background = _texSwitchOn },
                hover = { background = _texSwitchOnHover },
                active = { background = _texSwitchOn },
                focused = { background = _texSwitchOn },
                onNormal = { background = _texSwitchOn },
                onHover = { background = _texSwitchOnHover },
                onActive = { background = _texSwitchOn },
                onFocused = { background = _texSwitchOn },
            };
            checkOnStyle.name = "SilksongCheckOn";

            // "Ghost" — text button without a background until hovered.
            var ghostStyle = new GUIStyle(skin.button)
            {
                normal  = { background = null,           textColor = TextMuted },
                hover   = { background = _texGhostHover, textColor = TextCream },
                active  = { background = _texGhostHover, textColor = GoldBright },
                focused = { background = null,           textColor = TextMuted },
                font = font,
                fontSize = 12,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                wordWrap = false,
                border = new RectOffset(10, 10, 10, 10),
                padding = new RectOffset(10, 10, 6, 6),
                margin = new RectOffset(0, 0, 0, 0),
            };
            ghostStyle.name = "SilksongGhost";

            // "IconButton" — compact ghost button for the window close glyph.
            var iconButtonStyle = new GUIStyle(ghostStyle)
            {
                normal  = { textColor = TextMuted },
                hover   = { background = _texGhostHover, textColor = GoldBright },
                active  = { background = _texGhostHover, textColor = GoldBright },
                focused = { background = null,           textColor = TextMuted },
                fontSize = 16,
                fontStyle = FontStyle.Bold,
                padding = new RectOffset(0, 0, 0, 0),
            };
            iconButtonStyle.name = "SilksongIconButton";

            // "Danger" — rose-tinted destructive action button.
            var dangerButton = new GUIStyle(skin.button)
            {
                normal  = { background = _texDanger,      textColor = RedError },
                hover   = { background = _texDangerHover, textColor = Color.Lerp(RedError, Color.white, 0.15f) },
                active  = { background = _texDangerHover, textColor = RedError },
                focused = { background = _texDangerHover, textColor = RedError },
                font = font,
                fontSize = 13,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                wordWrap = true,
                border = new RectOffset(10, 10, 10, 10),
                padding = new RectOffset(12, 12, 7, 7),
            };
            dangerButton.name = "SilksongDanger";

            // "Strip" — compact connection strip card.
            var stripStyle = new GUIStyle(skin.box)
            {
                normal = { background = _texStrip, textColor = TextCream },
                font = font,
                fontSize = 13,
                richText = true,
                border = new RectOffset(12, 12, 12, 12),
                padding = new RectOffset(12, 12, 7, 7),
                margin = new RectOffset(0, 0, 4, 4),
            };
            stripStyle.name = "SilksongStrip";

            // Append custom styles
            var customList = new List<GUIStyle>(skin.customStyles ?? Array.Empty<GUIStyle>())
            {
                titleStyle,
                subtitleStyle,
                tabStyle,
                tabActiveStyle,
                goodStyle,
                warnStyle,
                badStyle,
                dividerStyle,
                primaryButton,
                checkLabel,
                switchStyle,
                checkOffStyle,
                checkOnStyle,
                ghostStyle,
                iconButtonStyle,
                dangerButton,
                stripStyle,
            };
            skin.customStyles = customList.ToArray();

            _cached = skin;
            return skin;
        }

        #endregion
    }
}
