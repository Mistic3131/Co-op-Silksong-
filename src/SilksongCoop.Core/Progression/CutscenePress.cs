using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// Steps a cutscene's listener states (a bind, a parry, the Needolin) that wait for a
    /// player's press, as the Silkbound reference's CutscenePress: a step is encoded as
    /// "from\nto" in a state packet whose sequence is 0 (sequence 0 marks a press, not a
    /// state its run told). A release or a timer is no press, so a player who does nothing
    /// never ends another's step.
    /// </summary>
    public static class CutscenePress
    {
        /// <summary>The listener action types whose press is a bind, a parry or the Needolin.</summary>
        public static readonly IReadOnlyCollection<string> ListenerTypes = new[]
        {
            "ListenForCast", "ListenForQuickCast", "ListenForQuickCastV2", "ListenForDreamNail"
        };

        /// <summary>The listener fields that mark a press (not a release or a not-pressed).</summary>
        public static readonly IReadOnlyCollection<string> PressFields = new[] { "wasPressed", "isPressed" };

        private const char Separator = '\u241F';

        /// <summary>A step as a cutscene state packet's state (sequence 0 marks it a press).</summary>
        public static string Encode(string from, string to) => from + Separator + to;

        /// <summary>A press packet's step, or null for one that is not.</summary>
        public static (string From, string To)? Decode(string? state)
        {
            if (string.IsNullOrEmpty(state)) return null;
            int cut = state!.IndexOf(Separator);
            return cut <= 0 || cut == state.Length - 1 ? null : (state.Substring(0, cut), state.Substring(cut + 1));
        }

        /// <summary>Whether the event that left a state is one of its listeners' press events.</summary>
        public static bool IsPress(string? eventName, IEnumerable<string> pressEvents)
        {
            if (string.IsNullOrEmpty(eventName)) return false;
            foreach (var press in pressEvents)
                if (string.Equals(press, eventName, StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>
        /// Whether another game's step moves this game's FSM, now in <paramref name="current"/>:
        /// only an FSM waiting in the step's from state, and never into that same state.
        /// </summary>
        public static bool Moves((string From, string To) step, string? current) =>
            string.Equals(current, step.From, StringComparison.Ordinal) &&
            !string.Equals(step.To, step.From, StringComparison.Ordinal);
    }
}
