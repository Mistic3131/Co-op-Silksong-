using System;
using System.Text;
using SilksongCoop.Core.Visuals;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Wire packet of the player look feature (additive type 0x65, protocol v15). Every peer
    /// broadcasts its own look as a snapshot (on connect, on change and periodically) so the
    /// others can colour the owner's clone and draw the owner's name above their head.
    /// Wire format after the 12-byte header: byte R, byte G, byte B, byte A, string Name.
    /// </summary>
    public struct PlayerLookPacket : IPacket
    {
        /// <summary>Maximum UTF-8 byte length of the nickname.</summary>
        public const int MaxNameBytes = 32;

        /// <summary>Maximum character length of the nickname (defensive UI bound).</summary>
        public const int MaxNameLength = 24;

        /// <summary>Largest serialized size including the header (12 + 4 + 2 + 32).</summary>
        public const int MaxWireSize = PacketHeader.HeaderSize + 4 + 2 + MaxNameBytes;

        /// <summary>Wire packet header (12 bytes).</summary>
        public PacketHeader Header;

        /// <summary>Chosen dress colour, red channel.</summary>
        public byte DressColorR;

        /// <summary>Chosen dress colour, green channel.</summary>
        public byte DressColorG;

        /// <summary>Chosen dress colour, blue channel.</summary>
        public byte DressColorB;

        /// <summary>Chosen dress colour, alpha channel (0 or 255 in practice).</summary>
        public byte DressColorA;

        /// <summary>Nickname shown above the owner's clone (empty = fall back to the peer's display name).</summary>
        public string Name;

        /// <summary>The dress colour as a <see cref="LookColor"/>.</summary>
        public LookColor DressColor => new LookColor(DressColorR, DressColorG, DressColorB, DressColorA);

        /// <summary>Sets the dress colour from a <see cref="LookColor"/>.</summary>
        public void SetDressColor(LookColor color)
        {
            DressColorR = color.R;
            DressColorG = color.G;
            DressColorB = color.B;
            DressColorA = color.A;
        }

        /// <summary>Serializes the packet, truncating the nickname to its UTF-8 byte budget.</summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteByte(DressColorR);
            writer.WriteByte(DressColorG);
            writer.WriteByte(DressColorB);
            writer.WriteByte(DressColorA);
            writer.WriteString(TruncateUtf8(Name, MaxNameBytes));
        }

        /// <summary>
        /// Deserializes a look packet from the reader positioned at its header. The caller is
        /// responsible for checking the remaining bytes and calling <see cref="IsValid"/>.
        /// </summary>
        public static PlayerLookPacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            byte r = reader.ReadByte();
            byte g = reader.ReadByte();
            byte b = reader.ReadByte();
            byte a = reader.ReadByte();
            string name = reader.ReadString() ?? string.Empty;
            return new PlayerLookPacket
            {
                Header = header,
                DressColorR = r,
                DressColorG = g,
                DressColorB = b,
                DressColorA = a,
                Name = name
            };
        }

        /// <summary>
        /// Validates the packet: 0x65 on the World channel, bounded UTF-8 nickname without control
        /// characters, and a sane alpha (0 = unset, 255 = opaque).
        /// </summary>
        public static bool IsValid(in PlayerLookPacket packet)
        {
            if (packet.Header.PacketId != PacketType.PlayerLook) return false;
            if (packet.Header.ChannelId != Networking.NetworkChannels.World) return false;
            if (packet.DressColorA != 0 && packet.DressColorA != 255) return false;

            string name = packet.Name ?? string.Empty;
            if (name.Length > MaxNameLength) return false;
            if (Encoding.UTF8.GetByteCount(name) > MaxNameBytes) return false;
            for (int i = 0; i < name.Length; i++)
            {
                if (char.IsControl(name[i])) return false;
            }
            return true;
        }

        /// <summary>
        /// Cleans a nickname: control characters dropped, whitespace collapsed, UTF-8/char bounded.
        /// Returns empty when nothing usable remains (the caller then falls back to DisplayName).
        /// </summary>
        public static string SanitizeName(string? name)
        {
            if (string.IsNullOrWhiteSpace(name)) return string.Empty;
            // Extra room for the surrogate-unit cap: pairs are appended atomically and the final
            // character count (a pair counts as two UTF-16 units) stays within MaxNameLength.
            var builder = new StringBuilder(Math.Min(name!.Length, MaxNameLength + 1));
            int byteBudget = MaxNameBytes;
            bool lastWasSpace = false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (char.IsHighSurrogate(c) && i + 1 < name.Length && char.IsLowSurrogate(name[i + 1]))
                {
                    // Surrogate pairs are atomic: never split them, always within the char budget.
                    if (byteBudget < 4 || builder.Length + 2 > MaxNameLength) break;
                    byteBudget -= 4;
                    builder.Append(c).Append(name[i + 1]);
                    i++;
                    lastWasSpace = false;
                    continue;
                }
                if (char.IsSurrogate(c)) continue;
                if (char.IsControl(c))
                {
                    // Tab/newline inside a nickname read as a word break, not as a deletion.
                    if (c == '\t' || c == '\n' || c == '\r') c = ' ';
                    else continue;
                }
                if (char.IsWhiteSpace(c))
                {
                    if (lastWasSpace || builder.Length == 0) continue;
                    lastWasSpace = true;
                    c = ' ';
                }
                else
                {
                    lastWasSpace = false;
                }
                int charBytes;
                if (c < 0x80) charBytes = 1;
                else if (c < 0x800) charBytes = 2;
                else charBytes = 3;
                if (charBytes > byteBudget || builder.Length + 1 > MaxNameLength) break;
                byteBudget -= charBytes;
                builder.Append(c);
            }
            return builder.ToString().Trim();
        }

        /// <summary>
        /// Truncates <paramref name="value"/> so its UTF-8 encoding fits in <paramref name="maxBytes"/>,
        /// never splitting a surrogate pair.
        /// </summary>
        public static string TruncateUtf8(string? value, int maxBytes)
        {
            if (string.IsNullOrEmpty(value)) return string.Empty;
            if (maxBytes <= 0) return string.Empty;
            if (Encoding.UTF8.GetByteCount(value!) <= maxBytes) return value!;

            int bytes = 0;
            int index = 0;
            while (index < value!.Length)
            {
                char c = value[index];
                int charBytes;
                int step = 1;
                if (char.IsHighSurrogate(c) && index + 1 < value.Length && char.IsLowSurrogate(value[index + 1]))
                {
                    charBytes = 4;
                    step = 2;
                }
                else if (char.IsSurrogate(c)) charBytes = 3;
                else if (c < 0x80) charBytes = 1;
                else if (c < 0x800) charBytes = 2;
                else charBytes = 3;

                if (bytes + charBytes > maxBytes) break;
                bytes += charBytes;
                index += step;
            }
            return value.Substring(0, index);
        }
    }
}
