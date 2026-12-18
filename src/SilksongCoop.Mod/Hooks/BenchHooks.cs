using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using HutongGames.PlayMaker;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using SilksongCoop.Mod.State;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.Hooks
{
    /// <summary>
    /// Synchronizes paid Bell Benches (the <c>BellBench</c> raised by the Bellway toll
    /// machine for rosaries). The game persists a bought bench as a <c>PersistentBoolItem</c>
    /// record (<c>SceneData.PersistentBools</c>) whose FSM bool "Activated" drives the
    /// toll machine's "Init" -> ACTIVATED -> Disabled path (BellBench.Opened()/Open()).
    /// The existing world sync already transports that record through the generic
    /// <c>PersistentState</c> packet; this hook adds what was missing:
    ///   * local unlock is broadcast even if the generic SaveState postfix misses it;
    ///   * a remote record is applied to the bench immediately, including when the
    ///     receiver's item has no loaded value yet (first visit) or its FSM already left
    ///     the "Init" state - simply flipping the FSM bool did not open the bench;
    ///   * unlocking is monotonic: a stale "false" from a peer never locks a bought bench;
    ///   * unlocks learned while the room is not loaded are kept in memory and applied as
    ///     soon as the player enters the room (late join / repeated entry).
    /// </summary>
    public static class BenchHooks
    {
        private const float ScanIntervalSeconds = 0.5f;

        private static bool _installed;
        private static bool _busy;
        private static float _nextScanAt;
        private static readonly BellBenchUnlockRegistry Registry = new BellBenchUnlockRegistry();
        private static readonly SaveScopeTracker SaveScope = new SaveScopeTracker();
        private static readonly HashSet<string> LoggedScenes = new HashSet<string>(StringComparer.Ordinal);

        private static FieldInfo? _benchIsActivatedField;
        private static FieldInfo? _benchStartWorkingPersistentField;
        private static FieldInfo? _benchTollMachineField;

        internal static void Install(Harmony harmony)
        {
            if (_installed) return;
            try
            {
                _benchIsActivatedField = AccessTools.Field(typeof(BellBench), "isActivated");
                _benchStartWorkingPersistentField = AccessTools.Field(typeof(BellBench), "startWorkingPersistent");
                _benchTollMachineField = AccessTools.Field(typeof(BellBench), "tollMachine");

                Patch(harmony, typeof(BellBench), nameof(BellBench.Opened), Type.EmptyTypes,
                    postfix: nameof(PostfixBellBenchOpened));
                Patch(harmony, typeof(BellBench), nameof(BellBench.Open), Type.EmptyTypes,
                    postfix: nameof(PostfixBellBenchOpened));
                Patch(harmony, typeof(BellBench), "Start", Type.EmptyTypes,
                    postfix: nameof(PostfixBellBenchStart));

                var apply = AccessTools.Method(typeof(EnemySyncController), nameof(EnemySyncController.ApplyRemotePersistentState),
                    new[] { typeof(PersistentStatePacket) });
                if (apply != null)
                {
                    harmony.Patch(apply,
                        prefix: new HarmonyMethod(typeof(BenchHooks), nameof(PrefixApplyRemotePersistentState)),
                        postfix: new HarmonyMethod(typeof(BenchHooks), nameof(PostfixApplyRemotePersistentState)));
                }
                else
                {
                    SilksongCoopPlugin.LogWarn("[BenchSync] ApplyRemotePersistentState not found; remote bench apply uses generic path only");
                }

                EnsureTicker();
                _installed = true;
                SilksongCoopPlugin.LogInfo("[BenchSync] Bell bench hooks installed");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BenchSync] install failed: {ex.Message}");
            }
        }

        private static void Patch(Harmony harmony, Type type, string methodName, Type[]? parameters, string postfix)
        {
            var target = AccessTools.Method(type, methodName, parameters);
            if (target == null)
            {
                SilksongCoopPlugin.LogWarn($"[BenchSync] {type.Name}.{methodName} not found");
                return;
            }
            harmony.Patch(target, postfix: new HarmonyMethod(typeof(BenchHooks), postfix));
        }

        private static void EnsureTicker()
        {
            var plugin = SilksongCoopPlugin.Instance;
            if (plugin == null) return;
            var host = plugin.gameObject;
            if (host == null) return;
            if (host.GetComponent<BellBenchTicker>() == null)
                host.AddComponent<BellBenchTicker>();
        }

        // ---- local unlock capture ----

        public static void PostfixBellBenchOpened(BellBench __instance)
        {
            try
            {
                if (__instance == null || RemoteApplyScope.IsActive) return;
                var item = ResolvePersistentItem(__instance);
                if (item == null) return;
                if (!TryGetItemKey(item, out ulong key, out string scene, out string id)) return;

                Registry.LearnUnlocked(key);
                if (!IsPersistentTrue(item, scene, id))
                {
                    using (RemoteApplyScope.Begin())
                    {
                        PersistItemTrue(item, scene, id);
                    }
                }
                BroadcastUnlock(scene, id);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BenchSync] Opened hook failed: {ex.Message}");
            }
        }

        public static void PostfixBellBenchStart()
        {
            _nextScanAt = 0f;
        }

        // ---- remote unlock capture ----

        public static bool PrefixApplyRemotePersistentState(PersistentStatePacket packet)
        {
            try
            {
                if (packet.ItemKey == 0) return true;

                if (BellBenchUnlockPolicy.IsLockPacket(packet.ValueType, packet.Value))
                {
                    if (BellBenchUnlockPolicy.ShouldIgnoreRemoteLock(packet.ValueType, packet.Value, packet.ItemKey,
                            Registry.IsUnlocked(packet.ItemKey)))
                        return false;
                    if (HasUnlockedBenchInCurrentScene(packet.ItemKey))
                    {
                        Registry.LearnUnlocked(packet.ItemKey);
                        return false;
                    }
                    return true;
                }

                if (!BellBenchUnlockPolicy.IsUnlockPacket(packet.ValueType, packet.Value)) return true;

                Registry.LearnUnlocked(packet.ItemKey);
                // Apply before the generic handler so the item is already true when it runs:
                // the generic code then records the revision and (on the host) relays the
                // unlock to other peers, and the first-visit HasLoadedValue=false case works.
                ApplyRemoteUnlockInCurrentScene(packet.ItemKey);
                return true;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BenchSync] Remote persistent prefix failed: {ex.Message}");
                return true;
            }
        }

        public static void PostfixApplyRemotePersistentState(PersistentStatePacket packet)
        {
            try
            {
                if (!BellBenchUnlockPolicy.IsUnlockPacket(packet.ValueType, packet.Value)) return;
                Registry.LearnUnlocked(packet.ItemKey);
                ApplyRemoteUnlockInCurrentScene(packet.ItemKey);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BenchSync] Remote persistent postfix failed: {ex.Message}");
            }
        }

        private static void ApplyRemoteUnlockInCurrentScene(ulong key)
        {
            if (_busy || key == 0UL) return;
            BellBench[] benches;
            try
            {
                benches = UnityEngine.Object.FindObjectsByType<BellBench>(
                    FindObjectsInactive.Include, FindObjectsSortMode.None);
            }
            catch
            {
                return;
            }

            for (int i = 0; i < benches.Length; i++)
            {
                var bench = benches[i];
                if (bench == null) continue;
                var item = ResolvePersistentItem(bench);
                if (item == null) continue;
                if (!TryGetItemKey(item, out ulong localKey, out string scene, out string id)) continue;
                if (localKey != key) continue;

                if (ReadIsActivated(bench) && IsPersistentTrue(item, scene, id))
                {
                    Registry.LearnUnlocked(key);
                    continue;
                }
                ApplyUnlock(bench, item, key, scene, id, broadcast: false);
            }
        }

        private static bool HasUnlockedBenchInCurrentScene(ulong key)
        {
            BellBench[] benches;
            try
            {
                benches = UnityEngine.Object.FindObjectsByType<BellBench>(
                    FindObjectsInactive.Include, FindObjectsSortMode.None);
            }
            catch
            {
                return false;
            }

            for (int i = 0; i < benches.Length; i++)
            {
                var bench = benches[i];
                if (bench == null) continue;
                var item = ResolvePersistentItem(bench);
                if (item == null) continue;
                if (!TryGetItemKey(item, out ulong localKey, out string scene, out string id)) continue;
                if (localKey != key) continue;
                if (ReadIsActivated(bench) || IsPersistentTrue(item, scene, id)) return true;
            }
            return false;
        }

        // ---- periodic scene reconciliation ----

        internal static void Tick()
        {
            if (!_installed) return;
            float now = Time.unscaledTime;
            if (now < _nextScanAt) return;
            _nextScanAt = now + ScanIntervalSeconds;

            try
            {
                ObserveSaveScope();

                var activeScene = SceneManager.GetActiveScene();
                string sceneName = activeScene.name;
                if (IsNonGameplayScene(sceneName)) return;
                if (GameManager.instance == null || !PlayerData.HasInstance) return;

                BellBench[] benches;
                try
                {
                    benches = UnityEngine.Object.FindObjectsByType<BellBench>(
                        FindObjectsInactive.Include, FindObjectsSortMode.None);
                }
                catch
                {
                    return;
                }

                for (int i = 0; i < benches.Length; i++)
                {
                    var bench = benches[i];
                    if (bench == null) continue;
                    if (bench.gameObject.scene.handle != activeScene.handle) continue;
                    ProcessBench(bench, sceneName);
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BenchSync] Tick failed: {ex.Message}");
            }
        }

        private static void ObserveSaveScope()
        {
            var gm = GameManager.instance;
            if (gm == null) return;
            int profileId = 0;
            try { profileId = gm.profileID; } catch { }
            object? pd = PlayerData.HasInstance ? PlayerData.instance : null;
            if (SaveScope.Observe(profileId, pd))
            {
                Registry.Clear();
                SilksongCoopPlugin.LogInfo("[BenchSync] Save scope changed; cleared bell bench unlock cache");
            }
        }

        private static bool IsNonGameplayScene(string sceneName)
        {
            if (string.IsNullOrEmpty(sceneName)) return true;
            return sceneName == "Menu_Title" ||
                   sceneName == "Title_Screens" ||
                   sceneName == "Quit_To_Menu" ||
                   sceneName.StartsWith("Opening", StringComparison.OrdinalIgnoreCase) ||
                   sceneName.StartsWith("End_", StringComparison.OrdinalIgnoreCase) ||
                   sceneName == "PermaDeath";
        }

        private static void ProcessBench(BellBench bench, string activeSceneName)
        {
            var item = ResolvePersistentItem(bench);
            if (item == null)
            {
                if (LoggedScenes.Add(activeSceneName) && LoggedScenes.Count <= 32)
                    SilksongCoopPlugin.LogWarn($"[BenchSync] BellBench in '{activeSceneName}' has no resolvable PersistentBoolItem");
                return;
            }
            if (!TryGetItemKey(item, out ulong key, out string scene, out string id)) return;

            bool activated = ReadIsActivated(bench);
            bool saved = IsPersistentTrue(item, scene, id);
            bool known = Registry.IsUnlocked(key);

            if (activated && saved)
            {
                if (Registry.LearnUnlocked(key)) BroadcastUnlock(scene, id);
                return;
            }

            bool shouldPersist = BellBenchUnlockPolicy.NeedsPersistentRecord(activated, saved, known);
            if (!BellBenchUnlockPolicy.ShouldOpenLocalBench(activated, saved, known) && !shouldPersist) return;

            bool firstLearn = Registry.LearnUnlocked(key);
            bool localOrigin = (activated || saved) && firstLearn;
            ApplyUnlock(bench, item, key, scene, id, broadcast: localOrigin);
        }

        // ---- applying the unlock ----

        private static void ApplyUnlock(BellBench bench, PersistentBoolItem item, ulong key,
            string scene, string id, bool broadcast)
        {
            if (_busy) return;
            _busy = true;
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    PersistItemTrue(item, scene, id);
                    TriggerActivationFsm(bench);
                    if (!ReadIsActivated(bench))
                    {
                        try { bench.Opened(); }
                        catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[BenchSync] BellBench.Opened failed: {ex.Message}"); }
                    }
                }
                Registry.LearnUnlocked(key);
            }
            finally
            {
                _busy = false;
            }

            if (broadcast) BroadcastUnlock(scene, id);
        }

        private static void PersistItemTrue(PersistentBoolItem item, string scene, string id)
        {
            try
            {
                PersistentItem<bool> baseItem = item;
                if (!item.HasLoadedValue || !IsSceneRecordTrue(scene, id) || !baseItem.GetCurrentValue())
                {
                    baseItem.SetValueOverride(true);
                    baseItem.SaveState();
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BenchSync] Failed persisting bell bench item: {ex.Message}");
            }
        }

        /// <summary>
        /// Replays the game's own load-time activation path on the toll machine FSM: with
        /// "Activated" true the "Init" state goes through ACTIVATED/Disabled, which calls
        /// BellBench.Opened()/Open() and retracts the toll machine. Works even when the FSM
        /// was already sitting in Inert/Prompt (where flipping the bool alone did nothing).
        /// </summary>
        private static void TriggerActivationFsm(BellBench bench)
        {
            var fsm = FindActivationFsm(bench);
            if (fsm == null) return;
            try
            {
                var activatedVar = fsm.FsmVariables?.FindFsmBool("Activated");
                if (activatedVar != null) activatedVar.Value = true;

                var fsmData = fsm.Fsm;
                if (fsmData == null) return;
                if (fsmData.HasState("Init"))
                {
                    try { fsmData.SetState("Init"); }
                    catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[BenchSync] FSM SetState(Init) failed: {ex.Message}"); }
                }
                if (!ReadIsActivated(bench))
                {
                    try { fsm.SendEvent("ACTIVATED"); }
                    catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[BenchSync] FSM event ACTIVATED failed: {ex.Message}"); }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BenchSync] Activation FSM failed: {ex.Message}");
            }
        }

        private static void BroadcastUnlock(string scene, string id)
        {
            try
            {
                SilksongCoopPlugin.Instance?.EnemySync?.OnLocalPersistentState(
                    scene, id, PersistentValueType.Bool, 1);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BenchSync] Broadcast failed: {ex.Message}");
            }
        }

        // ---- game object resolution ----

        private static bool ReadIsActivated(BellBench bench)
        {
            try
            {
                return _benchIsActivatedField?.GetValue(bench) is bool value && value;
            }
            catch
            {
                return false;
            }
        }

        private static PlayMakerFSM? FindActivationFsm(BellBench bench)
        {
            var roots = new List<GameObject>(2);
            try
            {
                if (_benchTollMachineField?.GetValue(bench) is GameObject toll && toll != null)
                    roots.Add(toll);
            }
            catch { }
            if (bench.gameObject != null) roots.Add(bench.gameObject);

            PlayMakerFSM? fallback = null;
            var seen = new HashSet<int>();
            for (int r = 0; r < roots.Count; r++)
            {
                var root = roots[r];
                if (root == null || !seen.Add(root.GetInstanceID())) continue;
                PlayMakerFSM[] fsms;
                try { fsms = root.GetComponentsInChildren<PlayMakerFSM>(true); }
                catch { continue; }
                for (int i = 0; i < fsms.Length; i++)
                {
                    var fsm = fsms[i];
                    if (fsm == null || fsm.Fsm == null || fsm.FsmVariables == null) continue;
                    try
                    {
                        if (fsm.FsmVariables.FindFsmBool("Activated") == null) continue;
                        if (LooksLikeTollMachineFsm(fsm.Fsm)) return fsm;
                        fallback ??= fsm;
                    }
                    catch { }
                }
            }
            return fallback;
        }

        private static bool LooksLikeTollMachineFsm(Fsm fsm)
        {
            try
            {
                if (fsm.HasState("Init") && (fsm.HasState("Disabled") || fsm.HasState("Retract Animation"))) return true;
                if (fsm.Variables != null &&
                    (fsm.Variables.FindFsmBool("Activated") != null && fsm.Variables.FindFsmString("PD Bool Set When Unlocked") != null))
                    return true;
                if (fsm.Variables != null && fsm.Variables.FindFsmBool("Activated") != null && fsm.HasState("Prompt")) return true;
            }
            catch { }
            return false;
        }

        private static PersistentBoolItem? ResolvePersistentItem(BellBench bench)
        {
            if (bench == null) return null;

            var fsm = FindActivationFsm(bench);
            if (fsm != null)
            {
                var fromFsm = fsm.GetComponent<PersistentBoolItem>();
                if (fromFsm == null) fromFsm = fsm.GetComponentInChildren<PersistentBoolItem>(true);
                if (fromFsm != null) return fromFsm;
            }

            try
            {
                if (_benchStartWorkingPersistentField?.GetValue(bench) is PersistentBoolItem startWorking && startWorking != null)
                    return startWorking;
            }
            catch { }

            try
            {
                if (_benchTollMachineField?.GetValue(bench) is GameObject toll && toll != null)
                {
                    var fromToll = toll.GetComponent<PersistentBoolItem>();
                    if (fromToll == null) fromToll = toll.GetComponentInChildren<PersistentBoolItem>(true);
                    if (fromToll != null) return fromToll;
                }
            }
            catch { }

            var own = bench.GetComponent<PersistentBoolItem>();
            if (own == null) own = bench.GetComponentInChildren<PersistentBoolItem>(true);
            return own;
        }

        private static bool TryGetItemKey(PersistentBoolItem item, out ulong key, out string scene, out string id)
        {
            key = 0;
            scene = string.Empty;
            id = string.Empty;
            if (item == null) return false;
            try
            {
                scene = item.GetSceneName() ?? string.Empty;
                if (string.IsNullOrEmpty(scene) && item.gameObject != null)
                    scene = GameManager.GetBaseSceneName(item.gameObject.scene.name) ?? string.Empty;
                id = item.GetId() ?? string.Empty;
                if (string.IsNullOrEmpty(id) && item.gameObject != null)
                    id = item.gameObject.name;
                if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(id)) return false;
                key = BellBenchUnlockPolicy.ComputeKey(scene, id);
                return key != 0UL;
            }
            catch
            {
                return false;
            }
        }

        private static bool IsPersistentTrue(PersistentBoolItem item, string scene, string id)
        {
            if (IsSceneRecordTrue(scene, id)) return true;
            try
            {
                PersistentItem<bool> baseItem = item;
                return item.HasLoadedValue && baseItem.GetCurrentValue();
            }
            catch
            {
                return false;
            }
        }

        private static bool IsSceneRecordTrue(string scene, string id)
        {
            if (string.IsNullOrEmpty(scene) || string.IsNullOrEmpty(id)) return false;
            try
            {
                var sd = SceneData.instance;
                return sd != null && sd.PersistentBools.TryGetValue(scene, id, out var data) &&
                       data != null && data.Value;
            }
            catch
            {
                return false;
            }
        }
    }

    public sealed class BellBenchTicker : MonoBehaviour
    {
        private void Update()
        {
            BenchHooks.Tick();
        }
    }
}
