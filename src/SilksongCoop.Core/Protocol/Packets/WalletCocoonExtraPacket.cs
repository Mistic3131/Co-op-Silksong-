using System;
using SilksongCoop.Core.Networking;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Additive protocol v15 packet (type 0x6A): the death room's scene size
    /// (PlayerData.HeroDeathSceneSize — the room tilemap width/height) of a shared wallet
    /// cocoon. Partners need it to place the cocoon marker at its exact position on the map
    /// in a room that is not loaded locally: GameMap.GetMapPosition scales the world position
    /// within the room bounds by this scene size, exactly as the game does for its own
    /// corpse marker (GameMap.GetCorpsePosition uses HeroDeathSceneSize).
    /// Wire layout after the 12-byte header: ulong Owner, Guid CocoonId, float SceneWidth,
    /// float SceneHeight.
    /// </summary>
    public struct WalletCocoonExtraPacket : IPacket
    {
        /// <summary>Largest accepted room tilemap dimension (sanity bound).</summary>
        public const float MaxSceneSize = 100000f;

        /// <summary>Buffer size sufficient for any valid extra packet.</summary>
        public const int MaxWireSize = 64;

        public PacketHeader Header;
        public ulong Owner;
        public Guid CocoonId;
        public float SceneWidth;
        public float SceneHeight;

        /// <summary>Serializes this packet to the specified writer.</summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteUInt64(Owner);
            writer.WriteGuid(CocoonId);
            writer.WriteFloat(SceneWidth);
            writer.WriteFloat(SceneHeight);
        }

        /// <summary>Deserializes a wallet cocoon extra packet from the specified reader.</summary>
        public static WalletCocoonExtraPacket Deserialize(ref PacketReader reader)
        {
            return new WalletCocoonExtraPacket
            {
                Header = reader.ReadHeader(),
                Owner = reader.ReadUInt64(),
                CocoonId = reader.ReadGuid(),
                SceneWidth = reader.ReadFloat(),
                SceneHeight = reader.ReadFloat()
            };
        }

        /// <summary>Validates the packet fields (identity and plausible positive scene size).</summary>
        public static bool Validate(WalletCocoonExtraPacket packet)
        {
            if (packet.Owner == 0 || packet.CocoonId == Guid.Empty) return false;
            return IsValidSize(packet.SceneWidth) && IsValidSize(packet.SceneHeight);
        }

        private static bool IsValidSize(float value) =>
            !float.IsNaN(value) && !float.IsInfinity(value) && value > 0f && value <= MaxSceneSize;
    }
}
