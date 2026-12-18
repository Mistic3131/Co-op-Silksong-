using System;
using UnityEngine;

namespace SilksongCoop.Mod.Visuals
{
    /// <summary>
    /// Visual-only replay of abilities on a remote clone: thrown tools, thread bind and silk skills.
    /// Tool prefabs are shared game assets (<see cref="ToolItem.Usage"/>.ThrowPrefab), so the clone
    /// resolves the tool by its id from <see cref="ToolItemManager.GetAllTools"/> — the same list
    /// and ordering the sender used — and spawns a stripped copy that cannot deal damage or run
    /// game logic. Binds use a short colour pulse on the clone's own sprite (no game prefab is
    /// exposed for the heal itself), skills a needle made from the hero's own animation library.
    /// </summary>
    public sealed class AbilityVisuals : MonoBehaviour
    {
        private const float DefaultLifetime = 2f;
        private const float MaxLifetime = 2.5f;
        private const float FadeDuration = 0.25f;
        private const float BindPulseHold = 1.6f;

        private float _expireAt;
        private Vector2 _velocity;

        // Bind pulse state (only used by the AbilityVisuals attached to the clone root).
        private tk2dSprite? _sprite;
        private Color _baseColor;
        private Color _tint;
        private float _fadeStart;
        private bool _hasEnded;

        /// <summary>
        /// Spawns a stripped, visual-only copy of the tool's throw prefab near the clone.
        /// </summary>
        /// <param name="parameter">Tool id: index in <see cref="ToolItemManager.GetAllTools"/> + 1 (0 = unresolved).</param>
        /// <param name="clone">The remote clone root (carries the facing flip).</param>
        /// <param name="facingRight">The remote player's facing direction.</param>
        public static void SpawnToolDeploy(byte parameter, Transform clone, bool facingRight)
        {
            if (parameter == 0 || clone == null) return;
            try
            {
                ToolItem? tool = ResolveTool(parameter - 1);
                if (tool == null) return;

                ToolItem.UsageOptions usage = tool.Usage;
                GameObject? prefab = usage.ThrowPrefab;
                if (prefab == null) return;

                float z = clone.position.z;
                var go = Instantiate(prefab, new Vector3(clone.position.x, clone.position.y, z), Quaternion.identity);
                go.name = $"CoopToolFx_{tool.name}";

                // Placement: the hero's prefab origin sits near the body; use the clone's
                // facing flip so the launch offset and scale mirror the sender.
                Vector3 localScale = prefab.transform.localScale;
                if (usage.ScaleToHero)
                {
                    float s = prefab.transform.localScale.x;
                    localScale.x = (facingRight ? -s : s);
                    if (usage.FlipScale) localScale.x = -localScale.x;
                }
                go.transform.localScale = localScale;

                // Strip gameplay: no collisions, no damage, no audio, no hover/trigger logic,
                // no child behaviour scripts. Renderers and tk2d components stay active.
                StripGameplay(go);

                // Launch velocity from the tool definition, mirrored by facing. The
                // Rigidbody2D is disabled, so the copy is moved manually each frame.
                Vector2 velocity = usage.ThrowVelocity;
                // HeroController.ThrowTool keeps +x when facing right and negates x only when
                // facing left, so mirror the same convention here.
                velocity.x *= facingRight ? 1f : -1f;
                float life = Math.Max(0.3f, Math.Min(MaxLifetime, usage.ThrowCooldown > 0f ? usage.ThrowCooldown : DefaultLifetime));
                life = Math.Min(life, MaxLifetime);

                var visual = go.AddComponent<AbilityVisuals>();
                visual._expireAt = Time.time + life;
                visual._velocity = velocity;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[AbilityVisuals] Failed to spawn tool deploy visual: {ex.Message}");
            }
        }

        /// <summary>
        /// Shows the partner channeling a thread bind: a soft silk-white tint on the clone's own
        /// sprite that stays for the bind duration and fades out shortly after the last refresh.
        /// </summary>
        /// <param name="clone">The remote clone root.</param>
        public static void SpawnBindPulse(Transform clone)
        {
            if (clone == null) return;
            try
            {
                var visual = clone.GetComponent<AbilityVisuals>();
                if (visual == null)
                {
                    var sprite = clone.GetComponent<tk2dSprite>();
                    if (sprite == null) return;
                    visual = clone.gameObject.AddComponent<AbilityVisuals>();
                    visual._sprite = sprite;
                    visual._baseColor = sprite.color;
                    visual._tint = Color.Lerp(visual._baseColor, new Color(1f, 0.95f, 1f, visual._baseColor.a), 0.6f);
                }
                if (visual._sprite == null) return;

                visual._hasEnded = false;
                visual._expireAt = Time.time + BindPulseHold;
                visual._fadeStart = visual._expireAt - FadeDuration;
                visual.ApplyTint(visual._tint);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[AbilityVisuals] Failed to spawn bind pulse: {ex.Message}");
            }
        }

        /// <summary>
        /// Ends the bind pulse and fades it out quickly. Safe to call when no pulse is active.
        /// </summary>
        /// <param name="clone">The remote clone root.</param>
        public static void EndBindPulse(Transform clone)
        {
            if (clone == null) return;
            try
            {
                var visual = clone.GetComponent<AbilityVisuals>();
                if (visual == null || visual._sprite == null || visual._hasEnded) return;

                // Fade from the current tint back to the base colour starting now.
                visual._hasEnded = true;
                visual._expireAt = Time.time + FadeDuration;
                visual._fadeStart = Time.time;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[AbilityVisuals] Failed to end bind pulse: {ex.Message}");
            }
        }

        /// <summary>
        /// Replays a silk skill (needle throw): a short streak made from the first frame of a clip
        /// in the hero's own animation library whose name mentions the needle. The skill FSM is the
        /// only owner of the real projectile prefab, so this is a best-effort visual only.
        /// </summary>
        /// <param name="clone">The remote clone root (carries the facing flip).</param>
        /// <param name="facingRight">The remote player's facing direction.</param>
        public static void SpawnNeedleThrow(Transform clone, bool facingRight)
        {
            if (clone == null) return;
            try
            {
                var sourceAnimator = HeroController.instance?.AnimCtrl?.animator;
                var library = sourceAnimator?.Library;
                if (library?.clips == null) return;

                tk2dSpriteAnimationClip? clip = FindNeedleClip(library);
                if (clip?.frames == null || clip.frames.Length == 0) return;
                var frame = clip.frames[0];
                if (frame == null) return;
                var collection = frame.spriteCollection;
                if (collection == null) return;

                float z = clone.position.z;
                var go = new GameObject("CoopNeedleFx");
                var sprite = tk2dSprite.AddComponent(go, collection, frame.spriteId);
                sprite.color = Color.white;
                go.transform.position = new Vector3(clone.position.x, clone.position.y, z);

                Vector3 localScale = go.transform.localScale;
                localScale.x = Math.Abs(localScale.x) * (facingRight ? -1f : 1f);
                go.transform.localScale = localScale;

                var visual = go.AddComponent<AbilityVisuals>();
                visual._expireAt = Time.time + 0.35f;
                visual._velocity = new Vector2((facingRight ? 1f : -1f) * 12f, 0f);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[AbilityVisuals] Failed to spawn needle throw visual: {ex.Message}");
            }
        }

        private static tk2dSpriteAnimationClip? FindNeedleClip(tk2dSpriteAnimation? library)
        {
            if (library?.clips == null) return null;
            // Prefer the throw projectile's own clip; fall back to any needle skill clip.
            string[] preferred = { "needle_throw_new_object", "needle_throw_object", "attack_needle_throw_new" };
            for (int p = 0; p < preferred.Length; p++)
            {
                var exact = library.GetClipByName(preferred[p]);
                if (exact != null) return exact;
            }
            for (int i = 0; i < library.clips.Length; i++)
            {
                var clip = library.clips[i];
                if (clip == null || string.IsNullOrEmpty(clip.name)) continue;
                if (clip.name.IndexOf("needle", StringComparison.OrdinalIgnoreCase) < 0) continue;
                if (clip.frames == null || clip.frames.Length == 0 || clip.frames[0]?.spriteCollection == null) continue;
                return clip;
            }
            return null;
        }

        private static ToolItem? ResolveTool(int index)
        {
            if (index < 0) return null;
            try
            {
                int i = 0;
                foreach (var tool in ToolItemManager.GetAllTools())
                {
                    if (i == index) return tool;
                    i++;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[AbilityVisuals] Tool lookup failed: {ex.Message}");
            }
            return null;
        }

        private static void StripGameplay(GameObject root)
        {
            // Disable every MonoBehaviour first (damage, AI, audio, pooling, FSM triggers),
            // then re-enable the purely visual tk2d animation components.
            foreach (var mb in root.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                if (mb is tk2dSpriteAnimator || mb is tk2dSprite)
                {
                    mb.enabled = true;
                    continue;
                }
                mb.enabled = false;
            }

            foreach (var rb in root.GetComponentsInChildren<Rigidbody2D>(true))
            {
                if (rb != null) rb.simulated = false;
            }
            foreach (var col in root.GetComponentsInChildren<Collider2D>(true))
            {
                if (col != null) col.enabled = false;
            }

            root.layer = 0;
        }

        private void ApplyTint(Color color)
        {
            if (_sprite != null) _sprite.color = color;
        }

        private void Update()
        {
            if (_sprite != null)
            {
                // Bind tint: hold until the fade window, then ease back to the base colour.
                // Re-applied every frame because PaletteSwapController periodically re-asserts
                // the clone's base colour for player-2 clones.
                if (Time.time >= _fadeStart)
                {
                    float t = Mathf.Clamp01((_expireAt - Time.time) / FadeDuration);
                    ApplyTint(Color.Lerp(_baseColor, _tint, t));
                }
                else
                {
                    ApplyTint(_tint);
                }
            }

            if (Time.time >= _expireAt)
            {
                if (_sprite != null)
                {
                    try
                    {
                        _sprite.color = _baseColor;
                    }
                    catch (Exception ex)
                    {
                        SilksongCoopPlugin.LogWarn($"[AbilityVisuals] Failed to restore sprite tint: {ex.Message}");
                    }
                    _sprite = null;
                    Destroy(this);
                    return;
                }
                Destroy(gameObject);
                return;
            }
            if (_velocity != Vector2.zero)
            {
                transform.position += new Vector3(_velocity.x, _velocity.y, 0f) * Time.deltaTime;
            }
        }
    }
}
