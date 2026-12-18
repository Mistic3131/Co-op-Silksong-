using System;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Core.Coop;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Answers "is the local hero inside this fight's arena?" for the wait-for-all rule. Room-type arenas
    /// count the whole scene; trigger-type arenas test the hero's position against the trigger object's
    /// collider bounds; near-boss arenas test the distance to the active boss object(s). Both anchored
    /// kinds fall back to "in the room" when their scene object cannot be resolved, so a renamed or
    /// hidden scene object can never block a fight forever.
    /// </summary>
    internal static class ArenaPresenceProbe
    {
        private const float TriggerPadding = 0.6f;

        private static FieldInfo? _completedField;
        private static FieldInfo? _startedField;
        private static bool _fieldsResolved;

        private static void EnsureFields()
        {
            if (_fieldsResolved) return;
            _fieldsResolved = true;
            try
            {
                _completedField = AccessTools.Field(typeof(BattleScene), "completed");
                _startedField = AccessTools.Field(typeof(BattleScene), "started");
            }
            catch
            {
                _completedField = null;
                _startedField = null;
            }
        }

        /// <summary>True when the local hero is inside <paramref name="entry"/>'s arena in the active scene.</summary>
        internal static bool IsHeroInArena(BossEntry? entry, string? activeScene)
        {
            if (entry == null || string.IsNullOrEmpty(activeScene)) return false;
            if (!entry.MatchesScene(activeScene)) return false;
            if (entry.Area.Kind == BossAreaKind.Room) return true;
            if (entry.Area.Kind == BossAreaKind.NearBoss)
            {
                bool near = HeroNearBossObject(entry, out bool bossResolved);
                return BossAreaRule.IsInside(entry.Area, bossResolved, near);
            }
            bool overlaps = HeroOverlapsAreaObject(entry, out bool resolved);
            return BossAreaRule.IsInside(entry.Area, resolved, overlaps);
        }

        /// <summary>
        /// True when the hero is inside one of the entry's trigger objects / near its boss object (or the
        /// area is the whole room). Does not apply the "unresolved anchor counts as inside" fallback.
        /// </summary>
        internal static bool HeroOverlapsArenaTrigger(BossEntry? entry)
        {
            if (entry == null) return false;
            if (entry.Area.Kind == BossAreaKind.Room) return true;
            if (entry.Area.Kind == BossAreaKind.NearBoss) return HeroNearBossObject(entry, out _);
            return HeroOverlapsAreaObject(entry, out _);
        }

        private static bool HeroOverlapsAreaObject(BossEntry entry, out bool resolved)
        {
            resolved = false;
            var hero = HeroController.SilentInstance;
            if (hero == null) return false;
            Vector3 pos = hero.transform.position;
            string[] objects = entry.Area.Objects;
            for (int i = 0; i < objects.Length; i++)
            {
                GameObject? go = null;
                try { go = GameObject.Find(objects[i]); }
                catch { go = null; }
                if (go == null) continue;

                resolved = true;
                var colliders = go.GetComponentsInChildren<Collider2D>(true);
                if (colliders == null || colliders.Length == 0) continue;
                for (int c = 0; c < colliders.Length; c++)
                {
                    var collider = colliders[c];
                    if (collider == null || !collider.enabled) continue;
                    Bounds b = collider.bounds;
                    if (pos.x >= b.min.x - TriggerPadding && pos.x <= b.max.x + TriggerPadding &&
                        pos.y >= b.min.y - TriggerPadding && pos.y <= b.max.y + TriggerPadding)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Tests the hero's position against the active boss object(s) named in <see cref="BossEntry.BossObjects"/>.
        /// <paramref name="resolved"/> stays false when no active boss object was found, which makes
        /// <see cref="BossAreaRule.IsInside"/> fall back to the whole room.
        /// </summary>
        private static bool HeroNearBossObject(BossEntry entry, out bool resolved)
        {
            resolved = false;
            var hero = HeroController.SilentInstance;
            if (hero == null) return false;
            Vector3 pos = hero.transform.position;
            float radius = entry.Area.Radius;
            string[] names = entry.BossObjects;
            bool foundAny = false;
            for (int i = 0; i < names.Length; i++)
            {
                GameObject? go = FindActiveBossObject(names[i]);
                if (go == null) continue;
                foundAny = true;
                Vector3 anchor = go.transform.position;
                if (BossAreaRule.IsWithinProximity(pos.x - anchor.x, pos.y - anchor.y, radius))
                {
                    resolved = true;
                    return true;
                }
            }
            resolved = foundAny;
            return false;
        }

        private static GameObject? FindActiveBossObject(string name)
        {
            if (string.IsNullOrEmpty(name)) return null;
            try
            {
                var go = GameObject.Find(name);
                if (go != null && go.activeInHierarchy) return go;
                go = GameObject.Find(name + " (Clone)");
                if (go != null && go.activeInHierarchy) return go;
            }
            catch
            {
            }
            return null;
        }

        /// <summary>
        /// True when the hero overlaps the trigger collider of any active, not-completed BattleScene in the
        /// current room (used for wave arenas that are not in the boss catalog).
        /// </summary>
        internal static bool IsHeroInAnyBattleSceneTrigger()
        {
            var hero = HeroController.SilentInstance;
            if (hero == null) return false;
            Vector3 pos = hero.transform.position;
            EnsureFields();

            BattleScene[]? scenes = null;
            try { scenes = UnityEngine.Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None); }
            catch { scenes = null; }
            if (scenes == null) return false;

            for (int i = 0; i < scenes.Length; i++)
            {
                var battle = scenes[i];
                if (battle == null || !battle.isActiveAndEnabled) continue;
                if (ReadBool(battle, _completedField)) continue;

                var box = battle.GetComponent<BoxCollider2D>();
                var poly = battle.GetComponent<PolygonCollider2D>();
                bool hasBox = box != null && box.enabled && box.isTrigger;
                bool hasPoly = poly != null && poly.enabled && poly.isTrigger;
                if (!hasBox && !hasPoly)
                {
                    // Scripted arena without a trigger collider: the whole room counts.
                    return true;
                }
                if (box != null && box.enabled && box.isTrigger)
                {
                    Bounds b = box.bounds;
                    if (pos.x >= b.min.x - TriggerPadding && pos.x <= b.max.x + TriggerPadding &&
                        pos.y >= b.min.y - TriggerPadding && pos.y <= b.max.y + TriggerPadding)
                        return true;
                }
                if (poly != null && poly.enabled && poly.isTrigger)
                {
                    Bounds b = poly.bounds;
                    if (pos.x >= b.min.x - TriggerPadding && pos.x <= b.max.x + TriggerPadding &&
                        pos.y >= b.min.y - TriggerPadding && pos.y <= b.max.y + TriggerPadding)
                        return true;
                }
            }
            return false;
        }

        /// <summary>
        /// True when a expected raid party (2+ players) is connected, and any connected peer reports being in
        /// <paramref name="scene"/> but not yet inside an arena. Used to decide the 5-second wave hold.
        /// </summary>
        internal static bool ReadBool(BattleScene? scene, FieldInfo? field)
        {
            if (scene == null || field == null) return false;
            try { return field.GetValue(scene) is bool value && value; }
            catch { return false; }
        }
    }
}
