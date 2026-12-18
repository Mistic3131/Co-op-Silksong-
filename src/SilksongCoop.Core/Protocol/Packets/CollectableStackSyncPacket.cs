using System;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// One collectible stack entry inside a <see cref="CollectableStackSyncPacket"/>.
    /// </summary>
    public struct CollectableStackEntry
    {
        public string ItemName;
        public int Amount;
    }

    /// <summary>
    /// Absolute stack counts of collectible items. Sent by the host to align inventory
    /// counters that were incremented on only one machine, so both peers converge on the
    /// same totals instead of drifting by duplicate pickups.
    /// </summary>
    public struct CollectableStackSyncPacket : IPacket
    {
        public const int MaxEntries = 24;

        public PacketHeader Header;
        public CollectableStackEntry[] Entries;
        public int Count;

        /// <summary>
        /// Serializes the packet into the specified writer.
        /// </summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);

            var entries = Entries ?? Array.Empty<CollectableStackEntry>();
            int count = Math.Min(Math.Max(Count, 0), Math.Min(MaxEntries, entries.Length));
            writer.WriteByte((byte)count);

            for (int i = 0; i < count; i++)
            {
                var entry = entries[i];
                writer.WriteString(entry.ItemName ?? string.Empty);
                writer.WriteInt32(entry.Amount);
            }
        }

        /// <summary>
        /// Deserializes a collectable stack sync packet from the specified reader.
        /// </summary>
        public static CollectableStackSyncPacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            int count = reader.ReadByte();
            if (count > MaxEntries)
            {
                throw new FormatException($"Collectable stack entry count {count} exceeds maximum {MaxEntries}.");
            }

            var entries = new CollectableStackEntry[count];
            for (int i = 0; i < count; i++)
            {
                entries[i] = new CollectableStackEntry
                {
                    ItemName = reader.ReadString() ?? string.Empty,
                    Amount = reader.ReadInt32()
                };
            }

            return new CollectableStackSyncPacket
            {
                Header = header,
                Entries = entries,
                Count = count
            };
        }
    }
}