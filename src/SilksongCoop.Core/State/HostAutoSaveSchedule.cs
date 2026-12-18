using System;

namespace SilksongCoop.Core.State
{
    /// <summary>
    /// Pure decision logic for host auto-save ("the host's game saves by itself every few minutes and
    /// whenever a friend leaves") and for the guest save guard ("a friend's own saves are never touched").
    /// Kept free of Unity and Harmony types so it can be unit-tested without the game.
    /// </summary>
    /// <remarks>
    /// Modelled on SSMP's <c>CoopAutoSave</c> (host) and <c>SaveGameUnlessFriend</c> (guest).
    /// </remarks>
    public static class HostAutoSaveSchedule
    {
        /// <summary>
        /// How long after a world change the periodic save waits before it is allowed to fire. Gives
        /// network-driven PlayerData writes (inventory, currency, world unlocks) a chance to settle so the
        /// save captures the state both players see, not a half-applied snapshot.
        /// </summary>
        public const double SettleSeconds = 2.0;

        /// <summary>
        /// Minimum gap between two host saves, whether periodic or caused by a peer leaving. Guards
        /// against a rapid leave/rejoin cycle and against a periodic save that has just started.
        /// </summary>
        public const double MinGapSeconds = 30.0;

        /// <summary>
        /// How long a pending (peer-left) save may wait for the host's hero to be back in control
        /// before it is dropped. Without this a request made while the host is at a bench or in a
        /// cutscene could fire minutes later when the request is no longer relevant.
        /// </summary>
        public const double MaxPendingSeconds = 120.0;

        /// <summary>
        /// Whether a save should be requested this tick.
        /// </summary>
        /// <param name="enabled">The user has auto-save enabled and the periodic interval (minutes) is positive.</param>
        /// <param name="intervalSeconds">Minutes * 60; ignored when <paramref name="enabled"/> is false.</param>
        /// <param name="now">Seconds, monotonic within the process (Unity unscaled time).</param>
        /// <param name="lastSaveAt">
        /// When the last save (or save request) happened. The caller initializes it to the session start so
        /// the first periodic save waits a full interval; 0 is treated as "now" (not due yet).
        /// </param>
        /// <param name="lastWorldChangeAt">When the world state last changed; 0 = unknown/none.</param>
        /// <param name="pendingSince">When a save was requested by a peer leaving; 0 = none pending.</param>
        /// <param name="saving">A save is currently in flight.</param>
        /// <param name="friendsPresent">At least one peer is connected.</param>
        /// <param name="inControl">The host's hero is in a safe, controllable gameplay state.</param>
        public static bool ShouldRequest(
            bool enabled,
            double intervalSeconds,
            double now,
            double lastSaveAt,
            double lastWorldChangeAt,
            double pendingSince,
            bool saving,
            bool friendsPresent,
            bool inControl)
        {
            if (saving) return false;
            if (!inControl) return false;

            // An initialized lastSaveAt of 0 means "never saved" — the first periodic save still waits
            // one interval (the caller normally sets it to the session start, this covers the rest).
            double sinceLast = lastSaveAt > 0.0 ? now - lastSaveAt : 0.0;
            bool minGapOk = sinceLast >= MinGapSeconds;

            if (pendingSince > 0.0 && now - pendingSince <= MaxPendingSeconds)
            {
                // A friend left: save out of schedule, as soon as the host is in control, but still
                // respecting the minimum gap so a rapid leave/rejoin cannot spam disk writes.
                return minGapOk;
            }

            if (!enabled || !friendsPresent) return false;
            if (intervalSeconds <= 0.0) return false;
            if (lastSaveAt <= 0.0) return false;
            if (sinceLast < intervalSeconds) return false;
            if (lastWorldChangeAt > 0.0 && now - lastWorldChangeAt < SettleSeconds) return false;
            return true;
        }

        /// <summary>
        /// True when the pending request has waited too long and should be dropped.
        /// </summary>
        public static bool PendingExpired(double now, double pendingSince)
            => pendingSince > 0.0 && now - pendingSince > MaxPendingSeconds;

        /// <summary>
        /// True when a guest must skip the game's own disk save because it is playing in the host's world.
        /// The host always saves; a guest never writes over its own slot while connected. A negative save
        /// slot (the game's <c>user://</c>/<c>user:/</c> pseudo-slot used for config and tutorial data) is
        /// not a save slot and is never suppressed.
        /// </summary>
        public static bool ShouldSuppressGuestSave(bool isConnected, bool isGuest, bool hasLoadedSave, int saveSlot)
            => isConnected && isGuest && hasLoadedSave && saveSlot >= 0;

        /// <summary>
        /// Same decision as the slot-aware overload when the save slot is not relevant (for example when
        /// no <c>int</c> could be read from the call arguments).
        /// </summary>
        public static bool ShouldSuppressGuestSave(bool isConnected, bool isGuest, bool hasLoadedSave)
            => isConnected && isGuest && hasLoadedSave;

        /// <summary>
        /// Converts the configured interval in minutes to seconds; 0 and negative values mean "off".
        /// Clamped to a sane upper bound (24 hours) so a typo cannot overflow.
        /// </summary>
        public static double IntervalSecondsFromMinutes(int minutes)
        {
            if (minutes <= 0) return 0.0;
            if (minutes > 1440) minutes = 1440;
            return minutes * 60.0;
        }
    }
}
