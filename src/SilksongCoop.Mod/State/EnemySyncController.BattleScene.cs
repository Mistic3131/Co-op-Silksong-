using System;
using System.Buffers;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using SilksongCoop.Core.Coop;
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

        private const float WaveArenaLookIntervalSeconds = 0.2f;
        private const float ArenaStartRequestSeconds = 4f;
        private const float GuestStartNotifyIntervalSeconds = 1f;

        private readonly Dictionary<ulong, BattleSceneLastSent> _battleSceneLastSent =
            new Dictionary<ulong, BattleSceneLastSent>();
        private float _nextBattleSceneSyncAt;
        private float _nextBattleSceneSyncWarnAt = -1000f;

        // BattleScene instance id -> unscaled time of the last allowed StartBattle call (local game
        // walk-in, hold release or host-synced start). Used to avoid launching DoStartBattle twice
        // during its battleStartPause and to broadcast the start to the peer right away.
        private readonly Dictionary<int, float> _battleSceneStartRequestedAt =
            new Dictionary<int, float>();
        private float _nextGuestStartNotifyAt;
        private bool _battleSceneStartBroadcastPending;

        // Wave-arena following (guest side): host's wave per arena path, this game's kicked wave per
        // instance, and the host's win/completion flags for the arena.
        private readonly Dictionary<string, int> _hostArenaWave = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly Dictionary<int, WaveArenaProgress> _waveArenaProgress = new Dictionary<int, WaveArenaProgress>();
        private readonly Dictionary<int, WaveArenaHostFlags> _hostArenaFlags = new Dictionary<int, WaveArenaHostFlags>();
        private float _nextWaveArenaLookAt;
        private string _waveArenaRoom = string.Empty;

        private sealed class WaveArenaProgress
        {
            public int Kicked = -1;
            public int PendingWave = -1;
            public float PendingUntil;
        }

        private struct WaveArenaHostFlags
        {
            public bool Won;
            public bool Completed;
            public float At;
        }

        private static MethodInfo? _battleSceneStartWaveMethod;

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

        /// <summary>Records that the game allowed a local <c>BattleScene.StartBattle</c> for this arena.</summary>
        internal void NoteLocalBattleSceneStartRequested(BattleScene? scene)
        {
            if (scene == null) return;
            try { _battleSceneStartRequestedAt[scene.GetInstanceID()] = Time.unscaledTime; }
            catch { }
            // Broadcast the start on the very next frame instead of waiting for the 0.4 s
            // snapshot throttle, so both arenas run the battleStartPause together and the
            // guest is not still spawning wave 0 while the host is already killing it.
            _battleSceneStartBroadcastPending = true;
            _nextGuestStartNotifyAt = 0f;
        }

        /// <summary>
        /// True while a local <c>StartBattle</c> is already running (the private <c>started</c> flag is set
        /// only after <c>battleStartPause</c>, so an unguarded second call would launch a duplicate wave 0).
        /// </summary>
        internal bool IsBattleSceneStartInProgress(BattleScene? scene)
        {
            if (scene == null) return false;
            EnsureBattleSceneFields();
            if (ReadPrivateBool(scene, _battleSceneStartedField)) return true;
            return IsBattleSceneStartPending(scene, Time.unscaledTime);
        }

        private bool IsBattleSceneStartPending(BattleScene? scene, float now)
        {
            if (scene == null) return false;
            int id;
            try { id = scene.GetInstanceID(); }
            catch { return false; }
            if (!_battleSceneStartRequestedAt.TryGetValue(id, out float at)) return false;
            if (now - at <= ArenaStartRequestSeconds) return true;
            _battleSceneStartRequestedAt.Remove(id);
            return false;
        }

        private bool TryStartArenaFromHost(BattleScene? battle, float now)
        {
            if (battle == null) return false;
            EnsureBattleSceneFields();
            if (ReadPrivateBool(battle, _battleSceneStartedField)) return false;
            if (IsBattleSceneStartPending(battle, now)) return false;
            if (!LocalHeroCanStartArena(battle)) return false;
            BossCoopService.StartBattleFromHostSync(battle);
            try { _battleSceneStartRequestedAt[battle.GetInstanceID()] = now; }
            catch { }
            return true;
        }

        private void EnsureWaveArenaRoom(string room)
        {
            string normalized = room ?? string.Empty;
            if (string.Equals(normalized, _waveArenaRoom, StringComparison.Ordinal)) return;
            _waveArenaRoom = normalized;
            _hostArenaWave.Clear();
            _waveArenaProgress.Clear();
            _hostArenaFlags.Clear();
            _nextGuestStartNotifyAt = 0f;
            if (_battleSceneStartRequestedAt.Count > 0)
            {
                float now = Time.unscaledTime;
                List<int>? expired = null;
                foreach (var pair in _battleSceneStartRequestedAt)
                {
                    if (now - pair.Value > ArenaStartRequestSeconds) (expired ??= new List<int>()).Add(pair.Key);
                }
                if (expired != null)
                {
                    for (int i = 0; i < expired.Count; i++) _battleSceneStartRequestedAt.Remove(expired[i]);
                }
            }
        }

        private bool SendBattleSceneSync(BattleSceneSyncPacket packet)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(256);
            try
            {
                var writer = new PacketWriter(buffer);
                packet.Serialize(ref writer);
                return SendBuffer(buffer, writer.Position);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
            }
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
                BossCoopService.Tick();
                BossArenaDoorSync.Tick();
                string activeScene = SceneManager.GetActiveScene().name ?? string.Empty;
                EnsureWaveArenaRoom(activeScene);
                if (_plugin?.SessionState?.IsHost != true)
                {
                    FollowHostWaveArena();
                    NotifyHostOfLocalBattleSceneStart();
                    return;
                }

                float now = Time.unscaledTime;
                if (_battleSceneStartBroadcastPending)
                {
                    _battleSceneStartBroadcastPending = false;
                    _nextBattleSceneSyncAt = 0f;
                }
                if (now < _nextBattleSceneSyncAt) return;
                _nextBattleSceneSyncAt = now + BattleSceneSyncIntervalSeconds;

                var scenes = UnityEngine.Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None);
                if (scenes == null || scenes.Length == 0) return;

                string sceneName = activeScene;

                EnsureBattleSceneFields();

                for (int i = 0; i < scenes.Length; i++)
                {
                    var scene = scenes[i];
                    if (scene == null) continue;

                    ulong key = WorldObjectKey.ComputeFresh(scene.transform);
                    if (key == 0) continue;

                    int sceneId = scene.GetInstanceID();
                    bool started = ReadPrivateBool(scene, _battleSceneStartedField);
                    bool completed = ReadPrivateBool(scene, _battleSceneCompletedField);
                    if (started || completed) _battleSceneStartRequestedAt.Remove(sceneId);
                    bool startRequested = !started && !completed && IsBattleSceneStartPending(scene, now);

                    // An idle arena that never ran (or was already finished in a prior visit)
                    // has nothing to report; a start that is still in battleStartPause is
                    // announced right away so the guest's arena starts together with the host's.
                    if (!started && !completed && !startRequested) continue;

                    // An arena that was just completed is a won fight even when it has no boss
                    // catalog entry (key=''): let a player downed in it come back from the cocoon.
                    if (completed &&
                        (!_battleSceneLastSent.TryGetValue(key, out var previousSent) ||
                         (previousSent.Flags & BattleSceneSyncPacket.FlagCompleted) == 0))
                    {
                        BossCoopService.NotifyArenaWon(sceneName);
                    }

                    bool announcedStarted = started || startRequested;
                    byte flags = (byte)((announcedStarted ? BattleSceneSyncPacket.FlagStarted : 0) |
                                        (completed ? BattleSceneSyncPacket.FlagCompleted : 0));
                    int wave = Math.Max(0, scene.currentWave);
                    int enemies = Math.Max(0, scene.currentEnemies);
                    int toNext = Math.Max(0, scene.enemiesToNext);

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

                    bool sent = SendBattleSceneSync(packet);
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
                if (session?.IsConnected != true) return;

                bool isHost = session.IsHost == true;
                if (!isHost && session.RemotePeerId.HasValue && sender != session.RemotePeerId.Value) return;

                string active = SceneManager.GetActiveScene().name ?? string.Empty;
                if (!string.Equals(packet.SceneName ?? string.Empty, active, StringComparison.Ordinal)) return;
                if (packet.BattleKey == 0) return;

                EnsureWaveArenaRoom(active);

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

                if (isHost)
                {
                    // A guest walked into / started a wave arena on its own: start the same arena
                    // on the host so the host becomes the authoritative wave source for both sides.
                    if ((packet.Flags & BattleSceneSyncPacket.FlagStarted) == 0) return;
                    if (ReadPrivateBool(target, _battleSceneStartedField)) return;
                    if (ReadPrivateBool(target, _battleSceneCompletedField)) return;
                    float hostNow = Time.unscaledTime;
                    if (IsBattleSceneStartPending(target, hostNow)) return;
                    try
                    {
                        target.StartBattle();
                        SyncDiagnostics.Note("[BattleScene] guest started battle -> host StartBattle()");
                    }
                    catch (Exception ex)
                    {
                        WarnBattleSceneSyncThrottled($"[BattleSceneSync] host start from guest failed: {ex.Message}");
                    }
                    return;
                }

                bool localCompleted = ReadPrivateBool(target, _battleSceneCompletedField);

                bool hostStarted = (packet.Flags & BattleSceneSyncPacket.FlagStarted) != 0;
                bool hostCompleted = (packet.Flags & BattleSceneSyncPacket.FlagCompleted) != 0;

                string? arenaPath = null;
                try { arenaPath = PathOfTransform(target.transform); } catch { arenaPath = null; }
                int currentId = target.GetInstanceID();

                if (hostCompleted)
                {
                    var flags = new WaveArenaHostFlags { Completed = true, Won = true, At = Time.unscaledTime };
                    _hostArenaFlags[currentId] = flags;
                    // The arena was won on the host: a player downed in it (cocoon or watch)
                    // comes back even when the arena has no boss catalog entry (key='').
                    BossCoopService.NotifyArenaWon(active);
                    if (!localCompleted)
                    {
                        _battleSceneStartRequestedAt.Remove(currentId);
                        target.DoEndBattle();
                        SyncDiagnostics.BattleSnapshotsApplied++;
                        SyncDiagnostics.Note("[BattleScene] host completed battle -> DoEndBattle()");
                        return;
                    }
                }

                if (hostStarted && !localCompleted)
                {
                    // Record the host wave before starting the local arena so the guest start
                    // notification does not echo back to the host and FollowHostWaveArena sees it.
                    if (arenaPath != null && packet.CurrentWave >= 0)
                    {
                        if (!_hostArenaWave.TryGetValue(arenaPath, out int known) || packet.CurrentWave > known)
                            _hostArenaWave[arenaPath] = packet.CurrentWave;
                    }

                    bool localStarted = ReadPrivateBool(target, _battleSceneStartedField);
                    if (!localStarted)
                    {
                        // Wave arenas start together: the guest starts its own arena as soon as the
                        // host's started and its hero can play (no trigger-collider overlap required).
                        if (TryStartArenaFromHost(target, Time.unscaledTime))
                            SyncDiagnostics.Note("[BattleScene] host started battle -> local StartBattle()");
                    }

                    int newWave = Math.Max(0, packet.CurrentWave);
                    int newEnemies = Math.Max(0, packet.CurrentEnemies);
                    int newToNext = Math.Max(0, packet.EnemiesToNext);
                    // The wave index/enemy counters are mirrored for the HUD; the actual wave bodies
                    // are started by FollowHostWaveArena so each wave comes out for everyone.
                    // currentWave itself is not mirrored: FollowHostWaveArena uses it to know which
                    // local wave actually started, and writing the host's index ahead of the local
                    // StartWave would skip spawning intermediate waves.
                    bool changed = target.currentEnemies != newEnemies ||
                                   target.enemiesToNext != newToNext ||
                                   target.currentWave != newWave;
                    if (!changed) return;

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

        /// <summary>
        /// Guest-side: while a local wave arena runs before the host has taken over, tell the
        /// host about it so the host starts the same arena and both sides see the same waves.
        /// </summary>
        private void NotifyHostOfLocalBattleSceneStart()
        {
            try
            {
                var session = _plugin?.SessionState;
                if (session?.IsConnected != true || session.IsHost == true) return;
                float now = Time.unscaledTime;
                if (now < _nextGuestStartNotifyAt) return;
                _nextGuestStartNotifyAt = now + GuestStartNotifyIntervalSeconds;

                var scenes = UnityEngine.Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None);
                if (scenes == null || scenes.Length == 0) return;
                EnsureBattleSceneFields();
                string sceneName = SceneManager.GetActiveScene().name ?? string.Empty;

                for (int i = 0; i < scenes.Length; i++)
                {
                    var battle = scenes[i];
                    if (battle == null) continue;
                    int id = battle.GetInstanceID();
                    bool started = ReadPrivateBool(battle, _battleSceneStartedField);
                    if (started) _battleSceneStartRequestedAt.Remove(id);
                    bool startRequested = !started && IsBattleSceneStartPending(battle, now);
                    if (!started && !startRequested) continue;
                    if (ReadPrivateBool(battle, _battleSceneCompletedField)) continue;

                    string path = PathOfTransform(battle.transform);
                    if (_hostArenaWave.ContainsKey(path)) continue;
                    ulong key = WorldObjectKey.ComputeFresh(battle.transform);
                    if (key == 0) continue;

                    var packet = new BattleSceneSyncPacket
                    {
                        Header = new PacketHeader(PacketType.BattleSceneSync, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                        BattleKey = key,
                        SceneName = sceneName,
                        Flags = BattleSceneSyncPacket.FlagStarted,
                        CurrentWave = Math.Max(0, battle.currentWave),
                        CurrentEnemies = Math.Max(0, battle.currentEnemies),
                        EnemiesToNext = Math.Max(0, battle.enemiesToNext)
                    };
                    if (SendBattleSceneSync(packet))
                    {
                        SyncDiagnostics.Note(
                            $"[BattleScene] guest started arena key={key} scene='{sceneName}' -> host");
                    }
                }
            }
            catch (Exception ex)
            {
                WarnBattleSceneSyncThrottled($"[BattleSceneSync] NotifyHostOfLocalBattleSceneStart failed: {ex.Message}");
            }
        }

        private void ClearBattleSceneSyncState()
        {
            _battleSceneLastSent.Clear();
            _hostArenaWave.Clear();
            _waveArenaProgress.Clear();
            _hostArenaFlags.Clear();
            _battleSceneStartRequestedAt.Clear();
            _waveArenaRoom = string.Empty;
            _nextBattleSceneSyncAt = 0f;
            _nextWaveArenaLookAt = 0f;
            _nextGuestStartNotifyAt = 0f;
            _battleSceneStartBroadcastPending = false;
        }

        /// <summary>
        /// Guest-side wave-arena follower: starts the local arena once the host's started (when the local
        /// hero can trigger it) and spawns each next wave the host's arena reached. Every wave comes out for
        /// everyone; the local arena's own wave count no longer advances waves while following.
        /// </summary>
        private void FollowHostWaveArena()
        {
            try
            {
                float now = Time.unscaledTime;
                if (now < _nextWaveArenaLookAt) return;
                _nextWaveArenaLookAt = now + WaveArenaLookIntervalSeconds;

                string room = SceneManager.GetActiveScene().name ?? string.Empty;
                EnsureWaveArenaRoom(room);
                if (_hostArenaWave.Count == 0) return;

                BattleScene[]? scenes;
                try { scenes = UnityEngine.Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None); }
                catch { return; }
                if (scenes == null || scenes.Length == 0) return;

                EnsureBattleSceneFields();
                if (_battleSceneStartWaveMethod == null)
                {
                    try { _battleSceneStartWaveMethod = AccessTools.Method(typeof(BattleScene), "StartWave"); }
                    catch { _battleSceneStartWaveMethod = null; }
                }

                for (int i = 0; i < scenes.Length; i++)
                {
                    var battle = scenes[i];
                    if (battle == null || battle.waves == null) continue;
                    string path = PathOfTransform(battle.transform);
                    if (!_hostArenaWave.TryGetValue(path, out int hostWave)) continue;
                    if (hostWave >= battle.waves.Count)
                    {
                        _hostArenaWave.Remove(path);
                        continue;
                    }

                    int id = battle.GetInstanceID();
                    bool started = ReadPrivateBool(battle, _battleSceneStartedField);
                    bool completed = ReadPrivateBool(battle, _battleSceneCompletedField);
                    if (completed)
                    {
                        _battleSceneStartRequestedAt.Remove(id);
                        continue;
                    }
                    if (started) _battleSceneStartRequestedAt.Remove(id);
                    if (!started && IsBattleSceneStartPending(battle, now)) continue;

                    if (!_waveArenaProgress.TryGetValue(id, out var progress))
                    {
                        progress = new WaveArenaProgress();
                        _waveArenaProgress[id] = progress;
                    }
                    if (progress.PendingWave >= 0 &&
                        (battle.currentWave >= progress.PendingWave || now >= progress.PendingUntil))
                    {
                        progress.PendingWave = -1;
                    }
                    bool pending = progress.PendingWave >= 0;
                    int kicked = Math.Max(progress.Kicked, started ? battle.currentWave : -1);
                    bool canStart = LocalHeroCanStartArena(battle);
                    var step = ArenaSyncRule.WaveStep(started, completed, kicked, hostWave, canStart, pending, battle.waves.Count);
                    if (step == ArenaSyncStep.Start)
                    {
                        if (TryStartArenaFromHost(battle, now))
                        {
                            progress.Kicked = 0;
                            SyncDiagnostics.Note($"[WaveArena] followed host start path='{path}'");
                        }
                    }
                    else if (step == ArenaSyncStep.Wave)
                    {
                        int next = kicked + 1;
                        if (next < 0 || next >= battle.waves.Count || _battleSceneStartWaveMethod == null) continue;
                        try
                        {
                            var routine = _battleSceneStartWaveMethod.Invoke(battle, new object[] { next }) as System.Collections.IEnumerator;
                            if (routine == null) continue;
                            progress.Kicked = next;
                            progress.PendingWave = next;
                            float delay = 0f;
                            try { delay = battle.waves[next].startDelay; } catch { delay = 0f; }
                            progress.PendingUntil = now + Math.Max(0.5f, delay + 0.5f);
                            battle.StartCoroutine(routine);
                            SyncDiagnostics.Note($"[WaveArena] followed host wave {next} path='{path}'");
                        }
                        catch (Exception ex)
                        {
                            WarnBattleSceneSyncThrottled($"[BattleSceneSync] wave follow failed: {ex.Message}");
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                WarnBattleSceneSyncThrottled($"[BattleSceneSync] FollowHostWaveArena failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Prefix hook for <c>BattleScene.WaveEnd</c>: while this guest follows the host's waves, the local
        /// arena's own enemy count must not advance its waves (the host's wave announcements do).
        /// </summary>
        internal bool ShouldSuppressLocalWaveEnd(BattleScene? battle)
        {
            try
            {
                if (battle == null) return false;
                var session = _plugin?.SessionState;
                if (session?.IsConnected != true || session.IsHost == true) return false;
                string path = PathOfTransform(battle.transform);
                return _hostArenaWave.TryGetValue(path, out int wave) && battle.waves != null && wave < battle.waves.Count;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// Guest readiness for a host-driven arena start. The trigger-collider overlap is NOT required:
        /// the host's fight has already started and the guest must join from wherever it stands in the
        /// room, otherwise a player standing next to the trigger could never start the fight.
        /// </summary>
        private static bool LocalHeroCanStartArena(BattleScene battle)
        {
            if (battle == null) return false;
            var hero = HeroController.SilentInstance;
            return hero != null && hero.isHeroInPosition;
        }

        private static string PathOfTransform(Transform t)
        {
            return t.parent == null ? t.name : PathOfTransform(t.parent) + "/" + t.name;
        }

        #endregion
    }
}
