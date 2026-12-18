using System;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Tests for the v15 additive sync packets: boss FSM state report, battle scene sync
    /// and collectable stack sync, plus the new Dialogue item category.
    /// </summary>
    public class NewSyncFeaturePacketTests
    {
        [Theory]
        [InlineData(PacketType.BossFsmStateReport)]
        [InlineData(PacketType.BattleSceneSync)]
        [InlineData(PacketType.CollectableStackSync)]
        public void NewPacketTypes_Header_IsValidPacketType(PacketType packetType)
        {
            var header = new PacketHeader(packetType, 4, 1, 100);
            Assert.True(header.IsValidPacketType);
        }

        [Fact]
        public void BossFsmStateReportPacket_Roundtrip_PreservesAllFields()
        {
            var original = new BossFsmStateReportPacket
            {
                Header = new PacketHeader(PacketType.BossFsmStateReport, 4, 1, 1234),
                EnemyKey = 0x0BADFACE5EEDUL,
                SceneName = "Room_Boss",
                FsmName = "BossFSM",
                StateName = "Phase_2",
                Hp = 1234
            };

            Span<byte> buffer = stackalloc byte[256];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = BossFsmStateReportPacket.Deserialize(ref reader);

            Assert.Equal(original.EnemyKey, roundtrip.EnemyKey);
            Assert.Equal(original.SceneName, roundtrip.SceneName);
            Assert.Equal(original.FsmName, roundtrip.FsmName);
            Assert.Equal(original.StateName, roundtrip.StateName);
            Assert.Equal(original.Hp, roundtrip.Hp);
            Assert.True(PacketValidator.ValidateBossFsmStateReport(roundtrip));
        }

        [Fact]
        public void BossFsmStateReportValidator_RejectsMalformedPackets()
        {
            var valid = new BossFsmStateReportPacket
            {
                EnemyKey = 1UL,
                SceneName = "Room_Boss",
                FsmName = "BossFSM",
                StateName = "Phase_2",
                Hp = 100
            };
            Assert.True(PacketValidator.ValidateBossFsmStateReport(valid));

            var badKey = valid;
            badKey.EnemyKey = 0;
            Assert.False(PacketValidator.ValidateBossFsmStateReport(badKey));

            var emptyScene = valid;
            emptyScene.SceneName = string.Empty;
            Assert.False(PacketValidator.ValidateBossFsmStateReport(emptyScene));

            var longScene = valid;
            longScene.SceneName = new string('a', PacketValidator.MaxBossFsmStateSceneNameLength + 1);
            Assert.False(PacketValidator.ValidateBossFsmStateReport(longScene));

            var controlScene = valid;
            controlScene.SceneName = "Room\nBoss";
            Assert.False(PacketValidator.ValidateBossFsmStateReport(controlScene));

            var emptyFsm = valid;
            emptyFsm.FsmName = string.Empty;
            Assert.False(PacketValidator.ValidateBossFsmStateReport(emptyFsm));

            var controlFsm = valid;
            controlFsm.FsmName = "Boss\tFSM";
            Assert.False(PacketValidator.ValidateBossFsmStateReport(controlFsm));

            var emptyState = valid;
            emptyState.StateName = string.Empty;
            Assert.False(PacketValidator.ValidateBossFsmStateReport(emptyState));

            var controlState = valid;
            controlState.StateName = "Phase\u00012";
            Assert.False(PacketValidator.ValidateBossFsmStateReport(controlState));

            var negativeHp = valid;
            negativeHp.Hp = -1;
            Assert.False(PacketValidator.ValidateBossFsmStateReport(negativeHp));

            var hugeHp = valid;
            hugeHp.Hp = PacketValidator.MaxEnemyHp + 1;
            Assert.False(PacketValidator.ValidateBossFsmStateReport(hugeHp));

            var maxHp = valid;
            maxHp.Hp = PacketValidator.MaxEnemyHp;
            Assert.True(PacketValidator.ValidateBossFsmStateReport(maxHp));
        }

        [Fact]
        public void BattleSceneSyncPacket_Roundtrip_PreservesAllFields()
        {
            var original = new BattleSceneSyncPacket
            {
                Header = new PacketHeader(PacketType.BattleSceneSync, 4, 2, 5678),
                BattleKey = 0x123456789ABCDEFUL,
                SceneName = "Room_Arena",
                Flags = BattleSceneSyncPacket.FlagStarted | BattleSceneSyncPacket.FlagCompleted,
                CurrentWave = 2,
                CurrentEnemies = 5,
                EnemiesToNext = 3
            };

            Span<byte> buffer = stackalloc byte[256];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = BattleSceneSyncPacket.Deserialize(ref reader);

            Assert.Equal(original.BattleKey, roundtrip.BattleKey);
            Assert.Equal(original.SceneName, roundtrip.SceneName);
            Assert.Equal(original.Flags, roundtrip.Flags);
            Assert.Equal(original.CurrentWave, roundtrip.CurrentWave);
            Assert.Equal(original.CurrentEnemies, roundtrip.CurrentEnemies);
            Assert.Equal(original.EnemiesToNext, roundtrip.EnemiesToNext);
            Assert.True(PacketValidator.ValidateBattleSceneSync(roundtrip));
        }

        [Fact]
        public void BattleSceneSyncValidator_RejectsMalformedPackets()
        {
            var valid = new BattleSceneSyncPacket
            {
                BattleKey = 1UL,
                SceneName = "Room_Arena",
                Flags = BattleSceneSyncPacket.FlagStarted,
                CurrentWave = 1,
                CurrentEnemies = 2,
                EnemiesToNext = 3
            };
            Assert.True(PacketValidator.ValidateBattleSceneSync(valid));

            var badKey = valid;
            badKey.BattleKey = 0;
            Assert.False(PacketValidator.ValidateBattleSceneSync(badKey));

            var emptyScene = valid;
            emptyScene.SceneName = string.Empty;
            Assert.False(PacketValidator.ValidateBattleSceneSync(emptyScene));

            var longScene = valid;
            longScene.SceneName = new string('a', PacketValidator.MaxBattleSceneNameLength + 1);
            Assert.False(PacketValidator.ValidateBattleSceneSync(longScene));

            var controlScene = valid;
            controlScene.SceneName = "Room\nArena";
            Assert.False(PacketValidator.ValidateBattleSceneSync(controlScene));

            var unknownFlag = valid;
            unknownFlag.Flags = 0x04;
            Assert.False(PacketValidator.ValidateBattleSceneSync(unknownFlag));

            var mixedUnknownFlag = valid;
            mixedUnknownFlag.Flags = (byte)(BattleSceneSyncPacket.FlagStarted | 0x80);
            Assert.False(PacketValidator.ValidateBattleSceneSync(mixedUnknownFlag));

            var negativeWave = valid;
            negativeWave.CurrentWave = -1;
            Assert.False(PacketValidator.ValidateBattleSceneSync(negativeWave));

            var negativeEnemies = valid;
            negativeEnemies.CurrentEnemies = -1;
            Assert.False(PacketValidator.ValidateBattleSceneSync(negativeEnemies));

            var negativeNext = valid;
            negativeNext.EnemiesToNext = -1;
            Assert.False(PacketValidator.ValidateBattleSceneSync(negativeNext));

            var hugeWave = valid;
            hugeWave.CurrentWave = PacketValidator.MaxBattleSceneCounter + 1;
            Assert.False(PacketValidator.ValidateBattleSceneSync(hugeWave));

            var hugeEnemies = valid;
            hugeEnemies.CurrentEnemies = PacketValidator.MaxBattleSceneCounter + 1;
            Assert.False(PacketValidator.ValidateBattleSceneSync(hugeEnemies));

            var hugeNext = valid;
            hugeNext.EnemiesToNext = PacketValidator.MaxBattleSceneCounter + 1;
            Assert.False(PacketValidator.ValidateBattleSceneSync(hugeNext));

            var bothFlags = valid;
            bothFlags.Flags = BattleSceneSyncPacket.FlagStarted | BattleSceneSyncPacket.FlagCompleted;
            Assert.True(PacketValidator.ValidateBattleSceneSync(bothFlags));
        }

        [Fact]
        public void CollectableStackSyncPacket_Roundtrip_PreservesEntries()
        {
            var original = new CollectableStackSyncPacket
            {
                Header = new PacketHeader(PacketType.CollectableStackSync, 4, 3, 999),
                Entries = new[]
                {
                    new CollectableStackEntry { ItemName = "Bone_Shard", Amount = 5 },
                    new CollectableStackEntry { ItemName = "Charm_1", Amount = 0 },
                    new CollectableStackEntry { ItemName = "Rosary_String", Amount = 1_000_000 }
                },
                Count = 3
            };

            Span<byte> buffer = stackalloc byte[256];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = CollectableStackSyncPacket.Deserialize(ref reader);

            Assert.Equal(3, roundtrip.Count);
            Assert.Equal("Bone_Shard", roundtrip.Entries[0].ItemName);
            Assert.Equal(5, roundtrip.Entries[0].Amount);
            Assert.Equal("Charm_1", roundtrip.Entries[1].ItemName);
            Assert.Equal(0, roundtrip.Entries[1].Amount);
            Assert.Equal("Rosary_String", roundtrip.Entries[2].ItemName);
            Assert.Equal(1_000_000, roundtrip.Entries[2].Amount);
            Assert.True(PacketValidator.ValidateCollectableStackSync(roundtrip));
        }

        [Fact]
        public void CollectableStackSyncValidator_RejectsMalformedPackets()
        {
            var valid = new CollectableStackSyncPacket
            {
                Entries = new[]
                {
                    new CollectableStackEntry { ItemName = "Bone_Shard", Amount = 5 },
                    new CollectableStackEntry { ItemName = "Charm_1", Amount = 0 }
                },
                Count = 2
            };
            Assert.True(PacketValidator.ValidateCollectableStackSync(valid));

            var nullEntries = new CollectableStackSyncPacket
            {
                Entries = null!,
                Count = 1
            };
            Assert.False(PacketValidator.ValidateCollectableStackSync(nullEntries));

            var zeroCount = valid;
            zeroCount.Count = 0;
            Assert.False(PacketValidator.ValidateCollectableStackSync(zeroCount));

            var tooMany = valid;
            tooMany.Count = CollectableStackSyncPacket.MaxEntries + 1;
            Assert.False(PacketValidator.ValidateCollectableStackSync(tooMany));

            var duplicate = new CollectableStackSyncPacket
            {
                Entries = new[]
                {
                    new CollectableStackEntry { ItemName = "Bone_Shard", Amount = 5 },
                    new CollectableStackEntry { ItemName = "Bone_Shard", Amount = 7 }
                },
                Count = 2
            };
            Assert.False(PacketValidator.ValidateCollectableStackSync(duplicate));

            var emptyName = valid;
            emptyName.Entries = new[] { new CollectableStackEntry { ItemName = string.Empty, Amount = 1 } };
            emptyName.Count = 1;
            Assert.False(PacketValidator.ValidateCollectableStackSync(emptyName));

            var whitespaceName = valid;
            whitespaceName.Entries = new[] { new CollectableStackEntry { ItemName = "  ", Amount = 1 } };
            whitespaceName.Count = 1;
            Assert.False(PacketValidator.ValidateCollectableStackSync(whitespaceName));

            var controlName = valid;
            controlName.Entries = new[] { new CollectableStackEntry { ItemName = "Bone\nShard", Amount = 1 } };
            controlName.Count = 1;
            Assert.False(PacketValidator.ValidateCollectableStackSync(controlName));

            var tooLongName = valid;
            tooLongName.Entries = new[]
            {
                new CollectableStackEntry
                {
                    ItemName = new string('a', PacketValidator.MaxCollectableItemNameLength + 1),
                    Amount = 1
                }
            };
            tooLongName.Count = 1;
            Assert.False(PacketValidator.ValidateCollectableStackSync(tooLongName));

            var overAmount = valid;
            overAmount.Entries = new[]
            {
                new CollectableStackEntry { ItemName = "Bone_Shard", Amount = PacketValidator.MaxCollectableAmount + 1 }
            };
            overAmount.Count = 1;
            Assert.False(PacketValidator.ValidateCollectableStackSync(overAmount));

            var negativeAmount = valid;
            negativeAmount.Entries = new[]
            {
                new CollectableStackEntry { ItemName = "Bone_Shard", Amount = -1 }
            };
            negativeAmount.Count = 1;
            Assert.False(PacketValidator.ValidateCollectableStackSync(negativeAmount));
        }

        [Fact]
        public void CollectableStackSync_Deserialize_RejectsWireCountAboveMax()
        {
            Span<byte> buffer = stackalloc byte[64];
            var writer = new PacketWriter(buffer);
            writer.WriteHeader(new PacketHeader(PacketType.CollectableStackSync, 4, 3, 999));
            writer.WriteByte((byte)(CollectableStackSyncPacket.MaxEntries + 1));

            var reader = new PacketReader(writer.WrittenSpan);
            bool threw = false;
            try
            {
                CollectableStackSyncPacket.Deserialize(ref reader);
            }
            catch (FormatException)
            {
                threw = true;
            }
            Assert.True(threw);
        }

        [Fact]
        public void ItemUnlockValidator_AcceptsDialogueCategory()
        {
            var packet = new ItemUnlockPacket
            {
                Header = new PacketHeader(PacketType.ItemUnlock, 3, 1, 1),
                ItemId = "metSherma",
                Category = ItemCategory.Dialogue,
                TransactionId = Guid.NewGuid(),
                Timestamp = 100
            };

            Assert.True(PacketValidator.ValidateItemUnlock(packet));

            var emptyTransaction = packet;
            emptyTransaction.TransactionId = Guid.Empty;
            Assert.False(PacketValidator.ValidateItemUnlock(emptyTransaction));

            var emptyId = packet;
            emptyId.ItemId = string.Empty;
            Assert.False(PacketValidator.ValidateItemUnlock(emptyId));

            var unknownCategory = packet;
            unknownCategory.Category = (ItemCategory)99;
            Assert.False(PacketValidator.ValidateItemUnlock(unknownCategory));
        }
    }
}