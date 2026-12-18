using System;
using SilksongCoop.Core.Protocol.Packets;
using UnityEngine;

namespace SilksongCoop.Mod.Visuals
{
    /// <summary>
    /// One-shot, visual-only replay of the hero's nail slash arc on a remote clone.
    /// The game keeps its slash arcs as separate NailSlash objects wired to the local
    /// HeroController (damage, recoil, audio, quickening), so they cannot be reused for a
    /// clone. This spawns a plain tk2d sprite with the same collection, animation library
    /// and clip name, placed like the template relative to the hero root and parented to
    /// the clone so it follows its facing flip.
    /// </summary>
    public sealed class AttackSlashVisual : MonoBehaviour
    {
        private const float DefaultDuration = 0.5f;

        private float _expireAt;

        /// <summary>
        /// Replays the nail slash arc for the given slash action.
        /// </summary>
        /// <param name="action">The slash action that triggered the visual.</param>
        /// <param name="clone">The remote clone root (carries the facing flip).</param>
        /// <param name="facingRight">The remote player's facing direction.</param>
        public static void Spawn(ActionType action, Transform clone, bool facingRight)
        {
            try
            {
                var hero = HeroController.instance;
                if (hero == null || clone == null) return;

                var group = hero.CurrentConfigGroup;
                if (group == null) return;
                NailSlash? slash = action switch
                {
                    ActionType.SlashUp => group.UpSlash,
                    ActionType.SlashDown => group.DownSlash,
                    _ => group.NormalSlash
                };
                if (slash != null)
                {
                    SpawnFromSlash(slash, hero, clone);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[AttackSlashVisual] Failed to spawn slash effect: {ex.Message}");
            }
        }

        private static void SpawnFromSlash(NailSlash slash, HeroController hero, Transform clone)
        {
            GameObject template = slash.gameObject;

            var sourceAnimator = slash.GetComponent<tk2dSpriteAnimator>();
            var sourceSprite = slash.GetComponent<tk2dSprite>();
            if (sourceAnimator == null || sourceSprite == null) return;
            var library = sourceAnimator.Library;
            var collection = sourceSprite.Collection;
            if (library == null || collection == null) return;

            string clipName = slash.animName;
            var clip = !string.IsNullOrEmpty(clipName)
                ? library.GetClipByName(clipName)
                : sourceAnimator.CurrentClip;
            if (clip == null) return;

            var go = new GameObject("CoopSlashFx");
            go.transform.SetParent(clone, false);

            // Same placement relative to the hero root as the game's own slash object;
            // the clone root carries the facing flip, so the arc mirrors like the hero's.
            go.transform.localPosition = hero.transform.InverseTransformPoint(template.transform.position);
            go.transform.localRotation = template.transform.localRotation;
            go.transform.localScale = template.transform.localScale;

            var sprite = tk2dSprite.AddComponent(go, collection, sourceSprite.spriteId);
            var animator = go.AddComponent<tk2dSpriteAnimator>();
            animator.Library = library;
            animator.Play(clip);

            var sourceRenderer = template.GetComponent<Renderer>();
            var spriteRenderer = sprite.GetComponent<Renderer>();
            if (sourceRenderer != null && spriteRenderer != null)
            {
                spriteRenderer.sortingLayerID = sourceRenderer.sortingLayerID;
                spriteRenderer.sortingLayerName = sourceRenderer.sortingLayerName;
                spriteRenderer.sortingOrder = sourceRenderer.sortingOrder;
            }

            var visual = go.AddComponent<AttackSlashVisual>();
            visual._expireAt = Time.time + GetClipDuration(clip) + 0.15f;
        }

        private static float GetClipDuration(tk2dSpriteAnimationClip clip)
        {
            float duration = (clip.frames != null && clip.frames.Length > 0 && clip.fps > 0f)
                ? clip.frames.Length / clip.fps
                : DefaultDuration;
            return Math.Max(0.05f, duration);
        }

        private void Update()
        {
            if (Time.time < _expireAt) return;
            Destroy(gameObject);
        }
    }
}
