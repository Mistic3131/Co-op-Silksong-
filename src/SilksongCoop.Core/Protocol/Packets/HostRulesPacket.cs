using System;
using SilksongCoop.Core.Chat;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Snapshot of every <c>CoopRules</c> field. The host broadcasts it after each
    /// <c>/set</c> command and resends it to peers that have not acknowledged the current
    /// <see cref="Revision"/> yet; a guest echoes the packet back to the host as an ack.
    /// Wire format (after the 12-byte header): byte Revision, int BossHpPerExtraPlayerPercent,
    /// int BossHpFixedPercent, byte Flags (bit0 BossWaitForAll, bit1 RebindEnabled),
    /// float RebindTimeSeconds, int RebindPerFight. Total size is
    /// <see cref="EncodedSize"/> (30 bytes).
    /// </summary>
    public struct HostRulesPacket : IPacket
    {
        /// <summary>Flag bit: <see cref="BossWaitForAll"/>.</summary>
        public const byte FlagBossWaitForAll = 1;

        /// <summary>Flag bit: <see cref="RebindEnabled"/>.</summary>
        public const byte FlagRebindEnabled = 2;

        /// <summary>All flag bits understood by this build.</summary>
        public const byte ValidFlags = FlagBossWaitForAll | FlagRebindEnabled;

        /// <summary>Exact wire size of the packet, including the 12-byte header.</summary>
        public const int EncodedSize =
            PacketHeader.HeaderSize + 1 + 4 + 4 + 1 + 4 + 4;

        public PacketHeader Header;

        /// <summary>Host revision counter; incremented whenever the host changes a rule.</summary>
        public byte Revision;

        /// <summary>Extra boss health per extra player, percent (0..500, 0 = off).</summary>
        public int BossHpPerExtraPlayerPercent;

        /// <summary>Fixed boss health percent regardless of player count (0..1000, 0 = off).</summary>
        public int BossHpFixedPercent;

        /// <summary>Bitmask of <see cref="FlagBossWaitForAll"/> and <see cref="FlagRebindEnabled"/>.</summary>
        public byte Flags;

        /// <summary>Seconds a downed player waits in a cocoon (0..3600, 0 = no limit).</summary>
        public float RebindTimeSeconds;

        /// <summary>Rescues per player per fight (0..10).</summary>
        public int RebindPerFight;

        /// <summary>True when a boss fight waits for every player in the arena.</summary>
        public bool BossWaitForAll
        {
            get => (Flags & FlagBossWaitForAll) != 0;
            set => Flags = value ? (byte)(Flags | FlagBossWaitForAll) : (byte)(Flags & ~FlagBossWaitForAll);
        }

        /// <summary>True when a downed player is bound in a cocoon until rescued.</summary>
        public bool RebindEnabled
        {
            get => (Flags & FlagRebindEnabled) != 0;
            set => Flags = value ? (byte)(Flags | FlagRebindEnabled) : (byte)(Flags & ~FlagRebindEnabled);
        }

        /// <summary>Serializes the packet.</summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteByte(Revision);
            writer.WriteInt32(BossHpPerExtraPlayerPercent);
            writer.WriteInt32(BossHpFixedPercent);
            writer.WriteByte(Flags);
            writer.WriteFloat(RebindTimeSeconds);
            writer.WriteInt32(RebindPerFight);
        }

        /// <summary>
        /// Reads a rules packet from the reader positioned at its header. The caller is
        /// responsible for checking the remaining bytes and calling <see cref="Validate"/>.
        /// </summary>
        public static HostRulesPacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            return new HostRulesPacket
            {
                Header = header,
                Revision = reader.ReadByte(),
                BossHpPerExtraPlayerPercent = reader.ReadInt32(),
                BossHpFixedPercent = reader.ReadInt32(),
                Flags = reader.ReadByte(),
                RebindTimeSeconds = reader.ReadFloat(),
                RebindPerFight = reader.ReadInt32()
            };
        }

        /// <summary>
        /// Validates the payload: known flag bits, values inside the <c>/set</c> ranges and
        /// a finite, non-negative rebind time.
        /// </summary>
        public static bool Validate(in HostRulesPacket packet)
        {
            if ((packet.Flags & ~ValidFlags) != 0) return false;
            if (packet.BossHpPerExtraPlayerPercent < ChatCommands.MinBossHpPerExtraPlayerPercent ||
                packet.BossHpPerExtraPlayerPercent > ChatCommands.MaxBossHpPerExtraPlayerPercent) return false;
            if (packet.BossHpFixedPercent < ChatCommands.MinBossHpFixedPercent ||
                packet.BossHpFixedPercent > ChatCommands.MaxBossHpFixedPercent) return false;
            if (float.IsNaN(packet.RebindTimeSeconds) || float.IsInfinity(packet.RebindTimeSeconds)) return false;
            if (packet.RebindTimeSeconds < ChatCommands.MinRebindTimeSeconds ||
                packet.RebindTimeSeconds > ChatCommands.MaxRebindTimeSeconds) return false;
            if (packet.RebindPerFight < ChatCommands.MinRebindPerFight ||
                packet.RebindPerFight > ChatCommands.MaxRebindPerFight) return false;
            return true;
        }
    }
}
