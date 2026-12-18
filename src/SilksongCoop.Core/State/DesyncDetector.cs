using System;
using System.Collections.Generic;
using SilksongCoop.Core.Events;
using SilksongCoop.Core.Networking;

namespace SilksongCoop.Core.State
{
    /// <summary>
    /// Detects desynchronization between peers by comparing state checksums.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Both peers sample the shared state once per <see cref="CheckIntervalSeconds"/> using a
    /// round number derived from wall-clock time (see <see cref="DesyncRoundSchedule"/>), so
    /// equal rounds describe the same instant. Checksums are only compared within a round;
    /// comparing a fresh local sample against a remote one taken seconds earlier reported a
    /// desync on every legitimate state change.
    /// </para>
    /// <para>
    /// A small history of local samples is retained because unreliable checksum frames can
    /// arrive after the local peer has already sampled the next round. Keeping only the latest
    /// sample silently skipped those comparisons.
    /// </para>
    /// </remarks>
    public class DesyncDetector
    {
        public class DesyncDetectedEvent : GameEvent
        {
            public string LocalChecksum { get; set; } = string.Empty;
            public string RemoteChecksum { get; set; } = string.Empty;
            public string Context { get; set; } = string.Empty;

            /// <summary>
            /// Round label of the sample that triggered the report, so callers can look up
            /// the state signature that was actually compared instead of logging whatever
            /// the current (already converged) state happens to be.
            /// </summary>
            public uint Round { get; set; }
        }

        private const int MaxRetainedRounds = 8;
        private const int MaxPendingSendersPerRound = 64;

        private readonly IEventBus _eventBus;
        private readonly Dictionary<uint, uint> _localSamples = new Dictionary<uint, uint>();
        private readonly Dictionary<uint, Dictionary<ulong, (uint Checksum, string Context)>> _pendingRemote =
            new Dictionary<uint, Dictionary<ulong, (uint Checksum, string Context)>>();
        private readonly List<uint> _pruneScratch = new List<uint>(MaxRetainedRounds);

        private struct MismatchTracker
        {
            public uint LastRound;
            public int Count;
        }

        private readonly Dictionary<ulong, MismatchTracker> _mismatchTrackers = new Dictionary<ulong, MismatchTracker>();

        private float _lastReportTime = float.NegativeInfinity;
        private readonly Dictionary<ulong, float> _lastReportTimeBySender = new Dictionary<ulong, float>();
        private uint _newestLocalRound;
        private bool _hasLocalSample;

        public float CheckIntervalSeconds { get; set; } = 5f;
        public float ReportCooldownSeconds { get; set; } = 10f;

        /// <summary>
        /// How many distinct mismatching rounds for the same peer are required before a
        /// desync is reported. A matching round resets the count. Shared currency is
        /// delta-synced and may legitimately differ for a few seconds after a pickup or a
        /// wallet seed, so the Unity layer raises this to 3–4 (and keeps currency out of
        /// the checksum). The default stays 1 for callers/tests that expect immediate
        /// reporting.
        /// </summary>
        public int MismatchConfirmationsRequired { get; set; } = 1;

        /// <summary>
        /// Maximum distance (in round labels) between two mismatching samples for them to
        /// still count towards the same confirmation sequence. Frame stalls or a skipped
        /// sampling bucket widen the gap between rounds; the previous logic reset the
        /// confirmation whenever the gap exceeded two rounds, so a genuinely persistent
        /// divergence was never confirmed.
        /// </summary>
        public int MismatchConfirmationWindowRounds { get; set; } = 8;
        public bool Enabled { get; set; } = true;

        public DesyncDetector(IEventBus eventBus)
        {
            _eventBus = eventBus ?? throw new ArgumentNullException(nameof(eventBus));
        }

        /// <summary>
        /// Stores the local sample for <paramref name="round"/> and compares it with a
        /// remote sample for the same round that arrived early, if any.
        /// </summary>
        public void Update(float now, uint localChecksum, uint round)
        {
            if (!Enabled) return;

            if (!_hasLocalSample)
            {
                _newestLocalRound = round;
                _hasLocalSample = true;
            }
            else if (IsNewerRound(round, _newestLocalRound))
            {
                _newestLocalRound = round;
            }
            else if (unchecked((int)(round - _newestLocalRound)) <= -MaxRetainedRounds)
            {
                // The wall clock stepped backwards by more than the retention window (manual
                // clock change, VM resume). Samples from the old timeline can never be
                // compared with the new round numbers, so start a fresh history instead of
                // pruning every new sample until the clock catches up.
                _localSamples.Clear();
                _pendingRemote.Clear();
                _newestLocalRound = round;
            }

            _localSamples[round] = localChecksum;
            Prune();

            if (_pendingRemote.TryGetValue(round, out var earlyRemotes))
            {
                _pendingRemote.Remove(round);
                foreach (var early in earlyRemotes)
                {
                    ReportIfMismatch(early.Key, localChecksum, early.Value.Checksum, round, now, early.Value.Context);
                }
            }
        }

        /// <summary>
        /// Handles a remote sample. Samples that belong to a round the local peer has not
        /// reached yet are buffered and compared by the next <see cref="Update"/>; samples
        /// for an older round are compared against the retained local history.
        /// </summary>
        /// <returns>True when a desync event was published.</returns>
        public bool OnRemoteChecksumReceived(uint remoteChecksum, uint round, float now, string context = "state")
            => OnRemoteChecksumReceived(default, remoteChecksum, round, now, context);

        /// <summary>
        /// Handles a remote sample from a specific peer so early checksums from multiple
        /// guests in the same round do not overwrite one another before the local sample runs.
        /// </summary>
        public bool OnRemoteChecksumReceived(NetworkPeerId sender, uint remoteChecksum, uint round, float now, string context = "state")
        {
            if (!Enabled) return false;

            if (_localSamples.TryGetValue(round, out uint localChecksum))
                return ReportIfMismatch(sender.Value, localChecksum, remoteChecksum, round, now, context);

            if (!_pendingRemote.TryGetValue(round, out var bySender))
            {
                bySender = new Dictionary<ulong, (uint Checksum, string Context)>();
                _pendingRemote[round] = bySender;
            }
            if (bySender.Count < MaxPendingSendersPerRound || bySender.ContainsKey(sender.Value))
            {
                bySender[sender.Value] = (remoteChecksum, context);
            }
            Prune();
            return false;
        }

        private static bool IsNewerRound(uint candidate, uint reference)
        {
            return unchecked((int)(candidate - reference)) > 0;
        }

        private bool ReportIfMismatch(ulong senderKey, uint localChecksum, uint remoteChecksum, uint round, float now, string context)
        {
            int required = Math.Max(1, MismatchConfirmationsRequired);
            if (remoteChecksum == localChecksum)
            {
                // Divergence settled: the next mismatch starts a fresh confirmation sequence.
                _mismatchTrackers.Remove(senderKey);
                return false;
            }
            if (required > 1 && !CountConfirmation(senderKey, round, required))
                return false;
            // Per-sender cooldown: with three players a report about one peer must not
            // suppress detecting a real divergence with another peer in the same window.
            if (_lastReportTimeBySender.TryGetValue(senderKey, out float lastBySender) &&
                now - lastBySender < ReportCooldownSeconds) return false;
            _lastReportTimeBySender[senderKey] = now;
            _lastReportTime = now;
            _mismatchTrackers.Remove(senderKey);
            _eventBus.Publish(new DesyncDetectedEvent
            {
                LocalChecksum = localChecksum.ToString("X8"),
                RemoteChecksum = remoteChecksum.ToString("X8"),
                Context = string.IsNullOrEmpty(context) ? $"round {round}" : $"{context} (round {round})",
                Round = round
            });
            return true;
        }

        /// <summary>
        /// Records a mismatching sample for <paramref name="senderKey"/> and returns true
        /// once <paramref name="required"/> distinct mismatching rounds were seen within
        /// <see cref="MismatchConfirmationWindowRounds"/>. Repeats of the same round do not
        /// count twice; a gap wider than the window restarts the sequence.
        /// </summary>
        private bool CountConfirmation(ulong senderKey, uint round, int required)
        {
            if (_mismatchTrackers.TryGetValue(senderKey, out var tracker))
            {
                if (round == tracker.LastRound) return false;
                int gap = unchecked((int)(round - tracker.LastRound));
                if (gap > 0 && gap <= Math.Max(1, MismatchConfirmationWindowRounds))
                {
                    tracker.Count++;
                    tracker.LastRound = round;
                    if (tracker.Count >= required) return true;
                    _mismatchTrackers[senderKey] = tracker;
                    return false;
                }
            }
            _mismatchTrackers[senderKey] = new MismatchTracker { LastRound = round, Count = 1 };
            return required <= 1;
        }

        private void Prune()
        {
            if (!_hasLocalSample)
            {
                // Without a local timeline there is no modular reference point, but the
                // pending map must still stay bounded while detection is paused (partner in
                // another scene or clone not spawned yet).
                if (_pendingRemote.Count > MaxRetainedRounds)
                    _pendingRemote.Clear();
                return;
            }

            PruneMap(_localSamples);
            PruneMap(_pendingRemote);
        }

        private void PruneMap<TValue>(Dictionary<uint, TValue> samples)
        {
            if (samples.Count == 0) return;

            // Drop rounds that fell out of the retention window. Keep
            // MaxRetainedRounds entries including the current one.
            _pruneScratch.Clear();
            foreach (uint round in samples.Keys)
            {
                if (unchecked((int)(round - _newestLocalRound)) <= -MaxRetainedRounds)
                    _pruneScratch.Add(round);
            }
            for (int i = 0; i < _pruneScratch.Count; i++)
                samples.Remove(_pruneScratch[i]);

            // Keep the samples closest to the local round: those are the first that will be
            // compared. Distance is absolute so a burst of old samples is pruned from the
            // oldest end, while a clock jump into the future is pruned from the farthest end.
            while (samples.Count > MaxRetainedRounds)
            {
                uint farthestRound = 0;
                long farthestDistance = -1;
                bool found = false;

                foreach (uint round in samples.Keys)
                {
                    int delta = unchecked((int)(round - _newestLocalRound));
                    long distance = delta < 0 ? -(long)delta : delta;
                    if (distance > farthestDistance)
                    {
                        farthestDistance = distance;
                        farthestRound = round;
                        found = true;
                    }
                }

                if (!found) break;
                samples.Remove(farthestRound);
            }
        }

        /// <summary>
        /// Computes a stable FNV-1a checksum over a caller-supplied state signature.
        /// The signature must contain only state both peers are expected to share
        /// (scene, progression, shared currency), never per-player positions or health.
        /// </summary>
        public uint ComputeChecksumValue(string stateSignature)
        {
            unchecked
            {
                uint hash = 2166136261;
                string signature = stateSignature ?? string.Empty;

                for (int i = 0; i < signature.Length; i++)
                {
                    char c = signature[i];
                    hash ^= (byte)c;
                    hash *= 16777619;
                    hash ^= (byte)(c >> 8);
                    hash *= 16777619;
                }

                return hash;
            }
        }

        public void Reset()
        {
            _lastReportTime = float.NegativeInfinity;
            _lastReportTimeBySender.Clear();
            _newestLocalRound = 0;
            _hasLocalSample = false;
            _localSamples.Clear();
            _pendingRemote.Clear();
            _mismatchTrackers.Clear();
            _pruneScratch.Clear();
        }
    }
}
