using System;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Kinds of permanent world-state changes that must be mirrored on both clients.
    /// </summary>
    public enum WorldEventType : byte
    {
        /// <summary>A <c>Breakable</c> wall/object was destroyed.</summary>
        BreakableBroken = 0,

        /// <summary>A <c>Gate</c> was opened.</summary>
        GateOpened = 1,

        /// <summary>A <c>BreakableInfectedVine</c> growth was shot/cut (blobs pop, effects on).</summary>
        InfectedVinePopped = 2,

        /// <summary>A cuttable <c>BreakableObject</c> (vines/foliage) was cut.</summary>
        BreakableObjectCut = 3,

        /// <summary>An <c>InfectedBurstSmall</c> sac popped.</summary>
        InfectedBurstSmallPopped = 4,

        /// <summary>An <c>InfectedBurstLarge</c> sac popped.</summary>
        InfectedBurstLargePopped = 5,

        /// <summary>A <c>Lever</c> was activated (including levers persisted via PlayerData bool).</summary>
        LeverActivated = 6,

        /// <summary>A collectable-item pickup was taken (shared inventory).</summary>
        CollectablePickupTaken = 7,

        /// <summary>A <c>PersistentPressurePlate</c> (playerDataBool variant) was activated.</summary>
        PressurePlateActivated = 8,

        /// <summary>A <c>Gate</c> was closed (Close / ForceClose).</summary>
        GateClosed = 9,

        /// <summary>A cuttable <c>GrassCut</c> patch was cut (cosmetic, not persisted).</summary>
        GrassCutDone = 10,

        /// <summary>A cuttable <c>SuspendedPlatformCut</c> (hung vine platform) was cut down.</summary>
        SuspendedPlatformCut = 11
    }

    /// <summary>
    /// Replicates a permanent world change (breakable wall / gate). The object is identified
    /// by the same stable scene-path hash used for enemies.
    /// </summary>
    public struct WorldEventPacket : IPacket
    {
        public PacketHeader Header;
        public ulong ObjectKey;
        public string OriginScene;
        public WorldEventType EventType;
        public float PositionX;
        public float PositionY;
        /// <summary>Monotonic revision of this world event, used for idempotency/ordering.</summary>
        public uint StateRevision;
        /// <summary>Steam/transport id of the peer that originated this event.</summary>
        public ulong OriginPeerId;

        /// <summary>
        /// Revision value carried by <see cref="WorldEventType.LeverActivated"/> packets that
        /// describe a one-shot lever pulse (<c>Lever.doesNotActivate</c>, e.g. Trapdoor levers)
        /// rather than a persistent activation. Cosmetic events otherwise carry 0, so the wire
        /// layout and protocol version are unchanged.
        /// </summary>
        public const uint TransientLeverRevision = 1;

        /// <summary>True for a repeatable one-shot lever hit that must not be history-deduped/replayed.</summary>
        public bool IsTransientLeverPulse =>
            EventType == WorldEventType.LeverActivated && StateRevision == TransientLeverRevision;

        public bool TargetsScene(string activeScene) => string.Equals(OriginScene, activeScene, StringComparison.Ordinal);

        /// <summary>
        /// Serializes this packet to the specified writer.
        /// </summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteUInt64(ObjectKey);
            writer.WriteByte((byte)EventType);
            writer.WriteFloat(PositionX);
            writer.WriteFloat(PositionY);
            writer.WriteUInt32(StateRevision);
            writer.WriteUInt64(OriginPeerId);
            writer.WriteString(OriginScene);
        }

        /// <summary>
        /// Deserializes a world event packet from the specified reader.
        /// </summary>
        public static WorldEventPacket Deserialize(ref PacketReader reader)
        {
            return new WorldEventPacket
            {
                Header = reader.ReadHeader(),
                ObjectKey = reader.ReadUInt64(),
                EventType = (WorldEventType)reader.ReadByte(),
                PositionX = reader.ReadFloat(),
                PositionY = reader.ReadFloat(),
                StateRevision = reader.ReadUInt32(),
                OriginPeerId = reader.ReadUInt64(),
                OriginScene = reader.ReadString() ?? string.Empty
            };
        }
    }
}
