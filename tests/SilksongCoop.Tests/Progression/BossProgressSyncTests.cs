using System;
using System.Linq;
using System.Text;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests.Progression
{
    public class BossProgressSyncTests
    {
        [Theory]
        [InlineData("defeatedBellBeast")]
        [InlineData("defeatedMossMother")]
        [InlineData("DefeatedBonetownBoss")]
        [InlineData("defeatedLace1")]
        [InlineData("defeatedLastJudge")]
        [InlineData("defeatedTrobbio")]
        [InlineData("defeatedCogworkDancers")]
        [InlineData("defeatedPhantom")]
        [InlineData("defeatedCoralKing")]
        [InlineData("wardBossDefeated")]
        [InlineData("cog7_automaton_defeated")]
        [InlineData("defeatedBlueAngel")]
        public void Policy_AllowsKnownBossDefeatFlags(string name)
        {
            Assert.True(SharedBossDefeatPolicy.IsAllowed(name));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData("DEFEATEDBELLBEAST")]
        [InlineData("defeatedbellbeast")]
        [InlineData("hasDash")]
        [InlineData("isInvincible")]
        [InlineData("hasKilled")]
        [InlineData("dicePilgrimDefeated")]
        [InlineData("rockRollerDefeated_bone01")]
        [InlineData("defeatedBellBeast\0")]
        [InlineData("defeatedBellBeast ")]
        public void Policy_RejectsNonBossOrNonExactNames(string? name)
        {
            Assert.False(SharedBossDefeatPolicy.IsAllowed(name));
        }

        [Fact]
        public void Policy_ListHasNoDuplicatesOrInvalidEntries()
        {
            var names = SharedBossDefeatPolicy.BossDefeatBools;
            Assert.NotEmpty(names);
            Assert.Equal(names.Length, names.Distinct(StringComparer.Ordinal).Count());
            Assert.All(names, name =>
            {
                Assert.False(string.IsNullOrWhiteSpace(name));
                Assert.True(SharedBossDefeatPolicy.IsAllowed(name));
                Assert.True(name.Length <= BossProgressPacket.MaxNameLength);
                Assert.True(Encoding.UTF8.GetByteCount(name) <= BossProgressPacket.MaxNameBytes);
            });
        }

        [Fact]
        public void Merge_DefeatFlagOnlyAppliesForwardAndOnlyFromPolicy()
        {
            Assert.True(BossProgressMerge.ShouldApplyDefeat(false, "defeatedBellBeast"));
            Assert.False(BossProgressMerge.ShouldApplyDefeat(true, "defeatedBellBeast"));
            Assert.False(BossProgressMerge.ShouldApplyDefeat(false, "hasDash"));
            Assert.False(BossProgressMerge.ShouldApplyDefeat(false, null));
        }

        [Fact]
        public void Merge_SilkHeartsIsMonotonicAndClamped()
        {
            Assert.Equal(0, BossProgressMerge.MergeSilkHearts(0, 0, 64));
            Assert.Equal(1, BossProgressMerge.MergeSilkHearts(0, 1, 64));
            Assert.Equal(1, BossProgressMerge.MergeSilkHearts(1, 0, 64));
            Assert.Equal(2, BossProgressMerge.MergeSilkHearts(2, 1, 64));
            Assert.Equal(3, BossProgressMerge.MergeSilkHearts(1, 3, 64));
            Assert.Equal(64, BossProgressMerge.MergeSilkHearts(0, 999, 64));
            Assert.Equal(0, BossProgressMerge.MergeSilkHearts(0, -5, 64));
            Assert.Equal(70, BossProgressMerge.MergeSilkHearts(70, 3, 64));
        }

        [Fact]
        public void Packet_Roundtrip_PreservesHeartCountAndFlags()
        {
            var original = new BossProgressPacket
            {
                Header = new PacketHeader(PacketType.BossProgress, 5, 7, 1234),
                SilkHearts = 1,
                Count = 2,
                Entries = new[] { "defeatedBellBeast", "defeatedMossMother" }
            };

            Span<byte> buffer = stackalloc byte[512];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = BossProgressPacket.Deserialize(ref reader);

            Assert.Equal(PacketType.BossProgress, roundtrip.Header.PacketId);
            Assert.Equal(1, roundtrip.SilkHearts);
            Assert.Equal(2, roundtrip.Count);
            Assert.Equal("defeatedBellBeast", roundtrip.Entries[0]);
            Assert.Equal("defeatedMossMother", roundtrip.Entries[1]);
            Assert.True(PacketValidator.ValidateBossProgress(roundtrip));
        }

        [Fact]
        public void Packet_AllPolicyFlagsFitOneDatagram()
        {
            var names = SharedBossDefeatPolicy.BossDefeatBools;
            Assert.True(names.Length <= BossProgressPacket.MaxEntries);
            var packet = new BossProgressPacket
            {
                Header = new PacketHeader(PacketType.BossProgress, 5, 1, 0),
                SilkHearts = 3,
                Count = names.Length,
                Entries = names
            };
            Assert.True(PacketValidator.ValidateBossProgress(packet));

            byte[] buffer = new byte[BossProgressPacket.MaxEncodedBytes];
            var writer = new PacketWriter(buffer);
            packet.Serialize(ref writer);
            Assert.True(writer.Position <= BossProgressPacket.MaxEncodedBytes);
            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = BossProgressPacket.Deserialize(ref reader);
            Assert.Equal(0, reader.Remaining);
            Assert.Equal(names.Length, roundtrip.Count);
        }

        [Fact]
        public void Packet_HeaderIsValidAndRoundtripsZeroEntries()
        {
            Assert.True(new PacketHeader(PacketType.BossProgress, 5, 1, 0).IsValidPacketType);

            var original = new BossProgressPacket
            {
                Header = new PacketHeader(PacketType.BossProgress, 5, 1, 0),
                SilkHearts = 0,
                Count = 0,
                Entries = Array.Empty<string>()
            };
            Span<byte> buffer = stackalloc byte[64];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);
            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = BossProgressPacket.Deserialize(ref reader);
            Assert.Equal(0, roundtrip.Count);
            Assert.Empty(roundtrip.Entries);
            Assert.True(PacketValidator.ValidateBossProgress(roundtrip));
        }

        [Fact]
        public void Validator_AcceptsValidAndRejectsMalformedPackets()
        {
            var valid = new BossProgressPacket
            {
                SilkHearts = 1,
                Count = 1,
                Entries = new[] { "defeatedBellBeast" }
            };
            Assert.True(PacketValidator.ValidateBossProgress(valid));

            var maxHearts = valid;
            maxHearts.SilkHearts = (byte)PacketValidator.MaxReasonableSilkHearts;
            Assert.True(PacketValidator.ValidateBossProgress(maxHearts));

            var tooManyHearts = valid;
            tooManyHearts.SilkHearts = (byte)(PacketValidator.MaxReasonableSilkHearts + 1);
            Assert.False(PacketValidator.ValidateBossProgress(tooManyHearts));

            var unknownFlag = new BossProgressPacket
            {
                Count = 1,
                Entries = new[] { "isInvincible" }
            };
            Assert.False(PacketValidator.ValidateBossProgress(unknownFlag));

            var nonBossFlag = new BossProgressPacket
            {
                Count = 1,
                Entries = new[] { "dicePilgrimDefeated" }
            };
            Assert.False(PacketValidator.ValidateBossProgress(nonBossFlag));

            var duplicate = new BossProgressPacket
            {
                Count = 2,
                Entries = new[] { "defeatedBellBeast", "defeatedBellBeast" }
            };
            Assert.False(PacketValidator.ValidateBossProgress(duplicate));

            var emptyName = new BossProgressPacket
            {
                Count = 1,
                Entries = new[] { " " }
            };
            Assert.False(PacketValidator.ValidateBossProgress(emptyName));

            var controlChar = new BossProgressPacket
            {
                Count = 1,
                Entries = new[] { "defeated\nBellBeast" }
            };
            Assert.False(PacketValidator.ValidateBossProgress(controlChar));

            var tooLong = new BossProgressPacket
            {
                Count = 1,
                Entries = new[] { new string('a', BossProgressPacket.MaxNameLength + 1) }
            };
            Assert.False(PacketValidator.ValidateBossProgress(tooLong));

            var negativeCount = new BossProgressPacket
            {
                Count = -1,
                Entries = Array.Empty<string>()
            };
            Assert.False(PacketValidator.ValidateBossProgress(negativeCount));

            var countAboveMax = new BossProgressPacket
            {
                Count = BossProgressPacket.MaxEntries + 1,
                Entries = new string[BossProgressPacket.MaxEntries + 1]
            };
            Assert.False(PacketValidator.ValidateBossProgress(countAboveMax));

            var nullEntries = new BossProgressPacket
            {
                Count = 0,
                Entries = null!
            };
            Assert.False(PacketValidator.ValidateBossProgress(nullEntries));

            var entriesTooShort = new BossProgressPacket
            {
                Count = 2,
                Entries = new[] { "defeatedBellBeast" }
            };
            Assert.False(PacketValidator.ValidateBossProgress(entriesTooShort));
        }

        [Fact]
        public void Deserialize_RejectsWireCountAboveMaximum()
        {
            Span<byte> buffer = stackalloc byte[64];
            var writer = new PacketWriter(buffer);
            writer.WriteHeader(new PacketHeader(PacketType.BossProgress, 5, 1, 0));
            writer.WriteByte(0);
            writer.WriteByte((byte)(BossProgressPacket.MaxEntries + 1));

            var reader = new PacketReader(writer.WrittenSpan);
            bool threw = false;
            try
            {
                BossProgressPacket.Deserialize(ref reader);
            }
            catch (FormatException)
            {
                threw = true;
            }
            Assert.True(threw);
        }
    }
}
