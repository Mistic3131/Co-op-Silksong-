using System;
using System.Text;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Tests for the shared death-wallet cocoon: packet roundtrip/validation, the pure cocoon
    /// tracker (replace/broken dedupe) and the cocoon rules (pool merge, wallet delta, hit reach).
    /// </summary>
    public class WalletCocoonTests
    {
        private static WalletCocoonPacket SpawnPacket(ulong owner = 7, int amount = 120)
        {
            return new WalletCocoonPacket
            {
                Header = new PacketHeader(PacketType.WalletCocoon, 5, 1, 1234),
                Kind = (byte)WalletCocoonKind.Spawn,
                Currency = (byte)CurrencyType.Rosaries,
                Owner = owner,
                CocoonId = Guid.NewGuid(),
                Scene = "Bone_04",
                MarkerGuid = Convert.ToBase64String(Guid.NewGuid().ToByteArray()),
                X = 12.5f,
                Y = -3.25f,
                Amount = amount
            };
        }

        [Fact]
        public void SpawnPacket_Roundtrip_PreservesFields()
        {
            var original = SpawnPacket();
            Span<byte> buffer = stackalloc byte[WalletCocoonPacket.MaxWireSize];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);
            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = WalletCocoonPacket.Deserialize(ref reader);

            Assert.Equal(0, reader.Remaining);
            Assert.Equal(original.Header, roundtrip.Header);
            Assert.Equal(original.Kind, roundtrip.Kind);
            Assert.Equal(original.Currency, roundtrip.Currency);
            Assert.Equal(original.Owner, roundtrip.Owner);
            Assert.Equal(original.CocoonId, roundtrip.CocoonId);
            Assert.Equal(original.Scene, roundtrip.Scene);
            Assert.Equal(original.MarkerGuid, roundtrip.MarkerGuid);
            Assert.Equal(original.X, roundtrip.X);
            Assert.Equal(original.Y, roundtrip.Y);
            Assert.Equal(original.Amount, roundtrip.Amount);
            Assert.True(WalletCocoonPacket.Validate(roundtrip));
        }

        [Fact]
        public void BrokenPacket_Roundtrip_PreservesFields()
        {
            var original = SpawnPacket();
            original.Kind = (byte)WalletCocoonKind.Broken;
            original.MarkerGuid = string.Empty;
            original.Amount = 0;

            Span<byte> buffer = stackalloc byte[WalletCocoonPacket.MaxWireSize];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);
            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = WalletCocoonPacket.Deserialize(ref reader);

            Assert.Equal(0, reader.Remaining);
            Assert.Equal((byte)WalletCocoonKind.Broken, roundtrip.Kind);
            Assert.Equal(string.Empty, roundtrip.MarkerGuid);
            Assert.Equal(0, roundtrip.Amount);
            Assert.True(WalletCocoonPacket.Validate(roundtrip));
        }

        [Fact]
        public void Validate_AcceptsCocoonWithoutMarker()
        {
            var packet = SpawnPacket();
            packet.MarkerGuid = string.Empty;
            Assert.True(WalletCocoonPacket.Validate(packet));
        }

        [Fact]
        public void Validate_RejectsMalformedPackets()
        {
            Assert.True(WalletCocoonPacket.Validate(SpawnPacket()));

            var badKind = SpawnPacket();
            badKind.Kind = 9;
            Assert.False(WalletCocoonPacket.Validate(badKind));

            var badCurrency = SpawnPacket();
            badCurrency.Currency = 1;
            Assert.False(WalletCocoonPacket.Validate(badCurrency));

            var noOwner = SpawnPacket();
            noOwner.Owner = 0;
            Assert.False(WalletCocoonPacket.Validate(noOwner));

            var noId = SpawnPacket();
            noId.CocoonId = Guid.Empty;
            Assert.False(WalletCocoonPacket.Validate(noId));

            var noScene = SpawnPacket();
            noScene.Scene = "";
            Assert.False(WalletCocoonPacket.Validate(noScene));

            var longScene = SpawnPacket();
            longScene.Scene = new string('s', WalletCocoonPacket.MaxSceneLength + 1);
            Assert.False(WalletCocoonPacket.Validate(longScene));

            var controlScene = SpawnPacket();
            controlScene.Scene = "Bone\n04";
            Assert.False(WalletCocoonPacket.Validate(controlScene));

            var longMarker = SpawnPacket();
            longMarker.MarkerGuid = new string('A', WalletCocoonPacket.MaxMarkerGuidLength + 1);
            Assert.False(WalletCocoonPacket.Validate(longMarker));

            var nanX = SpawnPacket();
            nanX.X = float.NaN;
            Assert.False(WalletCocoonPacket.Validate(nanX));

            var infiniteY = SpawnPacket();
            infiniteY.Y = float.PositiveInfinity;
            Assert.False(WalletCocoonPacket.Validate(infiniteY));

            var farX = SpawnPacket();
            farX.X = WalletCocoonPacket.MaxCoordinate + 1f;
            Assert.False(WalletCocoonPacket.Validate(farX));

            var negative = SpawnPacket();
            negative.Amount = -1;
            Assert.False(WalletCocoonPacket.Validate(negative));

            var huge = SpawnPacket();
            huge.Amount = PacketValidator.MaxReasonableCurrency + 1;
            Assert.False(WalletCocoonPacket.Validate(huge));
        }

        [Fact]
        public void Validate_RejectsSceneWhoseUtf8ExceedsLimit()
        {
            var packet = SpawnPacket();
            packet.Scene = new string('я', WalletCocoonPacket.MaxSceneLength / 2 + 1);
            Assert.False(WalletCocoonPacket.Validate(packet));
        }

        [Fact]
        public void State_ApplySpawn_RegistersAndFindsCocoon()
        {
            var state = new WalletCocoonState();
            var packet = SpawnPacket();

            Assert.True(state.ApplySpawn(packet));
            Assert.Equal(1, state.Count);
            var entry = state.FindById(packet.CocoonId);
            Assert.NotNull(entry);
            Assert.Equal(packet.Owner, entry!.Owner);
            Assert.Equal(packet.Scene, entry.Scene);
            Assert.Equal(packet.Amount, entry.Amount);
            Assert.Same(entry, state.FindByOwner(packet.Owner));

            // The very same spawn repeated is not a change.
            Assert.False(state.ApplySpawn(packet));
            Assert.Equal(1, state.Count);
        }

        [Fact]
        public void State_NewDeathOfSameOwner_ReplacesPreviousCocoonAndRemembersItBroken()
        {
            var state = new WalletCocoonState();
            var first = SpawnPacket(owner: 7, amount: 50);
            var second = SpawnPacket(owner: 7, amount: 130);
            Assert.True(state.ApplySpawn(first));

            bool accepted = state.ApplySpawn(second.Owner, second.CocoonId, second.Scene, second.MarkerGuid,
                second.X, second.Y, second.Amount, second.Currency, out var old);
            Assert.True(accepted);
            Assert.NotNull(old);
            Assert.Equal(first.CocoonId, old!.CocoonId);
            Assert.Equal(1, state.Count);
            Assert.Equal(second.CocoonId, state.FindByOwner(7)!.CocoonId);
            Assert.Equal(130, state.FindByOwner(7)!.Amount);
            Assert.True(state.IsBroken(first.CocoonId));
            // A late retransmitted spawn of the superseded cocoon is ignored.
            Assert.False(state.ApplySpawn(first));
        }

        [Fact]
        public void State_ApplyBreak_PaysOnceAndIgnoresLateSpawn()
        {
            var state = new WalletCocoonState();
            var packet = SpawnPacket();
            state.ApplySpawn(packet);

            Assert.True(state.ApplyBreak(packet.CocoonId, out var broken));
            Assert.NotNull(broken);
            Assert.Equal(packet.Amount, broken!.Amount);
            Assert.Equal(0, state.Count);

            // Second break (simultaneous breaker) is not accepted again.
            Assert.False(state.ApplyBreak(packet.CocoonId, out var second));
            Assert.Null(second);

            // Late spawn cannot revive the broken cocoon.
            Assert.False(state.ApplySpawn(packet));
            Assert.Equal(0, state.Count);
        }

        [Fact]
        public void State_BreakOfUnknownCocoon_BlocksLateSpawn()
        {
            var state = new WalletCocoonState();
            var packet = SpawnPacket();
            Assert.False(state.ApplyBreak(packet.CocoonId, out var broken));
            Assert.Null(broken);
            Assert.False(state.ApplySpawn(packet));
        }

        [Fact]
        public void State_TwoOwnersKeepIndependentCocoons()
        {
            var state = new WalletCocoonState();
            var a = SpawnPacket(owner: 1, amount: 10);
            var b = SpawnPacket(owner: 2, amount: 20);
            Assert.True(state.ApplySpawn(a));
            Assert.True(state.ApplySpawn(b));
            Assert.Equal(2, state.Count);
            Assert.Equal(2, state.Snapshot().Length);
            Assert.True(state.ApplyBreak(a.CocoonId, out _));
            Assert.Equal(1, state.Count);
            Assert.NotNull(state.FindByOwner(2));
            Assert.Null(state.FindByOwner(1));
            state.Clear();
            Assert.Equal(0, state.Count);
        }

        [Fact]
        public void Rule_PoolAfterDeath_MergesOldPoolWithFreshWalletPart()
        {
            Assert.Equal(120, WalletCocoonRule.PoolAfterDeath(0, 120, 100_000_000));
            Assert.Equal(170, WalletCocoonRule.PoolAfterDeath(120, 50, 100_000_000));
            Assert.Equal(0, WalletCocoonRule.PoolAfterDeath(-5, -1, 100_000_000));
            Assert.Equal(10, WalletCocoonRule.PoolAfterDeath(4, 6, 10));
        }

        [Fact]
        public void Rule_WalletDeltaOnDeath_IsNegativeOfMovedAmount()
        {
            Assert.Equal(-120, WalletCocoonRule.WalletDeltaOnDeath(120));
            Assert.Equal(0, WalletCocoonRule.WalletDeltaOnDeath(0));
            Assert.Equal(0, WalletCocoonRule.WalletDeltaOnDeath(-7));
        }

        [Fact]
        public void Rule_IsInHitReach_RespectsDirectionAndRange()
        {
            Assert.True(WalletCocoonRule.IsInHitReach(0, 0, facingRight: true, 1.5f, 0.5f));
            Assert.True(WalletCocoonRule.IsInHitReach(0, 0, facingRight: false, -1.5f, 0.5f));
            Assert.False(WalletCocoonRule.IsInHitReach(0, 0, facingRight: true, -1.5f, 0f));
            Assert.False(WalletCocoonRule.IsInHitReach(0, 0, facingRight: false, 1.5f, 0f));
            // Right next to the hero: facing does not matter.
            Assert.True(WalletCocoonRule.IsInHitReach(0, 0, facingRight: true, -0.3f, 0f));
            Assert.True(WalletCocoonRule.IsInHitReach(0, 0, facingRight: false, 0.3f, 0f));
            // Out of reach.
            Assert.False(WalletCocoonRule.IsInHitReach(0, 0, facingRight: true, WalletCocoonRule.HitReachX + 0.1f, 0f));
            Assert.False(WalletCocoonRule.IsInHitReach(0, 0, facingRight: true, 1f, WalletCocoonRule.HitReachY + 0.1f));
        }
    }
}
