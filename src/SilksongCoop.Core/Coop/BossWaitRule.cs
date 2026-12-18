using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Coop
{
    /// <summary>One connected player as the host sees them for the waiting rule.</summary>
    public readonly struct PlayerPresence
    {
        public ushort PeerId { get; }
        public string Name { get; }
        public bool Connected { get; }
        public bool InArena { get; }

        public PlayerPresence(ushort peerId, string? name, bool connected, bool inArena)
        {
            PeerId = peerId;
            Name = string.IsNullOrEmpty(name) ? peerId.ToString() : name!;
            Connected = connected;
            InArena = inArena;
        }
    }

    /// <summary>Result of evaluating who is still missing from the boss arena.</summary>
    public readonly struct WaitResult
    {
        public bool Allowed { get; }
        public string[] Missing { get; }
        public int Present { get; }
        public int Total { get; }

        public WaitResult(bool allowed, string[] missing, int present, int total)
        {
            Allowed = allowed;
            Missing = missing ?? Array.Empty<string>();
            Present = present;
            Total = total;
        }
    }

    /// <summary>
    /// "A boss fight starts only when every connected player is inside its arena." Pure and Unity-free so both
    /// the host code and unit tests use the same rule.
    /// </summary>
    public static class BossWaitRule
    {
        /// <summary>Waiting applies only when the rule is on and at least two players are connected.</summary>
        public static bool ShouldWait(bool waitForAll, int connectedPlayers) => waitForAll && connectedPlayers >= 2;

        /// <summary>
        /// Evaluates the connected players: allowed when every connected player is in the arena. Missing players
        /// are sorted alphabetically (ordinal ignore case) as in the reference.
        /// </summary>
        public static WaitResult Evaluate(IEnumerable<PlayerPresence>? players)
        {
            var connected = new List<PlayerPresence>();
            if (players != null)
            {
                foreach (var p in players)
                {
                    if (p.Connected) connected.Add(p);
                }
            }

            var missing = new List<string>();
            for (int i = 0; i < connected.Count; i++)
            {
                if (!connected[i].InArena) missing.Add(connected[i].Name);
            }
            missing.Sort(StringComparer.OrdinalIgnoreCase);
            int present = connected.Count - missing.Count;
            return new WaitResult(missing.Count == 0, missing.ToArray(), present, connected.Count);
        }

        /// <summary>Chat line while the fight waits: <c>Waiting for Bob, Carol (1 of 3 in the arena)</c>.</summary>
        public static string Message(WaitResult result) =>
            $"Waiting for {string.Join(", ", result.Missing)} ({result.Present} of {result.Total} in the arena)";
    }

    /// <summary>
    /// Host-side wait bookkeeping: remembers the held boss and suppresses repeated chat lines when nothing
    /// changed (no spam).
    /// </summary>
    public sealed class BossWaitTracker
    {
        public string BossKey { get; private set; } = string.Empty;
        public bool Waiting { get; private set; }
        public string LastMessage { get; private set; } = string.Empty;

        /// <summary>A new hold for <paramref name="bossKey"/>: the next message is announced again.</summary>
        public void Begin(string bossKey)
        {
            BossKey = bossKey ?? string.Empty;
            Waiting = true;
            LastMessage = string.Empty;
        }

        /// <summary>
        /// Observes a wait evaluation. Returns the chat line only when the wait is still on and the line changed
        /// since the last announce; otherwise null.
        /// </summary>
        public string? Observe(WaitResult result)
        {
            if (!Waiting || result.Allowed) return null;
            string message = BossWaitRule.Message(result);
            if (string.Equals(message, LastMessage, StringComparison.Ordinal)) return null;
            LastMessage = message;
            return message;
        }

        public void Reset()
        {
            BossKey = string.Empty;
            Waiting = false;
            LastMessage = string.Empty;
        }
    }

    /// <summary>
    /// The "wait up to 5 seconds" hold used for wave arenas and slow guest scenes: while not everyone is ready,
    /// the hold starts counting at the first check and lets the fight go once the timeout ran out.
    /// </summary>
    public sealed class ArenaHold
    {
        public const float DefaultTimeoutSeconds = 5f;

        private float? _since;

        public float TimeoutSeconds { get; }

        public ArenaHold(float timeoutSeconds = DefaultTimeoutSeconds)
        {
            TimeoutSeconds = timeoutSeconds < 0f ? 0f : timeoutSeconds;
        }

        /// <summary>True while the hold is still waiting for a late player.</summary>
        public bool IsWaiting => _since.HasValue;

        /// <summary>
        /// True when the held start may go: everybody is ready now, or the timeout elapsed since the hold first
        /// found someone missing. Ready again resets the timer for the next hold.
        /// </summary>
        public bool MayGo(bool allReady, float now)
        {
            if (allReady)
            {
                _since = null;
                return true;
            }
            if (!_since.HasValue) _since = now;
            return now - _since.Value >= TimeoutSeconds;
        }

        /// <summary>Seconds elapsed since the hold started waiting (0 when nobody is missing).</summary>
        public float Waited(float now) => _since.HasValue ? Math.Max(0f, now - _since.Value) : 0f;

        public void Reset() => _since = null;
    }

    /// <summary>What a following game does with one of its wave arenas for the host's arena.</summary>
    public enum ArenaSyncStep
    {
        None,
        Start,
        Wave,
        End,
        Open
    }

    /// <summary>
    /// Wave-arena synchronization rules ("wave arenas start and end together; every wave comes out for
    /// everyone"): a guest arena follows the host's start and wave index, and ends when the host ended it or won
    /// it. Pure, Unity-free.
    /// </summary>
    public static class ArenaSyncRule
    {
        public const float JoinWaitSeconds = 5f;

        /// <summary>
        /// Start (the arena's own start: gates shut) once the host's started and this one has not; then Wave (the
        /// next wave) while the waves this game started are behind the host's. Nothing once it ended here, or
        /// with no host wave yet (-1). kicked: the last wave this game started, or its own current wave.
        /// </summary>
        public static ArenaSyncStep WaveStep(bool started, bool completed, int kicked, int hostWave, bool canStart,
            bool pending = false, int waveCount = int.MaxValue) =>
            completed || pending || hostWave < 0 || hostWave >= waveCount ? ArenaSyncStep.None
            : !started ? (kicked < 0 && canStart ? ArenaSyncStep.Start : ArenaSyncStep.None)
            : kicked < hostWave ? ArenaSyncStep.Wave : ArenaSyncStep.None;

        /// <summary>
        /// End once the arena's win came and it has not ended here; Open once the shared completion arrived while
        /// it ran; else nothing so a later wave is never cut short.
        /// </summary>
        public static ArenaSyncStep EndStep(bool started, bool completed, bool won) =>
            completed ? (started ? ArenaSyncStep.Open : ArenaSyncStep.None)
            : won ? ArenaSyncStep.End : ArenaSyncStep.None;

        /// <summary>
        /// Whether a trigger walk-in should be held: waiting applies only with at least two players, and only for
        /// <see cref="JoinWaitSeconds"/> seconds while a player is still in the room.
        /// </summary>
        public static bool ShouldHoldTriggeredStart(bool waitForAll, int connectedPlayers, bool allInArena, float waitedSeconds) =>
            waitForAll && connectedPlayers >= 2 && !allInArena && waitedSeconds < JoinWaitSeconds;
    }
}
