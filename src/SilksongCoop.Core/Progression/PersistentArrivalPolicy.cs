using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// What an arriving persistent value does to a lever (<c>Lever_tk2d</c> / <c>Lever</c>)
    /// that is already live in the current room. Ported from Silkbound's
    /// <c>PersistentApply.ForLever</c>: a value that arrives from another player for a
    /// lever that is off here must play the lever's own hit (sound, animation, delayed
    /// gates) instead of the game's load path, which sets the lever on at once and jumps
    /// its gates open with none of the opening sequence.
    /// </summary>
    public enum LeverArrival
    {
        /// <summary>The game's own load of the saved value (<c>PersistentBoolItem.OnSetSaveState</c>).</summary>
        Load,
        /// <summary>The lever is already on here.</summary>
        Nothing,
        /// <summary>Play the lever's own hit path.</summary>
        Hit
    }

    /// <summary>
    /// What an arriving saved int does to a live <c>StateChangeSequence</c> (a bell
    /// shrine and similar staged world objects).
    /// </summary>
    public enum SequenceArrival
    {
        /// <summary>The game's own load of the saved value.</summary>
        Load,
        /// <summary>The sequence is at this state (or ahead of it) already.</summary>
        Nothing,
        /// <summary>Enter the states up to the value as the acting player's game entered them.</summary>
        Play
    }

    /// <summary>
    /// One FSM state reduced to what <see cref="PersistentArrivalPolicy.DoneState"/> needs:
    /// its name, the event its <c>BoolTest</c> of the <c>Activated</c> bool sends when the
    /// bool is true (null when the state has no such test) and its transitions by event.
    /// </summary>
    public readonly struct PersistentFsmState
    {
        public PersistentFsmState(string name, string? doneEvent, IReadOnlyDictionary<string, string> transitions)
        {
            Name = name;
            DoneEvent = doneEvent;
            Transitions = transitions;
        }

        public string Name { get; }
        public string? DoneEvent { get; }
        public IReadOnlyDictionary<string, string> Transitions { get; }
    }

    /// <summary>
    /// Pure arrival rules for replicated persistent world values. They mirror Silkbound's
    /// <c>PersistentApply</c> (Dahshan228/silkbound, 0.3.21–0.3.33) so engine-agnostic
    /// tests exercise the same decisions the mod makes when a <c>PersistentState</c>
    /// packet reaches a room that already has the object loaded.
    /// </summary>
    public static class PersistentArrivalPolicy
    {
        /// <summary>
        /// Decides how an arriving bool should be applied to a live lever.
        /// <paramref name="arriving"/> is false only for the game's own room load.
        /// </summary>
        public static LeverArrival ForLever(bool arriving, bool activated) =>
            !arriving ? LeverArrival.Load : activated ? LeverArrival.Nothing : LeverArrival.Hit;

        /// <summary>
        /// Whether an arriving "open" value for a gate is left to the lever of this room
        /// that is already on here: that lever's own delayed sequence will open the gate,
        /// so loading the value would open it early with no animation.
        /// </summary>
        public static bool LeftToItsLever(bool arriving, bool leverOn) => arriving && leverOn;

        /// <summary>
        /// Decides how an arriving int should be applied to a live
        /// <c>StateChangeSequence</c>. A live sequence behind the value plays its states
        /// forward; loading the value through <c>OnSetSaveState</c> would send it through
        /// the returning paths (or jump to the last state when the complete flag is
        /// already set) with none of the OnEnter events.
        /// </summary>
        public static SequenceArrival ForSequence(int arriving, int current, bool live) =>
            !live ? SequenceArrival.Load : arriving > current ? SequenceArrival.Play : SequenceArrival.Nothing;

        /// <summary>
        /// The state an arriving "done" value sends a saved object's FSM to, or null when
        /// it must be left alone. The FSM of such an object checks its <c>Activated</c>
        /// bool once as the room loads and then waits; loading the value into its
        /// variable does nothing to a live FSM that sits in the wait state, so it is sent
        /// along the check's done event. A state busy elsewhere (the local player's own
        /// interaction) does not match and plays out on its own.
        /// </summary>
        /// <param name="current">The FSM's active state name.</param>
        /// <param name="states">Each state: name, done event of its Activated check, transitions by event.</param>
        public static string? DoneState(string? current, IReadOnlyList<PersistentFsmState>? states)
        {
            if (string.IsNullOrEmpty(current) || states == null) return null;
            for (int i = 0; i < states.Count; i++)
            {
                var state = states[i];
                var doneEvent = state.DoneEvent;
                var transitions = state.Transitions;
                if (doneEvent == null || transitions == null) continue;
                if (transitions.TryGetValue("FINISHED", out var waiting) &&
                    string.Equals(waiting, current, StringComparison.Ordinal) &&
                    transitions.TryGetValue(doneEvent, out var done))
                {
                    return done;
                }
            }
            return null;
        }
    }
}
