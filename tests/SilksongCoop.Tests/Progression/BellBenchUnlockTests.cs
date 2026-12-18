using System;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.Progression
{
    public class BellBenchUnlockTests
    {
        [Theory]
        [InlineData(1)]
        [InlineData(-1)]
        [InlineData(42)]
        public void Policy_BoolTrueOrNonZero_IsUnlockPacket(int value)
        {
            Assert.True(BellBenchUnlockPolicy.IsUnlockPacket(PersistentValueType.Bool, value));
            Assert.False(BellBenchUnlockPolicy.IsLockPacket(PersistentValueType.Bool, value));
        }

        [Fact]
        public void Policy_BoolZero_IsLockPacket()
        {
            Assert.False(BellBenchUnlockPolicy.IsUnlockPacket(PersistentValueType.Bool, 0));
            Assert.True(BellBenchUnlockPolicy.IsLockPacket(PersistentValueType.Bool, 0));
        }

        [Theory]
        [InlineData(PersistentValueType.Int)]
        [InlineData(PersistentValueType.GeoRockHits)]
        [InlineData(PersistentValueType.BreakableHits)]
        public void Policy_NonBoolValueTypes_AreNotBenchPackets(PersistentValueType valueType)
        {
            Assert.False(BellBenchUnlockPolicy.IsUnlockPacket(valueType, 1));
            Assert.False(BellBenchUnlockPolicy.IsUnlockPacket(valueType, 0));
            Assert.False(BellBenchUnlockPolicy.IsLockPacket(valueType, 0));
        }

        [Fact]
        public void Policy_StaleLock_IsIgnoredOnlyForKnownUnlockedNonZeroKey()
        {
            ulong key = BellBenchUnlockPolicy.ComputeKey("Bellway_03", "Bellway Toll Machine");
            Assert.NotEqual(0UL, key);

            Assert.True(BellBenchUnlockPolicy.ShouldIgnoreRemoteLock(PersistentValueType.Bool, 0, key, knownUnlocked: true));
            Assert.False(BellBenchUnlockPolicy.ShouldIgnoreRemoteLock(PersistentValueType.Bool, 0, key, knownUnlocked: false));
            Assert.False(BellBenchUnlockPolicy.ShouldIgnoreRemoteLock(PersistentValueType.Bool, 1, key, knownUnlocked: true));
            Assert.False(BellBenchUnlockPolicy.ShouldIgnoreRemoteLock(PersistentValueType.Bool, 0, 0UL, knownUnlocked: true));
            Assert.False(BellBenchUnlockPolicy.ShouldIgnoreRemoteLock(PersistentValueType.Int, 0, key, knownUnlocked: true));
        }

        [Theory]
        [InlineData(false, false, false, false)]
        [InlineData(false, false, true, true)]
        [InlineData(false, true, false, true)]
        [InlineData(false, true, true, true)]
        [InlineData(true, false, false, false)]
        [InlineData(true, false, true, false)]
        [InlineData(true, true, false, false)]
        [InlineData(true, true, true, false)]
        public void Policy_ShouldOpenLocalBench_OpensOnlyWhenNotAlreadyActivated(bool activated, bool saved, bool known, bool expected)
        {
            Assert.Equal(expected, BellBenchUnlockPolicy.ShouldOpenLocalBench(activated, saved, known));
        }

        [Theory]
        [InlineData(false, false, false, false)]
        [InlineData(false, false, true, true)]
        [InlineData(false, true, false, false)]
        [InlineData(false, true, true, false)]
        [InlineData(true, false, false, true)]
        [InlineData(true, false, true, true)]
        [InlineData(true, true, false, false)]
        [InlineData(true, true, true, false)]
        public void Policy_NeedsPersistentRecord_WhenActivatedOrKnownWithoutSavedRecord(bool activated, bool saved, bool known, bool expected)
        {
            Assert.Equal(expected, BellBenchUnlockPolicy.NeedsPersistentRecord(activated, saved, known));
        }

        [Fact]
        public void Policy_ComputeKey_IsDeterministicAndMatchesStablePersistentKey()
        {
            ulong key = BellBenchUnlockPolicy.ComputeKey("Bellway_03", "Bellway Toll Machine");
            ulong expected = StableObjectKey.Persistent("Bellway_03", "Bellway Toll Machine", (int)PersistentValueType.Bool);
            Assert.Equal(expected, key);
            Assert.NotEqual(0UL, key);
            Assert.Equal(key, BellBenchUnlockPolicy.ComputeKey("Bellway_03", "Bellway Toll Machine"));
            Assert.NotEqual(key, BellBenchUnlockPolicy.ComputeKey("Bellway_08", "Bellway Toll Machine"));
            Assert.NotEqual(key, BellBenchUnlockPolicy.ComputeKey("Bellway_03", "toll_machine"));
            Assert.NotEqual(key, StableObjectKey.Persistent("Bellway_03", "Bellway Toll Machine", (int)PersistentValueType.Int));
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        public void Policy_ComputeKey_RejectsEmptyId_ButAllowsEmptyScene(string? id)
        {
            Assert.Equal(0UL, BellBenchUnlockPolicy.ComputeKey("Bellway_03", id));
            Assert.NotEqual(0UL, BellBenchUnlockPolicy.ComputeKey("", "Bellway Toll Machine"));
        }

        [Fact]
        public void Registry_LearnUnlocked_IsIdempotentAndRejectsZero()
        {
            var registry = new BellBenchUnlockRegistry();
            Assert.False(registry.LearnUnlocked(0UL));
            Assert.Equal(0, registry.Count);
            Assert.False(registry.IsUnlocked(0UL));

            ulong key = BellBenchUnlockPolicy.ComputeKey("Bellway_03", "Bellway Toll Machine");
            Assert.True(registry.LearnUnlocked(key));
            Assert.False(registry.LearnUnlocked(key));
            Assert.True(registry.IsUnlocked(key));
            Assert.Equal(1, registry.Count);
        }

        [Fact]
        public void Registry_EvictsOldestWhenCapacityExceeded()
        {
            var registry = new BellBenchUnlockRegistry(capacity: 3);
            registry.LearnUnlocked(10);
            registry.LearnUnlocked(20);
            registry.LearnUnlocked(30);
            Assert.True(registry.LearnUnlocked(40));

            Assert.False(registry.IsUnlocked(10));
            Assert.True(registry.IsUnlocked(20));
            Assert.True(registry.IsUnlocked(30));
            Assert.True(registry.IsUnlocked(40));
            Assert.Equal(3, registry.Count);

            Assert.True(registry.LearnUnlocked(10));
            Assert.False(registry.IsUnlocked(20));
            Assert.True(registry.IsUnlocked(10));
            Assert.True(registry.LearnUnlocked(50));
            Assert.False(registry.IsUnlocked(30));
        }

        [Fact]
        public void Registry_RelearningExistingKey_DoesNotRefreshEvictionOrder()
        {
            var registry = new BellBenchUnlockRegistry(capacity: 2);
            registry.LearnUnlocked(1);
            registry.LearnUnlocked(2);
            Assert.False(registry.LearnUnlocked(1));
            Assert.True(registry.LearnUnlocked(3));
            Assert.False(registry.IsUnlocked(1));
            Assert.True(registry.IsUnlocked(2));
            Assert.True(registry.IsUnlocked(3));
        }

        [Fact]
        public void Registry_ClearForgetsAllKeys()
        {
            var registry = new BellBenchUnlockRegistry();
            ulong key = BellBenchUnlockPolicy.ComputeKey("Dock_01", "Bellway Toll Machine");
            registry.LearnUnlocked(key);
            Assert.True(registry.IsUnlocked(key));

            registry.Clear();
            Assert.Equal(0, registry.Count);
            Assert.False(registry.IsUnlocked(key));
            Assert.True(registry.LearnUnlocked(key));
        }

        [Fact]
        public void Registry_HandlesAddsBeyondCapacityWithoutUnboundedGrowth()
        {
            var registry = new BellBenchUnlockRegistry(capacity: 8);
            for (ulong i = 1; i <= 100; i++)
                registry.LearnUnlocked(i);
            Assert.Equal(8, registry.Count);
            Assert.False(registry.IsUnlocked(1));
            Assert.True(registry.IsUnlocked(100));
        }

        [Fact]
        public void Registry_CapacityBelowOneIsClamped()
        {
            var registry = new BellBenchUnlockRegistry(capacity: 0);
            Assert.True(registry.LearnUnlocked(7));
            Assert.True(registry.LearnUnlocked(8));
            Assert.Equal(1, registry.Count);
            Assert.False(registry.IsUnlocked(7));
            Assert.True(registry.IsUnlocked(8));
        }

        [Fact]
        public void PersistentStatePacket_Roundtrip_CarriesBenchUnlockKey()
        {
            ulong key = BellBenchUnlockPolicy.ComputeKey("Bellway_03", "Bellway Toll Machine");
            var original = new PersistentStatePacket
            {
                Header = new PacketHeader(PacketType.PersistentState, NetworkChannels.World, 77, 1234),
                ItemKey = key,
                ValueType = PersistentValueType.Bool,
                Value = 1,
                StateRevision = 77,
                OriginPeerId = 42
            };

            Span<byte> buffer = stackalloc byte[64];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);
            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = PersistentStatePacket.Deserialize(ref reader);

            Assert.Equal(0, reader.Remaining);
            Assert.Equal(PacketType.PersistentState, roundtrip.Header.PacketId);
            Assert.Equal(key, roundtrip.ItemKey);
            Assert.Equal(PersistentValueType.Bool, roundtrip.ValueType);
            Assert.Equal(1, roundtrip.Value);
            Assert.Equal(42UL, roundtrip.OriginPeerId);
            Assert.True(PacketValidator.ValidatePersistentState(roundtrip));
            Assert.False(PacketValidator.ValidatePersistentState(new PersistentStatePacket
            {
                Header = roundtrip.Header, ItemKey = 0, ValueType = PersistentValueType.Bool, Value = 1, OriginPeerId = 1
            }));
        }

        [Fact]
        public void MonotonicScenario_RemoteUnlockThenStaleLockIsIgnored()
        {
            ulong key = BellBenchUnlockPolicy.ComputeKey("Shellwood_01b", "Bellway Toll Machine");
            var registry = new BellBenchUnlockRegistry();

            Assert.True(BellBenchUnlockPolicy.IsUnlockPacket(PersistentValueType.Bool, 1));
            registry.LearnUnlocked(key);
            Assert.True(registry.IsUnlocked(key));

            Assert.True(BellBenchUnlockPolicy.ShouldIgnoreRemoteLock(
                PersistentValueType.Bool, 0, key, registry.IsUnlocked(key)));
            Assert.False(BellBenchUnlockPolicy.ShouldIgnoreRemoteLock(
                PersistentValueType.Bool, 0, key, knownUnlocked: false));
        }
    }
}
