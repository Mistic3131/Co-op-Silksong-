using System;
using System.Text;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Kind of data carried by a <see cref="WorldUnlockPacket"/>. The same additively
    /// extensible packet transports the flag bitmask and the chunked string sets so that
    /// older peers simply ignore the unknown packet type.
    /// </summary>
    public enum WorldUnlockKind : byte
    {
        /// <summary>64-bit mask of <see cref="SilksongCoop.Core.Progression.WorldUnlockPolicy.BoolFlags"/>.</summary>
        Flags = 0,
        /// <summary>Scene names of <c>PlayerData.scenesEncounteredBench</c>.</summary>
        BenchScenes = 1,
        /// <summary>Scene names of <c>PlayerData.scenesEncounteredCocoon</c>.</summary>
        CocoonScenes = 2,
        /// <summary><c>PlayerData.DiscoveredLocations</c> entries (scene name + flags byte).</summary>
        DiscoveredLocations = 3
    }

    /// <summary>
    /// Replicates world unlock state that is not covered by ShopPurchase or MapProgress:
    /// fast travel stations/tubes (PlayMaker SetPlayerDataBool), map pins/markers (mapper
    /// shop flags), bench/cocoon encountered scene sets and Bay sub-travel discovered
    /// locations. Flags are monotonic (only true/forward bits are sent and OR-ed on the
    /// receiver). Scene lists are chunked by encoded size, like <see cref="MapProgressPacket"/>.
    /// Wire format (after the 12-byte header):
    ///   byte Kind, ulong UnlockBits, byte Count,
    ///   Count * string SceneName [, byte LocationFlags when Kind == DiscoveredLocations]
    /// </summary>
    public struct WorldUnlockPacket : IPacket
    {
        public const int MaxEntries = 48;

        /// <summary>Same UDP receive-buffer headroom as <see cref="MapProgressPacket"/>.</summary>
        public const int MaxEncodedBytes = 1500;

        /// <summary>Header + kind + ulong mask + entry count byte.</summary>
        public const int EncodedOverhead = PacketHeader.HeaderSize + 1 + 8 + 1;

        public const int MaxSceneNameLength = 64;

        /// <summary>UTF-8 byte budget of one scene name.</summary>
        public const int MaxSceneNameBytes = 64;

        public const byte LocationFlagHasAppeared = 1;
        public const byte LocationFlagIsSeen = 2;
        public const byte LocationAllFlags = LocationFlagHasAppeared | LocationFlagIsSeen;

        public PacketHeader Header;

        /// <summary>One of <see cref="WorldUnlockKind"/> values.</summary>
        public byte Kind;

        /// <summary>Bitmask for <see cref="WorldUnlockKind.Flags"/>; zero for scene chunks.</summary>
        public ulong UnlockBits;

        public int Count;
        public string[] Scenes;

        /// <summary>Per-entry flags for <see cref="WorldUnlockKind.DiscoveredLocations"/>.</summary>
        public byte[] LocationFlags;

        /// <summary>Exact wire size of one entry: string(2 + bytes) plus optional flags byte.</summary>
        public static int GetEntryEncodedSize(byte kind, string? sceneName)
        {
            int nameBytes = string.IsNullOrEmpty(sceneName) ? 0 : Encoding.UTF8.GetByteCount(sceneName);
            int extra = kind == (byte)WorldUnlockKind.DiscoveredLocations ? 1 : 0;
            return 2 + nameBytes + extra;
        }

        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteByte(Kind);
            writer.WriteUInt64(UnlockBits);
            var scenes = Scenes ?? Array.Empty<string>();
            int count = Math.Min(Math.Min(Math.Max(Count, 0), MaxEntries), scenes.Length);
            writer.WriteByte((byte)count);
            for (int i = 0; i < count; i++)
            {
                writer.WriteString(scenes[i] ?? string.Empty);
                if (Kind == (byte)WorldUnlockKind.DiscoveredLocations)
                {
                    byte flags = LocationFlags != null && i < LocationFlags.Length
                        ? (byte)(LocationFlags[i] & LocationAllFlags)
                        : (byte)0;
                    writer.WriteByte(flags);
                }
            }
        }

        public static WorldUnlockPacket Deserialize(ref PacketReader reader)
        {
            var header = reader.ReadHeader();
            byte kind = reader.ReadByte();
            ulong bits = reader.ReadUInt64();
            int count = reader.ReadByte();
            if (count > MaxEntries)
                throw new FormatException($"World unlock entry count {count} exceeds maximum {MaxEntries}.");

            var scenes = new string[count];
            bool locations = kind == (byte)WorldUnlockKind.DiscoveredLocations;
            var flags = locations ? new byte[count] : Array.Empty<byte>();
            for (int i = 0; i < count; i++)
            {
                scenes[i] = reader.ReadString() ?? string.Empty;
                if (locations) flags[i] = reader.ReadByte();
            }

            return new WorldUnlockPacket
            {
                Header = header,
                Kind = kind,
                UnlockBits = bits,
                Count = count,
                Scenes = scenes,
                LocationFlags = flags
            };
        }
    }
}
