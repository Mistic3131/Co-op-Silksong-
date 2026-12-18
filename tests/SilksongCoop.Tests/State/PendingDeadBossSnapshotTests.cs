using System;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.State
{
    /// <summary>
    /// Cross-scene "pending dead" boss handling: a boss whose death arrived as a snapshot
    /// before its object loaded must survive the scene change (registry) and its death must
    /// stay irreversible in the sync service even when newer live snapshots arrive.
    /// </summary>
    public class PendingDeadBossSnapshotTests
    {
        [Fact]
        public void BossKill_SurvivesSceneChange_AndFormsAValidWireSnapshot()
        {
            var registry = new DeadEnemyRegistry();
            const ulong bossKey = 0xB055DEADUL;
            const float x = 120f;
            const float y = -45f;

            // A boss dies before its scene is unloaded; one ordinary enemy dies too.
            registry.Register(bossKey, x, y, isBoss: true);
            registry.Register(42, 3f, 5f, isBoss: false);

            // Scene change: respawnable enemies are dropped, the pending-dead boss is kept.
            int removed = registry.DropRespawnable();

            Assert.Equal(1, removed);
            Assert.False(registry.Contains(42));
            Assert.True(registry.Contains(bossKey));
            Assert.Equal(1, registry.Count);

            // The surviving boss record becomes the catch-up snapshot entry a late joiner
            // needs: dead, zero HP, at the recorded position.
            var record = registry.Records[bossKey];
            var entry = new EnemySnapshotEntry
            {
                EnemyKey = bossKey,
                Hp = 0,
                IsDead = true,
                PositionX = record.X,
                PositionY = record.Y,
                StateHash = 0
            };

            var packet = new EnemySnapshotPacket
            {
                Header = new PacketHeader(PacketType.EnemySnapshot, 4, 9, 1234),
                Entries = new[] { entry },
                Count = 1
            };

            Assert.True(record.IsBoss);
            Assert.True(PacketValidator.ValidateEnemySnapshot(packet));

            // The entry survives a full serialize/deserialize round-trip intact.
            Span<byte> buffer = stackalloc byte[256];
            var writer = new PacketWriter(buffer);
            packet.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = EnemySnapshotPacket.Deserialize(ref reader);

            Assert.Equal(1, roundtrip.Count);
            Assert.Equal(bossKey, roundtrip.Entries[0].EnemyKey);
            Assert.Equal(0, roundtrip.Entries[0].Hp);
            Assert.True(roundtrip.Entries[0].IsDead);
            Assert.Equal(x, roundtrip.Entries[0].PositionX);
            Assert.Equal(y, roundtrip.Entries[0].PositionY);
            Assert.True(PacketValidator.ValidateEnemySnapshot(roundtrip));
        }

        [Fact]
        public void PendingDeadBossSnapshot_IsIrreversibleAcrossReplaysAndNewerAliveSnapshots()
        {
            var service = new EnemySyncService();
            const ulong bossKey = 0xB055DEADUL;

            // Boss death arrives as a snapshot while the object is not yet loaded.
            Assert.True(service.TryAcceptSnapshot(bossKey, 0, dead: true, timestamp: 100));

            // Replays of the same death are rejected: equal timestamp...
            Assert.False(service.TryAcceptSnapshot(bossKey, 0, dead: true, timestamp: 100));
            // ...and an older (delayed) timestamp.
            Assert.False(service.TryAcceptSnapshot(bossKey, 0, dead: true, timestamp: 99));

            // A strictly newer dead snapshot re-confirming the death is still applied, so a
            // slightly out-of-order retransmit never loses the dead state.
            Assert.True(service.TryAcceptSnapshot(bossKey, 0, dead: true, timestamp: 101));

            // The Unity death path is irreversible: a newer live snapshot must NOT resurrect
            // a pending-dead boss, so the boss stays dead for the catch-up.
            Assert.False(service.TryAcceptSnapshot(bossKey, 100, dead: false, timestamp: 102));

            // Neither a local state note nor an ordinary hit can revive it either.
            service.NoteLocalEnemyState(bossKey, 100, dead: false);
            Assert.False(service.TryAcceptHit(bossKey, 90, dead: false));
        }

        [Fact]
        public void DialogueUnlock_WithAppliedResult_CallsApplierExactlyOncePerTransaction()
        {
            var service = new InventorySyncService();
            var peer = new NetworkPeerId(5);
            var transaction = Guid.NewGuid();
            int applied = 0;
            service.RemoteItemResultApplier = (itemId, category) =>
            {
                applied++;
                return UnlockResult.Applied;
            };

            var packet = new ItemUnlockPacket
            {
                Header = new PacketHeader(PacketType.ItemUnlockSync, 3, 1, 100),
                ItemId = "metMapper",
                Category = ItemCategory.Dialogue,
                TransactionId = transaction,
                Timestamp = 100
            };

            Assert.True(service.TryHandleItemUnlockPacket(peer, packet));
            Assert.Equal(1, applied);
            Assert.True(service.IsItemUnlocked("metMapper"));
            Assert.True(service.IsTransactionProcessed(transaction));

            // Same packet (same TransactionId) replayed: deduped, the applier is not called
            // a second time and no duplicate commit happens.
            Assert.True(service.TryHandleItemUnlockPacket(peer, packet));
            Assert.Equal(1, applied);
            Assert.Equal(1, service.ProcessedTransactionsCount);
        }
    }
}