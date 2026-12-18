using System;

namespace SilksongCoop.Core.Progression
{
    /// <summary>
    /// Personal rides: the Bellway, the flea caravan and the submersible are each player's
    /// own. A ride's cinematic scene (<c>Cinematic_Stag_travel</c>,
    /// <c>Cinematic_Submarine_travel</c>) and the ride rooms of the Act 1 catalog are never
    /// shared: no state is followed into them, no cutscene is followed while the local hero
    /// is inside one, and the friend is never pulled along. Unity-free so it is unit-tested
    /// without the game.
    /// </summary>
    public static class RideRule
    {
        /// <summary>The game's cinematic travel scenes (GameManager.IsFastTravelScene).</summary>
        public static readonly string[] FastTravelScenes =
        {
            "Cinematic_Stag_travel",
            "Cinematic_Submarine_travel"
        };

        /// <summary>Whether a scene is a fast-travel cinematic (a ride in progress).</summary>
        public static bool IsTravelScene(string? scene)
        {
            if (string.IsNullOrEmpty(scene)) return false;
            for (int i = 0; i < FastTravelScenes.Length; i++)
                if (string.Equals(FastTravelScenes[i], scene, StringComparison.Ordinal)) return true;
            return false;
        }

        /// <summary>Whether this scene is a personal-ride room of the catalog (a ride's departure).</summary>
        public static bool IsRideRoom(string? scene)
        {
            if (string.IsNullOrEmpty(scene)) return false;
            foreach (var entry in CutsceneCatalog.InRoom(scene))
                if (IsRide(entry)) return true;
            return false;
        }

        /// <summary>Whether the entry is a personal ride (keeps_hero in the catalog).</summary>
        public static bool IsRide(CutsceneEntry? entry) => entry?.KeepsHero == true;

        /// <summary>
        /// Whether a cutscene state in this room may be followed at all: never while the
        /// local hero is in a travel cinematic, and never a ride's own states (the ride is
        /// its rider's).
        /// </summary>
        public static bool FollowsHere(CutsceneEntry? entry, string? localScene)
        {
            if (entry == null) return false;
            if (IsTravelScene(localScene)) return false;
            if (IsRide(entry)) return false;
            return true;
        }

        /// <summary>
        /// Whether a ride's state is one the room plays only as effects: the object's
        /// register events and sounds, and the object leaves at a leave state; the FSM is
        /// never set to it (it would fade this game's screen and change its room).
        /// </summary>
        public static bool LeavesAt(CutsceneEntry? entry, string? state)
        {
            if (entry == null || string.IsNullOrEmpty(state)) return false;
            for (int i = 0; i < entry.LeaveAt.Count; i++)
                if (string.Equals(entry.LeaveAt[i], state, StringComparison.Ordinal)) return true;
            return false;
        }
    }
}
