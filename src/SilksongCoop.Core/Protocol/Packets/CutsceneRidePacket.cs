using System;
using SilksongCoop.Core.Progression;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Kind of a <see cref="CutsceneRidePacket"/> (additive packet 0x67): a state a leading
    /// cutscene FSM entered, or a shared cutscene skip count.
    /// </summary>
    public enum CutsceneRideKind : byte
    {
        /// <summary>A leading game's cutscene FSM entered a state (Scene + Name + State + Seq).</summary>
        State = 1,
        /// <summary>A player skipped the room's cutscene (Scene + Seq = skip count there).</summary>
        Skip = 2
    }

    /// <summary>
    /// Shared Act 1 cutscenes and personal rides (protocol-additive packet 0x67).
    /// Wire format (after the 12-byte header):
    ///   byte Kind, string Scene, string Name, string State, ushort Seq.
    /// <see cref="CutsceneRideKind.State"/>: the room's cutscene (<c>Name</c>, from the Act 1
    /// catalog) entered <c>State</c> on the leading game; <c>Seq</c> is that run's 1-based
    /// state count. <see cref="CutsceneRideKind.Skip"/>: the sender made its <c>Seq</c>-th
    /// skip in <c>Scene</c>; <c>Name</c> and <c>State</c> are empty.
    /// </summary>
    public struct CutsceneRidePacket : IPacket
    {
        public const int MaxSceneLength = 128;
        public const int MaxSceneBytes = 200;
        public const int MaxNameLength = 64;
        public const int MaxStateLength = 160;

        /// <summary>Generous UDP headroom for the largest valid packet.</summary>
        public const int MaxEncodedBytes = 512;

        public PacketHeader Header;
        public byte Kind;
        public string Scene;
        public string Name;
        public string State;
        public ushort Seq;

        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteByte(Kind);
            writer.WriteString(Scene ?? string.Empty);
            writer.WriteString(Name ?? string.Empty);
            writer.WriteString(State ?? string.Empty);
            writer.WriteUInt16(Seq);
        }

        public static CutsceneRidePacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            byte kind = reader.ReadByte();
            string scene = reader.ReadString() ?? string.Empty;
            string name = reader.ReadString() ?? string.Empty;
            string state = reader.ReadString() ?? string.Empty;
            ushort seq = reader.ReadUInt16();
            return new CutsceneRidePacket
            {
                Header = header,
                Kind = kind,
                Scene = scene,
                Name = name,
                State = state,
                Seq = seq
            };
        }

        /// <summary>
        /// Validates the packet's fields: a known kind, bounded control-free text, a state
        /// packet naming its cutscene and state. Seq 0 on a state packet marks a press step
        /// ("from&lt;sep&gt;to", see <see cref="CutscenePress"/>); every other state carries its
        /// run's non-zero sequence, and a skip carries its non-zero skip count.
        /// </summary>
        public static bool Validate(CutsceneRidePacket packet)
        {
            bool isState = packet.Kind == (byte)CutsceneRideKind.State;
            bool isSkip = packet.Kind == (byte)CutsceneRideKind.Skip;
            if (!isState && !isSkip) return false;
            if (!IsValidRequired(packet.Scene, MaxSceneLength, MaxSceneBytes)) return false;
            if (!IsValidOptional(packet.Name, MaxNameLength)) return false;
            if (!IsValidOptional(packet.State, MaxStateLength)) return false;
            if (isState)
            {
                if (string.IsNullOrEmpty(packet.Name) || string.IsNullOrEmpty(packet.State)) return false;
                if (packet.Seq == 0) return CutscenePress.Decode(packet.State) != null;
                return true;
            }
            if (packet.Seq == 0) return false;
            return string.IsNullOrEmpty(packet.Name) && string.IsNullOrEmpty(packet.State);
        }

        private static bool IsValidRequired(string? value, int maxChars, int maxBytes)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            if (value!.Length > maxChars) return false;
            if (System.Text.Encoding.UTF8.GetByteCount(value) > maxBytes) return false;
            return !ContainsControl(value);
        }

        private static bool IsValidOptional(string? value, int maxChars)
        {
            if (string.IsNullOrEmpty(value)) return true;
            if (value!.Length > maxChars) return false;
            return !ContainsControl(value);
        }

        private static bool ContainsControl(string value)
        {
            for (int i = 0; i < value.Length; i++)
                if (char.IsControl(value[i])) return true;
            return false;
        }
    }
}
