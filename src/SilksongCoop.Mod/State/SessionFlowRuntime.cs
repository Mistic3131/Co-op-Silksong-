using System;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Cross-feature snapshot of the Waiting Room and synchronised start state. Written by
    /// <see cref="SilksongCoop.Mod.Coordinators.SessionFlowCoordinator"/> every frame and
    /// readable by other features (for example boss coordination, which should not act on
    /// game events while the session is still held in the waiting room).
    /// </summary>
    public static class SessionFlowRuntime
    {
        /// <summary>True while the waiting room is open and the gate is holding gameplay.</summary>
        public static bool IsWaitingRoomActive { get; private set; }

        /// <summary>True after the host's Start moment passed (late joiners enter immediately).</summary>
        public static bool IsSessionStarted { get; private set; }

        /// <summary>True while gameplay input is held by the waiting-room gate.</summary>
        public static bool IsGateActive { get; private set; }

        /// <summary>Raised when any of the flags changes.</summary>
        public static event Action? Changed;

        internal static void Update(bool waitingRoomActive, bool sessionStarted, bool gateActive)
        {
            if (IsWaitingRoomActive == waitingRoomActive &&
                IsSessionStarted == sessionStarted &&
                IsGateActive == gateActive)
                return;

            IsWaitingRoomActive = waitingRoomActive;
            IsSessionStarted = sessionStarted;
            IsGateActive = gateActive;
            try { Changed?.Invoke(); }
            catch (Exception ex) { SilksongCoopPlugin.LogWarn($"[SessionFlow] Runtime Changed handler failed: {ex.Message}"); }
        }

        /// <summary>Clears every flag (session end or plugin unload).</summary>
        internal static void Reset() => Update(false, false, false);
    }
}
