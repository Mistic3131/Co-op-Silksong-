using System;
using System.Collections.Generic;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.State;
using UnityEngine;

namespace SilksongCoop.Mod.Coordinators
{
    /// <summary>
    /// How a downed player's cocoon looks in each game (after the Silkbound RebindLook): a
    /// look-only copy of the game's own death cocoon where the player went down, dimming as
    /// its window runs out and trembling in its last seconds; around another player's cocoon
    /// a reach ring as wide as a Bind's reach (<see cref="RebindRule.Reach"/>), brighter when
    /// the local hero stands in it; a small copy at the screen's edge toward an out-of-view
    /// cocoon; "Bind to free" over the cocoon the first times in a session.
    ///
    /// If the game's corpse prefab cannot be copied, a procedural cocoon (a soft pale disc with
    /// a dark silk rim, the same reach ring) is drawn instead so the mechanic always has a
    /// visible marker.
    /// </summary>
    internal static class RebindLook
    {
        /// <summary>Key of this game's own player's cocoon.</summary>
        public const ulong SelfId = ulong.MaxValue;

        private const float DimTo = 0.35f;
        private const float TrembleSeconds = 3f;
        private const float Tremble = 0.05f;
        private const int HintCount = 3;

        private const float ReachFar = 0.35f;
        private const float ReachNear = 0.8f;
        private static readonly Color ReachColor = new Color(1f, 0.95f, 0.85f);

        private sealed class Look
        {
            public GameObject Cocoon = null!;
            public SpriteRenderer? Reach;
            public Vector3 At;
            public float Start;
            public float Window;
            public float Z;
        }

        private static readonly Dictionary<ulong, Look> Looks = new Dictionary<ulong, Look>();
        private static int _hintsShown;
        private static Func<Vector3>? _heroPosition;
        private static Sprite? _reachSprite;
        private static Sprite? _fallbackSprite;

        /// <summary>The position of the local cocoon, or <paramref name="fallback"/> when none.</summary>
        public static Vector3 SelfLastPosition =>
            Looks.TryGetValue(SelfId, out var look) ? look.At : _lastSelfPosition;
        private static Vector3 _lastSelfPosition;

        /// <summary>The local hero's position is read each frame for the reach ring's highlight.</summary>
        public static void SetHeroPositionProvider(Func<Vector3> provider) => _heroPosition = provider;

        /// <summary>A player's cocoon at <paramref name="at"/>; <paramref name="passed"/> is the window already gone.</summary>
        public static void Show(ulong player, Vector3 at, float window, float passed = 0f, string? name = null)
        {
            try
            {
                Hide(player);
                if (player == SelfId) _lastSelfPosition = at;

                GameObject? cocoon = CopyCocoon();
                if (cocoon == null) cocoon = FallbackCocoon();
                if (cocoon == null) return;

                var look = new Look
                {
                    Cocoon = cocoon,
                    At = at,
                    Start = Time.unscaledTime - passed,
                    Window = window,
                    Z = cocoon.transform.position.z
                };

                if (player != SelfId)
                {
                    // Reach ring: a soft disc of RebindRule.Reach around a friend's cocoon,
                    // brighter while the local hero stands in it.
                    look.Reach = ReachGlow(cocoon);
                    if (_hintsShown < HintCount)
                    {
                        _hintsShown++;
                        HintFor(cocoon.transform, name);
                    }
                }

                Looks[player] = look;
                Place(look);
                // The cocoon's own sprite carries the reach ring: tint it in the ring's colour
                // (the generated sprite is white, so the material colour works for both copies).
                Tint(look, 1f);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] RebindLook.Show error: {ex.Message}");
            }
        }

        public static void Hide(ulong player)
        {
            if (!Looks.TryGetValue(player, out var look)) return;
            Looks.Remove(player);
            try
            {
                if (look.Cocoon) UnityEngine.Object.Destroy(look.Cocoon);
            }
            catch { /* ignore teardown errors */ }
        }

        /// <summary>True while this player's cocoon object is really in the loaded scene.</summary>
        public static bool IsShowing(ulong player) =>
            Looks.TryGetValue(player, out var look) && look.Cocoon != null;

        public static void Clear()
        {
            var keys = new List<ulong>(Looks.Keys);
            foreach (var player in keys) Hide(player);
            _hintsShown = 0;
            _heroPosition = null;
        }

        /// <summary>Once per frame: each cocoon at its player, its window's dimming and trembling.</summary>
        public static void Tick()
        {
            if (Looks.Count == 0) return;
            var keys = new List<ulong>(Looks.Keys);
            foreach (var player in keys)
            {
                if (!Looks.TryGetValue(player, out var look)) continue;
                if (!look.Cocoon || !look.Cocoon)
                {
                    Hide(player);
                    continue;
                }

                try
                {
                    Place(look);
                    float left = look.Window - (Time.unscaledTime - look.Start);
                    // 0 = no window: a down stays lit, it ends only by a rescue or a let go.
                    float k = Mathf.Lerp(DimTo, 1f, look.Window > 0f ? Mathf.Clamp01(left / look.Window) : 1f);
                    Tint(look, k);
                    if (look.Window > 0f && left < TrembleSeconds)
                        look.Cocoon.transform.position += (Vector3)(UnityEngine.Random.insideUnitCircle * Tremble);
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[Rebind] RebindLook.Tick error: {ex.Message}");
                }
            }
        }

        private static void Place(Look look)
        {
            look.Cocoon.transform.position = new Vector3(look.At.x, look.At.y, look.Z);
            if (look.Reach != null && look.Reach) look.Reach.color = ReachColorFor(look);
        }

        private static float ReachAlpha(Look look, float k)
        {
            var hero = _heroPosition?.Invoke();
            bool near = hero.HasValue && RebindRule.AtCocoon(hero.Value.x - look.At.x, hero.Value.y - look.At.y);
            float breath = 0.85f + 0.15f * Mathf.Sin(Time.unscaledTime * 3f);
            return (near ? ReachNear : ReachFar) * k * breath;
        }

        private static Color ReachColorFor(Look look)
        {
            float left = look.Window - (Time.unscaledTime - look.Start);
            float k = Mathf.Lerp(DimTo, 1f, look.Window > 0f ? Mathf.Clamp01(left / look.Window) : 1f);
            return new Color(ReachColor.r, ReachColor.g, ReachColor.b, ReachAlpha(look, k));
        }

        /// <summary>
        /// A look-only copy of the game's death cocoon: made under an inactive holder so none
        /// of its scripts wake, then stripped to its transforms, renderers, sprites and
        /// animators (no FSM, no hit box, no money, no sound).
        /// </summary>
        private static GameObject? CopyCocoon()
        {
            try
            {
                var gm = GameManager.SilentInstance;
                if (gm == null) return null;
                var sm = gm.GetSceneManagerComponent();
                var prefab = sm != null ? sm.heroCorpsePrefab : null;
                if (prefab == null) prefab = ResolveCorpsePrefab();
                // Never fall back to HeroController.heroDeathPrefab: that is the white/yellow
                // death-slash burst, not a cocoon. Without a corpse prefab the procedural
                // cocoon (FallbackCocoon) is drawn instead.
                if (prefab == null) return null;

                var holder = new GameObject("Rebind Holder");
                holder.SetActive(false);
                var cocoon = UnityEngine.Object.Instantiate(prefab, holder.transform);
                cocoon.name = "Rebind Cocoon";
                foreach (var component in cocoon.GetComponentsInChildren<Component>(true))
                {
                    if (component == null || Kept(component)) continue;
                    UnityEngine.Object.DestroyImmediate(component);
                }

                // Its FSM picks the look (Normal, Rosary, Cursed) and switches it on: the plain one here.
                var appearances = cocoon.transform.Find("Appearances");
                if (appearances != null)
                {
                    appearances.gameObject.SetActive(true);
                    foreach (Transform look in appearances) look.gameObject.SetActive(look.name == "Normal");
                }

                cocoon.transform.SetParent(null, worldPositionStays: false);
                UnityEngine.Object.Destroy(holder);
                cocoon.SetActive(true);
                return cocoon;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] CopyCocoon error: {ex.Message}");
                return null;
            }
        }

        private static bool Kept(Component c) =>
            c is Transform or MeshFilter or tk2dBaseSprite or tk2dSpriteAnimator or Animator ||
            (c is Renderer && c.GetType().Name != "ParticleSystemRenderer");

        /// <summary>
        /// The game's hero-corpse (cocoon) prefab from any loaded CustomSceneManager. The current
        /// scene's manager may not expose it yet right after a scene transition, and looking at
        /// every manager keeps the cocoon a cocoon instead of anything else.
        /// </summary>
        private static GameObject? ResolveCorpsePrefab()
        {
            try
            {
                var managers = UnityEngine.Object.FindObjectsByType<CustomSceneManager>(
                    FindObjectsInactive.Include, FindObjectsSortMode.None);
                for (int i = 0; i < managers.Length; i++)
                {
                    if (managers[i] != null && managers[i].heroCorpsePrefab != null)
                        return managers[i].heroCorpsePrefab;
                }
            }
            catch { }
            return null;
        }

        /// <summary>A procedural cocoon (pale violet disc with a dark rim) when no corpse prefab can be copied.</summary>
        private static GameObject? FallbackCocoon()
        {
            try
            {
                var go = new GameObject("Rebind Cocoon (fallback)");
                var renderer = go.AddComponent<SpriteRenderer>();
                _fallbackSprite ??= MakeDiscSprite(new Color32(190, 150, 230, 255), new Color32(70, 40, 90, 255), 0.9f);
                renderer.sprite = _fallbackSprite;
                renderer.sortingOrder = 100;
                return go;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] FallbackCocoon error: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// The Bind's reach around another player's cocoon: a soft silk-white disc of
        /// <see cref="RebindRule.Reach"/> with a brighter rim at its edge, drawn just behind
        /// the cocoon.
        /// </summary>
        private static SpriteRenderer? ReachGlow(GameObject cocoon)
        {
            try
            {
                var glow = new GameObject("Rebind Reach");
                glow.transform.SetParent(cocoon.transform, false);
                foreach (var col in cocoon.GetComponentsInChildren<Collider2D>(true)) col.enabled = false;

                var s = cocoon.transform.lossyScale;
                float sx = Math.Abs(s.x) > 0.0001f ? s.x : 1f;
                float sy = Math.Abs(s.y) > 0.0001f ? s.y : 1f;
                glow.transform.localScale = new Vector3(1f / sx, 1f / sy, 1f);
                glow.transform.localPosition = new Vector3(0f, 0f, 0.01f / (Math.Abs(s.z) > 0.0001f ? s.z : 1f));

                var renderer = glow.AddComponent<SpriteRenderer>();
                renderer.sprite = _reachSprite ??= MakeReachSprite();
                var front = cocoon.GetComponentInChildren<SpriteRenderer>();
                if (front != null)
                {
                    renderer.sortingLayerID = front.sortingLayerID;
                    renderer.sortingOrder = front.sortingOrder;
                }
                return renderer;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] ReachGlow error: {ex.Message}");
                return null;
            }
        }

        /// <summary>A disc 2 x RebindRule.Reach units wide: faint inside, a soft rim at the reach, nothing past it.</summary>
        private static Sprite MakeReachSprite()
        {
            const int size = 128;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float r = new Vector2(x + 0.5f - size / 2f, y + 0.5f - size / 2f).magnitude / (size / 2f);
                    float fill = 0.25f * (1f - r);
                    float rim = Mathf.Exp(-Mathf.Pow((r - 0.93f) / 0.05f, 2f));
                    float a = r > 1f ? 0f : Mathf.Clamp01(fill + rim);
                    pixels[y * size + x] = new Color32(255, 255, 255, (byte)(a * 255));
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), size / (2f * RebindRule.Reach));
        }

        /// <summary>A filled disc (fallback cocoon): body colour inside, rim colour at the edge.</summary>
        private static Sprite MakeDiscSprite(Color32 body, Color32 rimColor, float radius)
        {
            const int size = 64;
            var tex = new Texture2D(size, size, TextureFormat.RGBA32, false) { wrapMode = TextureWrapMode.Clamp };
            var pixels = new Color32[size * size];
            for (int y = 0; y < size; y++)
            {
                for (int x = 0; x < size; x++)
                {
                    float r = new Vector2(x + 0.5f - size / 2f, y + 0.5f - size / 2f).magnitude / (size / 2f);
                    if (r > 1f)
                    {
                        pixels[y * size + x] = new Color32(0, 0, 0, 0);
                        continue;
                    }
                    float rim = Mathf.Clamp01((r - 0.78f) / 0.12f);
                    byte rr = (byte)Mathf.Lerp(body.r, rimColor.r, rim);
                    byte gg = (byte)Mathf.Lerp(body.g, rimColor.g, rim);
                    byte bb = (byte)Mathf.Lerp(body.b, rimColor.b, rim);
                    byte aa = (byte)(Mathf.Clamp01((1f - r) / 0.08f) * 255f);
                    pixels[y * size + x] = new Color32(rr, gg, bb, aa);
                }
            }

            tex.SetPixels32(pixels);
            tex.Apply();
            return Sprite.Create(tex, new Rect(0, 0, size, size), new Vector2(0.5f, 0.5f), size / (2f * radius));
        }

        /// <summary>The cocoon's sprites at this brightness, fully opaque; not its reach glow.</summary>
        private static void Tint(Look look, float k)
        {
            var c = new Color(k, k, k, 1f);
            foreach (var sprite in look.Cocoon.GetComponentsInChildren<tk2dBaseSprite>()) sprite.color = c;
            foreach (var sprite in look.Cocoon.GetComponentsInChildren<SpriteRenderer>())
            {
                if (look.Reach != null && ReferenceEquals(sprite, look.Reach)) continue;
                if (sprite.sprite == _reachSprite) continue;
                sprite.color = c;
            }
        }

        /// <summary>"Bind to free (name)" over the cocoon, using the game's own font.</summary>
        private static void HintFor(Transform cocoon, string? name)
        {
            try
            {
                var hint = new GameObject("Rebind Hint");
                hint.transform.SetParent(cocoon, false);
                hint.transform.localPosition = Vector3.up * 2.6f;
                hint.transform.localScale = new Vector3(0.25f, 0.25f, 1f);
                var text = hint.AddComponent<TextMesh>();
                text.text = string.IsNullOrEmpty(name) ? "Bind to free" : $"Bind to free {name}";
                text.alignment = TextAlignment.Center;
                text.anchor = TextAnchor.MiddleCenter;
                text.fontSize = 24;
                text.characterSize = 0.5f;
                text.color = Color.white;
                text.GetComponent<MeshRenderer>().sortingOrder = 1000;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] HintFor error: {ex.Message}");
            }
        }
    }
}
