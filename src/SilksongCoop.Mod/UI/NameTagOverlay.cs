using System;
using SilksongCoop.Core.Networking;
using UnityEngine;

namespace SilksongCoop.Mod.UI
{
    /// <summary>
    /// In-world nickname tags above the partner clones (the Silkbound "name above the head"
    /// feature, drawn here with IMGUI instead of a TextMeshPro child so the clone's flipped
    /// localScale never mirrors the text and no game font asset is required). The overlay lives
    /// on its own <c>DontDestroyOnLoad</c> object, so the clone hierarchy stays untouched.
    /// Names and colours come from <see cref="State.PlayerLookService"/>; the anchor is the top of
    /// the clone's <c>tk2dSprite</c> bounds projected through the active camera.
    /// </summary>
    public sealed class NameTagOverlay : MonoBehaviour
    {
        private const float MaxDistance = 45f;
        private const float BaseFontSize = 14f;
        private const int BaseScreenHeight = 1080;
        private const float MaxTagWidth = 320f;
        private const float TagHeight = 22f;
        private const float Margin = 48f;

        private static NameTagOverlay? _instance;

        private GUIStyle? _shadowStyle;
        private GUIStyle? _labelStyle;
        private float _cachedScale = -1f;
        private float _lastErrorLogTime = -100f;

        /// <summary>
        /// Creates (once) the overlay component on the plugin object (the plugin object is
        /// DontDestroyOnLoad, so the overlay lives exactly as long as the plugin).
        /// </summary>
        public static NameTagOverlay? EnsureCreated(SilksongCoopPlugin plugin)
        {
            try
            {
                if (_instance != null) return _instance;
                if (plugin == null || plugin.gameObject == null) return null;
                _instance = plugin.gameObject.AddComponent<NameTagOverlay>();
                return _instance;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[NameTag] Failed to create overlay: {ex.Message}");
                return null;
            }
        }

        /// <summary>Destroys the overlay component (plugin teardown).</summary>
        public static void DestroyInstance()
        {
            try
            {
                if (_instance != null) Destroy(_instance);
            }
            catch
            {
                // Unity may already be shutting down.
            }
            _instance = null;
        }

        private void OnDestroy()
        {
            if (_instance == this) _instance = null;
        }

        private static Camera? ResolveCamera()
        {
            try
            {
                var cam = Camera.main;
                if (cam != null) return cam;
                var cameras = Camera.allCameras;
                if (cameras == null) return null;
                for (int i = 0; i < cameras.Length; i++)
                {
                    if (cameras[i] != null && cameras[i].isActiveAndEnabled) return cameras[i];
                }
            }
            catch
            {
                // Camera subsystem unavailable during transitions.
            }
            return null;
        }

        private void EnsureStyles()
        {
            float scale = Mathf.Clamp(Screen.height / (float)BaseScreenHeight, 0.8f, 2.5f);
            if (_labelStyle != null && Mathf.Abs(scale - _cachedScale) < 0.01f) return;
            _cachedScale = scale;

            int fontSize = Mathf.Max(10, Mathf.RoundToInt(BaseFontSize * scale));
            _labelStyle = new GUIStyle(GUI.skin.label)
            {
                fontSize = fontSize,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                wordWrap = false,
                clipping = TextClipping.Overflow,
                richText = false
            };
            _labelStyle.normal.textColor = new Color(1f, 0.97f, 0.88f, 0.98f);
            _shadowStyle = new GUIStyle(_labelStyle);
            _shadowStyle.normal.textColor = new Color(0f, 0f, 0f, 0.85f);
        }

        private void OnGUI()
        {
            try
            {
                if (Event.current == null || Event.current.type != EventType.Repaint) return;
                if (!State.PlayerLookService.IsInstalled || !State.PlayerLookService.ShowNames) return;

                var plugin = SilksongCoopPlugin.Instance;
                var session = plugin?.SessionState;
                if (plugin == null || session == null || !session.IsConnected) return;
                var spawner = plugin.CloneSpawner;
                if (spawner == null) return;
                var peers = session.RemotePeerIds;
                if (peers == null || peers.Count == 0) return;

                var cam = ResolveCamera();
                if (cam == null) return;

                EnsureStyles();
                float scale = _cachedScale;
                float tagHeight = TagHeight * scale;
                float shadowOffset = Mathf.Max(1f, 1.5f * scale);
                var labelStyle = _labelStyle!;
                var shadowStyle = _shadowStyle!;

                for (int i = 0; i < peers.Count; i++)
                {
                    var peer = peers[i];
                    if (!spawner.TryGetRemoteNameAnchor(peer, out Vector3 anchor)) continue;
                    if (Vector3.Distance(cam.transform.position, anchor) > MaxDistance) continue;

                    Vector3 screen = cam.WorldToScreenPoint(anchor);
                    if (screen.z <= 0f) continue;
                    if (screen.x < -Margin || screen.x > Screen.width + Margin) continue;
                    if (screen.y < -Margin || screen.y > Screen.height + Margin) continue;

                    string name = State.PlayerLookService.ResolveDisplayName(peer);
                    if (string.IsNullOrEmpty(name)) continue;

                    var content = new GUIContent(name);
                    float tagWidth = Mathf.Min(MaxTagWidth,
                        labelStyle.CalcSize(content).x + 12f * scale);
                    float guiX = screen.x - tagWidth * 0.5f;
                    // GUI y grows downward while WorldToScreenPoint y grows upward.
                    float guiY = Screen.height - screen.y - tagHeight;

                    var look = State.PlayerLookService.GetPeerLook(peer);
                    var savedLabelColor = labelStyle.normal.textColor;
                    try
                    {
                        if (look.HasColor)
                        {
                            // Lightened chosen dress colour: readable over any background and
                            // visible at a glance which colour the partner picked.
                            var c = look.Color;
                            labelStyle.normal.textColor = new Color(
                                Mathf.Clamp01(c.Rf * 0.55f + 0.45f),
                                Mathf.Clamp01(c.Gf * 0.55f + 0.45f),
                                Mathf.Clamp01(c.Bf * 0.55f + 0.45f),
                                1f);
                        }
                        GUI.Label(new Rect(guiX + shadowOffset, guiY + shadowOffset, tagWidth, tagHeight), content, shadowStyle);
                        GUI.Label(new Rect(guiX, guiY, tagWidth, tagHeight), content, labelStyle);
                    }
                    finally
                    {
                        labelStyle.normal.textColor = savedLabelColor;
                    }
                }
            }
            catch (Exception ex)
            {
                float now = Time.unscaledTime;
                if (now - _lastErrorLogTime >= 5f)
                {
                    _lastErrorLogTime = now;
                    SilksongCoopPlugin.LogWarn($"[NameTag] OnGUI error: {ex.Message}");
                }
            }
        }
    }
}
