using System;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Identifies the type of player action in an action trigger packet.
    /// </summary>
    public enum ActionType : byte
    {
        SlashNormal = 0,
        SlashUp = 1,
        SlashDown = 2,
        HarpoonDash = 3,
        NeedleThrow = 4,
        ThreadBindStart = 5,
        ThreadBindComplete = 6,
        ToolDeploy = 7,
        Jump = 8,
        AirDash = 9,
        WallJump = 10,

        /// <summary>Tool throw aimed upward (body clip "ToolThrow Up"). Parameter = tool id + 1.</summary>
        ToolDeployUp = 11,

        /// <summary>Alternate horizontal tool throw (body clip "ToolThrowAlt Q"). Parameter = tool id + 1.</summary>
        ToolDeployAlt = 12,

        /// <summary>Tool throw while wall-sliding (body clip "ToolThrow Wall"). Parameter = tool id + 1.</summary>
        ToolDeployWall = 13
    }

    /// <summary>
    /// Bit flags carried in the action packet's variant/Parameter byte for slash actions.
    /// They let the clone pick the exact body clip the host is playing.
    /// </summary>
    public static class SlashActionFlags
    {
        /// <summary>Host used the crest's alternate slash (SlashAlt / UpSlashAlt / DownSlashAlt).</summary>
        public const byte Alt = 1;

        /// <summary>Normal slash performed while wall-sliding (body clip "Wall Slash").</summary>
        public const byte WallSlash = 2;

        /// <summary>Downward attack resolves to a DownSpike (body clip "DownSpike Antic").</summary>
        public const byte DownSpike = 4;

        /// <summary>Custom down-attack (crest FSM owns the animation); do not force a body clip.</summary>
        public const byte SkipBody = 8;
    }

    /// <summary>
    /// Network packet representing a player action trigger.
    /// </summary>
    public struct ActionTriggerPacket : IPacket
    {
        public PacketHeader Header;
        public uint SceneGeneration;
        public ActionType Action;
        public uint ActionSequenceId;
        public float OriginX;
        public float OriginY;
        public float DirectionX;
        public float DirectionY;
        public int Parameter;

        /// <summary>
        /// Serializes this packet to the specified writer.
        /// </summary>
        /// <param name="writer">The packet writer to serialize to.</param>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteUInt32(SceneGeneration);
            writer.WriteByte((byte)Action);
            writer.WriteUInt32(ActionSequenceId);
            writer.WriteFloat(OriginX);
            writer.WriteFloat(OriginY);
            writer.WriteFloat(DirectionX);
            writer.WriteFloat(DirectionY);
            writer.WriteInt32(Parameter);
        }

        /// <summary>
        /// Deserializes an action trigger packet from the specified reader.
        /// </summary>
        /// <param name="reader">The packet reader to deserialize from.</param>
        /// <returns>The deserialized action trigger packet.</returns>
        public static ActionTriggerPacket Deserialize(ref PacketReader reader)
        {
            return new ActionTriggerPacket
            {
                Header = reader.ReadHeader(),
                SceneGeneration = reader.ReadUInt32(),
                Action = (ActionType)reader.ReadByte(),
                ActionSequenceId = reader.ReadUInt32(),
                OriginX = reader.ReadFloat(),
                OriginY = reader.ReadFloat(),
                DirectionX = reader.ReadFloat(),
                DirectionY = reader.ReadFloat(),
                Parameter = reader.ReadInt32()
            };
        }
    }
}
