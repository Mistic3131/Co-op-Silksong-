using System;
using System.Text;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Прогресс по боссам: список флагов PlayerData о победе над боссами
    /// (например, <c>defeatedBellBeast</c>) и число шёлковых сердец
    /// (<c>PlayerData.silkRegenMax</c> — награда за победу, которую игра выдаёт
    /// через <c>HeroController.AddToMaxSilkRegen</c>).
    /// Аддитивный пакет: старые пиры игнорируют неизвестный тип. Передаются только
    /// установленные (true) флаги, приёмник ставит их монотонно; список батчится по
    /// размеру UDP-датаграммы, как <see cref="MapProgressPacket"/>.
    /// </summary>
    public struct BossProgressPacket : IPacket
    {
        public const int MaxEntries = 48;

        /// <summary>Тот же запас под UDP-приёмник, что у <see cref="MapProgressPacket"/>.</summary>
        public const int MaxEncodedBytes = 1500;

        /// <summary>Заголовок + поле SilkHearts + байт количества.</summary>
        public const int EncodedOverhead = PacketHeader.HeaderSize + 2;

        public const int MaxNameLength = 64;

        /// <summary>Ограничение на UTF-8 длину имени флага.</summary>
        public const int MaxNameBytes = 96;

        public PacketHeader Header;

        /// <summary><c>PlayerData.silkRegenMax</c> отправителя (шёлковые сердца).</summary>
        public byte SilkHearts;

        public int Count;

        /// <summary>Имена установленных флагов победы из белого списка.</summary>
        public string[] Entries;

        /// <summary>Точный размер одной записи на проводе: string(2+bytes).</summary>
        public static int GetEntryEncodedSize(string? name)
        {
            int bytes = string.IsNullOrEmpty(name) ? 0 : Encoding.UTF8.GetByteCount(name);
            return 2 + bytes;
        }

        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteByte(SilkHearts);
            var entries = Entries ?? Array.Empty<string>();
            int count = Math.Min(Math.Min(Math.Max(Count, 0), MaxEntries), entries.Length);
            writer.WriteByte((byte)count);
            for (int i = 0; i < count; i++)
                writer.WriteString(entries[i] ?? string.Empty);
        }

        public static BossProgressPacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            byte silkHearts = reader.ReadByte();
            int count = reader.ReadByte();
            if (count > MaxEntries)
                throw new FormatException($"Boss progress entry count {count} exceeds maximum {MaxEntries}.");

            var entries = new string[count];
            for (int i = 0; i < count; i++)
                entries[i] = reader.ReadString() ?? string.Empty;

            return new BossProgressPacket
            {
                Header = header,
                SilkHearts = silkHearts,
                Count = count,
                Entries = entries
            };
        }
    }
}
