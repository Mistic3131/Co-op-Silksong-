using System;
using System.Text;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>Which named quest list an entry belongs to.</summary>
    public enum QuestProgressKind : byte
    {
        /// <summary><c>PlayerData.QuestCompletionData</c> entry (FullQuestBase / MainQuest).</summary>
        Completion = 0,
        /// <summary><c>PlayerData.QuestRumourData</c> entry (QuestRumour).</summary>
        Rumour = 1
    }

    /// <summary>
    /// One quest-line progress entry. Flags carry the boolean quest fields; Count carries
    /// <c>Completion.CompletedCount</c> for completion entries.
    /// </summary>
    public struct QuestProgressEntry
    {
        public QuestProgressKind Kind;
        public string Name;
        public byte Flags;
        public int Count;
    }

    /// <summary>
    /// Replicates the Silksong global quest line stored in PlayerData.QuestCompletionData
    /// and PlayerData.QuestRumourData. Additive packet: older peers ignore the unknown type.
    /// Entries are batched by encoded size so a large quest log fits in one UDP datagram.
    /// </summary>
    public struct QuestProgressPacket : IPacket
    {
        public const int MaxEntries = 24;

        /// <summary>Same UDP receive-buffer headroom as <see cref="QuestStatePacket"/>.</summary>
        public const int MaxEncodedBytes = 1500;

        /// <summary>Header plus the entry-count byte.</summary>
        public const int EncodedOverhead = PacketHeader.HeaderSize + 1;

        public const int MaxNameBytes = 96;

        public const byte FlagSeen = 1;
        public const byte FlagAccepted = 2;
        public const byte FlagCompleted = 4;
        public const byte FlagEverCompleted = 8;
        public const byte AllFlags = FlagSeen | FlagAccepted | FlagCompleted | FlagEverCompleted;

        public PacketHeader Header;
        public int Count;
        public QuestProgressEntry[] Entries;

        /// <summary>Exact serialized size of one entry: kind(1) + string(2+bytes) + flags(1) + count(4).</summary>
        public static int GetEntryEncodedSize(string? name)
        {
            int nameBytes = string.IsNullOrEmpty(name) ? 0 : Encoding.UTF8.GetByteCount(name);
            return 1 + 2 + nameBytes + 1 + 4;
        }

        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            var entries = Entries ?? Array.Empty<QuestProgressEntry>();
            int count = Math.Min(Math.Min(Math.Max(Count, 0), MaxEntries), entries.Length);
            writer.WriteByte((byte)count);

            for (int i = 0; i < count; i++)
            {
                var entry = entries[i];
                writer.WriteByte((byte)entry.Kind);
                writer.WriteString(entry.Name ?? string.Empty);
                writer.WriteByte(entry.Flags);
                writer.WriteInt32(entry.Count);
            }
        }

        public static QuestProgressPacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            int count = reader.ReadByte();
            if (count > MaxEntries)
                throw new FormatException($"Quest progress entry count {count} exceeds maximum {MaxEntries}.");

            var entries = new QuestProgressEntry[count];
            for (int i = 0; i < count; i++)
            {
                entries[i] = new QuestProgressEntry
                {
                    Kind = (QuestProgressKind)reader.ReadByte(),
                    Name = reader.ReadString() ?? string.Empty,
                    Flags = reader.ReadByte(),
                    Count = reader.ReadInt32()
                };
            }

            return new QuestProgressPacket
            {
                Header = header,
                Count = count,
                Entries = entries
            };
        }
    }
}
