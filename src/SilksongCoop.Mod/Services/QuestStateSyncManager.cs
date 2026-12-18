using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq.Expressions;
using System.Reflection;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Mod.State;
using UnityEngine;

namespace SilksongCoop.Mod.Services
{
    /// <summary>
    /// Replicates the PlayerData bool/int flags that changed while an NPC dialogue was
    /// open. Quest state in Silksong is spread across NPC/quest/conversation flags; this
    /// manager diffs a conservative allowlist around each dialogue instead of copying every
    /// PlayerData field. Flags changed by the partner are applied under
    /// <see cref="RemoteApplyScope"/> and do not re-enter the local dialogue diff.
    /// </summary>
    public sealed class QuestStateSyncManager
    {
        private const BindingFlags FieldFlags =
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

        private static readonly float FlushDelaySeconds = 0.5f;

        private readonly struct BoolAccessor
        {
            public readonly Func<PlayerData, bool> Get;
            public readonly Action<PlayerData, bool> Set;

            public BoolAccessor(Func<PlayerData, bool> get, Action<PlayerData, bool> set)
            {
                Get = get;
                Set = set;
            }
        }

        private readonly struct IntAccessor
        {
            public readonly Func<PlayerData, int> Get;
            public readonly Action<PlayerData, int> Set;

            public IntAccessor(Func<PlayerData, int> get, Action<PlayerData, int> set)
            {
                Get = get;
                Set = set;
            }
        }

        private readonly SilksongCoopPlugin _plugin;
        private readonly Dictionary<string, BoolAccessor> _boolFields = new Dictionary<string, BoolAccessor>(StringComparer.Ordinal);
        private readonly Dictionary<string, IntAccessor> _intFields = new Dictionary<string, IntAccessor>(StringComparer.Ordinal);

        private QuestFlagSnapshot? _before;
        // Every dialogue that ended but has not flushed yet. A list (not a single field) is
        // required because two dialogues can finish within FlushDelaySeconds: overwriting
        // the baseline would let one coroutine clear another's marker and either re-send an
        // already replicated change or lose a legitimate diff.
        private readonly List<QuestFlagSnapshot> _pendingFlushes = new List<QuestFlagSnapshot>();
        private sealed class QuestReplay
        {
            public readonly Queue<string> Keys = new();
            public readonly HashSet<string> Queued = new(StringComparer.Ordinal);
            public float NextAttempt;

            public void Enqueue(string key)
            {
                if (Queued.Add(key)) Keys.Enqueue(key);
            }
        }

        private readonly Dictionary<NetworkPeerId, QuestReplay> _pendingQuestReplays = new();
        private readonly Dictionary<NetworkPeerId, float> _questReplayProgressAt = new();
        private QuestFlagSnapshot? _lastSnapshot;
        private PlayerData? _journalSave;
        private bool _reconcileAfterDisconnect;
        private float _nextPollAt;
        private int _generation;
        private uint _sequence;
        // Reliable packets dropped by transport backpressure are lost. A full allowlisted
        // snapshot is cheap and idempotent, so send one after the backlog drains.
        private long _observedDroppedReliable;
        private bool _resyncPending;
        private readonly Dictionary<string, QuestFlagValue> _authoredChanges = new(StringComparer.Ordinal);

        // ---- Global quest line (QuestCompletionData / QuestRumourData) ----
        // Silksong stores quest-line progress in named struct lists on PlayerData, not in
        // bool PlayerData fields; the "quest" allowlist above only sees flavour/NPC flags.
        private readonly struct ProgressKey : IEquatable<ProgressKey>
        {
            public readonly bool Rumour;
            public readonly string Name;

            public ProgressKey(bool rumour, string name)
            {
                Rumour = rumour;
                Name = name ?? string.Empty;
            }

            public bool Equals(ProgressKey other) => Rumour == other.Rumour && string.Equals(Name, other.Name, StringComparison.Ordinal);
            public override bool Equals(object? obj) => obj is ProgressKey other && Equals(other);
            public override int GetHashCode() => HashCode.Combine(Rumour, Name);
        }

        private sealed class ProgressReplay
        {
            public readonly Queue<ProgressKey> Keys = new();
            public readonly HashSet<ProgressKey> Queued = new();
            public float NextAttempt;

            public void Enqueue(ProgressKey key)
            {
                if (Queued.Add(key)) Keys.Enqueue(key);
            }
        }

        private readonly Dictionary<ProgressKey, QuestProgressValue> _authoredProgress =
            new Dictionary<ProgressKey, QuestProgressValue>();
        private readonly Dictionary<NetworkPeerId, ProgressReplay> _pendingProgressReplays = new();
        private Dictionary<ProgressKey, QuestProgressValue>? _lastProgressSnapshot;
        private Dictionary<ProgressKey, QuestProgressValue>? _beforeProgress;
        private readonly List<Dictionary<ProgressKey, QuestProgressValue>> _pendingProgressFlushes =
            new List<Dictionary<ProgressKey, QuestProgressValue>>();

        public QuestStateSyncManager(SilksongCoopPlugin plugin, Func<NetworkPeerId, bool> canShare)
        {
            _plugin = plugin ?? throw new ArgumentNullException(nameof(plugin));
            _canShare = canShare;
            CacheQuestFields();
        }

        /// <summary>Number of PlayerData fields that can participate in quest sync.</summary>
        public int TrackedFieldCount => _boolFields.Count + _intFields.Count;

        private readonly Func<NetworkPeerId, bool> _canShare;

        private bool Enabled => (_plugin.SessionSaveSharing & SaveSharing.QuestFlags) != 0;

        private bool CanSync =>
            Enabled &&
            _plugin.SessionState?.IsConnected == true &&
            _plugin.ActiveTransport != null &&
            _plugin.SessionState?.RemotePeerId != null;

        /// <summary>
        /// Called before an NPC dialogue starts. If a previous dialogue never reported its
        /// end (quest-board UI, interrupted scene), its stale baseline is dropped and a new
        /// one is captured from the current state.
        /// </summary>
        public void BeginDialogue()
        {
            if (!CanSync || PlayerData.instance == null) return;
            ObserveSave();

            // A flag can change after the last 1 Hz poll but before this dialogue starts.
            // It is present in the new "before" baseline, so the dialogue diff would never
            // contain it. Flush that window first; the dialogue baseline is captured next.
            FlushPollChangesBeforeDialogue();

            // Do not invalidate a flush queued by the previous dialogue: rapid
            // dialogue-to-dialogue transitions must still send the earlier changes.
            _before = Capture();
            _beforeProgress = CaptureProgress();
        }

        /// <summary>
        /// Sends changes accumulated since the last poll before a dialogue baseline replaces
        /// the poll snapshot. Seed-only on the first observation after connecting, so joining
        /// still cannot overwrite the partner's existing progress.
        /// </summary>
        private void FlushPollChangesBeforeDialogue()
        {
            QuestFlagSnapshot current;
            try
            {
                current = Capture();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[QuestSync] Pre-dialogue capture failed: {ex.Message}");
                return;
            }

            if (_lastSnapshot == null)
            {
                _lastSnapshot = current;
                return;
            }

            List<QuestFlagChange> changes;
            try
            {
                changes = QuestFlagDiff.Compute(_lastSnapshot, current);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[QuestSync] Pre-dialogue diff failed: {ex.Message}");
                return;
            }

            _lastSnapshot = current;
            SendChanges(changes);

            try
            {
                var progress = CaptureProgress();
                if (_lastProgressSnapshot == null)
                {
                    _lastProgressSnapshot = progress;
                }
                else
                {
                    SendProgressChanges(DiffProgress(_lastProgressSnapshot, progress));
                    _lastProgressSnapshot = progress;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[QuestSync] Pre-dialogue progress capture failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Called after an NPC dialogue ends. The actual diff is taken after a short delay
        /// because some quest FSMs set their flags in an end-of-dialogue coroutine.
        /// </summary>
        public void EndDialogue()
        {
            var before = _before;
            if (before == null) return;

            _before = null;
            var beforeProgress = _beforeProgress;
            _beforeProgress = null;

            if (!CanSync) return;

            // Keep the baseline until this flush finishes. Poll() and ApplyRemote() inspect
            // the list, so an overlapping dialogue cannot hide an in-flight diff.
            _pendingFlushes.Add(before);
            if (beforeProgress != null) _pendingProgressFlushes.Add(beforeProgress);
            int generation = _generation;
            _plugin.StartCoroutine(FlushAfterDelay(before, beforeProgress, generation));
        }

        private Dictionary<ProgressKey, QuestProgressValue> CaptureProgress()
        {
            var snapshot = new Dictionary<ProgressKey, QuestProgressValue>();
            var playerData = PlayerData.instance;
            if (playerData == null) return snapshot;

            foreach (var pair in QuestProgressAccess.Capture(playerData, rumour: false))
                snapshot[new ProgressKey(false, pair.Key)] = pair.Value;
            foreach (var pair in QuestProgressAccess.Capture(playerData, rumour: true))
                snapshot[new ProgressKey(true, pair.Key)] = pair.Value;
            return snapshot;
        }

        private static List<(ProgressKey Key, QuestProgressValue Value)> DiffProgress(
            Dictionary<ProgressKey, QuestProgressValue> before,
            Dictionary<ProgressKey, QuestProgressValue> after)
        {
            var changes = new List<(ProgressKey, QuestProgressValue)>();
            foreach (var pair in after)
            {
                if (!before.TryGetValue(pair.Key, out var old) || !old.Equals(pair.Value))
                    changes.Add((pair.Key, pair.Value));
            }
            return changes;
        }

        /// <summary>
        /// Drops an in-flight dialogue baseline. A diff already scheduled by
        /// <see cref="EndDialogue"/> is allowed to finish; the quest flags were set even if
        /// the dialogue box is leaving the scene.
        /// </summary>
        public void CancelDialogue()
        {
            _before = null;
            _beforeProgress = null;
        }

        public void ResetSession()
        {
            _generation++;
            _before = null;
            _beforeProgress = null;
            _pendingFlushes.Clear();
            _pendingProgressFlushes.Clear();
            _nextPollAt = 0f;
            _reconcileAfterDisconnect = _lastSnapshot != null || _lastProgressSnapshot != null;
            _pendingQuestReplays.Clear();
            _pendingProgressReplays.Clear();
            _questReplayProgressAt.Clear();
            _observedDroppedReliable = 0;
            _resyncPending = false;
        }

        /// <summary>
        /// Safety net for quest flags changed outside NPC dialogue (quest-item pickups,
        /// scripts, cutscenes). Runs at 1 Hz while connected and idle; the first snapshot
        /// after a connection only seeds the baseline, so joining cannot overwrite the
        /// partner's existing progress.
        /// </summary>
        public void Poll()
        {
            if (!CanSync || PlayerData.instance == null) return;

            ObserveSave();
            TrackReliableDrops();

            // Retry quest batches that were refused during an earlier peer catch-up.
            if ((_pendingQuestReplays.Count > 0 || _pendingProgressReplays.Count > 0) &&
                _plugin.SessionState is { } session)
            {
                foreach (var peer in session.RemotePeerIds)
                {
                    if (_pendingQuestReplays.TryGetValue(peer, out var replay)) PumpQuestReplay(peer, replay);
                    if (_pendingProgressReplays.TryGetValue(peer, out var progressReplay)) PumpProgressReplay(peer, progressReplay);
                }
            }

            if (_resyncPending && _plugin.ActiveTransport!.ReliableBacklogCount <= NetworkLimits.ResyncBacklogThreshold)
            {
                _resyncPending = false;
                SendFullSnapshot();
            }

            // Dialogue hooks send their own diff; do not duplicate it from the poll.
            if (_before != null || _pendingFlushes.Count > 0) return;
            if (Time.unscaledTime < _nextPollAt) return;
            _nextPollAt = Time.unscaledTime + 1f;

            QuestFlagSnapshot current;
            try
            {
                current = Capture();
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[QuestSync] Poll capture failed: {ex.Message}");
                return;
            }

            if (_lastSnapshot == null)
            {
                // Do not seed the baseline with an empty snapshot captured before PlayerData
                // has loaded. Otherwise the next poll would diff empty -> full and broadcast
                // every tracked flag, potentially overwriting the partner's newer state.
                if (PlayerData.instance == null) return;
                _lastSnapshot = current;
                try { _lastProgressSnapshot ??= CaptureProgress(); }
                catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[QuestSync] Progress seed failed: {ex.Message}"); }
                return;
            }

            var changes = QuestFlagDiff.Compute(_lastSnapshot, current);
            _lastSnapshot = current;
            SendChanges(changes);

            try
            {
                var progress = CaptureProgress();
                if (_lastProgressSnapshot == null)
                {
                    _lastProgressSnapshot = progress;
                }
                else
                {
                    SendProgressChanges(DiffProgress(_lastProgressSnapshot, progress));
                    _lastProgressSnapshot = progress;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[QuestSync] Progress poll failed: {ex.Message}");
            }
        }

        private void TrackReliableDrops()
        {
            if (_plugin.ActiveTransport is not IReliableDropDiagnostics diagnostics) return;

            long dropped = diagnostics.DroppedReliablePackets;
            if (dropped < _observedDroppedReliable)
            {
                _observedDroppedReliable = dropped;
            }
            else if (dropped > _observedDroppedReliable)
            {
                _observedDroppedReliable = dropped;
                _resyncPending = true;
            }
        }

        /// <summary>
        /// Replays locally authored flags after the transport dropped a reliable packet.
        /// </summary>
        private void SendFullSnapshot() => ReplayAuthoredChanges();

        public void ClearAuthoredChanges()
        {
            ResetSession();
            _journalSave = null;
            _lastSnapshot = null;
            _lastProgressSnapshot = null;
            _beforeProgress = null;
            _pendingProgressFlushes.Clear();
            _reconcileAfterDisconnect = false;
            _authoredChanges.Clear();
            _authoredProgress.Clear();
        }

        private void ObserveSave()
        {
            var save = PlayerData.instance;
            if (ReferenceEquals(_journalSave, save)) return;
            ClearAuthoredChanges();
            _journalSave = save;
        }

        public void RemovePeer(NetworkPeerId peer)
        {
            _pendingQuestReplays.Remove(peer);
            _pendingProgressReplays.Remove(peer);
            _questReplayProgressAt.Remove(peer);
        }

        internal bool HasPendingCatchUp(NetworkPeerId peer) =>
            _pendingQuestReplays.ContainsKey(peer) || _pendingProgressReplays.ContainsKey(peer);
        internal float GetQuestReplayProgressAt(NetworkPeerId peer) =>
            _questReplayProgressAt.TryGetValue(peer, out float progressAt) ? progressAt : 0f;

        public void ReplayAuthoredChanges(NetworkPeerId? peer = null)
        {
            if (!CanSync || PlayerData.instance == null) return;
            ObserveSave();
            _lastSnapshot ??= Capture();
            if (_reconcileAfterDisconnect)
            {
                var current = Capture();
                foreach (var change in QuestFlagDiff.Compute(_lastSnapshot, current))
                    _authoredChanges[change.Key] = change.Value;
                _lastSnapshot = current;
                _reconcileAfterDisconnect = false;
            }

            if (peer.HasValue)
            {
                // The replay queue already covers the authored journal; only when it is empty
                // (a fresh peer, or a peer whose previous replay drained) do we seed it with
                // the current full snapshot, so progress made before the session still reaches
                // a late joiner without duplicating already-queued keys.
                int queuedBefore = MergeFullSnapshot(peer.Value);
                if (queuedBefore > 0) SyncDiagnostics.QuestSnapshotKeysQueued += queuedBefore;
                if (_authoredChanges.Count > 0)
                {
                    var replay = GetQuestReplay(peer.Value);
                    foreach (var key in _authoredChanges.Keys) replay.Enqueue(key);
                    PumpQuestReplay(peer.Value, replay);
                }
                if (_authoredProgress.Count > 0)
                {
                    var progressReplay = GetProgressReplay(peer.Value);
                    foreach (var key in _authoredProgress.Keys) progressReplay.Enqueue(key);
                    PumpProgressReplay(peer.Value, progressReplay);
                }
                return;
            }

            var changes = new List<QuestFlagChange>(_authoredChanges.Count);
            foreach (var pair in _authoredChanges)
                changes.Add(new QuestFlagChange(pair.Key, pair.Value));
            SendChanges(changes);
            if (_authoredProgress.Count > 0)
            {
                var progressChanges = new List<(ProgressKey, QuestProgressValue)>(_authoredProgress.Count);
                foreach (var pair in _authoredProgress) progressChanges.Add((pair.Key, pair.Value));
                SendProgressChanges(progressChanges);
            }
        }

        private int MergeFullSnapshot(NetworkPeerId peer)
        {
            var snapshot = Capture();
            int bools = 0;
            int ints = 0;

            foreach (var pair in snapshot.EnumerateBools())
            {
                if (!pair.Value) continue;
                // Never overwrite a journaled value: authored changes (session progress,
                // including values received from a guest) take precedence over the save snapshot.
                if (_authoredChanges.ContainsKey(pair.Key)) continue;
                _authoredChanges[pair.Key] = QuestFlagValue.FromBool(true);
                bools++;
            }

            foreach (var pair in snapshot.EnumerateInts())
            {
                if (pair.Value <= 0) continue;
                if (_authoredChanges.ContainsKey(pair.Key)) continue;
                _authoredChanges[pair.Key] = QuestFlagValue.FromInt(pair.Value);
                ints++;
            }

            int progress = 0;
            try
            {
                var currentProgress = CaptureProgress();
                foreach (var pair in currentProgress)
                {
                    if (pair.Value.IsDefault) continue;
                    // Authored journal (session progress / received peer updates) wins over
                    // the save snapshot so reconnecting never lowers recorded quest progress.
                    if (_authoredProgress.ContainsKey(pair.Key)) continue;
                    _authoredProgress[pair.Key] = pair.Value;
                    progress++;
                }
                if (_lastProgressSnapshot == null) _lastProgressSnapshot = currentProgress;
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[QuestSync] Progress full snapshot failed: {ex.Message}");
            }

            int added = bools + ints + progress;
            if (added == 0) return 0;

            string message = progress > 0
                ? $"[QuestSync] full snapshot for peer {peer.Value}: {bools} bool + {ints} int flag(s) + {progress} quest progress entry(ies) merged"
                : $"[QuestSync] full snapshot for peer {peer.Value}: {bools} bool + {ints} int flag(s) merged";
            SyncDiagnostics.Note(message);
            SilksongCoopPlugin.LogInfo(message);
            return added;
        }

        private QuestReplay GetQuestReplay(NetworkPeerId peer)
        {
            if (!_pendingQuestReplays.TryGetValue(peer, out var replay))
                _pendingQuestReplays[peer] = replay = new QuestReplay();
            return replay;
        }

        private void PumpQuestReplay(NetworkPeerId peer, QuestReplay replay)
        {
            float now = Time.unscaledTime;
            if (now < replay.NextAttempt) return;
            var transport = _plugin.ActiveTransport!;
            var entries = new List<QuestFlagEntry>(QuestStatePacket.MaxEntries);
            for (int batch = 0; batch < 4 && replay.Keys.Count > 0; batch++)
            {
                entries.Clear();
                int encodedSize = QuestStatePacket.EncodedOverhead;
                int consumed = 0;
                foreach (var key in replay.Keys)
                {
                    if (!_authoredChanges.TryGetValue(key, out var value)) { consumed++; continue; }
                    int entrySize = GetQuestEntrySize(key, value.Kind);
                    if (entrySize > 0)
                    {
                        if (QuestBatchFull(entries.Count, encodedSize, entrySize)) break;
                        entries.Add(CreateQuestEntry(key, value));
                        encodedSize += entrySize;
                    }
                    consumed++;
                }

                if (entries.Count > 0)
                {
                    if (!SendBatch(transport, entries, peer)) break;
                    _questReplayProgressAt[peer] = now;
                }
                for (int i = 0; i < consumed; i++) replay.Queued.Remove(replay.Keys.Dequeue());
            }

            if (replay.Keys.Count == 0) _pendingQuestReplays.Remove(peer);
            else replay.NextAttempt = now + 0.25f;
        }

        /// <summary>
        /// Applies a quest-state packet from the partner. Only cached, allowlisted fields
        /// can be written; unknown names are ignored defensively.
        /// </summary>
        public void ApplyRemote(QuestStatePacket packet)
        {
            if (!Enabled || packet.Entries == null || packet.Count <= 0) return;

            var playerData = PlayerData.instance;
            if (playerData == null) return;
            ObserveSave();

            int applied = 0;
            using (RemoteApplyScope.Begin())
            {
                try
                {
                    int count = Math.Min(packet.Count, packet.Entries.Length);
                    for (int i = 0; i < count; i++)
                    {
                        var entry = packet.Entries[i];
                        if (entry.Kind == QuestFlagKind.Bool &&
                            _boolFields.TryGetValue(entry.Key, out var boolAccessor))
                        {
                            // Quest flags are monotonic: a true flag must not be cleared by a
                            // stale remote packet. Only apply when the remote value advances.
                            bool current = boolAccessor.Get(playerData);
                            if (entry.BoolValue && !current)
                            {
                                boolAccessor.Set(playerData, true);
                                _before?.SetBool(entry.Key, true);
                                for (int p = 0; p < _pendingFlushes.Count; p++)
                                    _pendingFlushes[p].SetBool(entry.Key, true);
                                _lastSnapshot?.SetBool(entry.Key, true);
                                applied++;
                            }
                            else if (!entry.BoolValue && !current)
                            {
                                // Both sides agree it is false; keep baselines in sync.
                                _before?.SetBool(entry.Key, false);
                                for (int p = 0; p < _pendingFlushes.Count; p++)
                                    _pendingFlushes[p].SetBool(entry.Key, false);
                                _lastSnapshot?.SetBool(entry.Key, false);
                            }
                            if (entry.BoolValue)
                                _authoredChanges[entry.Key] = QuestFlagValue.FromBool(true);
                        }
                        else if (entry.Kind == QuestFlagKind.Int &&
                                 _intFields.TryGetValue(entry.Key, out var intAccessor))
                        {
                            int current = intAccessor.Get(playerData);
                            // Quest stages only move forward; a lower stage must not roll
                            // back a newer local/remote one.
                            if (entry.IntValue > current)
                            {
                                intAccessor.Set(playerData, entry.IntValue);
                                _before?.SetInt(entry.Key, entry.IntValue);
                                for (int p = 0; p < _pendingFlushes.Count; p++)
                                    _pendingFlushes[p].SetInt(entry.Key, entry.IntValue);
                                _lastSnapshot?.SetInt(entry.Key, entry.IntValue);
                                applied++;
                            }
                            else if (entry.IntValue == current)
                            {
                                _before?.SetInt(entry.Key, current);
                                for (int p = 0; p < _pendingFlushes.Count; p++)
                                    _pendingFlushes[p].SetInt(entry.Key, current);
                                _lastSnapshot?.SetInt(entry.Key, current);
                            }
                            // Keep guest progress for late joins even when the host save
                            // already has a higher stage. An older packet cannot lower the journal.
                            if (!_authoredChanges.TryGetValue(entry.Key, out var recorded) ||
                                entry.IntValue > recorded.IntValue)
                                _authoredChanges[entry.Key] = QuestFlagValue.FromInt(entry.IntValue);
                        }
                    }
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[QuestSync] Failed applying remote quest flags: {ex.Message}");
                }
            }

            if (applied > 0)
            {
                SilksongCoopPlugin.LogInfo($"[QuestSync] Applied {applied} remote quest flag(s)");
            }
        }

        private IEnumerator FlushAfterDelay(QuestFlagSnapshot before, Dictionary<ProgressKey, QuestProgressValue>? beforeProgress, int generation)
        {
            yield return new WaitForSecondsRealtime(FlushDelaySeconds);

            try
            {
                if (generation != _generation) yield break;
                if (!CanSync) yield break;

                QuestFlagSnapshot after;
                try
                {
                    after = Capture();
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[QuestSync] Failed capturing quest flags: {ex.Message}");
                    yield break;
                }

                List<QuestFlagChange> changes;
                try
                {
                    changes = QuestFlagDiff.Compute(before, after);
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[QuestSync] Failed diffing quest flags: {ex.Message}");
                    yield break;
                }

                _lastSnapshot = after;
                SendChanges(changes);

                try
                {
                    var afterProgress = CaptureProgress();
                    if (beforeProgress != null)
                        SendProgressChanges(DiffProgress(beforeProgress, afterProgress));
                    else
                        SendProgressChanges(DiffProgress(_lastProgressSnapshot ?? afterProgress, afterProgress));
                    _lastProgressSnapshot = afterProgress;
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[QuestSync] Failed diffing quest progress: {ex.Message}");
                }
            }
            finally
            {
                // Remove only this flush's baseline; another dialogue may still be waiting.
                _pendingFlushes.Remove(before);
                if (beforeProgress != null) _pendingProgressFlushes.Remove(beforeProgress);
            }
        }

        private QuestFlagSnapshot Capture()
        {
            var snapshot = new QuestFlagSnapshot();
            var playerData = PlayerData.instance;
            if (playerData == null) return snapshot;

            foreach (var pair in _boolFields)
            {
                snapshot.SetBool(pair.Key, pair.Value.Get(playerData));
            }

            foreach (var pair in _intFields)
            {
                snapshot.SetInt(pair.Key, pair.Value.Get(playerData));
            }

            return snapshot;
        }

        private void SendChanges(List<QuestFlagChange> changes)
        {
            if (changes.Count == 0 || !CanSync) return;

            var transport = _plugin.ActiveTransport!;
            foreach (var change in changes)
                _authoredChanges[change.Key] = change.Value;
            var entries = new List<QuestFlagEntry>(Math.Min(changes.Count, QuestStatePacket.MaxEntries));
            int encodedSize = QuestStatePacket.EncodedOverhead;

            for (int i = 0; i < changes.Count; i++)
            {
                var change = changes[i];
                int entrySize = GetQuestEntrySize(change.Key, change.Value.Kind);
                if (entrySize == 0) continue;

                // Split by serialized size as well as by entry count: 64 long PlayerData
                // names exceed the UDP receive buffer even though they pass the old
                // MaxEntries check, and an oversized reliable datagram is never delivered.
                if (QuestBatchFull(entries.Count, encodedSize, entrySize))
                {
                    SendBatch(transport, entries, null);
                    entries.Clear();
                    encodedSize = QuestStatePacket.EncodedOverhead;
                }

                entries.Add(CreateQuestEntry(change.Key, change.Value));
                encodedSize += entrySize;
            }

            if (entries.Count > 0)
                SendBatch(transport, entries, null);
        }

        private static int GetQuestEntrySize(string key, QuestFlagKind kind)
        {
            int size = QuestStatePacket.GetEntryEncodedSize(key, kind);
            // A single name that cannot fit even in an otherwise empty packet would make
            // every batch overflow, so drop just that flag with a clear log line.
            if (QuestStatePacket.EncodedOverhead + size <= QuestStatePacket.MaxEncodedBytes) return size;
            SilksongCoopPlugin.LogWarn($"[QuestSync] Skipping oversized quest flag '{key}' ({size} bytes, limit {QuestStatePacket.MaxEncodedBytes})");
            return 0;
        }

        private static bool QuestBatchFull(int count, int encodedSize, int entrySize) =>
            count >= QuestStatePacket.MaxEntries || encodedSize + entrySize > QuestStatePacket.MaxEncodedBytes;

        private static QuestFlagEntry CreateQuestEntry(string key, QuestFlagValue value) => new QuestFlagEntry
        {
            Key = key,
            Kind = value.Kind,
            IntValue = value.IntValue,
            BoolValue = value.BoolValue
        };

        private bool SendBatch(INetworkTransport transport, List<QuestFlagEntry> entries, NetworkPeerId? target)
        {
            var packet = new QuestStatePacket
            {
                Header = new PacketHeader(PacketType.QuestState, NetworkChannels.World, ++_sequence, NetworkClock.NowMs),
                Count = entries.Count,
                Entries = entries.ToArray()
            };

            if (target.HasValue)
            {
                // Authored changes are replayed during peer catch-up, so a refusal only
                // delays the flags — surface it instead of dropping silently.
                return PacketSender.SendTo(transport, target.Value, packet, DeliveryMethod.ReliableOrdered,
                    NetworkChannels.World, QuestStatePacket.MaxEncodedBytes, logContext: "[QuestSync]", diagnostics: null);
            }
            var peers = _plugin.SessionState?.RemotePeerIds;
            if (peers == null) return false;

            bool accepted = true;
            foreach (var peer in peers)
            {
                // Initial catch-up will replay the journal to matching peers.
                if (!_canShare(peer)) continue;
                if (PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered,
                        NetworkChannels.World, QuestStatePacket.MaxEncodedBytes, diagnostics: null, logContext: "[QuestSync]"))
                    continue;

                accepted = false;
                var replay = GetQuestReplay(peer);
                foreach (var entry in entries) replay.Enqueue(entry.Key);
            }
            return accepted;
        }

        private ProgressReplay GetProgressReplay(NetworkPeerId peer)
        {
            if (!_pendingProgressReplays.TryGetValue(peer, out var replay))
                _pendingProgressReplays[peer] = replay = new ProgressReplay();
            return replay;
        }

        private void PumpProgressReplay(NetworkPeerId peer, ProgressReplay replay)
        {
            float now = Time.unscaledTime;
            if (now < replay.NextAttempt) return;
            var transport = _plugin.ActiveTransport!;
            var entries = new List<QuestProgressEntry>(QuestProgressPacket.MaxEntries);
            for (int batch = 0; batch < 4 && replay.Keys.Count > 0; batch++)
            {
                entries.Clear();
                int encodedSize = QuestProgressPacket.EncodedOverhead;
                int consumed = 0;
                foreach (var key in replay.Keys)
                {
                    if (!_authoredProgress.TryGetValue(key, out var value)) { consumed++; continue; }
                    int entrySize = QuestProgressPacket.GetEntryEncodedSize(key.Name);
                    if (entrySize > QuestProgressPacket.MaxEncodedBytes - QuestProgressPacket.EncodedOverhead) { consumed++; continue; }
                    if (entries.Count >= QuestProgressPacket.MaxEntries ||
                        encodedSize + entrySize > QuestProgressPacket.MaxEncodedBytes) break;
                    entries.Add(CreateProgressEntry(key, value));
                    encodedSize += entrySize;
                    consumed++;
                }

                if (entries.Count > 0)
                {
                    if (!SendProgressBatch(transport, entries, peer)) break;
                    _questReplayProgressAt[peer] = now;
                }
                for (int i = 0; i < consumed; i++) replay.Queued.Remove(replay.Keys.Dequeue());
            }

            if (replay.Keys.Count == 0) _pendingProgressReplays.Remove(peer);
            else replay.NextAttempt = now + 0.25f;
        }

        private void SendProgressChanges(List<(ProgressKey Key, QuestProgressValue Value)> changes)
        {
            if (changes.Count == 0 || !CanSync) return;

            foreach (var change in changes)
                _authoredProgress[change.Key] = change.Value;

            var transport = _plugin.ActiveTransport!;
            var entries = new List<QuestProgressEntry>(QuestProgressPacket.MaxEntries);
            int encodedSize = QuestProgressPacket.EncodedOverhead;

            for (int i = 0; i < changes.Count; i++)
            {
                var change = changes[i];
                int entrySize = QuestProgressPacket.GetEntryEncodedSize(change.Key.Name);
                if (entrySize > QuestProgressPacket.MaxEncodedBytes - QuestProgressPacket.EncodedOverhead) continue;

                if (entries.Count >= QuestProgressPacket.MaxEntries ||
                    encodedSize + entrySize > QuestProgressPacket.MaxEncodedBytes)
                {
                    SendProgressBatch(transport, entries, null);
                    entries.Clear();
                    encodedSize = QuestProgressPacket.EncodedOverhead;
                }

                entries.Add(CreateProgressEntry(change.Key, change.Value));
                encodedSize += entrySize;
            }

            if (entries.Count > 0)
                SendProgressBatch(transport, entries, null);
        }

        private static QuestProgressEntry CreateProgressEntry(ProgressKey key, QuestProgressValue value) => new QuestProgressEntry
        {
            Kind = key.Rumour ? QuestProgressKind.Rumour : QuestProgressKind.Completion,
            Name = key.Name,
            Flags = (byte)((value.HasBeenSeen ? QuestProgressPacket.FlagSeen : 0) |
                           (value.IsAccepted ? QuestProgressPacket.FlagAccepted : 0) |
                           (value.IsCompleted ? QuestProgressPacket.FlagCompleted : 0) |
                           (value.WasEverCompleted ? QuestProgressPacket.FlagEverCompleted : 0)),
            Count = key.Rumour ? 0 : Math.Clamp(value.Count, 0, PacketValidator.MaxQuestProgressCount)
        };

        private static QuestProgressValue FromProgressEntry(QuestProgressEntry entry) => new QuestProgressValue
        {
            HasBeenSeen = (entry.Flags & QuestProgressPacket.FlagSeen) != 0,
            IsAccepted = (entry.Flags & QuestProgressPacket.FlagAccepted) != 0,
            IsCompleted = (entry.Flags & QuestProgressPacket.FlagCompleted) != 0,
            WasEverCompleted = (entry.Flags & QuestProgressPacket.FlagEverCompleted) != 0,
            Count = entry.Kind == QuestProgressKind.Rumour ? 0 : entry.Count
        };

        private static bool IsValidProgressEntry(QuestProgressEntry entry)
        {
            var probe = new QuestProgressPacket
            {
                Count = 1,
                Entries = new[] { entry }
            };
            return PacketValidator.ValidateQuestProgress(probe);
        }

        private bool SendProgressBatch(INetworkTransport transport, List<QuestProgressEntry> entries, NetworkPeerId? target)
        {
            // Drop entries the receiver's validator would reject (oversized or control-char
            // names, out-of-range counters): a single bad entry made the peer discard the
            // whole batch while the sender still marked it delivered.
            int write = 0;
            for (int i = 0; i < entries.Count; i++)
            {
                if (IsValidProgressEntry(entries[i]))
                    entries[write++] = entries[i];
            }
            if (write < entries.Count) entries.RemoveRange(write, entries.Count - write);
            if (entries.Count == 0) return true;

            var packet = new QuestProgressPacket
            {
                Header = new PacketHeader(PacketType.QuestProgress, NetworkChannels.World, ++_sequence, NetworkClock.NowMs),
                Count = entries.Count,
                Entries = entries.ToArray()
            };
            if (!PacketValidator.ValidateQuestProgress(packet)) return false;

            if (target.HasValue)
            {
                bool ok = PacketSender.SendTo(transport, target.Value, packet, DeliveryMethod.ReliableOrdered,
                    NetworkChannels.World, QuestProgressPacket.MaxEncodedBytes, logContext: "[QuestSync]", diagnostics: null);
                if (ok) SyncDiagnostics.QuestProgressSent++;
                return ok;
            }

            var peers = _plugin.SessionState?.RemotePeerIds;
            if (peers == null) return false;

            bool accepted = true;
            foreach (var peer in peers)
            {
                if (!_canShare(peer)) continue;
                if (PacketSender.SendTo(transport, peer, packet, DeliveryMethod.ReliableOrdered,
                        NetworkChannels.World, QuestProgressPacket.MaxEncodedBytes, diagnostics: null, logContext: "[QuestSync]"))
                {
                    SyncDiagnostics.QuestProgressSent++;
                    continue;
                }

                accepted = false;
                var replay = GetProgressReplay(peer);
                foreach (var entry in entries)
                    replay.Enqueue(new ProgressKey(entry.Kind == QuestProgressKind.Rumour, entry.Name ?? string.Empty));
            }
            return accepted;
        }

        /// <summary>
        /// Applies global quest completion/rumour progress from the partner. Entries are
        /// merged monotonically into PlayerData.QuestCompletionData / QuestRumourData and
        /// recorded in the authored journal so late joiners receive them.
        /// </summary>
        public void ApplyRemoteProgress(QuestProgressPacket packet)
        {
            if (!Enabled || packet.Entries == null || packet.Count <= 0) return;

            var playerData = PlayerData.instance;
            if (playerData == null) return;
            ObserveSave();

            var completions = new Dictionary<string, QuestProgressValue>(StringComparer.Ordinal);
            var rumours = new Dictionary<string, QuestProgressValue>(StringComparer.Ordinal);
            int count = Math.Min(packet.Count, packet.Entries.Length);
            for (int i = 0; i < count; i++)
            {
                var entry = packet.Entries[i];
                if (string.IsNullOrEmpty(entry.Name)) continue;
                var value = FromProgressEntry(entry);
                if (entry.Kind == QuestProgressKind.Rumour)
                    rumours[entry.Name] = value;
                else
                    completions[entry.Name] = value;
            }

            int applied = 0;
            using (RemoteApplyScope.Begin())
            {
                try
                {
                    applied += QuestProgressAccess.Apply(playerData, rumour: false, completions);
                    applied += QuestProgressAccess.Apply(playerData, rumour: true, rumours);
                    if (applied > 0) QuestProgressAccess.IncrementQuestVersion();
                }
                catch (Exception ex)
                {
                    SilksongCoopPlugin.LogWarn($"[QuestSync] Failed applying remote quest progress: {ex.Message}");
                }
            }

            try
            {
                foreach (var pair in completions) RecordRemoteProgress(new ProgressKey(false, pair.Key), pair.Value);
                foreach (var pair in rumours) RecordRemoteProgress(new ProgressKey(true, pair.Key), pair.Value);
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[QuestSync] Failed recording remote quest progress: {ex.Message}");
            }

            if (applied > 0)
            {
                SyncDiagnostics.QuestProgressApplied += applied;
                SilksongCoopPlugin.LogInfo($"[QuestSync] Applied {applied} remote quest progress entry(ies)");
            }
        }

        private void RecordRemoteProgress(ProgressKey key, QuestProgressValue remote)
        {
            QuestProgressValue merged;
            if (_authoredProgress.TryGetValue(key, out var journaled))
                merged = QuestProgressValue.Merge(journaled, remote);
            else
                merged = remote;
            if (!merged.IsDefault) _authoredProgress[key] = merged;

            MergeIntoProgressSnapshot(_lastProgressSnapshot, key, remote);
            MergeIntoProgressSnapshot(_beforeProgress, key, remote);
            for (int i = 0; i < _pendingProgressFlushes.Count; i++)
                MergeIntoProgressSnapshot(_pendingProgressFlushes[i], key, remote);
        }

        private static void MergeIntoProgressSnapshot(Dictionary<ProgressKey, QuestProgressValue>? snapshot, ProgressKey key, QuestProgressValue remote)
        {
            if (snapshot == null) return;
            if (snapshot.TryGetValue(key, out var existing))
                snapshot[key] = QuestProgressValue.Merge(existing, remote);
            else
                snapshot[key] = remote;
        }

        private void CacheQuestFields()
        {
            try
            {
                foreach (var field in typeof(PlayerData).GetFields(FieldFlags))
                {
                    if (field.IsInitOnly || field.IsLiteral) continue;
                    if (!QuestFlagFilter.IsQuestRelated(field.Name)) continue;

                    if (field.FieldType == typeof(bool))
                    {
                        _boolFields[field.Name] = CreateBoolAccessor(field);
                    }
                    else if (field.FieldType == typeof(int))
                    {
                        _intFields[field.Name] = CreateIntAccessor(field);
                    }
                }

                SilksongCoopPlugin.LogInfo(
                    $"[QuestSync] Tracking {_boolFields.Count} bool and {_intFields.Count} int quest flag(s)");
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[QuestSync] Failed caching PlayerData fields: {ex.Message}");
            }
        }

        /// <summary>
        /// Builds a typed bool accessor pair once. Compilation failures (for example a field
        /// declared on an unexpected base type) fall back to reflection so quest sync keeps
        /// working instead of dropping the flag.
        /// </summary>
        private static BoolAccessor CreateBoolAccessor(FieldInfo field)
        {
            try
            {
                var instance = Expression.Parameter(typeof(PlayerData), "data");
                var value = Expression.Parameter(typeof(bool), "value");
                var fieldAccess = Expression.Field(instance, field);

                var getter = Expression.Lambda<Func<PlayerData, bool>>(fieldAccess, instance).Compile();
                var setter = Expression.Lambda<Action<PlayerData, bool>>(
                    Expression.Assign(fieldAccess, value), instance, value).Compile();
                return new BoolAccessor(getter, setter);
            }
            catch
            {
                return new BoolAccessor(
                    data => field.GetValue(data) is bool current && current,
                    (data, current) => field.SetValue(data, current));
            }
        }

        /// <summary>
        /// Builds a typed int accessor pair once, with the same reflection fallback as the
        /// bool path.
        /// </summary>
        private static IntAccessor CreateIntAccessor(FieldInfo field)
        {
            try
            {
                var instance = Expression.Parameter(typeof(PlayerData), "data");
                var value = Expression.Parameter(typeof(int), "value");
                var fieldAccess = Expression.Field(instance, field);

                var getter = Expression.Lambda<Func<PlayerData, int>>(fieldAccess, instance).Compile();
                var setter = Expression.Lambda<Action<PlayerData, int>>(
                    Expression.Assign(fieldAccess, value), instance, value).Compile();
                return new IntAccessor(getter, setter);
            }
            catch
            {
                return new IntAccessor(
                    data => field.GetValue(data) is int current ? current : 0,
                    (data, current) => field.SetValue(data, current));
            }
        }
    }

    /// <summary>
    /// Reflection adapter for PlayerData.QuestCompletionData / QuestRumourData. Uses
    /// reflection so the same source file compiles against the lightweight test shims
    /// and tolerates future field renames without crashing the session.
    /// </summary>
    internal static class QuestProgressAccess
    {
        private const BindingFlags FieldFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo? CompletionField = typeof(PlayerData).GetField("QuestCompletionData", FieldFlags);
        private static readonly FieldInfo? RumourField = typeof(PlayerData).GetField("QuestRumourData", FieldFlags);
        private static readonly MethodInfo? IncrementVersionMethod = FindIncrementVersion();

        public static Dictionary<string, QuestProgressValue> Capture(PlayerData playerData, bool rumour)
        {
            var result = new Dictionary<string, QuestProgressValue>(StringComparer.Ordinal);
            var field = rumour ? RumourField : CompletionField;
            if (field == null) return result;
            object? list;
            try { list = field.GetValue(playerData); }
            catch { return result; }
            if (list == null) return result;

            try
            {
                var listType = list.GetType();
                var enumerate = listType.GetMethod("Enumerate", BindingFlags.Instance | BindingFlags.Public, null, Type.EmptyTypes, null);
                if (enumerate == null) return result;
                if (!(enumerate.Invoke(list, null) is IEnumerable entries)) return result;
                foreach (var item in entries)
                {
                    if (item == null) continue;
                    var itemType = item.GetType();
                    string? name = itemType.GetProperty("Key")?.GetValue(item) as string;
                    object? data = itemType.GetProperty("Value")?.GetValue(item);
                    if (string.IsNullOrEmpty(name) || data == null) continue;
                    var value = ReadValue(data, rumour);
                    if (!value.IsDefault) result[name!] = value;
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[QuestSync] Failed reading {(rumour ? "QuestRumourData" : "QuestCompletionData")}: {ex.Message}");
            }
            return result;
        }

        public static int Apply(PlayerData playerData, bool rumour, Dictionary<string, QuestProgressValue> remote)
        {
            if (remote.Count == 0) return 0;
            var field = rumour ? RumourField : CompletionField;
            if (field == null) return 0;
            object? list;
            try { list = field.GetValue(playerData); }
            catch { return 0; }
            if (list == null) return 0;

            int applied = 0;
            try
            {
                var listType = list.GetType();
                MethodInfo? getData = null;
                MethodInfo? setData = null;
                foreach (var method in listType.GetMethods(BindingFlags.Instance | BindingFlags.Public))
                {
                    var parameters = method.GetParameters();
                    if (method.Name == "GetData" && parameters.Length == 1 && parameters[0].ParameterType == typeof(string))
                        getData = method;
                    else if (method.Name == "SetData" && parameters.Length == 2 && parameters[0].ParameterType == typeof(string))
                        setData = method;
                }
                if (getData == null || setData == null) return 0;
                Type dataType = getData.ReturnType;
                foreach (var pair in remote)
                {
                    try
                    {
                        object? currentObj = getData.Invoke(list, new object[] { pair.Key });
                        QuestProgressValue local = currentObj == null ? default : ReadValue(currentObj, rumour);
                        QuestProgressValue merged = QuestProgressValue.Merge(local, pair.Value);
                        if (merged.Equals(local)) continue;
                        object? boxed = dataType.IsValueType ? Activator.CreateInstance(dataType) : null;
                        if (boxed == null) continue;
                        WriteValue(dataType, boxed, merged, rumour);
                        setData.Invoke(list, new object[] { pair.Key, boxed });
                        applied++;
                    }
                    catch (Exception ex)
                    {
                        SilksongCoopPlugin.LogWarn($"[QuestSync] Failed applying quest progress '{pair.Key}': {ex.Message}");
                    }
                }
            }
            catch (Exception ex)
            {
                SilksongCoopPlugin.LogWarn($"[QuestSync] Failed writing {(rumour ? "QuestRumourData" : "QuestCompletionData")}: {ex.Message}");
            }
            return applied;
        }

        private static QuestProgressValue ReadValue(object data, bool rumour)
        {
            var type = data.GetType();
            return new QuestProgressValue
            {
                HasBeenSeen = ReadBool(type, data, "HasBeenSeen"),
                IsAccepted = ReadBool(type, data, "IsAccepted"),
                IsCompleted = !rumour && ReadBool(type, data, "IsCompleted"),
                WasEverCompleted = !rumour && ReadBool(type, data, "WasEverCompleted"),
                Count = rumour ? 0 : ReadInt(type, data, "CompletedCount")
            };
        }

        private static void WriteValue(Type type, object target, QuestProgressValue value, bool rumour)
        {
            WriteBool(type, target, "HasBeenSeen", value.HasBeenSeen);
            WriteBool(type, target, "IsAccepted", value.IsAccepted);
            if (!rumour)
            {
                WriteBool(type, target, "IsCompleted", value.IsCompleted);
                WriteBool(type, target, "WasEverCompleted", value.WasEverCompleted);
                WriteInt(type, target, "CompletedCount", value.Count);
            }
        }

        private static bool ReadBool(Type type, object target, string name)
        {
            var field = type.GetField(name, FieldFlags);
            return field != null && field.FieldType == typeof(bool) && field.GetValue(target) is bool value && value;
        }

        private static int ReadInt(Type type, object target, string name)
        {
            var field = type.GetField(name, FieldFlags);
            return field != null && field.FieldType == typeof(int) && field.GetValue(target) is int value ? value : 0;
        }

        private static void WriteBool(Type type, object target, string name, bool value)
        {
            var field = type.GetField(name, FieldFlags);
            if (field != null && field.FieldType == typeof(bool)) field.SetValue(target, value);
        }

        private static void WriteInt(Type type, object target, string name, int value)
        {
            var field = type.GetField(name, FieldFlags);
            if (field != null && field.FieldType == typeof(int)) field.SetValue(target, value);
        }

        public static void IncrementQuestVersion()
        {
            try { IncrementVersionMethod?.Invoke(null, null); }
            catch { /* optional UI refresh */ }
        }

        private static MethodInfo? FindIncrementVersion()
        {
            try
            {
                var questManager = typeof(PlayerData).Assembly.GetType("QuestManager");
                return questManager?.GetMethod("IncrementVersion", BindingFlags.Public | BindingFlags.Static, null, Type.EmptyTypes, null);
            }
            catch { return null; }
        }
    }
}
