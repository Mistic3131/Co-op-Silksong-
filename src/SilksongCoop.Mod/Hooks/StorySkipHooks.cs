using System;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Mod.State;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Story skip for the first Bone Bottom sequence: Hornet collapses in the street
    /// (object "Weakness Scene", FSM "Control", PD Bool = churchKeeperIntro) and the
    /// Churchkeeper ("прислужница капеллы", old woman) carries her into the church
    /// (objects "Churchkeeper Intro Scene" / "Cutscene Churchkeeper" / "Churchkeeper").
    ///
    /// The sequence is gated natively by PlayerData.churchKeeperIntro (and the same
    /// "Set End" FSM state sets completedTutorial). Those flags are mirrored through
    /// SharedDialogueFlagPolicy as Dialogue items, so a scene loaded after the sync
    /// already skips natively. This hook covers the remaining race: the partner's flag
    /// arrives while the local player is already standing in Bonetown and the scene FSMs
    /// have already evaluated their initial flag check. Only remote-applied flags
    /// (RemoteApplyScope) are handled, so single-player and the local completion path
    /// are never touched.
    /// </summary>
    public static class StorySkipHooks
    {
        private const string BonetownScene = "Bonetown";
        private const string BonetownIntroFlag = "churchKeeperIntro";
        private const string TutorialFlag = "completedTutorial";
        private const string BasementFlag = "ChurchKeeperLeftBasement";
        private const string WeaknessObjectName = "Weakness Scene";
        private const string WeaknessGateVariable = "PD Bool";

        private static readonly string[] WatchedFlags =
        {
            BonetownIntroFlag, TutorialFlag, BasementFlag
        };

        private static readonly string[] ChurchkeeperObjectNames =
        {
            "Churchkeeper Intro Scene",
            "Cutscene Churchkeeper",
            "Churchkeeper"
        };

        // States the Churchkeeper story FSMs are in before the collapse sequence starts
        // (or after they already took the "story done" branch).
        private static readonly string[] CutsceneSafeStates =
        {
            "Init", "Idle", "Gone", "Completed"
        };

        // Weakness Scene states that have not applied any weakness effect yet.
        private static readonly string[] WeaknessPreEntryStates =
        {
            "Init", "Check PD Bool", "Idle", "Take Control", "Wait For Entry", "Wait For Entry 2", "Activated"
        };

        // Weakness Scene states that are already cleaning up / finished.
        private static readonly string[] WeaknessSettledStates =
        {
            "End", "Resume", "Audio Fade", "Get Up"
        };

        // Native end-of-weakness chain: Audio Fade -> Get Up -> Resume restores hero control,
        // animation control, disableInventory and sends WEAKENED END.
        private static readonly string[] WeaknessRecoveryStates =
        {
            "Audio Fade", "Get Up", "Resume"
        };

        private static bool _installed;
        private static bool _installFailed;
        private static bool _inSkip;
        private static bool _missingBoneFsmsLogged;
        private static Harmony? _harmony;

        /// <summary>
        /// Installs the PlayerData.SetBool postfix through a dedicated Harmony instance.
        /// Safe to call repeatedly.
        /// </summary>
        internal static void Install()
        {
            if (_installed || _installFailed) return;
            try
            {
                _harmony = new Harmony("silksongcoop.storyskip");
                var target = AccessTools.Method(typeof(PlayerData), nameof(PlayerData.SetBool),
                    new[] { typeof(string), typeof(bool) });
                var postfix = typeof(StorySkipHooks).GetMethod(nameof(PostfixSetBool),
                    BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
                if (target == null || postfix == null)
                {
                    _installFailed = true;
                    SilksongCoopPlugin.LogWarn("[StorySkip] PlayerData.SetBool not found; story skip hook disabled");
                    return;
                }
                _harmony.Patch(target, postfix: new HarmonyMethod(postfix));
                _installed = true;
                SilksongCoopPlugin.LogInfo("[StorySkip] Bonetown story/weakness skip hook installed");
            }
            catch (Exception ex)
            {
                _installFailed = true;
                SilksongCoopPlugin.LogWarn($"[StorySkip] hook install failed: {ex.Message}");
            }
        }

        internal static void Uninstall()
        {
            try { _harmony?.UnpatchSelf(); }
            catch { /* ignore teardown errors */ }
            _harmony = null;
            _installed = false;
            _installFailed = false;
            _inSkip = false;
            _missingBoneFsmsLogged = false;
        }

        /// <summary>
        /// Fast filter on the hot PlayerData.SetBool path; only remote-applied story flags
        /// (mirrored from the partner) are considered.
        /// </summary>
        private static void PostfixSetBool(string boolName, bool value)
        {
            if (!value || string.IsNullOrEmpty(boolName)) return;
            bool watched = false;
            for (int i = 0; i < WatchedFlags.Length; i++)
            {
                if (string.Equals(boolName, WatchedFlags[i], StringComparison.Ordinal))
                {
                    watched = true;
                    break;
                }
            }
            if (!watched) return;
            if (!RemoteApplyScope.IsActive) return;
            // A followed shared cutscene (CutsceneFollower) is teaching the same collapse step by
            // step in both games; tearing it down from here would fight that run. The skip
            // resumes once the followed run's release state hands control back.
            if (CutsceneFollower.Playing) return;
            if (_inSkip) return;

            try
            {
                if (SilksongCoopPlugin.Instance?.SessionState?.IsConnected != true) return;
                if (!PlayerData.HasInstance) return;
                var pd = PlayerData.instance;
                if (pd == null) return;

                var scene = SceneManager.GetActiveScene();
                if (!scene.IsValid() || !scene.isLoaded) return;

                _inSkip = true;
                if (string.Equals(scene.name, BonetownScene, StringComparison.Ordinal) &&
                    pd.GetBool(BonetownIntroFlag))
                {
                    // A running collapse/dialogue cutscene is left to finish natively: the
                    // Weakness Scene must not be touched while that cutscene plays.
                    if (!TrySkipBonetownStory(scene)) return;
                    // The Bonetown path already ends the Weakness Scene for churchKeeperIntro.
                    if (string.Equals(boolName, BonetownIntroFlag, StringComparison.Ordinal)) return;
                }
                TrySkipWeaknessForFlag(scene, boolName!);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[StorySkip] PostfixSetBool({boolName}) failed: {ex.Message}");
            }
            finally
            {
                _inSkip = false;
            }
        }

        /// <summary>
        /// Disarms the Bonetown Churchkeeper intro and ends an already-active Weakness Scene.
        /// Does nothing while the collapse/dialogue cutscene is past its initial flag check:
        /// tearing down a running cutscene would leave faders/camera/control mid-state.
        /// Returns false when such a cutscene is running so callers skip the Weakness Scene too.
        /// </summary>
        private static bool TrySkipBonetownStory(Scene scene)
        {
            var fsms = UnityEngine.Object.FindObjectsByType<PlayMakerFSM>(
                FindObjectsInactive.Include, FindObjectsSortMode.None);
            bool foundChurchkeeperFsm = false;
            bool reinit = false;

            for (int i = 0; i < fsms.Length; i++)
            {
                var fsm = fsms[i];
                if (fsm == null || fsm.gameObject == null || fsm.gameObject.scene != scene) continue;
                if (!IsChurchkeeperObject(fsm.gameObject.name)) continue;
                foundChurchkeeperFsm = true;
                if (fsm.Fsm == null || !fsm.Fsm.Started || fsm.Fsm.Finished) continue;

                string state = SafeStateName(fsm);
                if (IsOneOf(state, CutsceneSafeStates))
                {
                    if (IsCutscenePreStoryState(state)) reinit = true;
                    continue;
                }

                SilksongCoopPlugin.LogInfo(
                    $"[StorySkip] Bonetown intro FSM '{fsm.gameObject.name}/{fsm.FsmName}' is in state '{state}'; leaving the running cutscene to finish natively");
                return false;
            }

            if (!foundChurchkeeperFsm && !_missingBoneFsmsLogged)
            {
                _missingBoneFsmsLogged = true;
                SilksongCoopPlugin.LogWarn("[StorySkip] No Churchkeeper intro FSMs found in Bonetown; only the Weakness Scene will be skipped");
            }

            if (reinit)
            {
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fsm = fsms[i];
                    if (fsm == null || fsm.gameObject == null || fsm.gameObject.scene != scene) continue;
                    if (!IsChurchkeeperObject(fsm.gameObject.name)) continue;
                    if (fsm.Fsm == null || !fsm.Fsm.Started || fsm.Fsm.Finished) continue;
                    if (!fsm.Fsm.HasState("Init")) continue;

                    string state = SafeStateName(fsm);
                    if (!IsCutscenePreStoryState(state)) continue;

                    // Re-running the native Init state re-evaluates churchKeeperIntro /
                    // ChurchKeeperLeftBasement / spinnerDefeated with the freshly synced values
                    // and takes the same Gone/Completed branch as a normal post-story revisit.
                    try
                    {
                        fsm.Fsm.SetState("Init");
                        SilksongCoopPlugin.LogInfo(
                            $"[StorySkip] Re-armed '{fsm.gameObject.name}/{fsm.FsmName}' Init after remote churchKeeperIntro (was '{state}')");
                    }
                    catch (Exception ex)
                    {
                        SilksongCoopPlugin.LogWarn($"[StorySkip] Re-init of '{fsm.gameObject.name}/{fsm.FsmName}' failed: {ex.Message}");
                    }
                }
            }

            CancelWeaknessForFlag(scene, BonetownIntroFlag, fsms);
            return true;
        }

        /// <summary>
        /// Ends a Weakness Scene Control FSM in the active scene when its gate flag
        /// ("PD Bool" FsmString) matches the flag that was just synced.
        /// </summary>
        private static void TrySkipWeaknessForFlag(Scene scene, string flagName)
        {
            CancelWeaknessForFlag(scene, flagName, null);
        }

        private static bool CancelWeaknessForFlag(Scene scene, string flagName, PlayMakerFSM[]? fsms)
        {
            if (fsms == null)
            {
                fsms = UnityEngine.Object.FindObjectsByType<PlayMakerFSM>(
                    FindObjectsInactive.Include, FindObjectsSortMode.None);
            }

            bool handled = false;
            for (int i = 0; i < fsms.Length; i++)
            {
                var fsm = fsms[i];
                if (fsm == null || fsm.gameObject == null || fsm.gameObject.scene != scene) continue;
                if (!string.Equals(fsm.gameObject.name, WeaknessObjectName, StringComparison.Ordinal)) continue;
                if (fsm.Fsm == null || !fsm.Fsm.Started) continue;

                string gate = GetGateVariable(fsm);
                if (!string.IsNullOrEmpty(gate))
                {
                    if (!string.Equals(gate, flagName, StringComparison.Ordinal)) continue;
                }
                else if (!string.Equals(scene.name, BonetownScene, StringComparison.Ordinal))
                {
                    continue;
                }

                if (fsm.Fsm.Finished) continue;
                string state = SafeStateName(fsm);
                if (IsOneOf(state, WeaknessSettledStates)) continue;

                if (IsOneOf(state, WeaknessPreEntryStates))
                {
                    // Never activated: take the same terminal state the FSM itself uses when
                    // Check PD Bool sees the gate flag already true.
                    if (fsm.Fsm.HasState("End"))
                    {
                        fsm.Fsm.SetState("End");
                        SilksongCoopPlugin.LogInfo($"[StorySkip] Weakness Scene '{state}' -> 'End' (gate {gate})");
                    }
                    else if (fsm.Fsm.HasState("Resume"))
                    {
                        fsm.Fsm.SetState("Resume");
                        SilksongCoopPlugin.LogInfo($"[StorySkip] Weakness Scene '{state}' -> 'Resume' (gate {gate})");
                    }
                    else
                    {
                        try { fsm.Fsm.Stop(); } catch { /* ignore */ }
                        SilksongCoopPlugin.LogInfo($"[StorySkip] Weakness Scene stopped in '{state}' (gate {gate})");
                    }
                    handled = true;
                    continue;
                }

                // Weakness is active (weak walk, heartbeat/low-health audio, disableInventory).
                // Drive the native recovery chain so audio fades, hero control and animation
                // control are restored and WEAKENED END is sent.
                string? target = null;
                for (int r = 0; r < WeaknessRecoveryStates.Length; r++)
                {
                    if (fsm.Fsm.HasState(WeaknessRecoveryStates[r]))
                    {
                        target = WeaknessRecoveryStates[r];
                        break;
                    }
                }

                bool moved = false;
                if (target != null)
                {
                    try
                    {
                        fsm.Fsm.SetState(target);
                        moved = !string.Equals(SafeStateName(fsm), state, StringComparison.Ordinal);
                    }
                    catch (Exception ex)
                    {
                        SilksongCoopPlugin.LogWarn($"[StorySkip] Weakness Scene -> '{target}' failed: {ex.Message}");
                    }
                }

                StopWeaknessAudio(fsm.gameObject);

                if (moved)
                {
                    SilksongCoopPlugin.LogInfo($"[StorySkip] Weakness Scene '{state}' -> '{target}' (gate {gate}); native recovery chain will restore hero control");
                }
                else
                {
                    RecoverHeroManually();
                    SilksongCoopPlugin.LogWarn($"[StorySkip] Weakness Scene '{state}' could not enter a recovery state; applied manual hero cleanup");
                }
                handled = true;
                break;
            }
            return handled;
        }

        private static string GetGateVariable(PlayMakerFSM fsm)
        {
            try
            {
                var gate = fsm.FsmVariables?.GetFsmString(WeaknessGateVariable);
                return gate?.Value ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static void StopWeaknessAudio(GameObject weaknessScene)
        {
            try
            {
                var sources = weaknessScene.GetComponentsInChildren<AudioSource>(true);
                for (int i = 0; i < sources.Length; i++)
                {
                    var source = sources[i];
                    if (source == null) continue;
                    if (source.gameObject.name.IndexOf("Audio Loop", StringComparison.OrdinalIgnoreCase) < 0) continue;
                    try { source.Stop(); } catch { /* ignore */ }
                }
            }
            catch
            {
                // best effort only
            }
        }

        private static void RecoverHeroManually()
        {
            try
            {
                if (PlayerData.HasInstance && PlayerData.instance != null &&
                    PlayerData.instance.GetBool("disableInventory"))
                {
                    PlayerData.instance.SetBool("disableInventory", false);
                }
            }
            catch
            {
                // ignore
            }
            try
            {
                var hero = HeroController.instance;
                if (hero != null)
                {
                    hero.RegainControl();
                    hero.StartAnimationControl();
                }
            }
            catch
            {
                // ignore
            }
            try { EventRegister.SendEvent("LOW HEALTH EFFECT STOP"); } catch { /* ignore */ }
            try { EventRegister.SendEvent("HEALTH ALL JITTER STOP"); } catch { /* ignore */ }
            try { EventRegister.SendEvent("WEAKENED END"); } catch { /* ignore */ }
        }

        private static bool IsChurchkeeperObject(string? name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            for (int i = 0; i < ChurchkeeperObjectNames.Length; i++)
            {
                if (string.Equals(name, ChurchkeeperObjectNames[i], StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        private static string SafeStateName(PlayMakerFSM fsm)
        {
            try { return fsm.ActiveStateName ?? string.Empty; }
            catch { return string.Empty; }
        }

        private static bool IsOneOf(string value, string[] values)
        {
            for (int i = 0; i < values.Length; i++)
            {
                if (string.Equals(value, values[i], StringComparison.Ordinal))
                    return true;
            }
            return false;
        }

        // Init/Idle: the FSM has not yet taken the story-done branch (flag was false at
        // scene load). Gone: the FSM may have hidden the cutscene/NPC for the pre-intro
        // state; re-running Init re-selects the branch for the now-true flag.
        private static bool IsCutscenePreStoryState(string state)
        {
            return string.Equals(state, "Init", StringComparison.Ordinal) ||
                   string.Equals(state, "Idle", StringComparison.Ordinal) ||
                   string.Equals(state, "Gone", StringComparison.Ordinal);
        }
    }
}
