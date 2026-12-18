using System;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Mod.State;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Harmony hook on <c>HealthManager.OnAwake</c> that lets <see cref="BossCoopService"/> scale catalogued
    /// Act 1 boss health when the boss body loads in a co-op session. Every peer applies the host's agreed
    /// percent, so all screens face the same boss health.
    /// </summary>
    internal static class BossScalingHooks
    {
        private static bool _installed;
        private static Harmony? _harmony;

        internal static void Install()
        {
            if (_installed) return;
            _installed = true;
            try
            {
                _harmony = new Harmony("silksongcoop.bossscaling");
                var target = AccessTools.Method(typeof(HealthManager), "OnAwake");
                var postfixMethod = typeof(BossScalingHooks).GetMethod(nameof(PostfixOnAwake),
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (target == null || postfixMethod == null)
                {
                    SilksongCoopPlugin.LogWarn("[BossCoop] HealthManager.OnAwake target not found; boss scaling hook disabled");
                    return;
                }
                _harmony.Patch(target, postfix: new HarmonyMethod(postfixMethod));
                SilksongCoopPlugin.LogInfo("[BossCoop] boss health scaling hook installed");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BossCoop] boss health scaling hook failed to install: {ex.Message}");
            }
        }

        internal static void Uninstall()
        {
            try { _harmony?.UnpatchSelf(); }
            catch { }
            _harmony = null;
            _installed = false;
        }

        /// <summary>Postfix: the boss body just initialized its hp; apply the agreed scaling if catalogued.</summary>
        public static void PostfixOnAwake(HealthManager __instance)
        {
            try
            {
                BossCoopService.OnHealthManagerAwake(__instance);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BossCoop] scaling postfix failed: {ex.Message}");
            }
        }
    }
}
