using System;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Kind of a <see cref="RebindCocoonPacket"/>. Mirrors the reference Rebind message set:
    /// a down, a rescue Bind's start and end, and the down's outcome as ordered by the host.
    /// </summary>
    public enum RebindCocoonKind : byte
    {
        /// <summary>The sender went down in a cocoon (instead of dying).</summary>
        Down = 0,
        /// <summary>The sender started a Bind at the target's cocoon.</summary>
        Begun = 1,
        /// <summary>The sender's Bind freed the target (with the heal it gave).</summary>
        Done = 2,
        /// <summary>The sender's Bind freed no one (interrupted); the heal is theirs again.</summary>
        Failed = 3,
        /// <summary>The sender's window ran out, let go of Jump, or the down cannot continue.</summary>
        Expired = 4,
        /// <summary>The sender is up again without a rescue (boss won).</summary>
        Risen = 5,
        /// <summary>Host: the target is up again (with the heal; 0 for a rise).</summary>
        Freed = 6,
        /// <summary>Host: the target's down is a death after all.</summary>
        Ended = 7
    }

    /// <summary>Bits of the <see cref="RebindCocoonPacket.Flags"/> byte.</summary>
    public static class RebindCocoonFlags
    {
        /// <summary>
        /// A Down for a down that just began (not a retry of an older one): the host opens a
        /// new cocoon even inside the short grace after this player was freed. A Down without
        /// this bit is a repeat of a down already sent and stays inside that grace.
        /// </summary>
        public const byte DownFresh = 0x01;
    }

    /// <summary>
    /// Wire packet of the Rebind rescue feature (type 0x63). It carries one piece of the
    /// cocoon state machine so every peer can show the same cocoons, reach rings and
    /// downed players.
    /// </summary>
    public struct RebindCocoonPacket : IPacket
    {
        /// <summary>Fixed wire size: header (12) + kind (1) + player (8) + rescuer (8) + x (4) + y (4) + heal (2) + passed (2) + window (4) + scene hash (4) + flags (1).</summary>
        public const int WireSize = PacketHeader.HeaderSize + 38;

        public PacketHeader Header;

        /// <summary>One of the <see cref="RebindCocoonKind"/> values.</summary>
        public byte Kind;

        /// <summary>Network peer id of the downed player in a host-ordered message; 0 otherwise.</summary>
        public ulong PlayerId;

        /// <summary>Network peer id of the rescuer; 0 when no rescuer is involved.</summary>
        public ulong RescuerId;

        public float X;
        public float Y;

        /// <summary>The heal of a rescue Bind (clamped to 0..255).</summary>
        public ushort Heal;

        /// <summary>Seconds of the window already gone for a late-joining viewer.</summary>
        public ushort PassedSeconds;

        /// <summary>Rebind window length in seconds; 0 = no limit.</summary>
        public float WindowSeconds;

        /// <summary>Hash of the scene the down happened in (the room that owns the cocoon).</summary>
        public int SceneHash;

        /// <summary>Bits of <see cref="RebindCocoonFlags"/> (0 today; unknown bits are ignored).</summary>
        public byte Flags;

        public RebindCocoonKind GetKind() => (RebindCocoonKind)Kind;

        public void SetKind(RebindCocoonKind kind) => Kind = (byte)kind;

        /// <summary>Serializes this packet to the specified writer.</summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteByte(Kind);
            writer.WriteUInt64(PlayerId);
            writer.WriteUInt64(RescuerId);
            writer.WriteFloat(X);
            writer.WriteFloat(Y);
            writer.WriteUInt16(Heal);
            writer.WriteUInt16(PassedSeconds);
            writer.WriteFloat(WindowSeconds);
            writer.WriteInt32(SceneHash);
            writer.WriteByte(Flags);
        }

        /// <summary>Deserializes a Rebind packet from the specified reader.</summary>
        public static RebindCocoonPacket Deserialize(ref PacketReader reader)
        {
            var packet = new RebindCocoonPacket
            {
                Header = reader.ReadHeader(),
                Kind = reader.ReadByte(),
                PlayerId = reader.ReadUInt64(),
                RescuerId = reader.ReadUInt64(),
                X = reader.ReadFloat(),
                Y = reader.ReadFloat(),
                Heal = reader.ReadUInt16(),
                PassedSeconds = reader.ReadUInt16(),
                WindowSeconds = reader.ReadFloat(),
                SceneHash = reader.ReadInt32(),
                Flags = reader.ReadByte()
            };
            return packet;
        }

        /// <summary>
        /// Validates the packet fields. Header framing (magic, remaining bytes) is checked by the router.
        /// </summary>
        public static bool IsValid(in RebindCocoonPacket packet)
        {
            if (packet.Kind > (byte)RebindCocoonKind.Ended) return false;
            if (float.IsNaN(packet.X) || float.IsInfinity(packet.X) ||
                float.IsNaN(packet.Y) || float.IsInfinity(packet.Y)) return false;
            if (float.IsNaN(packet.WindowSeconds) || float.IsInfinity(packet.WindowSeconds)) return false;
            return true;
        }
    }
}
