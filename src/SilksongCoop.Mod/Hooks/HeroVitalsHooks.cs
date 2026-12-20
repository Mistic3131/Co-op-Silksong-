using System;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Mod.State;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Harmony hooks for synchronizing hero vitals (health, silk, needle upgrades) and actions.
    /// </summary>
    [HarmonyPatch]
    public static class HeroVitalsHooks
    {
        #region Harmony Patches

        /// <summary>
        /// Hook that fires after max health is increased.
        /// </summary>
        /// <param name="amount">The amount of health added to max.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.AddToMaxHealth))]
        public static void PostfixAddToMaxHealth(int amount, bool __runOriginal)
        {
            if (!__runOriginal || RemoteApplyScope.IsActive) return;
            
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                var save = PlayerData.instance;
                if (plugin == null || save == null) return;
                plugin.NoteLocalHealthUpgrade(amount);
                if (plugin.SessionState?.IsConnected == true)
                    plugin.VitalsSync?.OnLocalMaxHealthUpgrade(save.maxHealthBase, save.health);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixAddToMaxHealth error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after max silk is increased.
        /// </summary>
        /// <param name="amount">The amount of silk added to max.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.AddToMaxSilk))]
        public static void PostfixAddToMaxSilk(int amount, bool __runOriginal)
        {
            if (!__runOriginal || RemoteApplyScope.IsActive) return;
            
            try
            {
                var plugin = SilksongCoopPlugin.Instance;
                var save = PlayerData.instance;
                if (plugin == null || save == null) return;
                plugin.NoteLocalSilkUpgrade(amount);
                if (plugin.SessionState?.IsConnected == true)
                    plugin.VitalsSync?.OnLocalMaxSilkUpgrade(save.silkMax);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixAddToMaxSilk error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after the hero takes damage.
        /// </summary>
        /// <param name="damageAmount">The amount of damage taken.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.TakeDamage))]
        public static void PostfixTakeDamage(int damageAmount)
        {
            try
            {
                if (SilksongCoopPlugin.Instance?.VitalsSync == null || !SilksongCoopPlugin.Instance.SessionState.IsConnected) return;
                if (PlayerData.instance == null) return;
                
                SilksongCoopPlugin.Instance.VitalsSync.OnLocalDamageTaken(damageAmount, PlayerData.instance.health);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixTakeDamage error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after silk is consumed.
        /// </summary>
        /// <param name="amount">The amount of silk used.</param>
        /// <param name="source">The source of the silk consumption.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.TakeSilk), new Type[] { typeof(int), typeof(SilkSpool.SilkTakeSource) })]
        public static void PostfixTakeSilk(int amount, SilkSpool.SilkTakeSource source)
        {
            try
            {
                if (SilksongCoopPlugin.Instance?.VitalsSync == null || !SilksongCoopPlugin.Instance.SessionState.IsConnected) return;
                if (PlayerData.instance == null) return;
                
                SilksongCoopPlugin.Instance.VitalsSync.OnLocalSilkUsed(amount, PlayerData.instance.silk);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixTakeSilk error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after health is restored.
        /// </summary>
        /// <param name="amount">The amount of health restored.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.AddHealth))]
        public static void PostfixAddHealth(int amount, bool __runOriginal)
        {
            try
            {
                // A prefix may swallow the heal (e.g. a rescue Bind): nothing changed, so the
                // old PlayerData value must not be broadcast as if it were a gain.
                if (!__runOriginal || RemoteApplyScope.IsActive) return;
                if (SilksongCoopPlugin.Instance?.VitalsSync == null || !SilksongCoopPlugin.Instance.SessionState.IsConnected) return;
                if (PlayerData.instance == null) return;
                
                SilksongCoopPlugin.Instance.VitalsSync.OnLocalHealthGained(amount, PlayerData.instance.health);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixAddHealth error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after the game refills health to the maximum (respawn, bench reload,
        /// charm/crest recalculation). Respawning after death sets PlayerData.health directly
        /// through PlayerData.MaxHealth without going through HeroController.AddHealth, so this
        /// hook is what tells the partner about the restored health.
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerData), nameof(PlayerData.MaxHealth))]
        public static void PostfixMaxHealth()
        {
            try
            {
                if (RemoteApplyScope.IsActive) return;
                var plugin = SilksongCoopPlugin.Instance;
                if (plugin?.VitalsSync == null || plugin.SessionState?.IsConnected != true) return;
                var pd = PlayerData.instance;
                if (pd == null) return;
                plugin.VitalsSync.OnLocalHealthGained(pd.health, pd.health);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixMaxHealth error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after silk is gained. Every silk gain funnels through the 4-argument
        /// AddSilk overload; the shorter overloads forward to it.
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.AddSilk),
            new Type[] { typeof(int), typeof(bool), typeof(SilkSpool.SilkAddSource), typeof(bool) })]
        public static void PostfixAddSilk(int amount, bool __runOriginal)
        {
            try
            {
                if (!__runOriginal || RemoteApplyScope.IsActive) return;
                var plugin = SilksongCoopPlugin.Instance;
                if (plugin?.VitalsSync == null || plugin.SessionState?.IsConnected != true) return;
                var pd = PlayerData.instance;
                if (pd == null) return;
                plugin.VitalsSync.OnLocalSilkGained(amount, pd.silk);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixAddSilk error: {ex.Message}");
            }
        }

        /// <summary>
        /// Frame number of the last downward attack. A downward attack entered from DoAttack()
        /// triggers the DownAttack postfix first (broadcasting SlashDown); the DoAttack postfix
        /// fires right after in the same frame and must not send a second SlashNormal cue.
        /// </summary>
        private static int _lastDownAttackFrame = -1;

        /// <summary>
        /// Hook that fires after the hero performs an attack.
        /// </summary>
        /// <param name="__instance">The HeroController instance.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), "DoAttack")]
        public static void PostfixDoAttack(HeroController __instance)
        {
            if (RemoteApplyScope.IsActive) return;
            if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
            try
            {
                // A downward attack runs DownAttack inside this same DoAttack call; that hook
                // already sent SlashDown, so do not emit an extra SlashNormal/arc for it.
                if (_lastDownAttackFrame == UnityEngine.Time.frameCount) return;

                // Read the resolved state, not raw input: DoAttack picks upward from the Up
                // input action while vertical_input is the analog MoveVector.y (so the old check
                // missed sticks pushed slightly up and could misread the direction).
                var st = __instance?.cState;
                bool up = st?.upAttacking == true;
                bool wall = !up && st?.wallSliding == true;
                bool alt = st?.altAttack == true;
                byte variant = (byte)((alt ? SlashActionFlags.Alt : 0) |
                                      (wall ? SlashActionFlags.WallSlash : 0));
                SilksongCoopPlugin.Instance?.BroadcastActionTrigger(
                    up ? ActionType.SlashUp : ActionType.SlashNormal,
                    variant);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixDoAttack error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after the hero performs a down attack.
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), "DownAttack")]
        public static void PostfixDownAttack(HeroController __instance)
        {
            if (RemoteApplyScope.IsActive) return;
            if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
            try
            {
                _lastDownAttackFrame = UnityEngine.Time.frameCount;
                var st = __instance?.cState;
                // Direction-dependent body clip: normal downward slash (DownSlash), down-spike
                // crests (DownSpike Antic), or a custom crest FSM (leave the animation to the stream).
                bool downSlash = st?.downAttacking == true;
                bool downSpike = st?.downSpikeAntic == true;
                bool alt = st?.altAttack == true;
                byte variant = 0;
                if (alt) variant |= SlashActionFlags.Alt;
                if (downSpike) variant |= SlashActionFlags.DownSpike;
                if (!downSlash && !downSpike) variant |= SlashActionFlags.SkipBody;
                SilksongCoopPlugin.Instance?.BroadcastActionTrigger(ActionType.SlashDown, variant);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixDownAttack error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after the hero performs a dash.
        /// </summary>
        /// <param name="__instance">The HeroController instance.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), "HeroDash")]
        public static void PostfixHeroDash(HeroController __instance)
        {
            if (RemoteApplyScope.IsActive) return;
            if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
            try
            {
                bool isAir = __instance != null && !__instance.cState.onGround;
                SilksongCoopPlugin.Instance?.BroadcastActionTrigger(isAir ? ActionType.AirDash : ActionType.HarpoonDash);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixHeroDash error: {ex.Message}");
            }
        }

        /// <summary>
        /// Harmony state passed from the ThrowTool prefix to its postfix: the tool that was queued
        /// before the call and, for skills, the skill FSM's active state before the call.
        /// </summary>
        public struct ThrowState
        {
            public ToolItem? Tool;
            public string? SkillFsmStateBefore;
        }

        /// <summary>
        /// Captures the tool that the hero is about to throw before <see cref="HeroController"/>'s
        /// ThrowTool runs. Stored in Harmony state for the postfix, which decides whether the throw succeeded.
        /// </summary>
        /// <param name="___willThrowTool">The private field, injected by Harmony (prefix: value before the call).</param>
        /// <param name="___skillEventTarget">The private skill FSM, injected so the postfix can tell a
        /// skill throw actually transitioned its FSM (a "sent" event is no proof a throw happened).</param>
        /// <param name="__state">The captured tool and the skill FSM's active state before the call.</param>
        [HarmonyPrefix]
        [HarmonyPatch(typeof(HeroController), "ThrowTool")]
        public static void PrefixThrowTool(
            ToolItem? ___willThrowTool,
            PlayMakerFSM ___skillEventTarget,
            out ThrowState __state)
        {
            __state = new ThrowState { Tool = ___willThrowTool };
            if (___willThrowTool != null && ___willThrowTool.Type == ToolItemType.Skill && ___skillEventTarget != null)
            {
                try { __state.SkillFsmStateBefore = ___skillEventTarget.ActiveStateName; }
                catch { /* FSM without a started state: leave null and skip the skill broadcast */ }
            }
        }

        /// <summary>
        /// Broadcasts the tool or skill that was just thrown. ThrowTool has several early exits:
        /// a skill succeeded only when its FSM transitioned on the sent event (the skill branch never
        /// clears <c>willThrowTool</c>); a tool with a throw prefab succeeded only when the field was
        /// cleared at the end of the method's success path.
        /// </summary>
        /// <param name="__state">The tool and skill FSM state captured by the prefix.</param>
        /// <param name="__runOriginal">False when the original method was skipped.</param>
        /// <param name="___willThrowTool">The private field, injected by Harmony (postfix: value after the call).</param>
        /// <param name="___skillEventTarget">The private skill FSM, injected by Harmony (postfix: value after the call).</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), "ThrowTool")]
        public static void PostfixThrowTool(ThrowState __state, bool __runOriginal, ToolItem? ___willThrowTool, PlayMakerFSM? ___skillEventTarget, HeroController __instance)
        {
            ToolItem? tool = __state.Tool;
            if (!__runOriginal || tool == null || RemoteApplyScope.IsActive) return;
            if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
            try
            {
                if (tool.Type == ToolItemType.Skill)
                {
                    // The skill branch returns before willThrowTool is cleared (HeroController.cs:3997),
                    // so the only evidence a skill actually fired is its FSM transitioning on the event.
                    if (__state.SkillFsmStateBefore == null || ___skillEventTarget == null) return;
                    if (___skillEventTarget.ActiveStateName == __state.SkillFsmStateBefore) return;
                    SilksongCoopPlugin.Instance?.BroadcastActionTrigger(ActionType.NeedleThrow, 0);
                    return;
                }

                // A tool with a throw prefab went out only when the field was cleared by the method
                // (HeroController.cs:4141); early failure returns keep it set (or leave it null when
                // nothing was queued). FSM-only tools return at 4020 with the field still set.
                if (___willThrowTool != null) return;
                if (tool.Usage.ThrowPrefab == null) return;

                byte parameter = 0;
                try
                {
                    int index = 0;
                    foreach (var candidate in ToolItemManager.GetAllTools())
                    {
                        if (candidate == tool) { parameter = (byte)(index + 1); break; }
                        if (index >= 254) break;
                        index++;
                    }
                }
                catch (Exception ex)
                {
                    LogThrowToolOnce($"Tool index lookup error: {ex.Message}");
                }
                // With no resolvable id the clone cannot pick a prefab; still tell it a tool went out
                // so it can show the throw motion without a projectile. The action variant selects
                // the throw body clip the hero animation controller plays for this throw:
                // wall > throwingToolVertical > (toolThrowCount parity: Alt Q / Q).
                ActionType toolAction = ActionType.ToolDeploy;
                var st = __instance?.cState;
                if (st != null)
                {
                    if (st.wallSliding) toolAction = ActionType.ToolDeployWall;
                    else if (st.throwingToolVertical > 0) toolAction = ActionType.ToolDeployUp;
                    else if (st.toolThrowCount % 2 == 0) toolAction = ActionType.ToolDeployAlt;
                }
                SilksongCoopPlugin.Instance?.BroadcastActionTrigger(toolAction, parameter);
            }
            catch (Exception ex)
            {
                LogThrowToolOnce($"PostfixThrowTool error: {ex.Message}");
            }
        }

        private static bool _throwToolWarned;

        private static void LogThrowToolOnce(string message)
        {
            if (_throwToolWarned) return;
            _throwToolWarned = true;
            SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] ThrowTool: {message}");
        }

        /// <summary>
        /// Hook that fires after the hero completes a thread bind (heal).
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.BindCompleted))]
        public static void PostfixBindCompleted()
        {
            if (RemoteApplyScope.IsActive) return;
            if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
            try
            {
                SilksongCoopPlugin.Instance?.BroadcastActionTrigger(ActionType.ThreadBindComplete);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixBindCompleted error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after a thread bind (heal) is interrupted. Releases the clone's bind
        /// body clip and pulse so they don't stay stuck when the heal is cancelled (e.g. by damage).
        /// </summary>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(HeroController), nameof(HeroController.BindInterrupted))]
        public static void PostfixBindInterrupted()
        {
            if (RemoteApplyScope.IsActive) return;
            if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
            try
            {
                SilksongCoopPlugin.Instance?.BroadcastActionTrigger(ActionType.ThreadBindComplete);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixBindInterrupted error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after an integer value is set in PlayerData.
        /// </summary>
        /// <param name="intName">The name of the integer field.</param>
        /// <param name="value">The new value.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerData), nameof(PlayerData.SetInt))]
        public static void PostfixSetInt(string intName, int value)
        {
            if (RemoteApplyScope.IsActive) return;
            
            try
            {
                if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;

                if (intName == "nailUpgrades" && SilksongCoopPlugin.Instance?.VitalsSync != null)
                {
                    SilksongCoopPlugin.Instance.VitalsSync.OnLocalNeedleUpgrade(value);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixSetInt error: {ex.Message}");
            }
        }

        /// <summary>
        /// Hook that fires after an integer value is incremented in PlayerData.
        /// </summary>
        /// <param name="intName">The name of the integer field.</param>
        /// <param name="amount">The amount to add.</param>
        [HarmonyPostfix]
        [HarmonyPatch(typeof(PlayerData), nameof(PlayerData.IntAdd))]
        public static void PostfixIntAdd(string intName, int amount)
        {
            if (RemoteApplyScope.IsActive) return;
            
            try
            {
                if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
                var pd = PlayerData.instance;
                if (pd == null) return;

                if (intName == "nailUpgrades" && SilksongCoopPlugin.Instance?.VitalsSync != null)
                {
                    SilksongCoopPlugin.Instance.VitalsSync.OnLocalNeedleUpgrade(pd.nailUpgrades);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[HeroVitalsHooks] PostfixIntAdd error: {ex.Message}");
            }
        }

        #endregion
    }
}
