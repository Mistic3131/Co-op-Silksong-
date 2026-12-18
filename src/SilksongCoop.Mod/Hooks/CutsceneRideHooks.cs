using HarmonyLib;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Harmony hooks for the shared Act 1 cutscenes (<see cref="SilksongCoop.Mod.State.CutsceneSync"/>):
    /// a local skip of a cutscene goes to the room's players (the reference's SharedSkips
    /// prefix on <c>GameManager.SkipCutscene</c>), and the Mod-side trigger is the
    /// game's own skip path. Installing is idempotent; unpatching removes both hooks.
    /// </summary>
    public static class CutsceneRideHooks
    {
        private static Harmony? _harmony;
        private static bool _installed;

        /// <summary>Installs the SkipCutscene prefix. Safe to call repeatedly.</summary>
        internal static void Install()
        {
            if (_installed) return;
            try
            {
                _harmony = new Harmony("silksongcoop.cutscene");
                var target = AccessTools.Method(typeof(GameManager), nameof(GameManager.SkipCutscene));
                var prefix = AccessTools.Method(typeof(CutsceneRideHooks), nameof(SkipCutscenePrefix));
                if (target == null || prefix == null)
                {
                    SilksongCoopPlugin.LogWarn("[Cutscene] GameManager.SkipCutscene not found; shared skip hook disabled");
                    return;
                }

                _harmony.Patch(target, prefix: new HarmonyMethod(prefix));
                _installed = true;
            }
            catch (System.Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] Hook install failed: {ex.Message}");
            }
        }

        /// <summary>Removes the hooks.</summary>
        internal static void Uninstall()
        {
            try { _harmony?.UnpatchSelf(); } catch { /* ignore teardown errors */ }
            _harmony = null;
            _installed = false;
        }

        /// <summary>
        /// Prefix on <c>GameManager.SkipCutscene</c>: this player's own skip of a cutscene in
        /// the room goes to the others (a skip applied from a partner's packet never echoes).
        /// </summary>
        private static void SkipCutscenePrefix()
        {
            try
            {
                SilksongCoop.Mod.State.CutsceneSync.OnLocalSkip();
            }
            catch (System.Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] SkipCutscene prefix error: {ex.Message}");
            }
        }
    }
}
