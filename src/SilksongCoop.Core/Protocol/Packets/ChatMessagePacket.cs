using System;
using System.Text;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// A chat line: either a player message relayed to every peer (<see cref="KindPlayer"/>)
    /// or a host-broadcast system announcement (<see cref="KindSystem"/>). Wire format
    /// (after the 12-byte header): byte Kind, string Sender (≤40 UTF-8 bytes),
    /// string Text (≤240 UTF-8 bytes). Total size never exceeds
    /// <see cref="MaxEncodedBytes"/> (297 bytes).
    /// </summary>
    public struct ChatMessagePacket : IPacket
    {
        /// <summary>Player message (accepted from any peer).</summary>
        public const byte KindPlayer = 0;

        /// <summary>System announcement (accepted only from the host).</summary>
        public const byte KindSystem = 1;

        /// <summary>Maximum UTF-8 byte length of <see cref="Sender"/>.</summary>
        public const int MaxSenderBytes = 40;

        /// <summary>Maximum UTF-8 byte length of <see cref="Text"/>.</summary>
        public const int MaxTextBytes = 240;

        /// <summary>Maximum wire size of the whole packet, including the 12-byte header.</summary>
        public const int MaxEncodedBytes =
            PacketHeader.HeaderSize + 1 + 2 + MaxSenderBytes + 2 + MaxTextBytes;

        public PacketHeader Header;

        /// <summary>One of <see cref="KindPlayer"/> or <see cref="KindSystem"/>.</summary>
        public byte Kind;

        /// <summary>Display name of the author (empty for system lines).</summary>
        public string Sender;

        /// <summary>Message text.</summary>
        public string Text;

        /// <summary>Serializes the packet, truncating strings to their UTF-8 byte budgets.</summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteByte(Kind);
            writer.WriteString(TruncateUtf8(Sender, MaxSenderBytes));
            writer.WriteString(TruncateUtf8(Text, MaxTextBytes));
        }

        /// <summary>
        /// Reads a chat packet from the reader positioned at its header. The caller is
        /// responsible for checking the remaining bytes and calling <see cref="Validate"/>.
        /// </summary>
        public static ChatMessagePacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            byte kind = reader.ReadByte();
            string sender = reader.ReadString() ?? string.Empty;
            string text = reader.ReadString() ?? string.Empty;
            return new ChatMessagePacket
            {
                Header = header,
                Kind = kind,
                Sender = sender,
                Text = text
            };
        }

        /// <summary>
        /// Validates the payload: known kind, UTF-8 byte limits, non-empty text, no control
        /// characters and a non-empty sender for player messages.
        /// </summary>
        public static bool Validate(in ChatMessagePacket packet)
        {
            if (packet.Kind != KindPlayer && packet.Kind != KindSystem) return false;

            string sender = packet.Sender ?? string.Empty;
            string text = packet.Text ?? string.Empty;

            if (Encoding.UTF8.GetByteCount(sender) > MaxSenderBytes) return false;
            if (Encoding.UTF8.GetByteCount(text) > MaxTextBytes) return false;
            if (text.Trim().Length == 0) return false;
            if (HasControlCharacters(sender) || HasControlCharacters(text)) return false;
            if (packet.Kind == KindPlayer && sender.Trim().Length == 0) return false;

            return true;
        }

        /// <summary>
        /// Truncates <paramref name="value"/> so its UTF-8 encoding fits in
        /// <paramref name="maxBytes"/>, never splitting a surrogate pair.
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
                else if (char.IsSurrogate(c))
                {
                    charBytes = 3;
                }
                else if (c < 0x80)
                {
                    charBytes = 1;
                }
                else if (c < 0x800)
                {
                    charBytes = 2;
                }
                else
                {
                    charBytes = 3;
                }

                if (bytes + charBytes > maxBytes) break;
                bytes += charBytes;
                index += step;
            }

            return value.Substring(0, index);
        }

        private static bool HasControlCharacters(string value)
        {
            for (int i = 0; i < value.Length; i++)
            {
                if (char.IsControl(value[i])) return true;
            }
            return false;
        }
    }
}
