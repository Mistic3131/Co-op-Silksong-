using System;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Shared state of the local boss fight: whether a co-op boss fight is running, which boss
    /// it is, and victory notifications. Written by the boss coordination feature; read by the
    /// down/revive flow (a player who falls during a fight watches and comes back when it is won).
    /// </summary>
    public static class CoopBossFight
    {
        /// <summary>True while a boss fight is active on this screen (started, not yet won/lost).</summary>
        public static bool IsFightActive { get; private set; }

        /// <summary>Stable key of the active boss (scene name or catalog key); empty when idle.</summary>
        public static string ActiveBossKey { get; private set; } = string.Empty;

        /// <summary>Raised when a boss fight starts on this screen.</summary>
        public static event Action<string>? FightStarted;

        /// <summary>Raised when a boss fight ends in victory on this screen.</summary>
        public static event Action<string>? FightWon;

        /// <summary>Raised when a boss fight ends in defeat (team wipe / everyone down).</summary>
        public static event Action<string>? FightLost;

        public static void NotifyStarted(string bossKey)
        {
            ActiveBossKey = bossKey ?? string.Empty;
            IsFightActive = true;
            try { FightStarted?.Invoke(ActiveBossKey); } catch { }
        }

        public static void NotifyWon()
        {
            string key = ActiveBossKey;
            IsFightActive = false;
            ActiveBossKey = string.Empty;
            try { FightWon?.Invoke(key); } catch { }
        }

        public static void NotifyLost()
        {
            string key = ActiveBossKey;
            IsFightActive = false;
            ActiveBossKey = string.Empty;
            try { FightLost?.Invoke(key); } catch { }
        }

        public static void Reset()
        {
            IsFightActive = false;
            ActiveBossKey = string.Empty;
        }
    }
}
