using System;
using System.Text;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.Visuals;
using Xunit;

namespace SilksongCoop.Tests.State
{
    public class PlayerLookTests
    {
        private static PlayerLookPacket SamplePacket(string name = "Хорнет", byte r = 30, byte g = 144, byte b = 255, byte a = 255)
        {
            var packet = new PlayerLookPacket
            {
                Header = new PacketHeader(PacketType.PlayerLook, NetworkChannels.World, 7, 12345),
                Name = name
            };
            packet.SetDressColor(new LookColor(r, g, b, a));
            return packet;
        }

        private static byte[] Serialize(PlayerLookPacket packet)
        {
            var buffer = new byte[PlayerLookPacket.MaxWireSize];
            var writer = new PacketWriter(buffer);
            packet.Serialize(ref writer);
            Array.Resize(ref buffer, writer.Position);
            return buffer;
        }

        [Fact]
        public void Header_PlayerLook_IsValidPacketType()
        {
            var header = new PacketHeader(PacketType.PlayerLook, NetworkChannels.World, 0, 100);
            Assert.True(header.IsValidPacketType);
        }

        [Fact]
        public void Roundtrip_PreservesColorAndName()
        {
            var original = SamplePacket("Хорнет-2");

            var bytes = Serialize(original);
            Assert.True(bytes.Length <= PlayerLookPacket.MaxWireSize);

            var reader = new PacketReader(bytes);
            var roundtrip = PlayerLookPacket.Deserialize(ref reader);

            Assert.Equal(0, reader.Remaining);
            Assert.Equal(PacketType.PlayerLook, roundtrip.Header.PacketId);
            Assert.Equal(NetworkChannels.World, roundtrip.Header.ChannelId);
            Assert.Equal(original.DressColorR, roundtrip.DressColorR);
            Assert.Equal(original.DressColorG, roundtrip.DressColorG);
            Assert.Equal(original.DressColorB, roundtrip.DressColorB);
            Assert.Equal(original.DressColorA, roundtrip.DressColorA);
            Assert.Equal("Хорнет-2", roundtrip.Name);
            Assert.True(PlayerLookPacket.IsValid(in roundtrip));
            Assert.Equal(new LookColor(30, 144, 255), roundtrip.DressColor);
        }

        [Fact]
        public void Roundtrip_NoColor_EmptyName_IsValid()
        {
            var original = new PlayerLookPacket
            {
                Header = new PacketHeader(PacketType.PlayerLook, NetworkChannels.World, 1, 2),
                Name = string.Empty
            };
            original.SetDressColor(new LookColor(0, 0, 0, 0));

            var bytes = Serialize(original);
            var reader = new PacketReader(bytes);
            var roundtrip = PlayerLookPacket.Deserialize(ref reader);

            Assert.Equal(0, reader.Remaining);
            Assert.True(PlayerLookPacket.IsValid(in roundtrip));
            Assert.True(roundtrip.DressColor.IsEmpty);
            Assert.Equal(string.Empty, roundtrip.Name);
            Assert.Equal(PacketHeader.HeaderSize + 4 + 2, bytes.Length);
        }

        [Fact]
        public void Serialize_TruncatesNameToUtf8Budget()
        {
            var original = SamplePacket(new string('Я', 40));

            var bytes = Serialize(original);
            Assert.True(bytes.Length <= PlayerLookPacket.MaxWireSize);

            var reader = new PacketReader(bytes);
            var roundtrip = PlayerLookPacket.Deserialize(ref reader);
            Assert.Equal(0, reader.Remaining);
            Assert.InRange(Encoding.UTF8.GetByteCount(roundtrip.Name), 1, PlayerLookPacket.MaxNameBytes);
            Assert.Equal(PlayerLookPacket.MaxNameBytes / 2, roundtrip.Name.Length);
            Assert.True(PlayerLookPacket.IsValid(in roundtrip));
        }

        [Fact]
        public void Serialize_DoesNotSplitSurrogatePair()
        {
            string name = string.Concat(System.Linq.Enumerable.Repeat("😀", 20));
            var bytes = Serialize(SamplePacket(name));
            var reader = new PacketReader(bytes);
            var roundtrip = PlayerLookPacket.Deserialize(ref reader);

            Assert.True(PlayerLookPacket.IsValid(in roundtrip));
            Assert.Equal(PlayerLookPacket.MaxNameBytes / 4 * 2, roundtrip.Name.Length);
            Assert.Equal("😀😀😀😀😀😀😀😀", roundtrip.Name);
        }

        [Fact]
        public void IsValid_RejectsWrongPacketIdOrChannel()
        {
            var wrongId = SamplePacket();
            wrongId.Header = new PacketHeader(PacketType.ChatMessage, NetworkChannels.World, 0, 1);
            Assert.False(PlayerLookPacket.IsValid(in wrongId));

            var wrongChannel = SamplePacket();
            wrongChannel.Header = new PacketHeader(PacketType.PlayerLook, NetworkChannels.Action, 0, 1);
            Assert.False(PlayerLookPacket.IsValid(in wrongChannel));
        }

        [Theory]
        [InlineData(1)]
        [InlineData(127)]
        [InlineData(254)]
        public void IsValid_RejectsPartialAlpha(byte alpha)
        {
            var packet = SamplePacket(a: alpha);
            Assert.False(PlayerLookPacket.IsValid(in packet));
        }

        [Fact]
        public void IsValid_RejectsControlCharactersAndOversizedNames()
        {
            var withControl = SamplePacket("Horn\net");
            Assert.False(PlayerLookPacket.IsValid(in withControl));

            var tooLong = SamplePacket(new string('a', PlayerLookPacket.MaxNameLength + 1));
            Assert.False(PlayerLookPacket.IsValid(in tooLong));

            // 11 Cyrillic letters = 22 bytes ≤ 32, but 17 letters = 34 bytes > 32.
            var tooManyBytes = SamplePacket(new string('я', 17));
            Assert.False(PlayerLookPacket.IsValid(in tooManyBytes));

            var maxName = SamplePacket(new string('я', 16));
            Assert.True(PlayerLookPacket.IsValid(in maxName));
        }

        [Fact]
        public void IsValid_RejectsNullNameAsEmptyAndAllowsEmpty()
        {
            var packet = SamplePacket(string.Empty);
            Assert.True(PlayerLookPacket.IsValid(in packet));

            var nullName = SamplePacket(null!);
            Assert.True(PlayerLookPacket.IsValid(in nullName));
        }

        [Fact]
        public void SanitizeName_CleansAndBounds()
        {
            Assert.Equal(string.Empty, PlayerLookPacket.SanitizeName(null));
            Assert.Equal(string.Empty, PlayerLookPacket.SanitizeName("   "));
            Assert.Equal(string.Empty, PlayerLookPacket.SanitizeName("\t\n"));
            Assert.Equal("Hornt", PlayerLookPacket.SanitizeName("Horn\x00\x01et"));
            Assert.Equal("Horn et", PlayerLookPacket.SanitizeName("  Horn\tet  "));
            Assert.Equal("Hornet", PlayerLookPacket.SanitizeName("Horn\u0000et"));
            Assert.Equal("A B", PlayerLookPacket.SanitizeName(" A   B "));
            Assert.Equal("Хорнет", PlayerLookPacket.SanitizeName("Хорнет"));
            Assert.Equal(new string('я', 16), PlayerLookPacket.SanitizeName(new string('я', 40)));
            Assert.Equal("😀😀😀😀😀😀😀😀", PlayerLookPacket.SanitizeName(string.Concat(System.Linq.Enumerable.Repeat("😀", 12))));
            Assert.Equal("A B C", PlayerLookPacket.SanitizeName("  A  B\tC "));
            var cleaned = SamplePacket(PlayerLookPacket.SanitizeName("  A  B\tC "));
            Assert.True(PlayerLookPacket.IsValid(in cleaned));
        }

        [Fact]
        public void TruncateUtf8_DoesNotSplitSurrogatePairs()
        {
            Assert.Equal("😀", PlayerLookPacket.TruncateUtf8("😀😀", 5));
            Assert.Equal("😀😀", PlayerLookPacket.TruncateUtf8("😀😀", 8));
            Assert.Equal(string.Empty, PlayerLookPacket.TruncateUtf8("abc", 0));
            Assert.Equal(string.Empty, PlayerLookPacket.TruncateUtf8(null, 10));
            Assert.Equal("abc", PlayerLookPacket.TruncateUtf8("abc", 10));
        }

        [Theory]
        [InlineData("#FF0000", 255, 0, 0)]
        [InlineData("#00ff00", 0, 255, 0)]
        [InlineData("0000FF", 0, 0, 255)]
        [InlineData("  #1E90FF  ", 30, 144, 255)]
        [InlineData("#ABC", 0xAA, 0xBB, 0xCC)]
        [InlineData("abc", 0xAA, 0xBB, 0xCC)]
        [InlineData("#11223344", 0x11, 0x22, 0x33)]
        public void LookColor_TryParseHex_Valid(string text, byte r, byte g, byte b)
        {
            Assert.True(LookColor.TryParseHex(text, out var color));
            Assert.Equal(r, color.R);
            Assert.Equal(g, color.G);
            Assert.Equal(b, color.B);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("#")]
        [InlineData("#12")]
        [InlineData("#12345")]
        [InlineData("#1234567")]
        [InlineData("GGGGGG")]
        [InlineData("#ZZZZZZ")]
        [InlineData("red")]
        [InlineData("#FF0000 extra")]
        public void LookColor_TryParseHex_Invalid(string? text)
        {
            Assert.False(LookColor.TryParseHex(text, out _));
        }

        [Fact]
        public void LookColor_Parse_Format_Roundtrip()
        {
            Assert.True(LookColor.TryParseHex("#1e90ff", out var color));
            Assert.Equal("#1E90FF", color.ToHexString());
            Assert.Equal(new LookColor(30, 144, 255), color);
            Assert.False(color.IsEmpty);
        }

        [Fact]
        public void LookColor_EmptyForBlackAndTransparent()
        {
            Assert.True(new LookColor(0, 0, 0, 255).IsEmpty);
            Assert.True(new LookColor(0, 0, 0, 0).IsEmpty);
            Assert.True(new LookColor(255, 255, 255, 0).IsEmpty);
            Assert.False(new LookColor(255, 255, 255, 255).IsEmpty);
            Assert.True(default(LookColor).IsEmpty);
        }

        [Theory]
        [InlineData("#FF0000", 0.0f)]
        [InlineData("#00FF00", 1f / 3f)]
        [InlineData("#0000FF", 2f / 3f)]
        [InlineData("#FF8000", 30f / 360f)]
        [InlineData("#1E90FF", 210f / 360f)]
        public void LookColor_ComputeDressHueShift_MatchesHueWheel(string hex, float expected)
        {
            Assert.True(LookColor.TryParseHex(hex, out var color));
            Assert.InRange(color.ComputeDressHueShift(), expected - 0.002f, expected + 0.002f);
        }

        [Theory]
        [InlineData("#808080")]
        [InlineData("#FFFFFF")]
        [InlineData("#000000")]
        public void LookColor_AchromaticAndEmpty_YieldZeroShift(string hex)
        {
            var color = LookColor.TryParseHex(hex, out var parsed) ? parsed : default;
            Assert.Equal(PaletteSwapMath.Player1HueShift, color.ComputeDressHueShift(), 4);
            Assert.Equal(PaletteSwapMath.Player1HueShift, default(LookColor).ComputeDressHueShift(), 4);
            Assert.Equal(PaletteSwapMath.Player1HueShift, new LookColor(255, 255, 0, 0).ComputeDressHueShift(), 4);
        }

        [Fact]
        public void LookColor_WithHueShift_MatchesPaletteSwapMath()
        {
            Assert.True(LookColor.TryParseHex("#FF0000", out var red));
            var shifted = red.WithHueShift(PaletteSwapMath.Player2HueShift);
            Assert.True(shifted.B > shifted.R);
            Assert.True(shifted.B > shifted.G);
            Assert.Equal(255, shifted.A);
        }
    }
}
