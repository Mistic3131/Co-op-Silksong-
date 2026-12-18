using System;

namespace SilksongCoop.Core.Visuals
{
    /// <summary>
    /// Phases of the dash trail visual effect lifecycle.
    /// </summary>
    public enum DashTrailPhase : byte
    {
        Idle = 0,
        Active = 1,
        Cooldown = 2
    }

    /// <summary>
    /// Controls the lifecycle and rendering of dash trail visual effects for co-op players.
    /// </summary>
    public interface IDashTrailController
    {
        DashTrailPhase CurrentPhase { get; }
        float ActiveTimeRemaining { get; }
        float CooldownTimeRemaining { get; }
        bool CanTriggerDash { get; }

        void TriggerDash(bool isAirDash, int playerSlot);
        void Update(float deltaTime, bool isGrounded, bool isWallSliding);
        void InterruptDash();
        void Reset();
        void GetTrailColor(int playerSlot, out float r, out float g, out float b, out float a);
    }

    /// <summary>
    /// Manages dash trail visual effect timing and color for co-op players.
    /// </summary>
    public class DashTrailLifecycle : IDashTrailController
    {
        public const float DefaultDashTime = 0.25f;
        public const float DefaultDashCooldown = 0.40f;

        /// <summary>Player 1 (host) dash trail: Hornet crimson.</summary>
        public const float Player1TrailR = 0.90f, Player1TrailG = 0.15f, Player1TrailB = 0.20f, Player1TrailA = 0.80f;
        /// <summary>Player 2 (slot 1) dash trail: azure / cyan.</summary>
        public const float Player2TrailR = 0.15f, Player2TrailG = 0.75f, Player2TrailB = 0.95f, Player2TrailA = 0.80f;
        /// <summary>Player 3 (slot 2) dash trail: magenta / violet, distinct from P1 crimson and P2 cyan.</summary>
        public const float Player3TrailR = 0.85f, Player3TrailG = 0.20f, Player3TrailB = 0.85f, Player3TrailA = 0.80f;

        /// <summary>Fades the dash rim light and snaps small residual values to zero.</summary>
        public static float FadeRimLight(float intensity, float deltaTime)
        {
            float remaining = intensity + (0f - intensity) * Math.Clamp(deltaTime * 5f, 0f, 1f);
            return remaining <= 0.05f ? 0f : remaining;
        }

        private DashTrailPhase _phase = DashTrailPhase.Idle;
        private float _activeTime;
        private float _cooldownTime;

        public DashTrailPhase CurrentPhase => _phase;
        public float ActiveTimeRemaining => _activeTime;
        public float CooldownTimeRemaining => _cooldownTime;
        public bool CanTriggerDash => _phase == DashTrailPhase.Idle;

        /// <summary>
        /// Triggers a dash visual effect for the specified player slot.
        /// </summary>
        /// <param name="isAirDash">True if this is an air dash, false for ground dash.</param>
        /// <param name="playerSlot">Zero-based player slot (0 = P1, 1 = P2, 2 = P3). Affects trail color selection.</param>
        public void TriggerDash(bool isAirDash, int playerSlot)
        {
            if (!CanTriggerDash) return;
            _phase = DashTrailPhase.Active;
            _activeTime = DefaultDashTime;
            _cooldownTime = DefaultDashCooldown;
        }

        /// <summary>
        /// Compatibility overload: maps the legacy boolean (isPlayer2) onto player slots
        /// (false -> slot 0, true -> slot 1) and forwards to <see cref="TriggerDash(bool,int)"/>.
        /// </summary>
        public void TriggerDash(bool isAirDash, bool isPlayer2)
        {
            TriggerDash(isAirDash, isPlayer2 ? 1 : 0);
        }

        /// <summary>
        /// Updates the dash trail lifecycle state based on elapsed time and player state.
        /// </summary>
        /// <param name="deltaTime">Time elapsed since last update in seconds.</param>
        /// <param name="isGrounded">True if the player is on the ground.</param>
        /// <param name="isWallSliding">True if the player is wall sliding.</param>
        public void Update(float deltaTime, bool isGrounded, bool isWallSliding)
        {
            if (isGrounded || isWallSliding)
            {
                if (_phase == DashTrailPhase.Cooldown)
                {
                    _phase = DashTrailPhase.Idle;
                    _cooldownTime = 0f;
                }
            }

            if (_phase == DashTrailPhase.Active)
            {
                _activeTime -= deltaTime;
                if (_activeTime <= 0f)
                {
                    _phase = DashTrailPhase.Cooldown;
                    _activeTime = 0f;
                }
            }
            else if (_phase == DashTrailPhase.Cooldown)
            {
                _cooldownTime -= deltaTime;
                if (_cooldownTime <= 0f)
                {
                    _phase = DashTrailPhase.Idle;
                    _cooldownTime = 0f;
                }
            }
        }

        /// <summary>
        /// Interrupts an active dash, transitioning to cooldown phase.
        /// </summary>
        public void InterruptDash()
        {
            if (_phase == DashTrailPhase.Active)
            {
                _phase = DashTrailPhase.Cooldown;
                _activeTime = 0f;
            }
        }

        /// <summary>
        /// Resets the dash trail to idle state, clearing all timers.
        /// </summary>
        public void Reset()
        {
            _phase = DashTrailPhase.Idle;
            _activeTime = 0f;
            _cooldownTime = 0f;
        }

        /// <summary>
        /// Gets the trail color for the specified player slot.
        /// </summary>
        /// <param name="playerSlot">Zero-based player slot: 0 = P1 (crimson), 1 = P2 (cyan), 2 = P3 (magenta/violet).</param>
        /// <param name="r">Output red component [0, 1].</param>
        /// <param name="g">Output green component [0, 1].</param>
        /// <param name="b">Output blue component [0, 1].</param>
        /// <param name="a">Output alpha component [0, 1].</param>
        public void GetTrailColor(int playerSlot, out float r, out float g, out float b, out float a)
        {
            switch (playerSlot)
            {
                case 2:
                    // Player 3 Magenta / Violet Dash Trail
                    r = Player3TrailR;
                    g = Player3TrailG;
                    b = Player3TrailB;
                    a = Player3TrailA;
                    break;
                case 1:
                    // Player 2 Azure / Cyan Dash Trail
                    r = Player2TrailR;
                    g = Player2TrailG;
                    b = Player2TrailB;
                    a = Player2TrailA;
                    break;
                default:
                    // Player 1 Hornet Crimson / Red Dash Trail (and default for slot 0)
                    r = Player1TrailR;
                    g = Player1TrailG;
                    b = Player1TrailB;
                    a = Player1TrailA;
                    break;
            }
        }

        /// <summary>
        /// Compatibility overload: maps the legacy boolean (isPlayer2) onto player slots
        /// (false -> slot 0, true -> slot 1) and forwards to <see cref="GetTrailColor(int,out float,out float,out float,out float)"/>.
        /// </summary>
        public void GetTrailColor(bool isPlayer2, out float r, out float g, out float b, out float a)
        {
            GetTrailColor(isPlayer2 ? 1 : 0, out r, out g, out b, out a);
        }
    }
}
