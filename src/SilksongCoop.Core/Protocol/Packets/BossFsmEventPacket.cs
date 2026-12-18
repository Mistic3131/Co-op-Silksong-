using System;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Host boss PlayMaker FSM event relay. The host is authoritative for boss phases and
    /// attack telegraphs: every non-system, non-damage FSM event sent to a boss's FSM on the
    /// host is forwarded to the guest, which replays the same event on its own boss FSM
    /// (unless the same event fired locally within a short dedupe window). Together with
    /// the state-hash alignment in the enemy snapshot this keeps boss phases and their tk2d
    /// animations in step.
    /// </summary>
    public struct BossFsmEventPacket : IPacket
    {
        public PacketHeader Header;
        /// <summary>Fresh hierarchy key of the boss HealthManager (same key as snapshots).</summary>
        public ulong EnemyKey;
        /// <summary>Name of the PlayMaker FSM on the boss object.</summary>
        public string FsmName;
        /// <summary>FSM event name (e.g. a phase or attack transition event).</summary>
        public string EventName;

        /// <summary>
        /// Serializes the packet into the specified writer.
        /// </summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteUInt64(EnemyKey);
            writer.WriteString(FsmName ?? string.Empty);
            writer.WriteString(EventName ?? string.Empty);
        }

        /// <summary>
        /// Deserializes a BossFsmEvent packet from the specified reader.
        /// </summary>
        public static BossFsmEventPacket Deserialize(ref PacketReader reader)
        {
            return new BossFsmEventPacket
            {
                Header = reader.ReadHeader(),
                EnemyKey = reader.ReadUInt64(),
                FsmName = reader.ReadString() ?? string.Empty,
                EventName = reader.ReadString() ?? string.Empty
            };
        }
    }
}
