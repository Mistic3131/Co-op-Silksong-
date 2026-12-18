namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>Kind of a lightweight partner signal.</summary>
    public enum CoopSignalType : byte
    {
        /// <summary>«Come here / help me» — the default hotkey signal.</summary>
        Call = 0,
        /// <summary>«Watch out / danger».</summary>
        Danger = 1,
        /// <summary>«Thanks».</summary>
        Thanks = 2
    }

    /// <summary>
    /// One-byte gameplay signal between partners (for example the "call partner" hotkey).
    /// It carries no save data, so it is not gated by the save-sharing categories. Additive
    /// packet: older peers reject the unknown type at the header layer and keep the session.
    /// </summary>
    public struct CoopSignalPacket : IPacket
    {
        /// <summary>Header plus the signal byte.</summary>
        public const int MaxEncodedBytes = PacketHeader.HeaderSize + 1;

        public PacketHeader Header;

        /// <summary>One of <see cref="CoopSignalType"/> values.</summary>
        public byte Signal;

        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteByte(Signal);
        }

        public static CoopSignalPacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            byte signal = reader.ReadByte();
            return new CoopSignalPacket
            {
                Header = header,
                Signal = signal
            };
        }
    }
}
