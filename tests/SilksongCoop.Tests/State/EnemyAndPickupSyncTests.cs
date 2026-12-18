using System;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Tests for enemy/boss HP replication, world events and physical-pickup deduplication.
    /// </summary>
    public class EnemyAndPickupSyncTests
    {
        [Fact]
        public void EnemySyncPacket_Roundtrip_PreservesAllFields()
        {
            var original = new EnemySyncPacket
            {
                Header = new PacketHeader(PacketType.EnemySync, 4, 7, 1234),
                EnemyKey = 0xDEADBEEFCAFEBABEUL,
                Hp = 1234,
                Damage = 12,
                PositionX = 1.5f,
                PositionY = -2.25f,
                EventType = EnemySyncEventType.Death,
                AttackType = 3
            };

            Span<byte> buffer = stackalloc byte[64];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = EnemySyncPacket.Deserialize(ref reader);

            Assert.Equal(original.EnemyKey, roundtrip.EnemyKey);
            Assert.Equal(original.Hp, roundtrip.Hp);
            Assert.Equal(original.Damage, roundtrip.Damage);
            Assert.Equal(original.PositionX, roundtrip.PositionX);
            Assert.Equal(original.PositionY, roundtrip.PositionY);
            Assert.Equal(original.EventType, roundtrip.EventType);
            Assert.Equal(original.AttackType, roundtrip.AttackType);
        }

        [Fact]
        public void EnemySnapshotPacket_Roundtrip_PreservesEntries()
        {
            var original = new EnemySnapshotPacket
            {
                Header = new PacketHeader(PacketType.EnemySnapshot, 4, 8, 5678),
                Entries = new[]
                {
                    new EnemySnapshotEntry
                    {
                        EnemyKey = 11,
                        Hp = 90,
                        Flags = 0,
                        PositionX = 3f,
                        PositionY = 4f,
                        StateHash = 0x1234ABCD
                    },
                    new EnemySnapshotEntry
                    {
                        EnemyKey = 22,
                        Hp = 0,
                        Flags = EnemySnapshotEntry.FlagDead,
                        PositionX = -3f,
                        PositionY = -4f
                    }
                },
                Count = 2
            };

            Span<byte> buffer = stackalloc byte[128];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = EnemySnapshotPacket.Deserialize(ref reader);

            Assert.Equal(2, roundtrip.Count);
            Assert.Equal(11UL, roundtrip.Entries[0].EnemyKey);
            Assert.Equal(90, roundtrip.Entries[0].Hp);
            Assert.False(roundtrip.Entries[0].IsDead);
            Assert.Equal(0x1234ABCDu, roundtrip.Entries[0].StateHash);
            Assert.Equal(22UL, roundtrip.Entries[1].EnemyKey);
            Assert.True(roundtrip.Entries[1].IsDead);
            Assert.Equal(0u, roundtrip.Entries[1].StateHash);
        }

        [Fact]
        public void WorldEventPacket_Roundtrip_PreservesFields()
        {
            var original = new WorldEventPacket
            {
                Header = new PacketHeader(PacketType.WorldEvent, 4, 9, 42),
                ObjectKey = 987654321,
                OriginScene = "Room_From",
                EventType = WorldEventType.GateOpened,
                PositionX = 10f,
                PositionY = 20f,
                StateRevision = 12345,
                OriginPeerId = 76561198000000001UL
            };

            Span<byte> buffer = stackalloc byte[64];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = WorldEventPacket.Deserialize(ref reader);

            Assert.Equal(original.ObjectKey, roundtrip.ObjectKey);
            Assert.Equal(original.OriginScene, roundtrip.OriginScene);
            Assert.True(PacketValidator.ValidateWorldEvent(roundtrip));
            Assert.False(roundtrip.TargetsScene("Room_With_Another_Gate_At_10_20"));
            Assert.True(roundtrip.TargetsScene(original.OriginScene));
            roundtrip.OriginScene = string.Empty;
            Assert.False(PacketValidator.ValidateWorldEvent(roundtrip));
            Assert.Equal(original.EventType, roundtrip.EventType);
            Assert.Equal(original.PositionX, roundtrip.PositionX);
            Assert.Equal(original.PositionY, roundtrip.PositionY);
            Assert.Equal(original.StateRevision, roundtrip.StateRevision);
            Assert.Equal(original.OriginPeerId, roundtrip.OriginPeerId);
        }

        [Fact]
        public void EnemySyncValidator_RejectsMalformedPackets()
        {
            Assert.False(PacketValidator.ValidateEnemySync(new EnemySyncPacket
            {
                EnemyKey = 0,
                Hp = 10,
                EventType = EnemySyncEventType.Hit,
                PositionX = 0,
                PositionY = 0
            }));

            Assert.False(PacketValidator.ValidateEnemySync(new EnemySyncPacket
            {
                EnemyKey = 1,
                Hp = 5,
                EventType = EnemySyncEventType.Death,
                PositionX = 0,
                PositionY = 0
            }));

            Assert.False(PacketValidator.ValidateEnemySync(new EnemySyncPacket
            {
                EnemyKey = 1,
                Hp = -1,
                EventType = EnemySyncEventType.Hit,
                PositionX = 0,
                PositionY = 0
            }));

            Assert.False(PacketValidator.ValidateEnemySync(new EnemySyncPacket
            {
                EnemyKey = 1,
                Hp = 5,
                EventType = EnemySyncEventType.Hit,
                PositionX = float.NaN,
                PositionY = 0
            }));

            Assert.True(PacketValidator.ValidateEnemySync(new EnemySyncPacket
            {
                EnemyKey = 1,
                Hp = 5,
                EventType = EnemySyncEventType.Hit,
                PositionX = 0,
                PositionY = 0
            }));
        }

        [Fact]
        public void EnemySnapshotValidator_RejectsMalformedEntries()
        {
            Assert.False(PacketValidator.ValidateEnemySnapshot(new EnemySnapshotPacket
            {
                Entries = new[]
                {
                    new EnemySnapshotEntry { EnemyKey = 1, Hp = 5, Flags = 2 }
                },
                Count = 1
            }));

            Assert.False(PacketValidator.ValidateEnemySnapshot(new EnemySnapshotPacket
            {
                Entries = new[]
                {
                    new EnemySnapshotEntry { EnemyKey = 1, Hp = PacketValidator.MaxEnemyHp + 1 }
                },
                Count = 1
            }));

            Assert.True(PacketValidator.ValidateEnemySnapshot(new EnemySnapshotPacket
            {
                Entries = new[]
                {
                    new EnemySnapshotEntry { EnemyKey = 1, Hp = 5, Flags = EnemySnapshotEntry.FlagDead }
                },
                Count = 1
            }));
        }

        [Fact]
        public void EnemySyncService_AppliesOnlyMonotonicDamage()
        {
            var service = new EnemySyncService();

            Assert.True(service.TryAcceptHit(1, 90, dead: false));
            Assert.False(service.TryAcceptHit(1, 90, dead: false)); // duplicate
            Assert.True(service.TryAcceptHit(1, 80, dead: false));
            Assert.False(service.TryAcceptHit(1, 85, dead: false)); // must not heal
            Assert.True(service.TryAcceptHit(1, 0, dead: true));
            Assert.False(service.TryAcceptHit(1, 0, dead: true)); // death only once
        }

        [Fact]
        public void EnemySyncService_RejectsStaleSnapshotsAndResurrection()
        {
            var service = new EnemySyncService();

            Assert.True(service.TryAcceptSnapshot(1, 90, dead: false, timestamp: 100));
            Assert.False(service.TryAcceptSnapshot(1, 89, dead: false, timestamp: 100));
            Assert.True(service.TryAcceptSnapshot(1, 80, dead: false, timestamp: 101));
            Assert.True(service.TryAcceptSnapshot(1, 0, dead: true, timestamp: 102));
            Assert.False(service.TryAcceptSnapshot(1, 80, dead: false, timestamp: 103));
        }

        [Fact]
        public void PersistentStatePacket_Roundtrip_PreservesFields()
        {
            var original = new PersistentStatePacket
            {
                Header = new PacketHeader(PacketType.PersistentState, 4, 11, 999),
                ItemKey = 0xABCDEF,
                ValueType = PersistentValueType.Int,
                Value = 7,
                StateRevision = 4096,
                OriginPeerId = 76561198000000002UL
            };

            Span<byte> buffer = stackalloc byte[64];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = PersistentStatePacket.Deserialize(ref reader);

            Assert.Equal(original.ItemKey, roundtrip.ItemKey);
            Assert.Equal(original.ValueType, roundtrip.ValueType);
            Assert.Equal(original.Value, roundtrip.Value);
            Assert.Equal(original.StateRevision, roundtrip.StateRevision);
            Assert.Equal(original.OriginPeerId, roundtrip.OriginPeerId);
        }

        [Fact]
        public void PersistentStateValidator_RejectsMalformedPackets()
        {
            Assert.False(PacketValidator.ValidatePersistentState(new PersistentStatePacket
            {
                ItemKey = 0,
                ValueType = PersistentValueType.Bool,
                Value = 1,
                OriginPeerId = 12345UL
            }));

            Assert.False(PacketValidator.ValidatePersistentState(new PersistentStatePacket
            {
                ItemKey = 1,
                ValueType = PersistentValueType.Bool,
                Value = 2,
                OriginPeerId = 12345UL
            }));

            Assert.True(PacketValidator.ValidatePersistentState(new PersistentStatePacket
            {
                ItemKey = 1,
                ValueType = PersistentValueType.Int,
                Value = -5,
                OriginPeerId = 12345UL
            }));

            Assert.True(PacketValidator.ValidatePersistentState(new PersistentStatePacket
            {
                ItemKey = 1,
                ValueType = PersistentValueType.Int,
                Value = PacketValidator.MaxPersistentIntValue,
                OriginPeerId = 12345UL
            }));

            Assert.False(PacketValidator.ValidatePersistentState(new PersistentStatePacket
            {
                ItemKey = 1,
                ValueType = PersistentValueType.Int,
                Value = PacketValidator.MaxPersistentIntValue + 1,
                OriginPeerId = 12345UL
            }));

            Assert.False(PacketValidator.ValidatePersistentState(new PersistentStatePacket
            {
                ItemKey = 1,
                ValueType = PersistentValueType.Int,
                Value = -PacketValidator.MaxPersistentIntValue - 1,
                OriginPeerId = 12345UL
            }));
        }

        [Fact]
        public void Currency_QueuedGameChange_DerivesTotalFromDelta()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 5, 9, 1, 0, initialRosaries: 100, initialShards: 0);

            // CurrencyManager.ChangeCurrency queues the amount; the hook passes 0 as the
            // total because PlayerData.geo has not been updated yet.
            service.OnLocalCurrencyChanged(CurrencyType.Rosaries, 10, 0, Guid.NewGuid());

            Assert.Equal(110, service.SharedRosaries);
        }

        [Fact]
        public void Currency_ClaimedPickupsReplayAsDeltaZero()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 5, 9, 1, 0, initialRosaries: 100, initialShards: 0);

            service.OnLocalCurrencyChanged(
                CurrencyType.Rosaries, 10, 0, Guid.NewGuid(), pickupKey: 77, pickupX: 5f, pickupY: 5f);
            Assert.Equal(110, service.SharedRosaries);

            CurrencySyncPacket? replay = null;
            service.OnOutgoingCurrencyBroadcast += p =>
            {
                if (p.DeltaAmount == 0 && p.PickupKey == 77)
                    replay = p;
            };

            service.BroadcastClaimedPickups();

            Assert.NotNull(replay);
            Assert.Equal(77UL, replay!.Value.PickupKey);
            Assert.Equal(0, replay.Value.DeltaAmount);
            Assert.Equal(110, replay.Value.TotalWalletAmount);

            var receiver = new VitalsSyncService();
            receiver.InitializeState(5, 5, 9, 1, 0, initialRosaries: 110, initialShards: 0);
            CurrencyType claimedCurrency = CurrencyType.ShellShards;
            ulong claimedKey = 0;
            receiver.OnRemotePickupClaimed += (currency, key, _, _) =>
            {
                claimedCurrency = currency;
                claimedKey = key;
            };

            receiver.HandleCurrencyPacket(new NetworkPeerId(1), replay.Value);

            Assert.Equal(110, receiver.SharedRosaries);
            Assert.Equal(CurrencyType.Rosaries, claimedCurrency);
            Assert.Equal(77UL, claimedKey);
        }

        [Fact]
        public void Currency_AllClaimedPickupsAreBroadcastOnReconnect()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 5, 9, 1, 0, initialRosaries: 100, initialShards: 0);
            for (int i = 0; i < 100; i++)
                service.OnLocalCurrencyChanged(CurrencyType.Rosaries, 1, 0, Guid.NewGuid(), pickupKey: (ulong)(i + 1), pickupX: i, pickupY: i);

            int broadcast = 0;
            service.OnOutgoingCurrencyBroadcast += p => { if (p.DeltaAmount == 0 && p.PickupKey != 0) broadcast++; };
            service.BroadcastClaimedPickups();
            Assert.Equal(100, broadcast);
        }

        [Fact]
        public void Currency_PickupKeyIsBroadcast()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 5, 9, 1, 0, initialRosaries: 100, initialShards: 0);

            CurrencySyncPacket? sent = null;
            service.OnOutgoingCurrencyBroadcast += p => sent = p;

            service.OnLocalCurrencyChanged(
                CurrencyType.Rosaries, 10, 110, Guid.NewGuid(), pickupKey: 42, pickupX: 1f, pickupY: 2f);

            Assert.NotNull(sent);
            Assert.Equal(42UL, sent!.Value.PickupKey);
            Assert.Equal(1f, sent.Value.PickupX);
            Assert.Equal(2f, sent.Value.PickupY);
            Assert.Equal(110, service.SharedRosaries);
        }

        [Fact]
        public void Currency_SamePickupKey_IsCreditedOnce()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 5, 9, 1, 0, initialRosaries: 100, initialShards: 0);

            service.OnLocalCurrencyChanged(
                CurrencyType.Rosaries, 10, 110, Guid.NewGuid(), pickupKey: 42, pickupX: 3f, pickupY: 4f);

            Assert.Equal(110, service.SharedRosaries);

            // The peer picked up its own copy of the same drop.
            service.HandleCurrencyPacket(new NetworkPeerId(1), new CurrencySyncPacket
            {
                Header = new PacketHeader(PacketType.CurrencySync, 3, 1, 1),
                Currency = CurrencyType.Rosaries,
                DeltaAmount = 10,
                TotalWalletAmount = 120,
                PickupUniqueId = 1,
                PickupKey = 42,
                PickupX = 3f,
                PickupY = 4f,
                TransactionId = Guid.NewGuid()
            });

            Assert.Equal(110, service.SharedRosaries);
        }

        [Fact]
        public void Currency_SimultaneousEnemyDropPickups_WithSameStableKey_AreCreditedOnce()
        {
            // Enemy-drop replicas on both peers carry one deterministic key (bit 62 set),
            // even though the two local physics copies sit at different coordinates.
            const ulong stableDropKey = (1UL << 62) | 0x12345UL;
            var host = new VitalsSyncService();
            host.InitializeState(5, 5, 9, 1, 0, initialRosaries: 100, initialShards: 0);
            var guest = new VitalsSyncService();
            guest.InitializeState(5, 5, 9, 1, 0, initialRosaries: 100, initialShards: 0);

            CurrencySyncPacket? hostPacket = null;
            CurrencySyncPacket? guestPacket = null;
            host.OnOutgoingCurrencyBroadcast += p => hostPacket = p;
            guest.OnOutgoingCurrencyBroadcast += p => guestPacket = p;

            host.OnLocalCurrencyChanged(
                CurrencyType.Rosaries, 7, 0, Guid.NewGuid(), stableDropKey, 1.0f, 2.0f);
            guest.OnLocalCurrencyChanged(
                CurrencyType.Rosaries, 7, 0, Guid.NewGuid(), stableDropKey, 1.4f, 2.1f);

            Assert.Equal(107, host.SharedRosaries);
            Assert.Equal(107, guest.SharedRosaries);
            Assert.NotNull(hostPacket);
            Assert.NotNull(guestPacket);

            host.HandleCurrencyPacket(new NetworkPeerId(2), guestPacket!.Value);
            guest.HandleCurrencyPacket(new NetworkPeerId(1), hostPacket!.Value);

            Assert.Equal(107, host.SharedRosaries);
            Assert.Equal(107, guest.SharedRosaries);
        }

        [Fact]
        public void Currency_LocalPickupAfterRemoteClaim_IsReverted()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 5, 9, 1, 0, initialRosaries: 100, initialShards: 0);

            service.HandleCurrencyPacket(new NetworkPeerId(1), new CurrencySyncPacket
            {
                Header = new PacketHeader(PacketType.CurrencySync, 3, 1, 1),
                Currency = CurrencyType.Rosaries,
                DeltaAmount = 10,
                TotalWalletAmount = 110,
                PickupUniqueId = 1,
                PickupKey = 7,
                PickupX = 5f,
                PickupY = 5f,
                TransactionId = Guid.NewGuid()
            });
            Assert.Equal(110, service.SharedRosaries);

            int revertedTotal = -1;
            service.OnSharedCurrencyChanged += (_, _, total) => revertedTotal = total;

            bool broadcast = false;
            service.OnOutgoingCurrencyBroadcast += _ => broadcast = true;

            // The local game already added the same drop before the remote packet was handled.
            service.OnLocalCurrencyChanged(
                CurrencyType.Rosaries, 10, 120, Guid.NewGuid(), pickupKey: 7, pickupX: 5f, pickupY: 5f);

            Assert.Equal(110, service.SharedRosaries);
            Assert.Equal(110, revertedTotal);
            Assert.False(broadcast);
        }

        [Fact]
        public void Currency_DifferentPickupKeys_AreBothCredited()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 5, 9, 1, 0, initialRosaries: 100, initialShards: 0);

            service.OnLocalCurrencyChanged(
                CurrencyType.Rosaries, 10, 110, Guid.NewGuid(), pickupKey: 1, pickupX: 0f, pickupY: 0f);
            service.OnLocalCurrencyChanged(
                CurrencyType.Rosaries, 15, 125, Guid.NewGuid(), pickupKey: 2, pickupX: 10f, pickupY: 10f);

            Assert.Equal(125, service.SharedRosaries);
        }

        [Fact]
        public void Currency_NearbyPickupsWithDifferentKeys_AreBothCredited()
        {
            var service = new VitalsSyncService();
            service.InitializeState(5, 5, 9, 1, 0, initialRosaries: 100, initialShards: 0);

            service.HandleCurrencyPacket(new NetworkPeerId(1), new CurrencySyncPacket
            {
                Header = new PacketHeader(PacketType.CurrencySync, 3, 1, 1),
                Currency = CurrencyType.Rosaries,
                DeltaAmount = 10,
                TotalWalletAmount = 110,
                PickupUniqueId = 1,
                PickupKey = 7,
                PickupX = 5f,
                PickupY = 5f,
                TransactionId = Guid.NewGuid()
            });

            // Proximity alone cannot establish that both claims refer to the same drop.
            service.OnLocalCurrencyChanged(
                CurrencyType.Rosaries, 10, 120, Guid.NewGuid(), pickupKey: 8, pickupX: 5.4f, pickupY: 5.2f);

            Assert.Equal(120, service.SharedRosaries);
        }

        [Fact]
        public void EnemySyncService_RegistryOverflow_EvictsOldestInsteadOfClearingAll()
        {
            var service = new EnemySyncService();

            // MaxTrackedEnemies is 1024; register more so the oldest entries must go.
            for (ulong key = 1; key <= 1100; key++)
            {
                Assert.True(service.TryAcceptHit(key, 100, false));
            }

            Assert.Equal(1024, service.TrackedCount);

            // A recent enemy is still tracked and its monotonic HP guard still applies.
            Assert.False(service.TryAcceptHit(1100, 100, false));

            // The oldest entry was evicted, so it can be learned again as a new enemy.
            Assert.True(service.TryAcceptHit(1, 50, false));
            Assert.Equal(1024, service.TrackedCount);
        }
    [Fact]
        public void EnemyDropSyncPacket_Roundtrip_PreservesAllFields()
        {
            var original = new EnemyDropSyncPacket
            {
                Header = new PacketHeader(PacketType.EnemyDropSync, 4, 12, 555),
                EnemyKey = 0x0BADFACE5EEDUL,
                SceneName = "Room_Town",
                Drops = new[]
                {
                    new EnemyDropEntry { Kind = EnemyDropKind.SmallGeo, PositionX = 1f, PositionY = 2f, VelocityX = 3f, VelocityY = 4f, ItemName = string.Empty },
                    new EnemyDropEntry { Kind = EnemyDropKind.LargeSmoothGeo, PositionX = -5f, PositionY = -6f, VelocityX = 0f, VelocityY = 1f, ItemName = string.Empty },
                    new EnemyDropEntry { Kind = EnemyDropKind.ShellShard, PositionX = 10f, PositionY = 11f, VelocityX = -1f, VelocityY = -2f, ItemName = string.Empty },
                    new EnemyDropEntry { Kind = EnemyDropKind.ItemInstant, PositionX = 20f, PositionY = 21f, VelocityX = 0.5f, VelocityY = -0.5f, ItemName = "Charm_1" },
                    new EnemyDropEntry { Kind = EnemyDropKind.ItemMeat, PositionX = 30f, PositionY = 31f, VelocityX = 2f, VelocityY = 3f, ItemName = "Meat" }
                },
                Count = 5
            };

            Span<byte> buffer = stackalloc byte[256];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = EnemyDropSyncPacket.Deserialize(ref reader);

            Assert.Equal(original.EnemyKey, roundtrip.EnemyKey);
            Assert.Equal(original.SceneName, roundtrip.SceneName);
            Assert.Equal(5, roundtrip.Count);
            Assert.Equal(EnemyDropKind.SmallGeo, roundtrip.Drops[0].Kind);
            Assert.Equal(1f, roundtrip.Drops[0].PositionX);
            Assert.Equal(2f, roundtrip.Drops[0].PositionY);
            Assert.Equal(3f, roundtrip.Drops[0].VelocityX);
            Assert.Equal(4f, roundtrip.Drops[0].VelocityY);
            Assert.Equal(EnemyDropKind.LargeSmoothGeo, roundtrip.Drops[1].Kind);
            Assert.Equal(EnemyDropKind.ShellShard, roundtrip.Drops[2].Kind);
            Assert.Equal(EnemyDropKind.ItemInstant, roundtrip.Drops[3].Kind);
            Assert.Equal("Charm_1", roundtrip.Drops[3].ItemName);
            Assert.Equal(EnemyDropKind.ItemMeat, roundtrip.Drops[4].Kind);
            Assert.Equal("Meat", roundtrip.Drops[4].ItemName);
        }

        [Fact]
        public void EnemyDropSync_Header_IsValidPacketType()
        {
            var header = new PacketHeader(PacketType.EnemyDropSync, 4, 12, 555);
            Assert.True(header.IsValidPacketType);
        }

        [Fact]
        public void EnemyDropSyncValidator_AcceptsValidPacket()
        {
            var packet = new EnemyDropSyncPacket
            {
                Header = new PacketHeader(PacketType.EnemyDropSync, 4, 12, 555),
                EnemyKey = 0x0BADFACE5EEDUL,
                SceneName = "Room_Town",
                Drops = new[]
                {
                    new EnemyDropEntry { Kind = EnemyDropKind.SmallGeo, PositionX = 1f, PositionY = 2f, VelocityX = 3f, VelocityY = 4f, ItemName = string.Empty },
                    new EnemyDropEntry { Kind = EnemyDropKind.ItemInstant, PositionX = 20f, PositionY = 21f, VelocityX = 0f, VelocityY = 0f, ItemName = "Charm_1" }
                },
                Count = 2
            };

            Assert.True(PacketValidator.ValidateEnemyDropSync(packet));
        }

        [Fact]
        public void EnemyDropSyncValidator_RejectsMalformedPackets()
        {
            var valid = new EnemyDropSyncPacket
            {
                EnemyKey = 1UL,
                SceneName = "Room_Town",
                Drops = new[] { new EnemyDropEntry { Kind = EnemyDropKind.SmallGeo, ItemName = string.Empty } },
                Count = 1
            };

            // EnemyKey == 0
            var badKey = valid;
            badKey.EnemyKey = 0;
            Assert.False(PacketValidator.ValidateEnemyDropSync(badKey));

            // invalid Kind
            var badKind = valid;
            badKind.Drops[0].Kind = (EnemyDropKind)99;
            Assert.False(PacketValidator.ValidateEnemyDropSync(badKind));

            // NaN PositionX
            var nanPos = valid;
            nanPos.Drops[0].PositionX = float.NaN;
            Assert.False(PacketValidator.ValidateEnemyDropSync(nanPos));

            // item with empty ItemName
            var emptyItem = valid;
            emptyItem.Drops[0].Kind = EnemyDropKind.ItemInstant;
            emptyItem.Drops[0].ItemName = "  ";
            Assert.False(PacketValidator.ValidateEnemyDropSync(emptyItem));

            // currency kind with non-empty ItemName
            var currencyWithItem = valid;
            currencyWithItem.Drops[0].ItemName = "Invasive";
            Assert.False(PacketValidator.ValidateEnemyDropSync(currencyWithItem));

            // Count > MaxEntries
            var tooMany = valid;
            tooMany.Drops = new[] { new EnemyDropEntry { Kind = EnemyDropKind.SmallGeo, ItemName = string.Empty } };
            tooMany.Count = EnemyDropSyncPacket.MaxEntries + 1;
            Assert.False(PacketValidator.ValidateEnemyDropSync(tooMany));

            // SceneName too long
            var longScene = valid;
            longScene.SceneName = new string('a', PacketValidator.MaxEnemyDropSceneNameLength + 1);
            Assert.False(PacketValidator.ValidateEnemyDropSync(longScene));
        }

        [Fact]
        public void EnemyDropSync_Deserialize_RejectsWireCountAboveMax()
        {
            Span<byte> buffer = stackalloc byte[64];
            var writer = new PacketWriter(buffer);
            writer.WriteHeader(new PacketHeader(PacketType.EnemyDropSync, 4, 12, 555));
            writer.WriteUInt64(1UL);
            writer.WriteString("Room_Town");
            writer.WriteByte((byte)(EnemyDropSyncPacket.MaxEntries + 1));

            var reader = new PacketReader(writer.WrittenSpan);
            var threw = false;
            try
            {
                EnemyDropSyncPacket.Deserialize(ref reader);
            }
            catch (FormatException)
            {
                threw = true;
            }
            Assert.True(threw);
        }
    }
}
