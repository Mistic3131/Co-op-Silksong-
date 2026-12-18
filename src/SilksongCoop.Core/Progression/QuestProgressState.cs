using System;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// Progress of a single quest completion or rumour entry. Silksong keeps the global
    /// quest line inside <c>PlayerData.QuestCompletionData</c> / <c>QuestRumourData</c>
    /// (named lists of structs) rather than in PlayerData bool fields; those entries are
    /// merged monotonically so a stale packet can never roll a quest back.
    /// </summary>
    public struct QuestProgressValue : IEquatable<QuestProgressValue>
    {
        public bool HasBeenSeen;
        public bool IsAccepted;
        public bool IsCompleted;
        public bool WasEverCompleted;
        public int Count;

        public bool IsDefault =>
            !HasBeenSeen && !IsAccepted && !IsCompleted && !WasEverCompleted && Count == 0;

        /// <summary>
        /// Monotonic merge: flags are OR-ed, completion wins over acceptance, and the
        /// highest counter survives. A completed quest is always treated as accepted and
        /// ever-completed, matching FullQuestBase.SilentlyComplete().
        /// </summary>
        public static QuestProgressValue Merge(QuestProgressValue local, QuestProgressValue remote)
        {
            bool completed = local.IsCompleted || remote.IsCompleted;
            return new QuestProgressValue
            {
                HasBeenSeen = local.HasBeenSeen || remote.HasBeenSeen,
                IsAccepted = local.IsAccepted || remote.IsAccepted || completed,
                IsCompleted = completed,
                WasEverCompleted = local.WasEverCompleted || remote.WasEverCompleted || completed,
                Count = Math.Max(local.Count, remote.Count)
            };
        }

        public bool Equals(QuestProgressValue other) =>
            HasBeenSeen == other.HasBeenSeen &&
            IsAccepted == other.IsAccepted &&
            IsCompleted == other.IsCompleted &&
            WasEverCompleted == other.WasEverCompleted &&
            Count == other.Count;

        public override bool Equals(object? obj) => obj is QuestProgressValue other && Equals(other);

        public override int GetHashCode() =>
            HashCode.Combine(HasBeenSeen, IsAccepted, IsCompleted, WasEverCompleted, Count);

        public static bool operator ==(QuestProgressValue left, QuestProgressValue right) => left.Equals(right);
        public static bool operator !=(QuestProgressValue left, QuestProgressValue right) => !left.Equals(right);

        public override string ToString() =>
            $"seen={HasBeenSeen}, accepted={IsAccepted}, completed={IsCompleted}, ever={WasEverCompleted}, count={Count}";
    }
}
