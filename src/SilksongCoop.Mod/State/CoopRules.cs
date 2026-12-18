using System;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;

namespace SilksongCoop.Mod.State
{
    /// <summary>
    /// Host-controlled co-op rules, changed by the host in chat (<c>/set ...</c>) and broadcast
    /// to every peer with the <c>HostRules</c> packet (0x68). Defaults match the Silksong
    /// Together / Silkbound rules: bosses wait for everyone, each extra player adds 50% health,
    /// rescues are on, no time limit, one rescue per fight.
    /// </summary>
    public static class CoopRules
    {
        public const int DefaultBossHpPerExtraPlayerPercent = 50;
        public const int DefaultBossHpFixedPercent = 0;
        public const bool DefaultBossWaitForAll = true;
        public const bool DefaultRebindEnabled = true;
        public const float DefaultRebindTimeSeconds = 0f;
        public const int DefaultRebindPerFight = 1;

        /// <summary>Extra boss health per extra player, percent (0 = scaling off).</summary>
        public static int BossHpPerExtraPlayerPercent { get; set; } = DefaultBossHpPerExtraPlayerPercent;

        /// <summary>Fixed boss health percent regardless of player count (0 = off).</summary>
        public static int BossHpFixedPercent { get; set; } = DefaultBossHpFixedPercent;

        /// <summary>True: a boss fight waits for every player in the arena; false: starts at once.</summary>
        public static bool BossWaitForAll { get; set; } = DefaultBossWaitForAll;

        /// <summary>True: a player who runs out of masks while a friend is in the room is bound in a cocoon.</summary>
        public static bool RebindEnabled { get; set; } = DefaultRebindEnabled;

        /// <summary>Seconds a downed player waits to be freed (0 = no limit).</summary>
        public static float RebindTimeSeconds { get; set; } = DefaultRebindTimeSeconds;

        /// <summary>Rescues per player per boss fight (or per room visit outside a fight).</summary>
        public static int RebindPerFight { get; set; } = DefaultRebindPerFight;

        /// <summary>Raised after any rule changed (locally or from the HostRules packet).</summary>
        public static event Action? Changed;

        public static void RaiseChanged()
        {
            try { Changed?.Invoke(); } catch { }
        }

        public static void ResetToDefaults()
        {
            BossHpPerExtraPlayerPercent = DefaultBossHpPerExtraPlayerPercent;
            BossHpFixedPercent = DefaultBossHpFixedPercent;
            BossWaitForAll = DefaultBossWaitForAll;
            RebindEnabled = DefaultRebindEnabled;
            RebindTimeSeconds = DefaultRebindTimeSeconds;
            RebindPerFight = DefaultRebindPerFight;
            RaiseChanged();
        }

        /// <summary>
        /// Builds a full <see cref="HostRulesPacket"/> snapshot of the current rules with the
        /// host's revision byte. The host sends it to every peer after a rule change and to
        /// peers that have not acknowledged the current revision yet.
        /// </summary>
        public static HostRulesPacket CreatePacket(byte revision)
        {
            return new HostRulesPacket
            {
                Header = new PacketHeader(PacketType.HostRules, NetworkChannels.World, 0, NetworkClock.NowMs),
                Revision = revision,
                BossHpPerExtraPlayerPercent = BossHpPerExtraPlayerPercent,
                BossHpFixedPercent = BossHpFixedPercent,
                BossWaitForAll = BossWaitForAll,
                RebindEnabled = RebindEnabled,
                RebindTimeSeconds = RebindTimeSeconds,
                RebindPerFight = RebindPerFight
            };
        }

        /// <summary>
        /// Applies the host's rules snapshot on a guest and raises <see cref="Changed"/>.
        /// Invalid snapshots are ignored and return false.
        /// </summary>
        public static bool ApplyPacket(in HostRulesPacket packet)
        {
            if (!HostRulesPacket.Validate(packet)) return false;
            BossHpPerExtraPlayerPercent = packet.BossHpPerExtraPlayerPercent;
            BossHpFixedPercent = packet.BossHpFixedPercent;
            BossWaitForAll = packet.BossWaitForAll;
            RebindEnabled = packet.RebindEnabled;
            RebindTimeSeconds = packet.RebindTimeSeconds;
            RebindPerFight = packet.RebindPerFight;
            RaiseChanged();
            return true;
        }
    }
}
