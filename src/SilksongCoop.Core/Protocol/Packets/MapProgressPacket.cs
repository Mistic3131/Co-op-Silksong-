using System;
using System.Text;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Replicates the silhouette map state: the <c>mapAllRooms</c> flag and the
    /// <c>scenesMapped</c> room set. Has*Map zone flags alone only unlock map items; the
    /// map screen draws rooms from scenesMapped/mapAllRooms. Additive packet: older peers
    /// ignore the unknown type.
    /// </summary>
    public struct MapProgressPacket : IPacket
    {
        public const int MaxScenes = 64;

        /// <summary>Same UDP receive-buffer headroom as <see cref="QuestStatePacket"/>.</summary>
        public const int MaxEncodedBytes = 1500;

        /// <summary>Header plus flags and scene-count bytes.</summary>
        public const int EncodedOverhead = PacketHeader.HeaderSize + 2;

        public const int MaxSceneNameLength = 64;

        /// <summary>UTF-8 byte budget of one scene name (the same as the character limit).</summary>
        public const int MaxSceneNameBytes = 64;

        /// <summary>Bit 0: PlayerData.mapAllRooms is true on the sender.</summary>
        public const byte FlagAllRooms = 1;
        public const byte AllFlags = FlagAllRooms;

        public PacketHeader Header;
        public byte Flags;
        public int Count;
        public string[] Scenes;

        public static int GetSceneEncodedSize(string? sceneName)
        {
            int bytes = string.IsNullOrEmpty(sceneName) ? 0 : Encoding.UTF8.GetByteCount(sceneName);
            return 2 + bytes;
        }

        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteByte(Flags);
            var scenes = Scenes ?? Array.Empty<string>();
            int count = Math.Min(Math.Min(Math.Max(Count, 0), MaxScenes), scenes.Length);
            writer.WriteByte((byte)count);
            for (int i = 0; i < count; i++)
                writer.WriteString(scenes[i] ?? string.Empty);
        }

        public static MapProgressPacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            byte flags = reader.ReadByte();
            int count = reader.ReadByte();
            if (count > MaxScenes)
                throw new FormatException($"Map progress scene count {count} exceeds maximum {MaxScenes}.");

            var scenes = new string[count];
            for (int i = 0; i < count; i++)
                scenes[i] = reader.ReadString() ?? string.Empty;

            return new MapProgressPacket
            {
                Header = header,
                Flags = flags,
                Count = count,
                Scenes = scenes
            };
        }
    }
}
