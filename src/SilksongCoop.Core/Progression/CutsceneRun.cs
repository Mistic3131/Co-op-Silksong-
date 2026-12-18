using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// One cutscene FSM of this game's room as the players follow each other's (Unity-free,
    /// ported from the Silkbound reference's CutsceneRun). Tracks whether the cutscene has
    /// started (entered one of its start states, on its own or by a follow), whether this
    /// game leads it (it started on its own: its player set the cutscene off), the states it
    /// entered since, and whether a state another game's FSM entered moves this one there.
    /// Each game runs its own cutscene on its own hero; a follow only keeps them in step past
    /// what waits for one player (a talk's press, a bind, a trigger only that player's hero
    /// touched). One game leads a run: a follower's own states are never sent back, so a
    /// state it skipped would not send the leader back.
    /// </summary>
    public sealed class CutsceneRun
    {
        private readonly IReadOnlyCollection<string> _starts;
        private readonly IReadOnlyCollection<string> _skip;
        private readonly HashSet<string> _entered = new HashSet<string>(StringComparer.Ordinal);
        private ushort _seen;

        public CutsceneRun(CutsceneEntry entry)
            : this(entry.Start, entry.Skip)
        {
        }

        /// <param name="starts">States that start the cutscene.</param>
        /// <param name="skip">States never followed (a crest's To Memory).</param>
        public CutsceneRun(IEnumerable<string> starts, IEnumerable<string>? skip = null)
        {
            _starts = new List<string>(starts);
            _skip = new List<string>(skip ?? Array.Empty<string>());
        }

        /// <summary>Whether the run has started.</summary>
        public bool Started { get; private set; }

        /// <summary>Whether this game's run started on its own: it leads, others follow it.</summary>
        public bool Leads { get; private set; }

        /// <summary>How many states this run told the other games: the last one's number.</summary>
        public ushort Sent { get; private set; }

        /// <summary>Whether this game is currently in a run (started, not yet reset).</summary>
        public bool Active => Started && Leads;

        /// <summary>
        /// This game's FSM entered a state, on its own or by a follow (<paramref name="followed"/>):
        /// whether the other games in the room are told. They are told each state a leading
        /// run's FSM entered first and on its own, from the start state on.
        /// </summary>
        public bool Entered(string state, bool followed)
        {
            if (string.IsNullOrEmpty(state)) return false;
            if (!Started && Contains(_starts, state))
            {
                Started = true;
                Leads = !followed;
            }
            if (followed)
            {
                _entered.Add(state);
                return false;
            }
            // A local transition of a run this game is not leading belongs to this game's own
            // cutscene only: it must not be remembered as entered (Follows would refuse that
            // state later) and must not be told to the room.
            if (!Started || !Leads) return false;
            if (!_entered.Add(state)) return false;
            Sent++;
            return true;
        }

        /// <summary>
        /// Another game's FSM entered a state, the <paramref name="seq"/>-th its leader told:
        /// whether this game's FSM, now in <paramref name="current"/>, goes there. A leading
        /// run follows nobody; before its start only to a start state (never into the middle);
        /// once started by a follow to each state it has not entered, so it never starts
        /// twice or goes back to a state it passed. A state told before one already seen (a
        /// resend that came in late) moves nothing.
        /// </summary>
        public bool Follows(ushort seq, string state, string? current)
        {
            if (seq <= _seen) return false;
            _seen = seq;
            if (string.IsNullOrEmpty(state)) return false;
            if (Contains(_skip, state)) return false;
            if (Leads) return false;
            if (string.Equals(state, current, StringComparison.Ordinal)) return false;
            return Started ? !_entered.Contains(state) : Contains(_starts, state);
        }

        /// <summary>Records that a followed state was entered (by a follow).</summary>
        public void MarkFollowed(string state)
        {
            if (!string.IsNullOrEmpty(state)) _entered.Add(state);
        }

        /// <summary>
        /// This run yields to the host's run (a state the host told arrives while this game
        /// was leading its own copy of the cutscene): it becomes a follower and forgets the
        /// states it entered on its own, so the host's next states are applied here.
        /// </summary>
        public void Yield()
        {
            Leads = false;
            _entered.Clear();
            _seen = 0;
        }

        /// <summary>The cutscene is over (release or cancel): a new talk is each game's own.</summary>
        public void Reset()
        {
            Started = false;
            Leads = false;
            _entered.Clear();
            _seen = 0;
            Sent = 0;
        }

        private static bool Contains(IReadOnlyCollection<string> values, string state)
        {
            foreach (var value in values)
                if (string.Equals(value, state, StringComparison.Ordinal)) return true;
            return false;
        }
    }
}
