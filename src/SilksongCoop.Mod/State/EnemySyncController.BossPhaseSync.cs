using System;
using System.Buffers;
using System.Collections.Generic;
using HutongGames.PlayMaker;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Bidirectional boss-phase selection. The host still publishes the authoritative state
    /// hash in snapshots and clients align to it; additionally every client periodically
    /// reports its own boss FSM phase (name + hp) to the host. If a reported phase persists
    /// and is "further" along the FSM transition graph than the host's (or the reporter has
    /// strictly lower boss hp), the host adopts it with the same SetState the client-side
    /// alignment uses. On the client side TrackBossState checks BossPhaseOrder before pulling
    /// the local FSM back to the host's earlier state.
    /// </summary>
    public partial class EnemySyncController
    {
        #region Bidirectional boss phase reports

        private const float BossPhaseReportIntervalSeconds = 0.5f;
        private const float BossPhaseHeartbeatSeconds = 2.0f;
        private const float BossPhaseAdoptHysteresis = 0.75f;
        private const float BossPhaseReportStaleSeconds = 3.0f;
        private const float BossPhasePumpIntervalSeconds = 0.1f;
        private const int MaxPeerBossReports = 64;

        private struct PeerBossPhaseReport
        {
            public string FsmName;
            public string StateName;
            public int Hp;
            public float Since;
            public float LastSeen;
        }

        private struct SentBossPhase
        {
            public uint Hash;
            public float At;
        }

        private readonly Dictionary<(ulong EnemyKey, NetworkPeerId Peer), PeerBossPhaseReport> _peerBossReports =
            new Dictionary<(ulong EnemyKey, NetworkPeerId Peer), PeerBossPhaseReport>();
        private readonly Dictionary<ulong, SentBossPhase> _lastSentBossPhase =
            new Dictionary<ulong, SentBossPhase>();
        private readonly List<(ulong EnemyKey, NetworkPeerId Peer)> _bossPhaseReportScratch =
            new List<(ulong EnemyKey, NetworkPeerId Peer)>();
        private float _nextBossPhaseReportAt;
        private float _nextBossPhasePumpAt;

        /// <summary>
        /// Called every frame from Update() while a session is connected. Clients send phase
        /// reports; the host pumps the pending reports and adopts the furthest phase.
        /// </summary>
        public void UpdateBossPhaseSync()
        {
            try
            {
                var session = _plugin?.SessionState;
                if (session?.IsConnected != true) return;
                if (session.IsHost == true)
                {
                    PumpPeerBossReports();
                }
                else
                {
                    SendBossPhaseReportsIfDue();
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BossPhase] UpdateBossPhaseSync failed: {ex.Message}");
            }
        }

        private void SendBossPhaseReportsIfDue()
        {
            float now = Time.unscaledTime;
            if (now < _nextBossPhaseReportAt) return;
            _nextBossPhaseReportAt = now + BossPhaseReportIntervalSeconds;

            string scene = SceneManager.GetActiveScene().name ?? string.Empty;
            if (scene.Length == 0) return;

            IEnumerable<HealthManager>? enemies;
            try { enemies = HealthManager.EnumerateActiveEnemies(); }
            catch { return; }
            if (enemies == null) return;

            foreach (var hm in enemies)
            {
                if (hm == null || hm.GetIsDead()) continue;
                if (!IsBossSyncTarget(hm)) continue;

                var fsm = SelectMainBossFsm(hm);
                if (fsm == null || fsm.Fsm == null) continue;
                string stateName = fsm.ActiveStateName ?? string.Empty;
                if (stateName.Length == 0) continue;
                string fsmName = fsm.Fsm.Name ?? string.Empty;
                if (fsmName.Length == 0) continue;

                ulong key;
                try { key = GetKey(hm); }
                catch { key = 0; }
                if (key == 0) continue;

                uint hash = HashBossFsmState(fsmName, stateName);
                bool changed = !_lastSentBossPhase.TryGetValue(key, out var last) || last.Hash != hash;
                if (!changed && now - last.At < BossPhaseHeartbeatSeconds) continue;

                var packet = new BossFsmStateReportPacket
                {
                    Header = new PacketHeader(PacketType.BossFsmStateReport, WorldChannel, ++_packetSequence, NetworkClock.NowMs),
                    EnemyKey = key,
                    SceneName = scene,
                    FsmName = fsmName,
                    StateName = stateName,
                    Hp = Math.Max(0, hm.hp)
                };
                byte[] buffer = ArrayPool<byte>.Shared.Rent(512);
                bool sent = false;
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

                _lastSentBossPhase[key] = new SentBossPhase { Hash = hash, At = now };
                SyncDiagnostics.BossPhaseReportsSent++;
                if (changed)
                    SyncDiagnostics.Note($"[BossPhase] reporting phase '{stateName}' ({fsmName}) enemy={key} hp={packet.Hp}");
            }
        }

        /// <summary>Host-side handler for a client phase report.</summary>
        public void ApplyRemoteBossStateReport(BossFsmStateReportPacket packet, NetworkPeerId sender)
        {
            try
            {
                var session = _plugin?.SessionState;
                if (session?.IsConnected != true || session.IsHost != true) return;
                if (packet.EnemyKey == 0 || string.IsNullOrEmpty(packet.StateName)) return;

                string active = SceneManager.GetActiveScene().name ?? string.Empty;
                if (!string.Equals(packet.SceneName ?? string.Empty, active, StringComparison.Ordinal)) return;

                HealthManager? target = null;
                try
                {
                    EnsureEnemyIndex();
                    _enemyIndex.TryGetValue(packet.EnemyKey, out target);
                }
                catch { target = null; }
                if (target == null) target = FindEnemy(packet.EnemyKey, 0f, 0f, allowProximity: false);
                if (target == null || target.GetIsDead()) return;
                if (!IsBossSyncTarget(target)) return;

                var fsm = SelectMainBossFsm(target);
                if (fsm == null || fsm.Fsm == null) return;
                string localState = fsm.ActiveStateName ?? string.Empty;
                string localFsm = fsm.Fsm.Name ?? string.Empty;

                SyncDiagnostics.BossPhaseReportsReceived++;
                var key = (packet.EnemyKey, sender);
                if (string.Equals(localState, packet.StateName, StringComparison.Ordinal) &&
                    string.Equals(localFsm, packet.FsmName ?? string.Empty, StringComparison.Ordinal))
                {
                    _peerBossReports.Remove(key);
                    return;
                }

                float now = Time.unscaledTime;
                if (_peerBossReports.TryGetValue(key, out var existing) &&
                    string.Equals(existing.StateName, packet.StateName, StringComparison.Ordinal) &&
                    string.Equals(existing.FsmName, packet.FsmName ?? string.Empty, StringComparison.Ordinal))
                {
                    existing.Hp = packet.Hp;
                    existing.LastSeen = now;
                    _peerBossReports[key] = existing;
                    return;
                }

                if (_peerBossReports.Count >= MaxPeerBossReports && !_peerBossReports.ContainsKey(key))
                    PruneOldestPeerBossReport();
                _peerBossReports[key] = new PeerBossPhaseReport
                {
                    FsmName = packet.FsmName ?? string.Empty,
                    StateName = packet.StateName,
                    Hp = packet.Hp,
                    Since = now,
                    LastSeen = now
                };
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[BossPhase] ApplyRemoteBossStateReport failed: {ex.Message}");
            }
        }

        private void PruneOldestPeerBossReport()
        {
            (ulong, NetworkPeerId) oldestKey = default;
            float oldest = float.MaxValue;
            foreach (var pair in _peerBossReports)
            {
                if (pair.Value.LastSeen < oldest)
                {
                    oldest = pair.Value.LastSeen;
                    oldestKey = pair.Key;
                }
            }
            if (oldest < float.MaxValue) _peerBossReports.Remove(oldestKey);
        }

        private void PumpPeerBossReports()
        {
            if (_peerBossReports.Count == 0) return;
            float now = Time.unscaledTime;
            if (now < _nextBossPhasePumpAt) return;
            _nextBossPhasePumpAt = now + BossPhasePumpIntervalSeconds;

            _bossPhaseReportScratch.Clear();
            foreach (var key in _peerBossReports.Keys) _bossPhaseReportScratch.Add(key);

            for (int i = 0; i < _bossPhaseReportScratch.Count; i++)
            {
                var key = _bossPhaseReportScratch[i];
                if (!_peerBossReports.TryGetValue(key, out var report)) continue;
                if (now - report.LastSeen > BossPhaseReportStaleSeconds)
                {
                    _peerBossReports.Remove(key);
                    continue;
                }

                HealthManager? target = null;
                try
                {
                    EnsureEnemyIndex();
                    _enemyIndex.TryGetValue(key.EnemyKey, out target);
                }
                catch { target = null; }
                if (target == null) target = FindEnemy(key.EnemyKey, 0f, 0f, allowProximity: false);
                if (target == null || target.GetIsDead())
                {
                    _peerBossReports.Remove(key);
                    continue;
                }

                var fsm = SelectMainBossFsm(target);
                if (fsm == null || fsm.Fsm == null)
                {
                    _peerBossReports.Remove(key);
                    continue;
                }
                string localState = fsm.ActiveStateName ?? string.Empty;
                if (string.Equals(localState, report.StateName, StringComparison.Ordinal))
                {
                    _peerBossReports.Remove(key);
                    continue;
                }
                if (now - report.Since < BossPhaseAdoptHysteresis) continue;

                var states = fsm.FsmStates;
                if (states == null)
                {
                    _peerBossReports.Remove(key);
                    continue;
                }
                bool stateExists = false;
                for (int s = 0; s < states.Length; s++)
                {
                    var state = states[s];
                    if (state != null && string.Equals(state.Name, report.StateName, StringComparison.Ordinal))
                    {
                        stateExists = true;
                        break;
                    }
                }
                if (!stateExists)
                {
                    _peerBossReports.Remove(key);
                    continue;
                }

                var graph = BuildBossPhaseGraph(fsm);
                bool further = BossPhaseOrder.IsFurther(report.StateName, localState, graph);
                if (!further && report.Hp < Math.Max(0, target.hp)) further = true;
                if (!further) continue;

                try
                {
                    if (!fsm.Fsm.Active || fsm.Fsm.Finished || fsm.Fsm.IsSwitchingState) continue;
                    fsm.SetState(report.StateName);
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[BossPhase] host SetState failed: {ex.Message}");
                    _peerBossReports.Remove(key);
                    continue;
                }

                _peerBossReports.Remove(key);
                SyncDiagnostics.BossPhaseAdopted++;
                SyncDiagnostics.Note($"[BossPhase] host adopted '{report.StateName}' from peer {key.Peer.Value} (was '{localState}')");
                SilksongCoopPlugin.LogInfo(
                    $"[BossPhase] host adopted phase '{report.StateName}' from peer {key.Peer.Value} (was '{localState}', enemy {key.EnemyKey})");
            }
        }

        /// <summary>
        /// Builds the state → outgoing transition targets map of a PlayMaker FSM. Used both by
        /// the host adoption path and by the client-side "keep our further phase" check.
        /// </summary>
        internal static Dictionary<string, IReadOnlyCollection<string>> BuildBossPhaseGraph(PlayMakerFSM? fsm)
        {
            var graph = new Dictionary<string, IReadOnlyCollection<string>>(StringComparer.Ordinal);
            try
            {
                if (fsm == null) return graph;
                var states = fsm.FsmStates;
                if (states == null) return graph;
                for (int i = 0; i < states.Length; i++)
                {
                    var state = states[i];
                    if (state == null || string.IsNullOrEmpty(state.Name)) continue;
                    var outs = new List<string>();
                    var transitions = state.Transitions;
                    if (transitions != null)
                    {
                        for (int t = 0; t < transitions.Length; t++)
                        {
                            var tr = transitions[t];
                            if (tr == null) continue;
                            string? to = tr.ToState;
                            if (!string.IsNullOrEmpty(to)) outs.Add(to!);
                        }
                    }
                    graph[state.Name] = outs;
                }
            }
            catch
            {
                // A broken FSM graph only disables the "further" heuristic; host authority stays.
            }
            return graph;
        }

        private void ClearBossPhaseSyncState()
        {
            _peerBossReports.Clear();
            _lastSentBossPhase.Clear();
            _bossPhaseReportScratch.Clear();
            _nextBossPhaseReportAt = 0f;
            _nextBossPhasePumpAt = 0f;
        }

        #endregion
    }
}
