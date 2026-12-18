using System;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Kind of a single drop emitted when an enemy dies.
    /// </summary>
    public enum EnemyDropKind : byte
    {
        SmallGeo = 0,
        MediumGeo = 1,
        LargeGeo = 2,
        LargeSmoothGeo = 3,
        ShellShard = 4,
        ShellShardMid = 5,
        ItemInstant = 6,
        ItemMeat = 7
    }

    /// <summary>
    /// One drop inside an <see cref="EnemyDropSyncPacket"/>. ItemName is set only for
    /// <see cref="EnemyDropKind.ItemInstant"/> and <see cref="EnemyDropKind.ItemMeat"/>; for
    /// currency kinds it is an empty string.
    /// </summary>
    public struct EnemyDropEntry
    {
        public EnemyDropKind Kind;
        public float PositionX;
        public float PositionY;
        public float VelocityX;
        public float VelocityY;
        public string ItemName;
    }

    /// <summary>
    /// Replicates the drops an enemy emitted on death so both peers see the same pickups.
    /// Additive: older peers drop this packet type and remain usable.
    /// </summary>
    public struct EnemyDropSyncPacket : IPacket
    {
        /// <summary>Maximum drops a single packet may carry (keeps it inside one UDP datagram).</summary>
        public const int MaxEntries = 48;

        public PacketHeader Header;
        public ulong EnemyKey;
        public string SceneName;
        public EnemyDropEntry[] Drops;
        public int Count;

        /// <summary>
        /// Serializes this packet to the specified writer.
        /// </summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteUInt64(EnemyKey);
            writer.WriteString(SceneName ?? string.Empty);

            var entries = Drops ?? Array.Empty<EnemyDropEntry>();
            int count = Math.Min(Math.Max(Count, 0), Math.Min(MaxEntries, entries.Length));
            writer.WriteByte((byte)count);

            for (int i = 0; i < count; i++)
            {
                var entry = entries[i];
                writer.WriteByte((byte)entry.Kind);
                writer.WriteFloat(entry.PositionX);
                writer.WriteFloat(entry.PositionY);
                writer.WriteFloat(entry.VelocityX);
                writer.WriteFloat(entry.VelocityY);
                if (entry.Kind == EnemyDropKind.ItemInstant || entry.Kind == EnemyDropKind.ItemMeat)
                {
                    writer.WriteString(entry.ItemName ?? string.Empty);
                }
            }
        }

        /// <summary>
        /// Deserializes an enemy drop sync packet from the specified reader.
        /// </summary>
        public static EnemyDropSyncPacket Deserialize(ref PacketReader reader)
        {
            var packet = new EnemyDropSyncPacket
            {
                Header = reader.ReadHeader(),
                EnemyKey = reader.ReadUInt64(),
                SceneName = reader.ReadString() ?? string.Empty
            };

            int count = reader.ReadByte();
            if (count > MaxEntries)
            {
                throw new FormatException($"Enemy drop entry count {count} exceeds maximum {MaxEntries}.");
            }

            packet.Count = count;
            packet.Drops = new EnemyDropEntry[count];
            for (int i = 0; i < count; i++)
            {
                var kind = (EnemyDropKind)reader.ReadByte();
                var entry = new EnemyDropEntry
                {
                    Kind = kind,
                    PositionX = reader.ReadFloat(),
                    PositionY = reader.ReadFloat(),
                    VelocityX = reader.ReadFloat(),
                    VelocityY = reader.ReadFloat()
                };

                if (kind == EnemyDropKind.ItemInstant || kind == EnemyDropKind.ItemMeat)
                {
                    entry.ItemName = reader.ReadString() ?? string.Empty;
                }
                else
                {
                    entry.ItemName = string.Empty;
                }

                packet.Drops[i] = entry;
            }

            return packet;
        }
    }
}
