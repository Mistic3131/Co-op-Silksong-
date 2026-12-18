using System;
using System.Collections.Generic;
using System.Reflection;
using HutongGames.PlayMaker;
using SilksongCoop.Core.Progression;
using UnityEngine;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// The game side of the Act 1 shared cutscenes: watches the room's catalogued cutscene
    /// FSMs, sends each state a leading run enters on its own (<see cref="CutsceneRun"/>),
    /// and moves this game's FSM where another game's run told it. Rides (KeepsHero: the
    /// Bellway's beast, the caravan) are never watched or followed here — they stay each
    /// rider's own — but their room-side effects are available through
    /// <see cref="PlayRideEffects"/> if a room ever plays them for a rider.
    /// </summary>
    internal static class CutsceneFollower
    {
        private sealed class Watched
        {
            public CutsceneEntry Entry = null!;
            public PlayMakerFSM? Fsm;
            public CutsceneRun Run = null!;
            public Action<FsmState> Handler = null!;
            // Latest state a partner reported while the FSM was not bound yet (the cutscene
            // object activates a little after the scene load): applied as soon as Attach runs.
            public ushort PendingSeq;
            public string? PendingState;
        }

        private static readonly List<Watched> WatchedList = new List<Watched>();
        private static string? _scene;
        private static float _nextFind;
        private static bool _following;

        /// <summary>Whether a cutscene of this room is currently running here (led or followed).</summary>
        public static bool Playing
        {
            get
            {
                for (int i = 0; i < WatchedList.Count; i++)
                    if (WatchedList[i].Run.Started) return true;
                return false;
            }
        }

        /// <summary>Clears every watched cutscene and starts over (idempotent).</summary>
        public static void Start()
        {
            StopScene();
            _scene = null;
        }

        /// <summary>Stops watching and clears every run (plugin unload / scene reset).</summary>
        public static void Stop() => Start();

        /// <summary>Every frame: a new room's cutscenes are watched once their objects load.</summary>
        public static void Tick()
        {
            try
            {
                if (GameManager.SilentInstance == null) return;
                string scene = UnityEngine.SceneManagement.SceneManager.GetActiveScene().name ?? string.Empty;
                if (!string.Equals(scene, _scene, StringComparison.Ordinal))
                {
                    StopScene();
                    _scene = scene;
                    if (string.IsNullOrEmpty(scene)) return;
                    // Rides are personal: never followed, never watched.
                    foreach (var entry in CutsceneCatalog.FollowedInRoom(scene))
                    {
                        if (RideRule.IsRide(entry)) continue;
                        if (RideRule.IsTravelScene(scene)) continue;
                        WatchedList.Add(new Watched
                        {
                            Entry = entry,
                            Run = new CutsceneRun(entry)
                        });
                    }
                }

                if (WatchedList.Count == 0) return;
                if (Time.unscaledTime < _nextFind) return;
                _nextFind = Time.unscaledTime + 0.25f;

                for (int i = 0; i < WatchedList.Count; i++)
                {
                    var w = WatchedList[i];
                    if (w.Fsm != null) continue;
                    if (Find(w.Entry) is not { } fsm) continue;
                    Attach(w, fsm);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] Follower tick error: {ex.Message}");
            }
        }

        private static void StopScene()
        {
            for (int i = 0; i < WatchedList.Count; i++)
            {
                var w = WatchedList[i];
                if (w.Fsm != null && w.Handler != null)
                {
                    try { w.Fsm.Fsm.StateChanged -= w.Handler; } catch { /* ignore */ }
                }
            }

            WatchedList.Clear();
            _nextFind = 0f;
        }

        private static void Attach(Watched w, PlayMakerFSM fsm)
        {
            w.Fsm = fsm;
            w.Handler = state => OnStateChanged(w, fsm, state);
            fsm.Fsm.StateChanged += w.Handler;
            SilksongCoopPlugin.LogInfo($"[Cutscene] Watching '{w.Entry.Name}' ({w.Entry.Object} / {w.Entry.Fsm}, state '{fsm.ActiveStateName}') in {_scene}");

            // A cutscene that is already in its start state when the FSM is found (the room
            // loaded straight into it): its run starts here so the room is told.
            try
            {
                string? active = fsm.ActiveStateName;
                if (!string.IsNullOrEmpty(active) && Contains(w.Entry.Start, active!))
                    OnStateChanged(w, fsm, null);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] Attach state check error: {ex.Message}");
            }

            // A state that arrived before the watcher was bound (the cutscene object loads
            // slightly after the scene) is applied now instead of being dropped.
            if (w.PendingState != null)
            {
                string pending = w.PendingState;
                ushort pendingSeq = w.PendingSeq;
                w.PendingState = null;
                ApplyFollow(w, pendingSeq, pending);
            }
        }

        private static void OnStateChanged(Watched w, PlayMakerFSM fsm, FsmState? state)
        {
            try
            {
                string? stateName = state != null ? state.Name : fsm.ActiveStateName;
                if (string.IsNullOrEmpty(stateName)) return;
                bool followed = _following;

                if (!followed)
                {
                    // a bind/parry/Needolin press this game made: others take the same step
                    if (w.Run.Started && PressLeft(fsm) is { } from)
                        CutsceneSync.TellRoom(_scene, w.Entry, CutscenePress.Encode(from, stateName!), 0);

                    if (w.Run.Entered(stateName!, false))
                        CutsceneSync.TellRoom(_scene, w.Entry, stateName!, w.Run.Sent);
                }
                else
                {
                    w.Run.Entered(stateName!, true);
                }

                bool ends = string.Equals(stateName, w.Entry.Release, StringComparison.Ordinal) ||
                            string.Equals(stateName, w.Entry.Cancel, StringComparison.Ordinal);
                if (w.Run.Started && ends)
                {
                    // a followed run gives the hero back here if nothing else did; the
                    // leader's own FSM does (a no-op when the hero already accepts input)
                    if (!w.Run.Leads) ReleaseHero(w.Entry, stateName!);
                    // the cutscene is over: what its FSM does next (the NPC's next talk) is
                    // each game's own
                    w.Run.Reset();
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] State handler error: {ex.Message}");
            }
        }

        /// <summary>Another game's player pressed on from a state this game's FSM is in.</summary>
        public static void Press(PlayMakerFSM fsm, (string From, string To) step)
        {
            try
            {
                if (fsm == null || !fsm.isActiveAndEnabled) return;
                if (!CutscenePress.Moves(step, fsm.ActiveStateName)) return;
                if (MidRoomChange()) return;
                SetStateFollowing(fsm, step.To);
                SilksongCoopPlugin.LogInfo($"[Cutscene] Takes another player's press: {step.From} -> {step.To}");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] Press error: {ex.Message}");
            }
        }

        /// <summary>Another game's cutscene entered a state: this game's FSM goes there.</summary>
        public static void Follow(CutsceneEntry entry, ushort seq, string state)
        {
            try
            {
                if (!RideRule.FollowsHere(entry, _scene)) return;
                var w = FindWatched(entry.Name);
                if (w == null) return;
                if (w.Fsm == null)
                {
                    // The FSM is not bound yet (its object activates slightly after the scene
                    // load): keep the latest state and apply it when Attach runs.
                    w.PendingSeq = seq;
                    w.PendingState = state;
                    return;
                }
                ApplyFollow(w, seq, state);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] Follow error: {ex.Message}");
            }
        }

        private static void ApplyFollow(Watched w, ushort seq, string state)
        {
            try
            {
                var fsm = w.Fsm;
                if (fsm == null || !fsm.isActiveAndEnabled || MidRoomChange()) return;
                if (!w.Run.Follows(seq, state, fsm.ActiveStateName)) return;

                bool starting = !w.Run.Started;
                w.Run.Entered(state, true);
                if (starting && HeroController.SilentInstance is { } hero) hero.RelinquishControl();
                CloseMessages();
                SetStateFollowing(fsm, state);
                SilksongCoopPlugin.LogInfo($"[Cutscene] '{w.Entry.Name}' follows another game's state '{state}' (seq {seq})");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] Follow error: {ex.Message}");
            }
        }

        /// <summary>Resets every run of this room (after release, or on a received run end).</summary>
        public static void ResetRuns()
        {
            for (int i = 0; i < WatchedList.Count; i++) WatchedList[i].Run.Reset();
        }

        /// <summary>Drops the attached FSM references of this room (its objects are unloading).</summary>
        public static void ResetWatchers()
        {
            StopScene();
        }

        private static Watched? FindWatched(string name)
        {
            for (int i = 0; i < WatchedList.Count; i++)
                if (string.Equals(WatchedList[i].Entry.Name, name, StringComparison.Ordinal)) return WatchedList[i];
            return null;
        }

        private static void SetStateFollowing(PlayMakerFSM fsm, string state)
        {
            _following = true;
            try
            {
                SetStateSafe(fsm, state);
            }
            finally
            {
                _following = false;
            }
        }

        /// <summary>Moves an FSM to a state with the helper method if present, else SetState.</summary>
        internal static void SetStateSafe(PlayMakerFSM fsm, string state)
        {
            if (fsm?.Fsm == null) return;
            try
            {
                if (ToggleSetStateAsUpdate(fsm, state)) return;
            }
            catch { /* fall through */ }

            try
            {
                fsm.Fsm.SetState(state);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] SetState({state}) failed: {ex.Message}");
            }
        }

        internal static bool ToggleSetStateAsUpdate(object target, string state)
        {
            try
            {
                var m = target.GetType().GetMethod("SetStateAsUpdate", BindingFlags.Public | BindingFlags.Instance);
                if (m == null) return false;
                m.Invoke(target, new object[] { state });
                return true;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>The state this game's FSM just left on its player's press, or null.</summary>
        private static string? PressLeft(PlayMakerFSM fsm)
        {
            try
            {
                var left = fsm.Fsm.PreviousActiveState;
                if (left == null) return null;
                var pressEvents = new List<string>();
                foreach (var action in left.Actions)
                {
                    if (action == null || !action.Enabled) continue;
                    var type = action.GetType();
                    if (!Contains(CutscenePress.ListenerTypes, type.Name)) continue;
                    foreach (var field in CutscenePress.PressFields)
                    {
                        var f = type.GetField(field, BindingFlags.Public | BindingFlags.Instance);
                        if (f != null && f.GetValue(action) is FsmEvent ev && ev.Name != null)
                            pressEvents.Add(ev.Name);
                    }
                }

                if (pressEvents.Count == 0) return null;
                var last = fsm.Fsm.LastTransition;
                return CutscenePress.IsPress(last?.EventName, pressEvents) ? left.Name : null;
            }
            catch
            {
                return null;
            }
        }

        private static bool Contains(IReadOnlyCollection<string> values, string name)
        {
            foreach (var v in values)
                if (string.Equals(v, name, StringComparison.Ordinal)) return true;
            return false;
        }

        private static bool MidRoomChange()
        {
            try { return HeroController.SilentInstance is { cState.transitioning: true }; }
            catch { return false; }
        }

        /// <summary>Closes any up message (a crest's, an item's, a skill's) as its own end would.</summary>
        public static void CloseMessages()
        {
            try
            {
                var msgs = UnityEngine.Object.FindObjectsByType<UIMsgProxy>(FindObjectsSortMode.None);
                for (int i = 0; i < msgs.Length; i++)
                {
                    var msg = msgs[i];
                    if (msg == null) continue;
                    try { msg.StopAllCoroutines(); } catch { /* ignore */ }
                    try { msg.SetIsInMsg(false); } catch { /* ignore */ }
                    try { HeroController.SilentInstance?.RemoveInputBlocker(msg); } catch { /* ignore */ }
                    try { msg.gameObject.SetActive(false); } catch { /* ignore */ }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] CloseMessages error: {ex.Message}");
            }
        }

        /// <summary>Gives the hero input back at the cutscene's release state if nothing else did.</summary>
        public static void ReleaseHero(CutsceneEntry entry, string at)
        {
            try
            {
                var hero = HeroController.SilentInstance;
                if (hero == null) return;
                if (hero.acceptingInput) return;
                if (hero.cState.transitioning || hero.cState.hazardRespawning || hero.cState.dead) return;
                hero.StartAnimationControl();
                hero.RegainControl();
                SilksongCoopPlugin.LogInfo($"[Cutscene] '{entry.Name}' gives the hero back at '{at}'");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] ReleaseHero error: {ex.Message}");
            }
        }

        /// <summary>The entry's FSM on the object at its path in this room, an active one first.</summary>
        internal static PlayMakerFSM? Find(CutsceneEntry entry)
        {
            try
            {
                string leaf = entry.ObjectName;
                var all = UnityEngine.Object.FindObjectsByType<PlayMakerFSM>(FindObjectsInactive.Include, FindObjectsSortMode.None);
                PlayMakerFSM? best = null;
                bool bestActive = false;
                for (int i = 0; i < all.Length; i++)
                {
                    var f = all[i];
                    if (f == null || f.gameObject == null || !string.Equals(f.FsmName, entry.Fsm, StringComparison.Ordinal)) continue;
                    if (!string.Equals(f.gameObject.name, leaf, StringComparison.Ordinal)) continue;
                    if (!string.Equals(PathOf(f.transform), entry.Object, StringComparison.Ordinal)) continue;
                    bool active = f.gameObject.activeInHierarchy;
                    if (best == null || (active && !bestActive))
                    {
                        best = f;
                        bestActive = active;
                        if (active) break;
                    }
                }

                if (best != null) return best;

                // Path fallback: the catalog path may use a different nesting than the live
                // scene (e.g. Bonetown's Weakness Scene). Match the leaf object and FSM names
                // in the active scene only.
                var activeScene = UnityEngine.SceneManagement.SceneManager.GetActiveScene();
                for (int i = 0; i < all.Length; i++)
                {
                    var f = all[i];
                    if (f == null || f.gameObject == null) continue;
                    if (f.gameObject.scene != activeScene) continue;
                    if (!string.Equals(f.FsmName, entry.Fsm, StringComparison.Ordinal)) continue;
                    if (!string.Equals(f.gameObject.name, leaf, StringComparison.Ordinal)) continue;
                    bool active = f.gameObject.activeInHierarchy;
                    if (best == null || (active && !bestActive))
                    {
                        best = f;
                        bestActive = active;
                        if (active) break;
                    }
                }

                return best;
            }
            catch
            {
                return null;
            }
        }

        internal static string PathOf(Transform t) => t.parent == null ? t.name : PathOf(t.parent) + "/" + t.name;

        /// <summary>
        /// Plays a ride's room-side effects (the state's register events and sound) and lets
        /// the ride's object leave at a leave state. Its FSM is never set to those states,
        /// because they would fade this game's screen, take its hero and change its room.
        /// </summary>
        public static void PlayRideEffects(CutsceneEntry entry, string state)
        {
            try
            {
                var w = FindWatched(entry.Name);
                var fsm = w?.Fsm ?? Find(entry);
                if (fsm == null) return;
                var told = FindState(fsm, state);
                if (told != null)
                {
                    foreach (var action in told.Actions)
                    {
                        if (action == null || !action.Enabled) continue;
                        var type = action.GetType();
                        if (type.Name == "SendEventToRegister")
                        {
                            var ev = type.GetField("eventName", BindingFlags.Public | BindingFlags.Instance);
                            var name = (ev?.GetValue(action) as FsmString)?.Value;
                            if (!string.IsNullOrEmpty(name))
                            {
                                try { EventRegister.SendEvent(name); } catch { /* ignore */ }
                            }
                        }
                        else if (type.Name == "PlayAudioEvent")
                        {
                            var clipField = type.GetField("audioClip", BindingFlags.Public | BindingFlags.Instance);
                            var clip = (clipField?.GetValue(action) as FsmObject)?.Value as AudioClip;
                            if (clip != null)
                            {
                                try
                                {
                                    new AudioEvent { Clip = clip, PitchMin = 1f, PitchMax = 1f, Volume = 1f }
                                        .SpawnAndPlayOneShot(fsm.transform.position);
                                }
                                catch { /* ignore */ }
                            }
                        }
                    }
                }

                if (RideRule.LeavesAt(entry, state))
                {
                    try { fsm.gameObject.SetActive(false); } catch { /* ignore */ }
                    SilksongCoopPlugin.LogInfo($"[Cutscene] Ride '{entry.Name}' left at '{state}' in this room");
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[Cutscene] Ride effects error: {ex.Message}");
            }
        }

        private static FsmState? FindState(PlayMakerFSM fsm, string name)
        {
            try
            {
                foreach (var s in fsm.FsmStates)
                    if (string.Equals(s.Name, name, StringComparison.Ordinal)) return s;
            }
            catch { /* ignore */ }
            return null;
        }
    }
}
