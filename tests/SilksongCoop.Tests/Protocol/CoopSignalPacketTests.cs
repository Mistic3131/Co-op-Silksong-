using System;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests.Protocol
{
    public class CoopSignalPacketTests
    {
        [Theory]
        [InlineData(CoopSignalType.Call)]
        [InlineData(CoopSignalType.Danger)]
        [InlineData(CoopSignalType.Thanks)]
        public void Roundtrip_PreservesSignal(CoopSignalType signal)
        {
            var original = new CoopSignalPacket
            {
                Header = new PacketHeader(PacketType.CoopSignal, NetworkChannels.World, 0, 1234),
                Signal = (byte)signal
            };

            Span<byte> buffer = stackalloc byte[64];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = CoopSignalPacket.Deserialize(ref reader);

            Assert.Equal(0, reader.Remaining);
            Assert.Equal(PacketType.CoopSignal, roundtrip.Header.PacketId);
            Assert.Equal(NetworkChannels.World, roundtrip.Header.ChannelId);
            Assert.Equal((byte)signal, roundtrip.Signal);
            Assert.True(PacketValidator.ValidateCoopSignal(roundtrip));
        }

        [Theory]
        [InlineData((byte)0)]
        [InlineData((byte)1)]
        [InlineData((byte)2)]
        public void Validator_AcceptsDefinedSignals(byte signal)
        {
            Assert.True(PacketValidator.ValidateCoopSignal(new CoopSignalPacket { Signal = signal }));
        }

        [Theory]
        [InlineData((byte)3)]
        [InlineData((byte)42)]
        [InlineData((byte)255)]
        public void Validator_RejectsUnknownSignals(byte signal)
        {
            Assert.False(PacketValidator.ValidateCoopSignal(new CoopSignalPacket { Signal = signal }));
        }

        [Fact]
        public void Header_CoopSignal_IsValidPacketType()
        {
            Assert.True(new PacketHeader(PacketType.CoopSignal, NetworkChannels.World, 0, 0).IsValidPacketType);
            Assert.Equal(0x5F, (byte)PacketType.CoopSignal);
        }
    }
}
