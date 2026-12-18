using System;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Mod.State;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Host-side boss PlayMaker FSM event relay. Postfixes <c>Fsm.ProcessEvent</c> (the single
    /// funnel for every FSM event, including in-FSM action sends and FSMUtility broadcasts) and
    /// forwards non-system, non-damage events delivered to a boss-sync-target to
    /// <see cref="EnemySyncController.OnLocalBossFsmEvent"/>, which only broadcasts on the host.
    /// </summary>
    [HarmonyPatch]
    public static class BossFsmHooks
    {
        private static readonly string[] SkippedEventTokens =
        {
            "TOOK DAMAGE", "DAMAGE", "HIT", "FATAL", "STUN", "ZERO HP",
            // Camera-only feedback must not be replayed on guests: replaying it on every
            // boss reliving the sequence locally produced a stuck screen shake after a boss kill.
            "SHAKE", "RUMBLE"
        };

        private static bool _failureLogged;
        private static bool _installed;
        private static Harmony? _harmony;

        /// <summary>
        /// Installs the ProcessEvent postfix through a dedicated Harmony instance. PlayMaker's
        /// Fsm lives in PlayMaker.dll, so this target cannot go through the game-assembly
        /// binding contract. Safe to call repeatedly.
        /// </summary>
        internal static void Install()
        {
            if (_installed) return;
            _installed = true;
            try { BossDoorHooks.Install(); }
            catch { }
            try { BossScalingHooks.Install(); }
            catch { }
            try { BossCoopService.Install(); }
            catch { }
            try
            {
                _harmony = new Harmony("silksongcoop.bossfsm");
                var target = AccessTools.Method(typeof(Fsm), nameof(Fsm.ProcessEvent),
                    new[] { typeof(FsmEvent), typeof(FsmEventData) });
                var prefixMethod = typeof(BossFsmHooks).GetMethod(nameof(PrefixProcessEvent),
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                var postfixMethod = typeof(BossFsmHooks).GetMethod(nameof(PostfixProcessEvent),
                    BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
                if (target == null || prefixMethod == null || postfixMethod == null)
                {
                    SilksongCoopPlugin.LogWarn("[EnemySync] Boss FSM hook target not found; boss event relay disabled");
                    return;
                }
                _harmony.Patch(target,
                    prefix: new HarmonyMethod(prefixMethod),
                    postfix: new HarmonyMethod(postfixMethod));
                SilksongCoopPlugin.LogInfo("[EnemySync] Boss FSM event hook installed");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[EnemySync] Boss FSM hook install failed: {ex.Message}");
            }
        }

        /// <summary>Removes the ProcessEvent postfix on plugin unload.</summary>
        internal static void Uninstall()
        {
            try
            {
                _harmony?.UnpatchSelf();
            }
            catch
            {
                // ignore teardown errors
            }
            try { BossDoorHooks.Uninstall(); }
            catch { }
            try { BossScalingHooks.Uninstall(); }
            catch { }
            try { BossCoopService.Uninstall(); }
            catch { }
            _harmony = null;
            _installed = false;
            _failureLogged = false;
        }

        /// <summary>
        /// Prefix that lets <see cref="BossCoopService"/> hold a catalogued boss's start event until every
        /// connected player is inside the arena (the event is replayed on the host's synchronized Go or on
        /// timeout). Returns false to skip the original <c>Fsm.ProcessEvent</c> for this event only.
        /// </summary>
        [HarmonyPrefix]
        public static bool PrefixProcessEvent(Fsm __instance, FsmEvent fsmEvent)
        {
            try
            {
                return !BossCoopService.ShouldHoldFsmEvent(__instance, fsmEvent);
            }
            catch
            {
                return true;
            }
        }

        [HarmonyTargetMethod]
        public static MethodBase TargetMethod()
        {
            return AccessTools.Method(typeof(Fsm), nameof(Fsm.ProcessEvent),
                new[] { typeof(FsmEvent), typeof(FsmEventData) });
        }

        [HarmonyPostfix]
        public static void PostfixProcessEvent(Fsm __instance, FsmEvent fsmEvent)
        {
            // Hot path: runs for every FSM event in the game.
            if (fsmEvent == null || fsmEvent.IsSystemEvent) return;
            if (RemoteApplyScope.IsActive) return;

            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                if (plugin?.SessionState?.IsConnected != true || plugin.EnemySync == null) return;

                string? eventName = fsmEvent.Name;
                if (string.IsNullOrEmpty(eventName)) return;
                for (int i = 0; i < SkippedEventTokens.Length; i++)
                {
                    if (eventName!.IndexOf(SkippedEventTokens[i], StringComparison.OrdinalIgnoreCase) >= 0)
                        return;
                }

                if (__instance == null) return;
                // Skip template / inactive / finishing FSMs (scene teardown noise).
                if (!__instance.Active || __instance.Finished) return;
                var owner = __instance.Owner;
                if (owner == null) return;
                var hm = owner.GetComponent<HealthManager>();
                if (hm == null) return;

                plugin.EnemySync.OnLocalBossFsmEvent(hm, __instance.Name, eventName!);
            }
            catch (Exception ex)
            {
                if (!_failureLogged)
                {
                    _failureLogged = true;
                    SilksongCoopPlugin.LogWarn($"[EnemySync] Boss FSM event hook failed: {ex.Message}");
                }
            }
        }
    }
}
