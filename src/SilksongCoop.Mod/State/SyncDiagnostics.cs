using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Lightweight counters and last-event notes for live co-op diagnostics: the F11
    /// snapshot, DiagnosticsBundle export and log lines read this shared sink. Kept
    /// engine-agnostic so tests and hooks can update it without touching UI code.
    /// </summary>
    public static class SyncDiagnostics
    {
        private static readonly object _lock = new object();
        private static readonly Queue<string> _recent = new Queue<string>();
        private const int MaxRecent = 16;

        /// <summary>Clip name resolved for the remote player's bind animation ("" if none).</summary>
        public static string BindClipName = string.Empty;
        /// <summary>How the bind clip was resolved: frames / name / heuristic / notfound.</summary>
        public static string BindClipSource = string.Empty;
        public static int BindClipFrames;

        /// <summary>Remote pickup claims resolved by exact computed key.</summary>
        public static int PickupClaimsExact;
        /// <summary>Remote pickup claims resolved by the nearest-dynamic-drop fallback.</summary>
        public static int PickupClaimsProximity;
        /// <summary>Remote pickup claims that matched nothing locally.</summary>
        public static int PickupClaimsMissed;

        /// <summary>Enemy drop batches broadcast by this peer.</summary>
        public static int DropBatchesSent;
        /// <summary>Enemy drop batches received from a peer.</summary>
        public static int DropBatchesReceived;
        /// <summary>Individual replica drops spawned from a received batch.</summary>
        public static int DropReplicasSpawned;
        /// <summary>Local drop spawns suppressed (remote death or duplicate key).</summary>
        public static int DropReplicasSuppressed;
        /// <summary>Drop capture passes that failed or found nothing unexpected.</summary>
        public static int DropCaptureFailed;

        /// <summary>Quest flag entries queued from the full snapshot for a joining peer.</summary>
        public static int QuestSnapshotKeysQueued;
        /// <summary>Key-item unlock entries sent in the initial inventory snapshot.</summary>
        public static int InitialKeyItemsSent;
        /// <summary>All unlock entries (abilities, maps, tools, crests, dialogue) sent initially.</summary>
        public static int InitialItemsSent;

        /// <summary>Boss FSM state alignments performed on this peer.</summary>
        public static int BossAlignments;
        /// <summary>Last boss alignment description ("key: local -> host").</summary>
        public static string LastBossAlignment = string.Empty;

        /// <summary>BattleScene arena snapshots sent by the host.</summary>
        public static int BattleSnapshotsSent;
        /// <summary>BattleScene arena snapshots applied from the host.</summary>
        public static int BattleSnapshotsApplied;

        /// <summary>Client boss-phase reports sent to the host.</summary>
        public static int BossPhaseReportsSent;
        /// <summary>Host-side boss-phase reports received from clients.</summary>
        public static int BossPhaseReportsReceived;
        /// <summary>Host-side: the host jumped its boss FSM to a client's further phase.</summary>
        public static int BossPhaseAdopted;

        /// <summary>Enemy snapshot batches sent by the host.</summary>
        public static int SnapshotsSent;
        /// <summary>Reconciliation snapshot passes (sent every 10s or on demand).</summary>
        public static int SnapshotsReconcile;
        /// <summary>Enemy snapshot batches received and processed.</summary>
        public static int SnapshotsReceived;

        /// <summary>Boss progress packets (0x5E) accepted by the transport.</summary>
        public static int BossProgressSent;
        /// <summary>Boss progress entries/silk hearts applied from a partner.</summary>
        public static int BossProgressApplied;
        /// <summary>Map progress packets (0x5D) accepted by the transport.</summary>
        public static int MapProgressSent;
        /// <summary>Map progress packets that changed local map state.</summary>
        public static int MapProgressApplied;
        /// <summary>Quest progress packets (0x5C) accepted by the transport.</summary>
        public static int QuestProgressSent;
        /// <summary>Quest progress entries applied from a partner.</summary>
        public static int QuestProgressApplied;

        /// <summary>Partner signals (0x5F) sent.</summary>
        public static int CoopSignalsSent;
        /// <summary>Partner signals (0x5F) received and validated.</summary>
        public static int CoopSignalsReceived;

        public static void Note(string message)
        {
            if (string.IsNullOrEmpty(message)) return;
            lock (_lock)
            {
                _recent.Enqueue(DateTime.Now.ToString("HH:mm:ss.fff", CultureInfo.InvariantCulture) + " " + message);
                while (_recent.Count > MaxRecent) _recent.Dequeue();
            }
        }

        public static string[] RecentSnapshot()
        {
            lock (_lock)
            {
                return _recent.ToArray();
            }
        }

        public static void ResetSession()
        {
            lock (_lock)
            {
                BindClipName = string.Empty;
                BindClipSource = string.Empty;
                BindClipFrames = 0;
                PickupClaimsExact = 0;
                PickupClaimsProximity = 0;
                PickupClaimsMissed = 0;
                DropBatchesSent = 0;
                DropBatchesReceived = 0;
                DropReplicasSpawned = 0;
                DropReplicasSuppressed = 0;
                DropCaptureFailed = 0;
                QuestSnapshotKeysQueued = 0;
                InitialKeyItemsSent = 0;
                InitialItemsSent = 0;
                BossAlignments = 0;
                LastBossAlignment = string.Empty;
                BattleSnapshotsSent = 0;
                BattleSnapshotsApplied = 0;
                BossPhaseReportsSent = 0;
                BossPhaseReportsReceived = 0;
                BossPhaseAdopted = 0;
                SnapshotsSent = 0;
                SnapshotsReconcile = 0;
                SnapshotsReceived = 0;
                BossProgressSent = 0;
                BossProgressApplied = 0;
                MapProgressSent = 0;
                MapProgressApplied = 0;
                QuestProgressSent = 0;
                QuestProgressApplied = 0;
                CoopSignalsSent = 0;
                CoopSignalsReceived = 0;
                _recent.Clear();
            }
        }

        public static string ShortSummary()
        {
            return "bind=" + (string.IsNullOrEmpty(BindClipName) ? "none" : BindClipName) +
                   "(" + (string.IsNullOrEmpty(BindClipSource) ? "-" : BindClipSource) + ")" +
                   " pickup[exact=" + PickupClaimsExact + " near=" + PickupClaimsProximity + " miss=" + PickupClaimsMissed + "]" +
                   " drop[sent=" + DropBatchesSent + " recv=" + DropBatchesReceived +
                   " rep=" + DropReplicasSpawned + " sup=" + DropReplicasSuppressed + "]" +
                   " bossAlign=" + BossAlignments;
        }

        public static string Describe()
        {
            var text = new StringBuilder();
            string[] recent;
            lock (_lock)
            {
                text.AppendLine("bind_clip: name='" + BindClipName + "' source=" + (string.IsNullOrEmpty(BindClipSource) ? "none" : BindClipSource) + " frames=" + BindClipFrames);
                text.AppendLine("pickup_claims: exact=" + PickupClaimsExact + " proximity=" + PickupClaimsProximity + " missed=" + PickupClaimsMissed);
                text.AppendLine("drop_sync: batches_sent=" + DropBatchesSent + " batches_received=" + DropBatchesReceived +
                                " replicas_spawned=" + DropReplicasSpawned + " suppressed=" + DropReplicasSuppressed + " capture_failed=" + DropCaptureFailed);
                text.AppendLine("quest_snapshot_keys: " + QuestSnapshotKeysQueued);
                text.AppendLine("initial_key_items_sent: " + InitialKeyItemsSent);
                text.AppendLine("initial_items_sent: " + InitialItemsSent);
                text.AppendLine("boss_alignments: " + BossAlignments + (string.IsNullOrEmpty(LastBossAlignment) ? string.Empty : " last='" + LastBossAlignment + "'"));
                text.AppendLine("boss_phase_reports: sent=" + BossPhaseReportsSent + " received=" + BossPhaseReportsReceived + " adopted=" + BossPhaseAdopted);
                text.AppendLine("battle_scene_sync: sent=" + BattleSnapshotsSent + " applied=" + BattleSnapshotsApplied);
                text.AppendLine("enemy_snapshots: sent=" + SnapshotsSent + " reconcile=" + SnapshotsReconcile + " received=" + SnapshotsReceived);
                text.AppendLine("boss_progress: sent=" + BossProgressSent + " applied=" + BossProgressApplied);
                text.AppendLine("map_progress: sent=" + MapProgressSent + " applied=" + MapProgressApplied);
                text.AppendLine("quest_progress: sent=" + QuestProgressSent + " applied=" + QuestProgressApplied);
                text.AppendLine("coop_signals: sent=" + CoopSignalsSent + " received=" + CoopSignalsReceived);
                recent = _recent.ToArray();
            }
            text.AppendLine("recent_events:");
            if (recent.Length == 0) text.AppendLine("  (none)");
            else
                for (int i = 0; i < recent.Length; i++) text.AppendLine("  " + recent[i]);
            return text.ToString();
        }
    }
}
