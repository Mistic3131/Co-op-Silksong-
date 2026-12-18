using System;
using System.Text;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests.Chat
{
    public class ChatPacketTests
    {
        [Theory]
        [InlineData(PacketType.ChatMessage)]
        [InlineData(PacketType.HostRules)]
        public void Header_IsValidPacketType(PacketType packetType)
        {
            var header = new PacketHeader(packetType, NetworkChannels.World, 0, 100);
            Assert.True(header.IsValidPacketType);
        }

        private static ChatMessagePacket ValidChat(byte kind = ChatMessagePacket.KindPlayer) => new ChatMessagePacket
        {
            Header = new PacketHeader(PacketType.ChatMessage, NetworkChannels.World, 0, 1),
            Kind = kind,
            Sender = kind == ChatMessagePacket.KindPlayer ? "Hornet" : string.Empty,
            Text = "Hello"
        };

        [Fact]
        public void ChatMessagePacket_Player_Roundtrip_PreservesFields()
        {
            var original = new ChatMessagePacket
            {
                Header = new PacketHeader(PacketType.ChatMessage, NetworkChannels.World, 0, 1234),
                Kind = ChatMessagePacket.KindPlayer,
                Sender = "Хорнет",
                Text = "Привет, напарник!"
            };

            Span<byte> buffer = stackalloc byte[ChatMessagePacket.MaxEncodedBytes];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            Assert.True(writer.Position <= ChatMessagePacket.MaxEncodedBytes);
            Assert.True(writer.Position <= 1500);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = ChatMessagePacket.Deserialize(ref reader);

            Assert.Equal(0, reader.Remaining);
            Assert.Equal(PacketType.ChatMessage, roundtrip.Header.PacketId);
            Assert.Equal(original.Kind, roundtrip.Kind);
            Assert.Equal(original.Sender, roundtrip.Sender);
            Assert.Equal(original.Text, roundtrip.Text);
            Assert.True(ChatMessagePacket.Validate(roundtrip));
        }

        [Fact]
        public void ChatMessagePacket_System_Roundtrip_AllowsEmptySender()
        {
            var original = ValidChat(ChatMessagePacket.KindSystem);
            original.Text = "Boss HP fixed: 200%";

            Span<byte> buffer = stackalloc byte[ChatMessagePacket.MaxEncodedBytes];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = ChatMessagePacket.Deserialize(ref reader);

            Assert.Equal(0, reader.Remaining);
            Assert.Equal(ChatMessagePacket.KindSystem, roundtrip.Kind);
            Assert.Equal(string.Empty, roundtrip.Sender);
            Assert.Equal(original.Text, roundtrip.Text);
            Assert.True(ChatMessagePacket.Validate(roundtrip));
        }

        [Fact]
        public void ChatMessagePacket_Serialize_TruncatesUtf8ToByteLimits()
        {
            var original = new ChatMessagePacket
            {
                Header = new PacketHeader(PacketType.ChatMessage, NetworkChannels.World, 0, 1),
                Kind = ChatMessagePacket.KindPlayer,
                Sender = new string('Я', 100),
                Text = new string('ж', 300)
            };

            Span<byte> buffer = stackalloc byte[ChatMessagePacket.MaxEncodedBytes];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);
            Assert.True(writer.Position <= ChatMessagePacket.MaxEncodedBytes);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = ChatMessagePacket.Deserialize(ref reader);

            Assert.InRange(Encoding.UTF8.GetByteCount(roundtrip.Sender), 1, ChatMessagePacket.MaxSenderBytes);
            Assert.InRange(Encoding.UTF8.GetByteCount(roundtrip.Text), 1, ChatMessagePacket.MaxTextBytes);
            Assert.Equal(20, roundtrip.Sender.Length);
            Assert.Equal(120, roundtrip.Text.Length);
            Assert.True(ChatMessagePacket.Validate(roundtrip));
        }

        [Fact]
        public void ChatMessagePacket_TruncateUtf8_DoesNotSplitSurrogatePairs()
        {
            Assert.Equal("😀", ChatMessagePacket.TruncateUtf8("😀😀", 5));
            Assert.Equal("😀😀", ChatMessagePacket.TruncateUtf8("😀😀", 8));
            Assert.Equal(string.Empty, ChatMessagePacket.TruncateUtf8("abc", 0));
            Assert.Equal(string.Empty, ChatMessagePacket.TruncateUtf8(null, 10));
            Assert.Equal("abc", ChatMessagePacket.TruncateUtf8("abc", 10));
        }

        [Fact]
        public void ChatMessagePacket_Validate_AcceptsValidPlayerAndSystem()
        {
            Assert.True(ChatMessagePacket.Validate(ValidChat(ChatMessagePacket.KindPlayer)));
            Assert.True(ChatMessagePacket.Validate(ValidChat(ChatMessagePacket.KindSystem)));
        }

        [Fact]
        public void ChatMessagePacket_Validate_RejectsInvalidPayloads()
        {
            var valid = ValidChat();

            var badKind = valid;
            badKind.Kind = 2;
            Assert.False(ChatMessagePacket.Validate(badKind));

            var emptyText = valid;
            emptyText.Text = string.Empty;
            Assert.False(ChatMessagePacket.Validate(emptyText));

            var whitespaceText = valid;
            whitespaceText.Text = "   ";
            Assert.False(ChatMessagePacket.Validate(whitespaceText));

            var newlineText = valid;
            newlineText.Text = "line1\nline2";
            Assert.False(ChatMessagePacket.Validate(newlineText));

            var controlText = valid;
            controlText.Text = "bad\u0001text";
            Assert.False(ChatMessagePacket.Validate(controlText));

            var tooLongText = valid;
            tooLongText.Text = new string('a', ChatMessagePacket.MaxTextBytes + 1);
            Assert.False(ChatMessagePacket.Validate(tooLongText));

            var tooLongCyrillicText = valid;
            tooLongCyrillicText.Text = new string('ж', ChatMessagePacket.MaxTextBytes / 2 + 1);
            Assert.False(ChatMessagePacket.Validate(tooLongCyrillicText));

            var tooLongSender = valid;
            tooLongSender.Sender = new string('a', ChatMessagePacket.MaxSenderBytes + 1);
            Assert.False(ChatMessagePacket.Validate(tooLongSender));

            var controlSender = valid;
            controlSender.Sender = "Ho\tst";
            Assert.False(ChatMessagePacket.Validate(controlSender));

            var emptyPlayerSender = valid;
            emptyPlayerSender.Sender = string.Empty;
            Assert.False(ChatMessagePacket.Validate(emptyPlayerSender));

            var whitespacePlayerSender = valid;
            whitespacePlayerSender.Sender = "   ";
            Assert.False(ChatMessagePacket.Validate(whitespacePlayerSender));

            var longSystemSender = ValidChat(ChatMessagePacket.KindSystem);
            longSystemSender.Sender = new string('a', ChatMessagePacket.MaxSenderBytes + 1);
            Assert.False(ChatMessagePacket.Validate(longSystemSender));

            var maxText = valid;
            maxText.Text = new string('a', ChatMessagePacket.MaxTextBytes);
            Assert.True(ChatMessagePacket.Validate(maxText));

            var maxSender = valid;
            maxSender.Sender = new string('a', ChatMessagePacket.MaxSenderBytes);
            Assert.True(ChatMessagePacket.Validate(maxSender));
        }

        [Fact]
        public void ChatMessagePacket_Deserialize_TruncatedPacketThrows()
        {
            Span<byte> buffer = stackalloc byte[32];
            var writer = new PacketWriter(buffer);
            writer.WriteHeader(new PacketHeader(PacketType.ChatMessage, NetworkChannels.World, 0, 0));
            writer.WriteByte(ChatMessagePacket.KindPlayer);
            writer.WriteInt16(50);

            var reader = new PacketReader(writer.WrittenSpan);
            bool threw = false;
            try
            {
                ChatMessagePacket.Deserialize(ref reader);
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }
            Assert.True(threw);
        }

        private static HostRulesPacket ValidRules() => new HostRulesPacket
        {
            Header = new PacketHeader(PacketType.HostRules, NetworkChannels.World, 0, 1),
            Revision = 3,
            BossHpPerExtraPlayerPercent = 50,
            BossHpFixedPercent = 0,
            BossWaitForAll = true,
            RebindEnabled = true,
            RebindTimeSeconds = 0f,
            RebindPerFight = 1
        };

        [Fact]
        public void HostRulesPacket_Roundtrip_PreservesAllFields()
        {
            var original = ValidRules();
            original.Revision = 200;
            original.BossHpPerExtraPlayerPercent = 125;
            original.BossHpFixedPercent = 350;
            original.BossWaitForAll = false;
            original.RebindEnabled = true;
            original.RebindTimeSeconds = 90f;
            original.RebindPerFight = 3;

            Span<byte> buffer = stackalloc byte[HostRulesPacket.EncodedSize];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            Assert.Equal(HostRulesPacket.EncodedSize, writer.Position);
            Assert.True(writer.Position <= 1500);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = HostRulesPacket.Deserialize(ref reader);

            Assert.Equal(0, reader.Remaining);
            Assert.Equal(original.Revision, roundtrip.Revision);
            Assert.Equal(original.BossHpPerExtraPlayerPercent, roundtrip.BossHpPerExtraPlayerPercent);
            Assert.Equal(original.BossHpFixedPercent, roundtrip.BossHpFixedPercent);
            Assert.Equal(original.BossWaitForAll, roundtrip.BossWaitForAll);
            Assert.Equal(original.RebindEnabled, roundtrip.RebindEnabled);
            Assert.Equal(original.RebindTimeSeconds, roundtrip.RebindTimeSeconds);
            Assert.Equal(original.RebindPerFight, roundtrip.RebindPerFight);
            Assert.True(HostRulesPacket.Validate(roundtrip));
        }

        [Fact]
        public void HostRulesPacket_Flags_ToggleIndependently()
        {
            var packet = ValidRules();
            packet.Flags = 0;
            Assert.False(packet.BossWaitForAll);
            Assert.False(packet.RebindEnabled);

            packet.BossWaitForAll = true;
            Assert.True(packet.BossWaitForAll);
            Assert.False(packet.RebindEnabled);
            Assert.Equal(HostRulesPacket.FlagBossWaitForAll, packet.Flags);

            packet.RebindEnabled = true;
            Assert.True(packet.BossWaitForAll);
            Assert.True(packet.RebindEnabled);
            Assert.Equal(HostRulesPacket.ValidFlags, packet.Flags);

            packet.BossWaitForAll = false;
            Assert.False(packet.BossWaitForAll);
            Assert.True(packet.RebindEnabled);
            Assert.Equal(HostRulesPacket.FlagRebindEnabled, packet.Flags);
        }

        [Fact]
        public void HostRulesPacket_Validate_AcceptsBoundaries()
        {
            var packet = ValidRules();
            packet.BossHpPerExtraPlayerPercent = 0;
            packet.BossHpFixedPercent = 0;
            packet.RebindTimeSeconds = 0f;
            packet.RebindPerFight = 0;
            Assert.True(HostRulesPacket.Validate(packet));

            packet.BossHpPerExtraPlayerPercent = 500;
            packet.BossHpFixedPercent = 1000;
            packet.RebindTimeSeconds = 3600f;
            packet.RebindPerFight = 10;
            Assert.True(HostRulesPacket.Validate(packet));

            packet.Revision = 0;
            Assert.True(HostRulesPacket.Validate(packet));

            packet.Revision = 255;
            Assert.True(HostRulesPacket.Validate(packet));
        }

        [Fact]
        public void HostRulesPacket_Validate_RejectsInvalidPayloads()
        {
            var valid = ValidRules();

            var unknownFlag = valid;
            unknownFlag.Flags = (byte)(HostRulesPacket.ValidFlags | 0x04);
            Assert.False(HostRulesPacket.Validate(unknownFlag));

            var mixedUnknownFlag = valid;
            mixedUnknownFlag.Flags = (byte)(HostRulesPacket.FlagBossWaitForAll | 0x80);
            Assert.False(HostRulesPacket.Validate(mixedUnknownFlag));

            var negativeBossHp = valid;
            negativeBossHp.BossHpPerExtraPlayerPercent = -1;
            Assert.False(HostRulesPacket.Validate(negativeBossHp));

            var hugeBossHp = valid;
            hugeBossHp.BossHpPerExtraPlayerPercent = 501;
            Assert.False(HostRulesPacket.Validate(hugeBossHp));

            var negativeFixed = valid;
            negativeFixed.BossHpFixedPercent = -1;
            Assert.False(HostRulesPacket.Validate(negativeFixed));

            var hugeFixed = valid;
            hugeFixed.BossHpFixedPercent = 1001;
            Assert.False(HostRulesPacket.Validate(hugeFixed));

            var negativeTime = valid;
            negativeTime.RebindTimeSeconds = -0.5f;
            Assert.False(HostRulesPacket.Validate(negativeTime));

            var hugeTime = valid;
            hugeTime.RebindTimeSeconds = 3600.1f;
            Assert.False(HostRulesPacket.Validate(hugeTime));

            var nanTime = valid;
            nanTime.RebindTimeSeconds = float.NaN;
            Assert.False(HostRulesPacket.Validate(nanTime));

            var infinityTime = valid;
            infinityTime.RebindTimeSeconds = float.PositiveInfinity;
            Assert.False(HostRulesPacket.Validate(infinityTime));

            var negativeRebinds = valid;
            negativeRebinds.RebindPerFight = -1;
            Assert.False(HostRulesPacket.Validate(negativeRebinds));

            var hugeRebinds = valid;
            hugeRebinds.RebindPerFight = 11;
            Assert.False(HostRulesPacket.Validate(hugeRebinds));
        }

        [Fact]
        public void HostRulesPacket_Deserialize_TruncatedPacketThrows()
        {
            Span<byte> buffer = stackalloc byte[32];
            var writer = new PacketWriter(buffer);
            writer.WriteHeader(new PacketHeader(PacketType.HostRules, NetworkChannels.World, 0, 0));
            writer.WriteByte(1);

            var reader = new PacketReader(writer.WrittenSpan);
            bool threw = false;
            try
            {
                HostRulesPacket.Deserialize(ref reader);
            }
            catch (InvalidOperationException)
            {
                threw = true;
            }
            Assert.True(threw);
        }
    }
}
