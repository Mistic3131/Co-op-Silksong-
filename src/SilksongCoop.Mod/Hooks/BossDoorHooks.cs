using System;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Mod.State;

namespace SilksongCoop.Mod.Hooks
{
    internal static class BossDoorHooks
    {
        private static bool _installed;
        private static Harmony? _harmony;

        internal static void Install()
        {
            if (_installed) return;
            _installed = true;
            try
            {
                _harmony = new Harmony("silksongcoop.bossdoor");
                var start = AccessTools.Method(typeof(BattleScene), "Start");
                var startPostfix = typeof(BossDoorHooks).GetMethod(nameof(PostfixBattleSceneStart),
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (start != null && startPostfix != null)
                    _harmony.Patch(start, postfix: new HarmonyMethod(startPostfix));

                var startBattle = AccessTools.Method(typeof(BattleScene), nameof(BattleScene.StartBattle));
                var startBattlePrefix = typeof(BossDoorHooks).GetMethod(nameof(PrefixStartBattle),
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (startBattle != null && startBattlePrefix != null)
                    _harmony.Patch(startBattle, prefix: new HarmonyMethod(startBattlePrefix));

                var waveEnd = AccessTools.Method(typeof(BattleScene), nameof(BattleScene.WaveEnd));
                var waveEndPrefix = typeof(BossDoorHooks).GetMethod(nameof(PrefixWaveEnd),
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (waveEnd != null && waveEndPrefix != null)
                    _harmony.Patch(waveEnd, prefix: new HarmonyMethod(waveEndPrefix));

                SilksongCoopPlugin.LogInfo("[BossDoor] BattleScene door hooks installed");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BossDoor] hook install failed: {ex.Message}");
            }
        }

        internal static void Uninstall()
        {
            try
            {
                _harmony?.UnpatchSelf();
            }
            catch
            {
            }
            _harmony = null;
            _installed = false;
            try { BossArenaDoorSync.ResetState(); }
            catch { }
        }

        private static void PostfixBattleSceneStart(BattleScene __instance)
        {
            try
            {
                BossArenaDoorSync.ReconcileNow(__instance);
            }
            catch
            {
            }
        }

        private static bool PrefixStartBattle(BattleScene __instance)
        {
            try
            {
                if (BossArenaDoorSync.ShouldSuppressBattleStart(__instance)) return false;
                if (BossCoopService.ShouldHoldBattleStart(__instance)) return false;
                var sync = SilksongCoopPlugin.Instance?.EnemySync;
                if (sync != null && sync.IsBattleSceneStartInProgress(__instance)) return false;
                BossCoopService.OnBattleSceneStarting(__instance);
                sync?.NoteLocalBattleSceneStartRequested(__instance);
                return true;
            }
            catch
            {
                return true;
            }
        }

        private static bool PrefixWaveEnd(BattleScene __instance)
        {
            try
            {
                var sync = SilksongCoopPlugin.Instance?.EnemySync;
                if (sync == null) return true;
                return !sync.ShouldSuppressLocalWaveEnd(__instance);
            }
            catch
            {
                return true;
            }
        }
    }
}
