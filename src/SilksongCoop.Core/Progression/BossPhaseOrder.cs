using System;
using System.Collections.Generic;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// Engine-agnostic helper for deciding which of two PlayMaker boss FSM states is
    /// "further" along the boss phase graph. Used to reject regressing the guest's boss
    /// back to an earlier phase while still accepting forward transitions.
    /// </summary>
    public static class BossPhaseOrder
    {
        /// <summary>
        /// True iff <paramref name="candidate"/> differs from <paramref name="current"/>,
        /// both are non-empty, <paramref name="candidate"/> is reachable from
        /// <paramref name="current"/> through at least one transition, and
        /// <paramref name="current"/> is not reachable from <paramref name="candidate"/>.
        /// Null transitions, empty names and equal names return false.
        /// </summary>
        public static bool IsFurther(
            string? candidate,
            string? current,
            IReadOnlyDictionary<string, IReadOnlyCollection<string>>? transitions)
        {
            if (transitions == null)
                return false;
            if (string.IsNullOrEmpty(candidate) || string.IsNullOrEmpty(current))
                return false;
            if (string.Equals(candidate, current, StringComparison.Ordinal))
                return false;

            return Reaches(current!, candidate!, transitions) &&
                   !Reaches(candidate!, current!, transitions);
        }

        /// <summary>
        /// True when <paramref name="to"/> is reachable from <paramref name="from"/> in at
        /// least one transition. Missing keys have no outgoing edges. Cycle-safe (visited).
        /// </summary>
        public static bool Reaches(
            string? from,
            string? to,
            IReadOnlyDictionary<string, IReadOnlyCollection<string>>? transitions)
        {
            if (transitions == null)
                return false;
            if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to))
                return false;

            var visited = new HashSet<string>(StringComparer.Ordinal);
            var queue = new Queue<string>();
            visited.Add(from!);
            queue.Enqueue(from!);

            while (queue.Count > 0)
            {
                string node = queue.Dequeue();
                if (!transitions.TryGetValue(node, out var edges) || edges == null)
                    continue;

                foreach (string next in edges)
                {
                    if (string.IsNullOrEmpty(next))
                        continue;
                    if (string.Equals(next, to, StringComparison.Ordinal))
                        return true;
                    if (visited.Add(next))
                        queue.Enqueue(next);
                }
            }

            return false;
        }
    }
}