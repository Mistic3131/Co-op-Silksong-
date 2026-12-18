using System;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Roundtrip and validator tests for the packets added for boss FSM event relay and
    /// shop purchase synchronization.
    /// </summary>
    public class BossAndShopPacketTests
    {
        [Fact]
        public void BossFsmEventPacket_Roundtrip_PreservesFields()
        {
            var original = new BossFsmEventPacket
            {
                Header = new PacketHeader(PacketType.BossFsmEvent, 4, 9, 4321),
                EnemyKey = 0x1122334455667788UL,
                FsmName = "Control",
                EventName = "PHASE 2"
            };

            Span<byte> buffer = stackalloc byte[128];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);
            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = BossFsmEventPacket.Deserialize(ref reader);

            Assert.Equal(original.EnemyKey, roundtrip.EnemyKey);
            Assert.Equal("Control", roundtrip.FsmName);
            Assert.Equal("PHASE 2", roundtrip.EventName);
            Assert.True(PacketValidator.ValidateBossFsmEvent(roundtrip));
        }

        [Fact]
        public void BossFsmEventPacket_Validator_RejectsMissingFields()
        {
            Assert.False(PacketValidator.ValidateBossFsmEvent(new BossFsmEventPacket
            {
                EnemyKey = 0, FsmName = "Control", EventName = "PHASE 2"
            }));
            Assert.False(PacketValidator.ValidateBossFsmEvent(new BossFsmEventPacket
            {
                EnemyKey = 1, FsmName = "", EventName = "PHASE 2"
            }));
            Assert.False(PacketValidator.ValidateBossFsmEvent(new BossFsmEventPacket
            {
                EnemyKey = 1, FsmName = "Control", EventName = ""
            }));
            Assert.False(PacketValidator.ValidateBossFsmEvent(new BossFsmEventPacket
            {
                EnemyKey = 1, FsmName = new string('a', PacketValidator.MaxBossFsmNameLength + 1), EventName = "X"
            }));
        }

        [Fact]
        public void ShopPurchasePacket_Roundtrip_PreservesFields()
        {
            var original = new ShopPurchasePacket
            {
                Header = new PacketHeader(PacketType.ShopPurchase, 5, 3, 77),
                TransactionId = Guid.NewGuid(),
                BoolCount = 2,
                BoolNames = new[] { "hasToolA", "boughtExtraFlag" },
                BoolValues = new[] { true, false },
                IntCount = 1,
                IntNames = new[] { "QuestCounter" },
                IntValues = new[] { 42 },
                ItemKind = (byte)ShopPurchaseItemKind.Collectable,
                ItemName = "Relic Ring",
                UpgradeFromName = "OldRelic"
            };

            Span<byte> buffer = stackalloc byte[512];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);
            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = ShopPurchasePacket.Deserialize(ref reader);

            Assert.Equal(original.TransactionId, roundtrip.TransactionId);
            Assert.Equal((byte)2, roundtrip.BoolCount);
            Assert.Equal("hasToolA", roundtrip.BoolNames[0]);
            Assert.True(roundtrip.BoolValues[0]);
            Assert.False(roundtrip.BoolValues[1]);
            Assert.Equal((byte)1, roundtrip.IntCount);
            Assert.Equal("QuestCounter", roundtrip.IntNames[0]);
            Assert.Equal(42, roundtrip.IntValues[0]);
            Assert.Equal((byte)ShopPurchaseItemKind.Collectable, roundtrip.ItemKind);
            Assert.Equal("Relic Ring", roundtrip.ItemName);
            Assert.Equal("OldRelic", roundtrip.UpgradeFromName);
            Assert.True(PacketValidator.ValidateShopPurchase(roundtrip));
        }

        [Fact]
        public void ShopPurchasePacket_Validator_RejectsMalformedRecords()
        {
            var valid = new ShopPurchasePacket
            {
                TransactionId = Guid.NewGuid(),
                BoolCount = 0,
                IntCount = 0,
                ItemKind = 0,
                ItemName = string.Empty,
                UpgradeFromName = string.Empty
            };
            Assert.True(PacketValidator.ValidateShopPurchase(valid));

            var noGuid = valid;
            noGuid.TransactionId = Guid.Empty;
            Assert.False(PacketValidator.ValidateShopPurchase(noGuid));

            var badKind = valid;
            badKind.ItemKind = 9;
            Assert.False(PacketValidator.ValidateShopPurchase(badKind));

            var noneWithName = valid;
            noneWithName.ItemName = "Something";
            Assert.False(PacketValidator.ValidateShopPurchase(noneWithName));

            var toolWithoutName = valid;
            toolWithoutName.ItemKind = (byte)ShopPurchaseItemKind.Tool;
            toolWithoutName.ItemName = "";
            Assert.False(PacketValidator.ValidateShopPurchase(toolWithoutName));

            var tooManyBools = valid;
            tooManyBools.BoolCount = ShopPurchaseLimits.MaxFlags + 1;
            Assert.False(PacketValidator.ValidateShopPurchase(tooManyBools));

            var mismatchedArrays = valid;
            mismatchedArrays.BoolCount = 1;
            mismatchedArrays.BoolNames = new[] { "a", "b" };
            mismatchedArrays.BoolValues = new[] { true };
            Assert.False(PacketValidator.ValidateShopPurchase(mismatchedArrays));

            var blankName = valid;
            blankName.BoolCount = 1;
            blankName.BoolNames = new[] { "   " };
            blankName.BoolValues = new[] { true };
            Assert.False(PacketValidator.ValidateShopPurchase(blankName));
        }

        [Fact]
        public void ValidateActionTrigger_AcceptsToolParameterInByteRange()
        {
            var packet = new ActionTriggerPacket
            {
                Action = ActionType.ToolDeploy,
                DirectionX = 1f,
                DirectionY = 0f,
                Parameter = 5
            };
            Assert.True(PacketValidator.ValidateActionTrigger(packet));

            packet.Parameter = 0;
            Assert.True(PacketValidator.ValidateActionTrigger(packet));

            packet.Parameter = 256;
            Assert.False(PacketValidator.ValidateActionTrigger(packet));

            packet.Parameter = -1;
            Assert.False(PacketValidator.ValidateActionTrigger(packet));
        }
    }
}
