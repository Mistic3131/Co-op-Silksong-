using System;

namespace SilksongCoop.Core.Coop
{
    /// <summary>
    /// Co-op boss health scaling. The host picks one percent for the fight; every peer applies the same percent
    /// to the boss's base health, so all screens fight the same boss.
    /// <list type="bullet">
    /// <item>Fixed percent above 0 wins (<c>BossHpFixedPercent</c>).</item>
    /// <item>Otherwise <c>100 + (players - 1) * perExtraPercent</c> (default 50% → 150/200/250% for 2/3/4 players).</item>
    /// <item>0 per-extra and 0 fixed means scaling is off → 100%.</item>
    /// </list>
    /// Pure, Unity-free and shared by host and guests.
    /// </summary>
    public static class BossScaling
    {
        public const int MinPercent = 10;
        public const int MaxPercent = 1000;
        public const int DefaultPercent = 100;

        /// <summary>
        /// Percent of base health for a fight with <paramref name="playersAtStart"/> players.
        /// </summary>
        public static int PercentFor(int playersAtStart, int perExtraPlayerPercent, int fixedPercent)
        {
            int players = Math.Max(1, playersAtStart);
            int percent;
            if (fixedPercent > 0)
            {
                percent = fixedPercent;
            }
            else if (perExtraPlayerPercent <= 0)
            {
                percent = DefaultPercent;
            }
            else
            {
                percent = DefaultPercent + (players - 1) * perExtraPlayerPercent;
            }

            if (percent < MinPercent) percent = MinPercent;
            if (percent > MaxPercent) percent = MaxPercent;
            return percent;
        }

        /// <summary>Multiplier (percent / 100), never below 0.1.</summary>
        public static float Multiplier(int percent) => Math.Max(0.1f, Math.Max(MinPercent, percent) / 100f);

        /// <summary>Scaled health: base health times the multiplier, rounded to nearest, at least 1.</summary>
        public static int ScaleHp(int baseHp, int percent)
        {
            int safeBase = Math.Max(1, baseHp);
            return Math.Max(1, (int)Math.Round(safeBase * Multiplier(percent), MidpointRounding.AwayFromZero));
        }

        /// <summary>Scales a phase threshold (same share of health) the way the reference does.</summary>
        public static float ScaleThreshold(float value, int percent) => value * Multiplier(percent);
    }
}
