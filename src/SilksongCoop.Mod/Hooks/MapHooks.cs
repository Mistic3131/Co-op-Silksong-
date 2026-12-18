using System;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Mod.UI;
using UnityEngine;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Self-contained bootstrap for <see cref="MapPartnerMarker"/>.
    ///
    /// This type intentionally lives outside the plugin's declared binding contract (which
    /// cannot be edited by this feature): it installs its own Harmony patch on a game method
    /// that fires reliably during startup/scene load, and creates the persistent marker
    /// MonoBehaviour once. Everything is idempotent and fully guarded — a failure to patch
    /// or instantiate simply leaves the map untouched.
    /// </summary>
    public static class MapHooks
    {
        private static bool _installed;
        private static bool _installFailed;
        private static Harmony? _harmony;

        /// <summary>
        /// Installs the bootstrap patch once. Safe to call repeatedly.
        /// </summary>
        public static void Install()
        {
            if (_installed || _installFailed) return;
            try
            {
                _installed = true;
                _harmony = new Harmony("silksongcoop.mapmarker");
                var patch = typeof(MapHooks).GetMethod(nameof(PostfixHeroAwake), BindingFlags.Static | BindingFlags.NonPublic);
                var awake = typeof(HeroController).GetMethod("Awake", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
                if (patch == null || awake == null)
                {
                    _installFailed = true;
                    LogOnce("[MapMarker] MapHooks.Init skipped: HeroController.Awake not found");
                    return;
                }
                _harmony.Patch(awake, postfix: new HarmonyMethod(patch));
            }
            catch (Exception ex)
            {
                _installFailed = true;
                LogOnce($"[MapMarker] MapHooks.Init failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Removes the bootstrap patch and the persistent marker. Called when the plugin is
        /// unloaded so a reloaded plugin instance does not keep the old patch alive.
        /// </summary>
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
            _harmony = null;
            _installed = false;
            _installFailed = false;
            try { MapPartnerMarker.DestroyExisting(); } catch { /* ignore */ }
        }

        [HarmonyPostfix]
        private static void PostfixHeroAwake()
        {
            try
            {
                MapPartnerMarker.EnsureExists();
            }
            catch (Exception ex)
            {
                LogOnce($"[MapMarker] PostfixHeroAwake failed: {ex.Message}");
            }
        }

        // Guaranteed automatic entry point: Unity invokes this once on game startup (the mod
        // assembly is loaded at process start), so no external caller is required. Install
        // the patch before the first scene loads and create the persistent marker immediately
        // so the marker does not depend on HeroController.Awake firing after the patch.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.BeforeSceneLoad)]
        private static void AutoInstall()
        {
            Install();
            try { MapPartnerMarker.EnsureExists(); } catch { /* ignore */ }
        }

        private static void LogOnce(string message)
        {
            try { SilksongCoopPlugin.LogWarn(message); } catch { /* ignore */ }
        }
    }
}
