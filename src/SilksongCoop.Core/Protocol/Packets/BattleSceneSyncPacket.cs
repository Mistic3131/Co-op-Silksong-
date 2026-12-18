using System;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Host-authoritative snapshot of an active BattleScene. The host broadcasts the scene
    /// key, current wave and alive/total enemy counts so the guest can render a consistent
    /// arena fight and join the battle without desync.
    /// </summary>
    public struct BattleSceneSyncPacket : IPacket
    {
        public const byte FlagStarted = 0x01;
        public const byte FlagCompleted = 0x02;

        public PacketHeader Header;
        public ulong BattleKey;
        public string SceneName;
        public byte Flags;
        public int CurrentWave;
        public int CurrentEnemies;
        public int EnemiesToNext;

        /// <summary>
        /// Serializes the packet into the specified writer.
        /// </summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteUInt64(BattleKey);
            writer.WriteString(SceneName ?? string.Empty);
            writer.WriteByte(Flags);
            writer.WriteInt32(CurrentWave);
            writer.WriteInt32(CurrentEnemies);
            writer.WriteInt32(EnemiesToNext);
        }

        /// <summary>
        /// Deserializes a battle scene sync packet from the specified reader.
        /// </summary>
        public static BattleSceneSyncPacket Deserialize(ref PacketReader reader)
        {
            return new BattleSceneSyncPacket
            {
                Header = reader.ReadHeader(),
                BattleKey = reader.ReadUInt64(),
                SceneName = reader.ReadString() ?? string.Empty,
                Flags = reader.ReadByte(),
                CurrentWave = reader.ReadInt32(),
                CurrentEnemies = reader.ReadInt32(),
                EnemiesToNext = reader.ReadInt32()
            };
        }
    }
}