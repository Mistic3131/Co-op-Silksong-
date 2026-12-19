using System;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// The host's current gameplay scene name (additive packet 0x69). <see cref="Scene"/> is a
    /// plain scene name such as <c>Bone_East_12</c>; it lets a late-joining guest move to the
    /// host's room even when the two are in different scenes (the transform stream only
    /// carries the non-reversible scene name hash).
    /// Wire format (after the 12-byte header): string Scene.
    /// </summary>
    public struct HostScenePacket : IPacket
    {
        public const int MaxSceneLength = 128;
        /// <summary>Generous UDP headroom for the largest valid packet.</summary>
        public const int MaxEncodedBytes = 192;

        public PacketHeader Header;
        public string Scene;

        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteString(Scene ?? string.Empty);
        }

        public static HostScenePacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            string scene = reader.ReadString() ?? string.Empty;
            return new HostScenePacket
            {
                Header = header,
                Scene = scene
            };
        }

        public static bool Validate(HostScenePacket packet) => IsValidSceneName(packet.Scene);

        /// <summary>
        /// A scene name is ASCII letters, digits and underscores only (the game's scene names
        /// such as <c>Bone_East_12</c> or <c>Bellshrine_Enclave</c>): nothing that could be a
        /// path, control character or an over-long string is accepted from a peer.
        /// </summary>
        public static bool IsValidSceneName(string? scene)
        {
            if (string.IsNullOrEmpty(scene)) return false;
            if (scene!.Length > MaxSceneLength) return false;
            for (int i = 0; i < scene.Length; i++)
            {
                char c = scene[i];
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') || c == '_';
                if (!ok) return false;
            }
            return true;
        }
    }
}
