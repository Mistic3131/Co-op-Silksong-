using System;

namespace SilksongCoop.Core.Protocol.Packets
{
    /// <summary>
    /// Bounds shared by the shop purchase packet writer, validator and consumers.
    /// </summary>
    public static class ShopPurchaseLimits
    {
        /// <summary>Maximum number of boolean flags carried by a single shop purchase packet.</summary>
        public const int MaxFlags = 16;

        /// <summary>Maximum number of integer values carried by a single shop purchase packet.</summary>
        public const int MaxInts = 12;

        /// <summary>Maximum length (in chars) of a PlayerData field name or item name in a shop purchase packet.</summary>
        public const int MaxNameLength = 64;

        /// <summary>Maximum byte length of the upgrade-from item name in a shop purchase packet.</summary>
        public const int MaxUpgradeNameBytes = 128;
    }

    /// <summary>
    /// Kind of the saved item granted by a shop purchase.
    /// </summary>
    public enum ShopPurchaseItemKind : byte
    {
        None = 0,
        Tool = 1,
        Collectable = 2
    }

    /// <summary>
    /// Network packet describing the full effect of a local shop purchase (PlayerData bool/int flags,
    /// extra flags, saved item and upgrade-from item) so the partner can reproduce it exactly once.
    /// Wire format (after the 12-byte header):
    ///   Guid TransactionId
    ///   byte BoolCount, then BoolCount * (string Name, byte Value)
    ///   byte IntCount, then IntCount * (string Name, int Value)
    ///   byte ItemKind, string ItemName, string UpgradeFromName
    /// Null arrays are treated as empty. Strings are written null-safe via PacketWriter.WriteString.
    /// </summary>
    public struct ShopPurchasePacket : IPacket
    {
        public PacketHeader Header;
        public Guid TransactionId;
        public byte BoolCount;
        public string[] BoolNames;
        public bool[] BoolValues;
        public byte IntCount;
        public string[] IntNames;
        public int[] IntValues;
        public byte ItemKind;
        public string ItemName;
        public string UpgradeFromName;

        /// <summary>
        /// Serializes this packet to the specified writer.
        /// </summary>
        public void Serialize(ref PacketWriter writer)
        {
            writer.WriteHeader(Header);
            writer.WriteGuid(TransactionId);

            int bools = BoolNames != null && BoolValues != null
                ? Math.Min(Math.Min(BoolNames.Length, BoolValues.Length), ShopPurchaseLimits.MaxFlags)
                : 0;
            writer.WriteByte((byte)bools);
            for (int i = 0; i < bools; i++)
            {
                writer.WriteString(BoolNames![i] ?? string.Empty);
                writer.WriteByte(BoolValues![i] ? (byte)1 : (byte)0);
            }

            int ints = IntNames != null && IntValues != null
                ? Math.Min(Math.Min(IntNames.Length, IntValues.Length), ShopPurchaseLimits.MaxInts)
                : 0;
            writer.WriteByte((byte)ints);
            for (int i = 0; i < ints; i++)
            {
                writer.WriteString(IntNames![i] ?? string.Empty);
                writer.WriteInt32(IntValues![i]);
            }

            writer.WriteByte(ItemKind);
            writer.WriteString(ItemName ?? string.Empty);
            writer.WriteString(UpgradeFromName ?? string.Empty);
        }

        /// <summary>
        /// Deserializes a shop purchase packet from the specified reader.
        /// </summary>
        public static ShopPurchasePacket Deserialize(ref PacketReader reader)
        {
            var packet = new ShopPurchasePacket
            {
                Header = reader.ReadHeader(),
                TransactionId = reader.ReadGuid()
            };

            int bools = reader.ReadByte();
            int safeBools = Math.Min(bools, ShopPurchaseLimits.MaxFlags);
            if (bools > ShopPurchaseLimits.MaxFlags)
            {
                // Consume the declared entries so the reader stays aligned; the validator rejects the over-limit count.
                packet.BoolCount = (byte)bools;
                for (int i = 0; i < bools; i++)
                {
                    reader.ReadString();
                    reader.ReadByte();
                }
            }
            else if (safeBools > 0)
            {
                packet.BoolCount = (byte)safeBools;
                packet.BoolNames = new string[safeBools];
                packet.BoolValues = new bool[safeBools];
                for (int i = 0; i < safeBools; i++)
                {
                    packet.BoolNames[i] = reader.ReadString() ?? string.Empty;
                    packet.BoolValues[i] = reader.ReadByte() != 0;
                }
            }

            int ints = reader.ReadByte();
            int safeInts = Math.Min(ints, ShopPurchaseLimits.MaxInts);
            if (ints > ShopPurchaseLimits.MaxInts)
            {
                packet.IntCount = (byte)ints;
                for (int i = 0; i < ints; i++)
                {
                    reader.ReadString();
                    reader.ReadInt32();
                }
            }
            else if (safeInts > 0)
            {
                packet.IntCount = (byte)safeInts;
                packet.IntNames = new string[safeInts];
                packet.IntValues = new int[safeInts];
                for (int i = 0; i < safeInts; i++)
                {
                    packet.IntNames[i] = reader.ReadString() ?? string.Empty;
                    packet.IntValues[i] = reader.ReadInt32();
                }
            }

            packet.ItemKind = reader.ReadByte();
            packet.ItemName = reader.ReadString() ?? string.Empty;
            packet.UpgradeFromName = reader.ReadString() ?? string.Empty;
            return packet;
        }
    }
}
