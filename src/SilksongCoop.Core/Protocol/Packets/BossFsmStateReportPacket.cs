using System;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Client boss FSM phase report sent to the host. The client reports its own PlayMaker
    /// boss state so the host can detect phase drift, reconcile a divided boss fight and
    /// keep both sides on the same active boss state.
    /// </summary>
    public struct BossFsmStateReportPacket : IPacket
    {
        public PacketHeader Header;
        public ulong EnemyKey;
        public string SceneName;
        public string FsmName;
        public string StateName;
        public int Hp;

        /// <summary>
        /// Serializes the packet into the specified writer.
        /// </summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteUInt64(EnemyKey);
            writer.WriteString(SceneName ?? string.Empty);
            writer.WriteString(FsmName ?? string.Empty);
            writer.WriteString(StateName ?? string.Empty);
            writer.WriteInt32(Hp);
        }

        /// <summary>
        /// Deserializes a boss FSM state report packet from the specified reader.
        /// </summary>
        public static BossFsmStateReportPacket Deserialize(ref PacketReader reader)
        {
            return new BossFsmStateReportPacket
            {
                Header = reader.ReadHeader(),
                EnemyKey = reader.ReadUInt64(),
                SceneName = reader.ReadString() ?? string.Empty,
                FsmName = reader.ReadString() ?? string.Empty,
                StateName = reader.ReadString() ?? string.Empty,
                Hp = reader.ReadInt32()
            };
        }
    }
}