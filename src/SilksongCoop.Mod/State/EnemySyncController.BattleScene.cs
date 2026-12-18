using System;
using System.Buffers;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    public partial class EnemySyncController
    {
        #region BattleScene (arena) sync

        private const float BattleSceneSyncIntervalSeconds = 0.4f;
        private const float BattleSceneHeartbeatSeconds = 2f;
        private const float BattleSceneWarnIntervalSeconds = 2f;

        private struct BattleSceneLastSent
        {
            public byte Flags;
            public int Wave;
            public int Enemies;
            public int ToNext;
            public float At;
        }

        private readonly Dictionary<ulong, BattleSceneLastSent> _battleSceneLastSent =
            new Dictionary<ulong, BattleSceneLastSent>();
        private float _nextBattleSceneSyncAt;
        private float _nextBattleSceneSyncWarnAt = -1000f;

        private static FieldInfo? _battleSceneStartedField;
        private static FieldInfo? _battleSceneCompletedField;
        private static bool _battleSceneFieldsResolved;

        private static void EnsureBattleSceneFields()
        {
            if (_battleSceneFieldsResolved) return;
            _battleSceneFieldsResolved = true;
            try
            {
                _battleSceneStartedField = AccessTools.Field(typeof(BattleScene), "started");
                _battleSceneCompletedField = AccessTools.Field(typeof(BattleScene), "completed");
            }
            catch
            {
                _battleSceneStartedField = null;
                _battleSceneCompletedField = null;
            }
        }

        private static bool ReadPrivateBool(BattleScene scene, FieldInfo? field)
        {
            if (scene == null || field == null) return false;
            try
            {
                return field.GetValue(scene) is bool value && value;
            }
            catch
            {
                return false;
            }
        }

        private void WarnBattleSceneSyncThrottled(string message)
        {
            float now = Time.unscaledTime;
            if (now < _nextBattleSceneSyncWarnAt) return;
            _nextBattleSceneSyncWarnAt = now + BattleSceneWarnIntervalSeconds;
            SilksongCoopPlugin.LogWarn(message);
        }

        /// <summary>
        /// Called every frame from Update() while a session is connected. On the host it
        /// periodically broadcasts the state of active BattleScene arenas in the current
        /// scene so guests see the same wave/enemy counters and the battle end.
        /// </summary>
        public void UpdateBattleSceneSync()
        {
            try
            {
                BossArenaDoorSync.Tick();
                if (_plugin?.SessionState?.IsHost != true) return;

                float now = Time.unscaledTime;
                if (now < _nextBattleSceneSyncAt) return;
                _nextBattleSceneSyncAt = now + BattleSceneSyncIntervalSeconds;

                var scenes = UnityEngine.Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None);
                if (scenes == null || scenes.Length == 0) return;

                string sceneName = SceneManager.GetActiveScene().name;
                if (sceneName == null) sceneName = string.Empty;

                EnsureBattleSceneFields();

                for (int i = 0; i < scenes.Length; i++)
                {
                    var scene = scenes[i];
                    if (scene == null) continue;

                    ulong key = WorldObjectKey.ComputeFresh(scene.transform);
                    if (key == 0) continue;

                    bool started = ReadPrivateBool(scene, _battleSceneStartedField);
                    bool completed = ReadPrivateBool(scene, _battleSceneCompletedField);

                    // An idle arena that never ran (or was already finished in a prior visit)
                    // has nothing to report.
                    if (!started && !completed) continue;

                    byte flags = (byte)((started ? BattleSceneSyncPacket.FlagStarted : 0) |
                                        (completed ? BattleSceneSyncPacket.FlagCompleted : 0));
                    int wave = scene.currentWave;
                    int enemies = scene.currentEnemies;
                    int toNext = scene.enemiesToNext;

                    bool changed = true;
                    if (_battleSceneLastSent.TryGetValue(key, out var last))
                    {
                        changed = last.Flags != flags || last.Wave != wave ||
                                  last.Enemies != enemies || last.ToNext != toNext;
                        if (!changed)
                        {
                            // Heartbeat keeps the state fresh while the fight is running; a
                            // completed arena is static, so it is not resent.
                            if ((flags & BattleSceneSyncPacket.FlagCompleted) != 0) continue;
                            if (now - last.At < BattleSceneHeartbeatSeconds) continue;
                        }
                    }

                    var packet = new BattleSceneSyncPacket
                    {
                        Header = new PacketHeader(PacketType.BattleSceneSync, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                        BattleKey = key,
                        SceneName = sceneName,
                        Flags = flags,
                        CurrentWave = wave,
                        CurrentEnemies = enemies,
                        EnemiesToNext = toNext
                    };

                    bool sent = false;
                    byte[] buffer = ArrayPool<byte>.Shared.Rent(256);
                    try
                    {
                        var writer = new PacketWriter(buffer);
                        packet.Serialize(ref writer);
                        sent = SendBuffer(buffer, writer.Position);
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
                    }

                    if (!sent) continue;

                    _battleSceneLastSent[key] = new BattleSceneLastSent
                    {
                        Flags = flags,
                        Wave = wave,
                        Enemies = enemies,
                        ToNext = toNext,
                        At = now
                    };
                    SyncDiagnostics.BattleSnapshotsSent++;
                    if (changed)
                    {
                        SyncDiagnostics.Note(
                            $"[BattleScene] sent state key={key} scene='{sceneName}' flags={flags} wave={wave} enemies={enemies} toNext={toNext}");
                    }
                }
            }
            catch (Exception ex)
            {
                WarnBattleSceneSyncThrottled($"[BattleSceneSync] UpdateBattleSceneSync failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Called on the guest when a host BattleScene snapshot arrives. Applies the
        /// authoritative counters and ends the local battle when the host completed it.
        /// </summary>
        public void ApplyRemoteBattleSceneSync(BattleSceneSyncPacket packet, NetworkPeerId sender)
        {
            try
            {
                var session = _plugin?.SessionState;
                if (session?.IsConnected != true || session.IsHost == true) return;

                string active = SceneManager.GetActiveScene().name ?? string.Empty;
                if (!string.Equals(packet.SceneName ?? string.Empty, active, StringComparison.Ordinal)) return;
                if (packet.BattleKey == 0) return;

                BattleScene? target = null;
                var scenes = UnityEngine.Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None);
                if (scenes != null)
                {
                    for (int i = 0; i < scenes.Length; i++)
                    {
                        var b = scenes[i];
                        if (b == null) continue;
                        ulong key;
                        try { key = WorldObjectKey.ComputeFresh(b.transform); }
                        catch { key = 0; }
                        if (key == packet.BattleKey)
                        {
                            target = b;
                            break;
                        }
                    }
                }
                if (target == null) return;

                EnsureBattleSceneFields();
                bool localCompleted = ReadPrivateBool(target, _battleSceneCompletedField);

                bool hostStarted = (packet.Flags & BattleSceneSyncPacket.FlagStarted) != 0;
                bool hostCompleted = (packet.Flags & BattleSceneSyncPacket.FlagCompleted) != 0;

                if (hostCompleted && !localCompleted)
                {
                    target.DoEndBattle();
                    SyncDiagnostics.BattleSnapshotsApplied++;
                    SyncDiagnostics.Note("[BattleScene] host completed battle -> DoEndBattle()");
                    return;
                }

                if (hostStarted && !localCompleted)
                {
                    // Only the public counters are mirrored; the private started flag and the
                    // wave coroutines are left alone so the local DecrementEnemy/WaveEnd flow
                    // does not restart waves.
                    int newWave = Math.Max(0, packet.CurrentWave);
                    int newEnemies = Math.Max(0, packet.CurrentEnemies);
                    int newToNext = Math.Max(0, packet.EnemiesToNext);
                    bool changed = target.currentWave != newWave ||
                                   target.currentEnemies != newEnemies ||
                                   target.enemiesToNext != newToNext;
                    if (!changed) return;

                    target.currentWave = newWave;
                    target.currentEnemies = newEnemies;
                    target.enemiesToNext = newToNext;
                    SyncDiagnostics.BattleSnapshotsApplied++;
                    SyncDiagnostics.Note(
                        $"[BattleScene] applied state key={packet.BattleKey} flags={packet.Flags} wave={newWave} enemies={newEnemies} toNext={newToNext}");
                }
            }
            catch (Exception ex)
            {
                WarnBattleSceneSyncThrottled($"[BattleSceneSync] ApplyRemoteBattleSceneSync failed: {ex.Message}");
            }
        }

        private void ClearBattleSceneSyncState()
        {
            _battleSceneLastSent.Clear();
            _nextBattleSceneSyncAt = 0f;
        }

        #endregion
    }
}
