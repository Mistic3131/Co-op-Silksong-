using System;
using System.Text;
using SilksongCoop.Core.Networking;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// What happened to the shared wallet cocoon: a player's death put the wallet into a
    /// cocoon (<see cref="Spawn"/>), or the cocoon was broken and the money returns to the
    /// shared wallet (<see cref="Broken"/>).
    /// </summary>
    public enum WalletCocoonKind : byte
    {
        /// <summary>The dying player's game announces a wallet cocoon in a scene.</summary>
        Spawn = 1,
        /// <summary>The cocoon was broken (by anyone); its money returns to the shared wallet.</summary>
        Broken = 2
    }

    /// <summary>
    /// Shared death-wallet cocoon packet (additive protocol v15, type 0x66).
    /// A player's death moves the shared wallet's rosaries into a cocoon visible to every
    /// player in that room; any player may break it, after which the money returns to the
    /// shared wallet once. <see cref="Owner"/> is the peer id of the dying player (its game
    /// is the authority for the cocoon's money and for paying it back on break).
    /// Wire layout after the 12-byte header:
    ///   byte Kind, byte Currency, ulong Owner, Guid CocoonId,
    ///   string Scene, string MarkerGuid (base64 or empty), float X, float Y, int Amount.
    /// </summary>
    public struct WalletCocoonPacket : IPacket
    {
        /// <summary>Maximum length (chars and UTF-8 bytes) of the cocoon's scene name.</summary>
        public const int MaxSceneLength = 128;

        /// <summary>Maximum length of the base64 corpse marker GUID.</summary>
        public const int MaxMarkerGuidLength = 64;

        /// <summary>Maximum absolute world coordinate accepted for the cocoon position.</summary>
        public const float MaxCoordinate = 10000f;

        /// <summary>Buffer size sufficient for any valid wallet cocoon packet.</summary>
        public const int MaxWireSize = 512;

        public PacketHeader Header;
        public byte Kind;
        public byte Currency;
        public ulong Owner;
        public Guid CocoonId;
        public string Scene;
        public string MarkerGuid;
        public float X;
        public float Y;
        public int Amount;

        /// <summary>Serializes this packet to the specified writer.</summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteByte(Kind);
            writer.WriteByte(Currency);
            writer.WriteUInt64(Owner);
            writer.WriteGuid(CocoonId);
            writer.WriteString(Scene ?? string.Empty);
            writer.WriteString(MarkerGuid ?? string.Empty);
            writer.WriteFloat(X);
            writer.WriteFloat(Y);
            writer.WriteInt32(Amount);
        }

        /// <summary>Deserializes a wallet cocoon packet from the specified reader.</summary>
        public static WalletCocoonPacket Deserialize(ref PacketReader reader)
        {
            return new WalletCocoonPacket
            {
                Header = reader.ReadHeader(),
                Kind = reader.ReadByte(),
                Currency = reader.ReadByte(),
                Owner = reader.ReadUInt64(),
                CocoonId = reader.ReadGuid(),
                Scene = reader.ReadString() ?? string.Empty,
                MarkerGuid = reader.ReadString() ?? string.Empty,
                X = reader.ReadFloat(),
                Y = reader.ReadFloat(),
                Amount = reader.ReadInt32()
            };
        }

        /// <summary>
        /// Validates the packet fields (bounds and plausibility) so a malformed or hostile
        /// packet cannot poison the local cocoon tracker or the shared wallet.
        /// </summary>
        public static bool Validate(WalletCocoonPacket packet)
        {
            if (packet.Kind != (byte)WalletCocoonKind.Spawn && packet.Kind != (byte)WalletCocoonKind.Broken)
                return false;
            if (packet.Currency != (byte)CurrencyType.Rosaries)
                return false;
            if (packet.Owner == 0 || packet.CocoonId == Guid.Empty)
                return false;
            if (!IsValidScene(packet.Scene))
                return false;
            if (!IsValidMarker(packet.MarkerGuid))
                return false;
            if (float.IsNaN(packet.X) || float.IsInfinity(packet.X) ||
                float.IsNaN(packet.Y) || float.IsInfinity(packet.Y))
                return false;
            if (Math.Abs(packet.X) > MaxCoordinate || Math.Abs(packet.Y) > MaxCoordinate)
                return false;
            if (packet.Amount < 0 || packet.Amount > PacketValidator.MaxReasonableCurrency)
                return false;
            return true;
        }

        private static bool IsValidScene(string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            if (value!.Length > MaxSceneLength) return false;
            for (int i = 0; i < value.Length; i++)
                if (char.IsControl(value[i])) return false;
            return Encoding.UTF8.GetByteCount(value) <= MaxSceneLength;
        }

        private static bool IsValidMarker(string? value)
        {
            if (string.IsNullOrEmpty(value)) return true;
            if (value!.Length > MaxMarkerGuidLength) return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                if (char.IsControl(c) || char.IsWhiteSpace(c)) return false;
            }
            return Encoding.UTF8.GetByteCount(value) <= MaxMarkerGuidLength;
        }
    }
}
