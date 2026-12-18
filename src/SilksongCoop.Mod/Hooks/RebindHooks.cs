using System;
using System.Collections;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Mod.Coordinators;
using UnityEngine;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Harmony hooks for the Rebind rescue and the boss-fight watch (self-contained feature
    /// hooks: installed through a dedicated Harmony instance, independent of the game binding
    /// contract, so a change in one target cannot block the rest of the mod):
    /// <list type="bullet">
    /// <item>HeroController.Die prefix: a lethal death with a friend up becomes a Rebind cocoon
    /// down or a boss-fight watch instead of the game's death (rosaries are never emptied).</item>
    /// <item>HeroController.TakeDamage prefix: remembers whether the last hit was a hazard hit
    /// (a hazard down sits on the hazard's safe ground, as the game's hazard respawn finds it).</item>
    /// <item>HeroController.AddHealth prefix: while binding at a friend's cocoon the Bind's heal
    /// is the downed friend's, not the rescuer's.</item>
    /// <item>HeroController.BindCompleted postfix: the Bind went through (even if it healed 0).</item>
    /// <item>GameManager.ReturnToMainMenu prefix: a disconnect after this is a quit to menu, not
    /// a lost connection (a downed player is restored without dying on the way out).</item>
    /// </list>
    /// </summary>
    [HarmonyPatch]
    public static class RebindHooks
    {
        private static Harmony? _harmony;
        private static bool _installed;
        private static bool _installAttempted;
        private static MethodInfo? _dieMethod;
        private static bool _dieMissingLogged;

        /// <summary>Installs the Rebind hooks once. Safe to call repeatedly.</summary>
        public static void Install()
        {
            if (_installed || _installAttempted) return;
            _installAttempted = true;
            try
            {
                _harmony = new Harmony("silksongcoop.rebind");
                PatchDie(_harmony);
                PatchTakeDamage(_harmony);
                PatchAddHealth(_harmony);
                PatchBindCompleted(_harmony);
                PatchReturnToMainMenu(_harmony);
                _installed = true;
                SilksongCoopPlugin.LogInfo("[Rebind] hooks installed");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] hooks install failed: {ex.Message}");
            }
        }

        /// <summary>Removes every Rebind hook on plugin unload.</summary>
        internal static void Uninstall()
        {
            try { _harmony?.UnpatchSelf(); }
            catch { /* ignore teardown errors */ }
            _harmony = null;
            _installed = false;
            _installAttempted = false;
            _dieMethod = null;
            _dieMissingLogged = false;
            RebindCoordinator.ResetHooksStatics();
        }

        private static void PatchDie(Harmony harmony)
        {
            try
            {
                var deathTypes = typeof(HeroController).GetNestedType("DeathTypes", BindingFlags.NonPublic | BindingFlags.Public);
                _dieMethod = deathTypes != null
                    ? AccessTools.Method(typeof(HeroController), "Die", new[] { typeof(bool), deathTypes })
                    : null;
                if (_dieMethod == null) _dieMethod = AccessTools.Method(typeof(HeroController), "Die");
                if (_dieMethod == null)
                {
                    SilksongCoopPlugin.LogWarn("[Rebind] HeroController.Die not found; Rebind and fight watch are disabled");
                    return;
                }
                var prefix = typeof(RebindHooks).GetMethod(nameof(PrefixDie), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (prefix != null) harmony.Patch(_dieMethod, prefix: new HarmonyMethod(prefix));
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] Die hook install failed: {ex.Message}");
            }
        }

        private static void PatchTakeDamage(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(HeroController), nameof(HeroController.TakeDamage), new[]
                {
                    typeof(GameObject), typeof(GlobalEnums.CollisionSide), typeof(int),
                    typeof(GlobalEnums.HazardType), typeof(GlobalEnums.DamagePropertyFlags), typeof(bool)
                });
                if (target == null) target = AccessTools.Method(typeof(HeroController), nameof(HeroController.TakeDamage));
                var prefix = typeof(RebindHooks).GetMethod(nameof(PrefixTakeDamage), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (target != null && prefix != null) harmony.Patch(target, prefix: new HarmonyMethod(prefix));
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] TakeDamage hook install failed: {ex.Message}");
            }
        }

        private static void PatchAddHealth(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(HeroController), nameof(HeroController.AddHealth), new[] { typeof(int) });
                var prefix = typeof(RebindHooks).GetMethod(nameof(PrefixAddHealth), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (target != null && prefix != null) harmony.Patch(target, prefix: new HarmonyMethod(prefix));
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] AddHealth hook install failed: {ex.Message}");
            }
        }

        private static void PatchBindCompleted(Harmony harmony)
        {
            try
            {
                var target = AccessTools.Method(typeof(HeroController), nameof(HeroController.BindCompleted));
                var postfix = typeof(RebindHooks).GetMethod(nameof(PostfixBindCompleted), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (target != null && postfix != null) harmony.Patch(target, postfix: new HarmonyMethod(postfix));
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] BindCompleted hook install failed: {ex.Message}");
            }
        }

        private static void PatchReturnToMainMenu(Harmony harmony)
        {
            try
            {
                MethodInfo? target = AccessTools.Method(typeof(GameManager), "ReturnToMainMenu",
                    new[] { typeof(bool), typeof(Action<bool>), typeof(bool), typeof(bool) });
                if (target == null)
                {
                    foreach (var method in typeof(GameManager).GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (method.Name == "ReturnToMainMenu") { target = method; break; }
                    }
                }
                var prefix = typeof(RebindHooks).GetMethod(nameof(PrefixReturnToMainMenu), BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (target != null && prefix != null) harmony.Patch(target, prefix: new HarmonyMethod(prefix));
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] ReturnToMainMenu hook install failed: {ex.Message}");
            }
        }

        /// <summary>Prefix on HeroController.Die: a down or a fight watch swallows the game's death.</summary>
        private static bool PrefixDie(bool nonLethal, ref IEnumerator __result)
        {
            try
            {
                var rebind = RebindCoordinator.Instance;
                if (rebind != null && rebind.TakesDeath(nonLethal))
                {
                    __result = EmptyRoutine();
                    return false;
                }
            }
            catch (Exception ex)
            {
                if (!_dieMissingLogged)
                {
                    _dieMissingLogged = true;
                    SilksongCoopPlugin.LogWarn($"[Rebind] PrefixDie error: {ex.Message}");
                }
            }
            return true;
        }

        private static IEnumerator EmptyRoutine()
        {
            yield break;
        }

        /// <summary>Prefix on HeroController.TakeDamage: records the kind of the last hit.</summary>
        private static void PrefixTakeDamage(GlobalEnums.HazardType hazardType)
        {
            try
            {
                bool isHazard = hazardType != GlobalEnums.HazardType.ENEMY &&
                                hazardType != GlobalEnums.HazardType.NON_HAZARD &&
                                hazardType != GlobalEnums.HazardType.EXPLOSION;
                RebindCoordinator.NoteDamage(isHazard);
            }
            catch
            {
                // never let a memory read break damage handling
            }
        }

        /// <summary>Prefix on HeroController.AddHealth: at a friend's cocoon the heal is theirs.</summary>
        private static bool PrefixAddHealth(int amount)
        {
            try
            {
                var rebind = RebindCoordinator.Instance;
                if (rebind != null && !rebind.AddHealthPrefix(amount)) return false;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] PrefixAddHealth error: {ex.Message}");
            }
            return true;
        }

        /// <summary>Postfix on HeroController.BindCompleted: a rescue Bind's heal is complete.</summary>
        private static void PostfixBindCompleted()
        {
            try
            {
                RebindCoordinator.Instance?.BindCompletedPostfix();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Rebind] PostfixBindCompleted error: {ex.Message}");
            }
        }

        /// <summary>Prefix on GameManager.ReturnToMainMenu: the next disconnect is a quit, not a loss.</summary>
        private static void PrefixReturnToMainMenu()
        {
            try
            {
                RebindCoordinator.NoteLeavingToMenu();
            }
            catch
            {
                // ignore
            }
        }
    }
}
