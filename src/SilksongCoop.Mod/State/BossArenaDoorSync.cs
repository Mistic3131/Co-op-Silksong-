using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Core.Progression;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    internal static class BossArenaDoorSync
    {
        private const float ScanIntervalSeconds = 0.35f;
        private const float WarnIntervalSeconds = 5f;

        private static FieldInfo? _completedField;
        private static FieldInfo? _startedField;
        private static bool _fieldsResolved;
        private static float _nextScanAt;
        private static float _nextWarnAt = -1000f;
        private static bool _warned;
        private static readonly HashSet<int> LoggedTargets = new HashSet<int>();

        private static void EnsureFields()
        {
            if (_fieldsResolved) return;
            _fieldsResolved = true;
            try
            {
                _completedField = AccessTools.Field(typeof(BattleScene), "completed");
                _startedField = AccessTools.Field(typeof(BattleScene), "started");
            }
            catch
            {
                _completedField = null;
                _startedField = null;
            }
        }

        internal static void ResetState()
        {
            _nextScanAt = 0f;
            _nextWarnAt = -1000f;
            _warned = false;
            LoggedTargets.Clear();
        }

        internal static void Tick()
        {
            try
            {
                float now = Time.unscaledTime;
                if (now < _nextScanAt) return;
                _nextScanAt = now + ScanIntervalSeconds;
                if (!PlayerData.HasInstance) return;
                var pd = PlayerData.instance;
                if (pd == null) return;

                BattleScene[]? scenes;
                try { scenes = UnityEngine.Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None); }
                catch { return; }
                if (scenes == null || scenes.Length == 0) return;

                string sceneName = SceneManager.GetActiveScene().name ?? string.Empty;
                for (int i = 0; i < scenes.Length; i++)
                {
                    var scene = scenes[i];
                    if (scene == null) continue;
                    try { ReconcileScene(scene, pd, sceneName); }
                    catch (Exception ex) { WarnThrottled($"[BossDoor] reconcile failed: {ex.Message}"); }
                }
            }
            catch (Exception ex)
            {
                WarnThrottled($"[BossDoor] tick failed: {ex.Message}");
            }
        }

        internal static void ReconcileNow(BattleScene? scene)
        {
            try
            {
                if (scene == null || !PlayerData.HasInstance) return;
                var pd = PlayerData.instance;
                if (pd == null) return;
                ReconcileScene(scene, pd, SceneManager.GetActiveScene().name ?? string.Empty);
            }
            catch (Exception ex)
            {
                WarnThrottled($"[BossDoor] immediate reconcile failed: {ex.Message}");
            }
        }

        internal static bool ShouldSuppressBattleStart(BattleScene? scene)
        {
            try
            {
                if (scene == null || !PlayerData.HasInstance) return false;
                var pd = PlayerData.instance;
                if (pd == null) return false;
                EnsureFields();
                if (ReadCompleted(scene)) return true;
                return ReconcileScene(scene, pd, SceneManager.GetActiveScene().name ?? string.Empty);
            }
            catch
            {
                return false;
            }
        }

        private static bool ReconcileScene(BattleScene scene, PlayerData pd, string sceneName)
        {
            if (scene == null) return false;
            bool acted = false;

            DeactivateIfPlayerdataTrue[]? deact = null;
            try { deact = scene.GetComponentsInChildren<DeactivateIfPlayerdataTrue>(true); }
            catch { deact = null; }
            if (deact != null)
            {
                for (int i = 0; i < deact.Length; i++)
                {
                    var component = deact[i];
                    if (component == null) continue;
                    string flag = component.boolName;
                    if (string.IsNullOrEmpty(flag)) continue;
                    if (!SafeGetBool(pd, flag)) continue;

                    GameObject target = component.objectToDeactivate != null
                        ? component.objectToDeactivate
                        : component.gameObject;
                    if (target == null) continue;
                    acted = true;
                    if (!target.activeSelf) continue;
                    int id = target.GetInstanceID();
                    if (LoggedTargets.Contains(id)) continue;
                    try
                    {
                        using (RemoteApplyScope.Begin())
                        {
                            target.SetActive(false);
                        }
                        LoggedTargets.Add(id);
                        SilksongCoopPlugin.LogInfo(
                            $"[BossDoor] scene='{sceneName}' flag '{flag}' is true -> deactivated '{target.name}' (DeactivateIfPlayerdataTrue), arena gate opened");
                    }
                    catch (Exception ex)
                    {
                        WarnThrottled($"[BossDoor] deactivate failed: {ex.Message}");
                    }
                }
            }
            if (acted) return true;

            EnsureFields();
            if (ReadCompleted(scene)) return false;

            string? hitFlag = null;
            string? mainFlag = scene.setPDBoolOnEnd;
            string? extraFlag = scene.setExtraPDBoolOnEnd;
            if (!string.IsNullOrEmpty(mainFlag) && SharedBossDefeatPolicy.IsAllowed(mainFlag) && SafeGetBool(pd, mainFlag!))
                hitFlag = mainFlag;
            else if (!string.IsNullOrEmpty(extraFlag) && SharedBossDefeatPolicy.IsAllowed(extraFlag) && SafeGetBool(pd, extraFlag!))
                hitFlag = extraFlag;
            if (hitFlag == null) return false;

            return CompleteBattleScene(scene, hitFlag, sceneName);
        }

        private static bool CompleteBattleScene(BattleScene scene, string flag, string sceneName)
        {
            try
            {
                using (RemoteApplyScope.Begin())
                {
                    try { _completedField?.SetValue(scene, true); } catch { }
                    try { _startedField?.SetValue(scene, false); } catch { }
                    try
                    {
                        var box = scene.GetComponent<BoxCollider2D>();
                        if (box != null) box.enabled = false;
                        var poly = scene.GetComponent<PolygonCollider2D>();
                        if (poly != null) poly.enabled = false;
                    }
                    catch { }
                    try { scene.BattleCompleted(); }
                    catch (Exception ex) { WarnThrottled($"[BossDoor] BattleCompleted failed: {ex.Message}"); }
                    try
                    {
                        if (scene.isActiveAndEnabled) scene.StartCoroutine(scene.CheckCompletion());
                    }
                    catch { }
                }
                SilksongCoopPlugin.LogInfo(
                    $"[BossDoor] scene='{sceneName}' boss flag '{flag}' is true -> BattleScene completed, gates opened (BG QUICK OPEN)");
                return true;
            }
            catch (Exception ex)
            {
                WarnThrottled($"[BossDoor] complete BattleScene failed: {ex.Message}");
                return false;
            }
        }

        private static bool SafeGetBool(PlayerData pd, string flag)
        {
            try { return pd.GetBool(flag); }
            catch { return false; }
        }

        private static bool ReadCompleted(BattleScene scene)
        {
            try
            {
                return _completedField != null &&
                       _completedField.GetValue(scene) is bool value && value;
            }
            catch
            {
                return false;
            }
        }

        private static void WarnThrottled(string message)
        {
            float now = Time.unscaledTime;
            if (now < _nextWarnAt) return;
            _nextWarnAt = now + WarnIntervalSeconds;
            if (!_warned)
            {
                _warned = true;
                SilksongCoopPlugin.LogWarn(message);
            }
        }
    }
}
