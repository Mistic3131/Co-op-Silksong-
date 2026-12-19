using System;
using HarmonyLib;
using SilksongCoop.Mod.State;
using UnityEngine;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Harmony hooks for the shared death-wallet cocoon:
    /// - the step of <see cref="HeroController"/>'s death coroutine that moves the wallet into
    ///   the hero corpse pool (detected through the pool/scene/geo changes of that step);
    /// - <see cref="HeroController.CocoonBroken"/> (the local player's own cocoon broken via
    ///   the game's own prefab or item);
    /// - <see cref="HeroController.DoAttack"/> (the local player's hit breaks a cocoon replica).
    /// Every failure is swallowed so a hook error can never break the game's death flow.
    /// </summary>
    internal static class WalletCocoonHooks
    {
        private static bool _installed;
        private static Harmony? _harmony;

        private static bool _deathStepValid;
        private static int _deathPoolBefore;
        private static int _deathGeoBefore;
        private static string? _deathSceneBefore;

        private static bool _vanillaBreakValid;

        internal static void Install()
        {
            if (_installed) return;
            _installed = true;
            try
            {
                _harmony = new Harmony("silksongcoop.walletcocoon");

                var die = AccessTools.Method(typeof(HeroController), "Die");
                var dieMoveNext = die != null ? AccessTools.EnumeratorMoveNext(die) : null;
                if (dieMoveNext != null)
                {
                    _harmony.Patch(dieMoveNext,
                        prefix: new HarmonyMethod(typeof(WalletCocoonHooks), nameof(DieStepPrefix)),
                        postfix: new HarmonyMethod(typeof(WalletCocoonHooks), nameof(DieStepPostfix)));
                }
                else
                {
                    SilksongCoopPlugin.LogWarn("[Economy] HeroController.Die not found; death cocoon hook disabled");
                }

                var broken = AccessTools.Method(typeof(HeroController), nameof(HeroController.CocoonBroken),
                    new[] { typeof(bool), typeof(bool) });
                if (broken != null)
                {
                    _harmony.Patch(broken,
                        prefix: new HarmonyMethod(typeof(WalletCocoonHooks), nameof(CocoonBrokenPrefix)),
                        postfix: new HarmonyMethod(typeof(WalletCocoonHooks), nameof(CocoonBrokenPostfix)));
                }
                else
                {
                    SilksongCoopPlugin.LogWarn("[Economy] HeroController.CocoonBroken not found; own cocoon hook disabled");
                }

                var doAttack = AccessTools.Method(typeof(HeroController), "DoAttack");
                if (doAttack != null)
                {
                    _harmony.Patch(doAttack,
                        postfix: new HarmonyMethod(typeof(WalletCocoonHooks), nameof(PostfixDoAttack)));
                }
                else
                {
                    SilksongCoopPlugin.LogWarn("[Economy] HeroController.DoAttack not found; cocoon hit hook disabled");
                }

                SilksongCoopPlugin.LogInfo("[Economy] Wallet cocoon hooks installed");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] Wallet cocoon hook install failed: {ex.Message}");
            }
        }

        internal static void Uninstall()
        {
            try { _harmony?.UnpatchSelf(); }
            catch { /* ignore teardown errors */ }
            _harmony = null;
            _installed = false;
            _deathStepValid = false;
            _vanillaBreakValid = false;
        }

        /// <summary>Captures the cocoon fields before one step of the death coroutine runs.</summary>
        public static void DieStepPrefix()
        {
            _deathStepValid = false;
            try
            {
                if (!PlayerData.HasInstance) return;
                var pd = PlayerData.instance;
                if (pd == null) return;
                _deathPoolBefore = pd.HeroCorpseMoneyPool;
                _deathGeoBefore = pd.geo;
                _deathSceneBefore = pd.HeroCorpseScene;
                _deathStepValid = true;
            }
            catch { }
        }

        /// <summary>When this death step moved the wallet into the cocoon, shares the cocoon.</summary>
        public static void DieStepPostfix()
        {
            if (!_deathStepValid) return;
            _deathStepValid = false;
            try
            {
                if (RemoteApplyScope.IsActive) return;
                if (!PlayerData.HasInstance) return;
                var pd = PlayerData.instance;
                if (pd == null) return;

                bool moved = pd.HeroCorpseMoneyPool != _deathPoolBefore ||
                             pd.geo != _deathGeoBefore ||
                             !string.Equals(pd.HeroCorpseScene ?? string.Empty,
                                 _deathSceneBefore ?? string.Empty, StringComparison.Ordinal);
                if (!moved || string.IsNullOrEmpty(pd.HeroCorpseScene)) return;

                string marker = pd.HeroCorpseMarkerGuid != null && pd.HeroCorpseMarkerGuid.Length > 0
                    ? Convert.ToBase64String(pd.HeroCorpseMarkerGuid)
                    : string.Empty;
                Vector2 pos = pd.HeroDeathScenePos;
                WalletCocoonController.OnLocalDeathStep(
                    _deathPoolBefore, pd.HeroCorpseMoneyPool, _deathGeoBefore, pd.geo,
                    pd.HeroCorpseScene, marker, pos.x, pos.y);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] Death hook error: {ex.Message}");
            }
        }

        /// <summary>Remembers whether the local player's own cocoon was present before the break.</summary>
        public static void CocoonBrokenPrefix()
        {
            _vanillaBreakValid = false;
            try
            {
                if (RemoteApplyScope.IsActive) return;
                if (!PlayerData.HasInstance) return;
                var pd = PlayerData.instance;
                if (pd == null) return;
                // Do not require pd.HeroCorpseScene here: the "Return Cocoon" item calls
                // PrepareCocoonBreak (which clears the corpse fields) BEFORE CocoonBroken.
                // The tracker still holds the local cocoon, so the break is announced and
                // partners remove their replica instead of keeping a ghost forever.
                _vanillaBreakValid = WalletCocoonController.HasLocalCocoon();
            }
            catch { }
        }

        /// <summary>Notifies peers when the local player's own cocoon was broken by the game.</summary>
        public static void CocoonBrokenPostfix()
        {
            if (!_vanillaBreakValid) return;
            _vanillaBreakValid = false;
            try
            {
                WalletCocoonController.OnVanillaCocoonBroken();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] CocoonBroken hook error: {ex.Message}");
            }
        }

        /// <summary>The local player attacked: break a shared cocoon replica within reach.</summary>
        public static void PostfixDoAttack(HeroController __instance)
        {
            try
            {
                if (RemoteApplyScope.IsActive || __instance == null) return;
                WalletCocoonController.OnLocalAttack(__instance);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Economy] DoAttack hook error: {ex.Message}");
            }
        }
    }
}
