using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using SilksongCoop.Core.Networking;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests.Progression
{
    public class WorldUnlockSyncTests
    {
        [Theory]
        [InlineData("UnlockedFastTravel")]
        [InlineData("UnlockedFastTravelTeleport")]
        [InlineData("UnlockedDocksStation")]
        [InlineData("UnlockedBoneforestEastStation")]
        [InlineData("UnlockedGreymoorStation")]
        [InlineData("UnlockedBelltownStation")]
        [InlineData("UnlockedCoralTowerStation")]
        [InlineData("UnlockedCityStation")]
        [InlineData("UnlockedPeakStation")]
        [InlineData("UnlockedShellwoodStation")]
        [InlineData("UnlockedShadowStation")]
        [InlineData("UnlockedAqueductStation")]
        [InlineData("UnlockedSongTube")]
        [InlineData("UnlockedUnderTube")]
        [InlineData("UnlockedCityBellwayTube")]
        [InlineData("UnlockedHangTube")]
        [InlineData("UnlockedEnclaveTube")]
        [InlineData("UnlockedArboriumTube")]
        [InlineData("hasPinBench")]
        [InlineData("hasPinShop")]
        [InlineData("hasPinCocoon")]
        [InlineData("hasPinSpa")]
        [InlineData("hasPinStag")]
        [InlineData("hasPinTube")]
        [InlineData("hasPinFleaMarrowlands")]
        [InlineData("hasPinFleaMucklands")]
        [InlineData("hasMarker")]
        [InlineData("hasMarker_e")]
        [InlineData("SeenBoneBottomShopKeep")]
        [InlineData("SeenGrindleShop")]
        public void Policy_AllowsKnownWorldUnlockFlags(string name)
        {
            Assert.True(WorldUnlockPolicy.IsAllowed(name));
            Assert.True(WorldUnlockPolicy.IndexOf(name) >= 0);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData("hasPinBench ")]
        [InlineData("HASPINBENCH")]
        [InlineData("hasPinBench\0")]
        [InlineData("hasDash")]
        [InlineData("isInvincible")]
        [InlineData("scenesEncounteredBench")]
        [InlineData("discoveredLocations")]
        public void Policy_RejectsNonAllowListedNames(string? name)
        {
            Assert.False(WorldUnlockPolicy.IsAllowed(name));
            Assert.Equal(-1, WorldUnlockPolicy.IndexOf(name));
        }

        [Fact]
        public void Policy_ListIsUniqueAndFitsMask()
        {
            var names = WorldUnlockPolicy.BoolFlags;
            Assert.NotEmpty(names);
            Assert.True(names.Length <= WorldUnlockPolicy.MaxFlags);
            Assert.Equal(names.Length, names.Distinct(StringComparer.Ordinal).Count());

            ulong mask = WorldUnlockPolicy.AllBitsMask;
            for (int i = 0; i < names.Length; i++)
            {
                Assert.False(string.IsNullOrWhiteSpace(names[i]));
                Assert.True(WorldUnlockPolicy.IsAllowed(names[i]));
                Assert.Equal(i, WorldUnlockPolicy.IndexOf(names[i]));
                Assert.NotEqual(0UL, mask & (1UL << i));
            }
            if (names.Length < 64)
                Assert.Equal(0UL, mask & (1UL << names.Length));
        }

        [Fact]
        public void PacketType_IsAdditiveAndWhitelisted()
        {
            Assert.Equal(0x60, (byte)PacketType.WorldUnlockSync);
            Assert.True(new PacketHeader(PacketType.WorldUnlockSync, NetworkChannels.Currency, 0, 0).IsValidPacketType);
        }

        [Fact]
        public void FlagsPacket_Roundtrip_PreservesMaskAndHeader()
        {
            ulong mask = (1UL << 0) | (1UL << 5) | (1UL << 18) | (1UL << (WorldUnlockPolicy.BoolFlags.Length - 1));
            var original = new WorldUnlockPacket
            {
                Header = new PacketHeader(PacketType.WorldUnlockSync, NetworkChannels.Currency, 0, 4242),
                Kind = (byte)WorldUnlockKind.Flags,
                UnlockBits = mask,
                Count = 0,
                Scenes = Array.Empty<string>(),
                LocationFlags = Array.Empty<byte>()
            };

            Span<byte> buffer = stackalloc byte[128];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);
            Assert.Equal(WorldUnlockPacket.EncodedOverhead, writer.Position);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = WorldUnlockPacket.Deserialize(ref reader);
            Assert.Equal(0, reader.Remaining);
            Assert.Equal(PacketType.WorldUnlockSync, roundtrip.Header.PacketId);
            Assert.Equal(original.Kind, roundtrip.Kind);
            Assert.Equal(mask, roundtrip.UnlockBits);
            Assert.Equal(0, roundtrip.Count);
            Assert.True(PacketValidator.ValidateWorldUnlock(roundtrip));
        }

        [Fact]
        public void FlagsPacket_ZeroMaskIsValidNoOp()
        {
            var packet = new WorldUnlockPacket
            {
                Kind = (byte)WorldUnlockKind.Flags,
                UnlockBits = 0,
                Count = 0,
                Scenes = Array.Empty<string>(),
                LocationFlags = Array.Empty<byte>()
            };
            Assert.True(PacketValidator.ValidateWorldUnlock(packet));
        }

        [Fact]
        public void BenchScenesPacket_Roundtrip_PreservesScenes()
        {
            var original = new WorldUnlockPacket
            {
                Header = new PacketHeader(PacketType.WorldUnlockSync, NetworkChannels.Currency, 0, 99),
                Kind = (byte)WorldUnlockKind.BenchScenes,
                UnlockBits = 0,
                Count = 2,
                Scenes = new[] { "Bone_01", "Halfway_03" },
                LocationFlags = Array.Empty<byte>()
            };

            Span<byte> buffer = stackalloc byte[256];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = WorldUnlockPacket.Deserialize(ref reader);
            Assert.Equal(0, reader.Remaining);
            Assert.Equal((byte)WorldUnlockKind.BenchScenes, roundtrip.Kind);
            Assert.Equal(2, roundtrip.Count);
            Assert.Equal("Bone_01", roundtrip.Scenes[0]);
            Assert.Equal("Halfway_03", roundtrip.Scenes[1]);
            Assert.True(PacketValidator.ValidateWorldUnlock(roundtrip));
        }

        [Fact]
        public void DiscoveredLocationsPacket_Roundtrip_PreservesFlags()
        {
            var original = new WorldUnlockPacket
            {
                Header = new PacketHeader(PacketType.WorldUnlockSync, NetworkChannels.Currency, 0, 7),
                Kind = (byte)WorldUnlockKind.DiscoveredLocations,
                UnlockBits = 0,
                Count = 2,
                Scenes = new[] { "Bay_01", "Bay_Island" },
                LocationFlags = new byte[]
                {
                    (byte)(WorldUnlockPacket.LocationFlagHasAppeared | WorldUnlockPacket.LocationFlagIsSeen),
                    WorldUnlockPacket.LocationFlagHasAppeared
                }
            };

            Span<byte> buffer = stackalloc byte[256];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = WorldUnlockPacket.Deserialize(ref reader);
            Assert.Equal(0, reader.Remaining);
            Assert.Equal(2, roundtrip.Count);
            Assert.Equal(WorldUnlockPacket.LocationAllFlags, roundtrip.LocationFlags[0]);
            Assert.Equal(WorldUnlockPacket.LocationFlagHasAppeared, roundtrip.LocationFlags[1]);
            Assert.True(PacketValidator.ValidateWorldUnlock(roundtrip));
        }

        [Fact]
        public void Validator_RejectsMalformedWorldUnlockPackets()
        {
            var validFlags = new WorldUnlockPacket
            {
                Kind = (byte)WorldUnlockKind.Flags,
                UnlockBits = 1UL << 2,
                Count = 0,
                Scenes = Array.Empty<string>(),
                LocationFlags = Array.Empty<byte>()
            };
            Assert.True(PacketValidator.ValidateWorldUnlock(validFlags));

            var unknownKind = validFlags;
            unknownKind.Kind = 9;
            Assert.False(PacketValidator.ValidateWorldUnlock(unknownKind));

            var unknownBit = validFlags;
            unknownBit.UnlockBits = 1UL << WorldUnlockPolicy.BoolFlags.Length;
            Assert.False(PacketValidator.ValidateWorldUnlock(unknownBit));

            var flagsWithEntries = validFlags;
            flagsWithEntries.Count = 1;
            flagsWithEntries.Scenes = new[] { "Bone_01" };
            Assert.False(PacketValidator.ValidateWorldUnlock(flagsWithEntries));

            var scenesWithBits = new WorldUnlockPacket
            {
                Kind = (byte)WorldUnlockKind.CocoonScenes,
                UnlockBits = 1,
                Count = 1,
                Scenes = new[] { "Bone_01" },
                LocationFlags = Array.Empty<byte>()
            };
            Assert.False(PacketValidator.ValidateWorldUnlock(scenesWithBits));

            var duplicate = new WorldUnlockPacket
            {
                Kind = (byte)WorldUnlockKind.BenchScenes,
                Count = 2,
                Scenes = new[] { "Bone_01", "Bone_01" },
                LocationFlags = Array.Empty<byte>()
            };
            Assert.False(PacketValidator.ValidateWorldUnlock(duplicate));

            var emptyName = new WorldUnlockPacket
            {
                Kind = (byte)WorldUnlockKind.BenchScenes,
                Count = 1,
                Scenes = new[] { " " },
                LocationFlags = Array.Empty<byte>()
            };
            Assert.False(PacketValidator.ValidateWorldUnlock(emptyName));

            var controlName = new WorldUnlockPacket
            {
                Kind = (byte)WorldUnlockKind.BenchScenes,
                Count = 1,
                Scenes = new[] { "Bone\n01" },
                LocationFlags = Array.Empty<byte>()
            };
            Assert.False(PacketValidator.ValidateWorldUnlock(controlName));

            var longName = new WorldUnlockPacket
            {
                Kind = (byte)WorldUnlockKind.BenchScenes,
                Count = 1,
                Scenes = new[] { new string('a', WorldUnlockPacket.MaxSceneNameLength + 1) },
                LocationFlags = Array.Empty<byte>()
            };
            Assert.False(PacketValidator.ValidateWorldUnlock(longName));

            var nullScenes = new WorldUnlockPacket
            {
                Kind = (byte)WorldUnlockKind.BenchScenes,
                Count = 0,
                Scenes = null!,
                LocationFlags = Array.Empty<byte>()
            };
            Assert.False(PacketValidator.ValidateWorldUnlock(nullScenes));

            var tooMany = new WorldUnlockPacket
            {
                Kind = (byte)WorldUnlockKind.BenchScenes,
                Count = WorldUnlockPacket.MaxEntries + 1,
                Scenes = new string[WorldUnlockPacket.MaxEntries + 1],
                LocationFlags = Array.Empty<byte>()
            };
            Assert.False(PacketValidator.ValidateWorldUnlock(tooMany));

            var locationMissingFlags = new WorldUnlockPacket
            {
                Kind = (byte)WorldUnlockKind.DiscoveredLocations,
                Count = 1,
                Scenes = new[] { "Bay_01" },
                LocationFlags = Array.Empty<byte>()
            };
            Assert.False(PacketValidator.ValidateWorldUnlock(locationMissingFlags));

            var locationZeroFlags = new WorldUnlockPacket
            {
                Kind = (byte)WorldUnlockKind.DiscoveredLocations,
                Count = 1,
                Scenes = new[] { "Bay_01" },
                LocationFlags = new byte[] { 0 }
            };
            Assert.False(PacketValidator.ValidateWorldUnlock(locationZeroFlags));

            var locationUnknownFlags = new WorldUnlockPacket
            {
                Kind = (byte)WorldUnlockKind.DiscoveredLocations,
                Count = 1,
                Scenes = new[] { "Bay_01" },
                LocationFlags = new byte[] { 0x80 }
            };
            Assert.False(PacketValidator.ValidateWorldUnlock(locationUnknownFlags));
        }

        [Fact]
        public void Deserialize_RejectsWireCountAboveMaximum()
        {
            Span<byte> buffer = stackalloc byte[64];
            var writer = new PacketWriter(buffer);
            writer.WriteHeader(new PacketHeader(PacketType.WorldUnlockSync, NetworkChannels.Currency, 0, 0));
            writer.WriteByte((byte)WorldUnlockKind.BenchScenes);
            writer.WriteUInt64(0);
            writer.WriteByte((byte)(WorldUnlockPacket.MaxEntries + 1));

            var reader = new PacketReader(writer.WrittenSpan);
            bool threw = false;
            try
            {
                WorldUnlockPacket.Deserialize(ref reader);
            }
            catch (FormatException)
            {
                threw = true;
            }
            Assert.True(threw);
        }

        [Fact]
        public void SceneChunks_StayWithinDatagramBudget()
        {
            var names = new List<string>();
            for (int i = 0; i < 120; i++)
                names.Add("Scene_" + i.ToString("D3") + "_" + new string('x', 24));
            names.Sort(StringComparer.Ordinal);

            var scenes = new List<string>();
            var flags = new List<byte>();
            int chunks = 0;
            int size = WorldUnlockPacket.EncodedOverhead;
            for (int i = 0; i < names.Count; i++)
            {
                string name = names[i];
                int entrySize = WorldUnlockPacket.GetEntryEncodedSize((byte)WorldUnlockKind.DiscoveredLocations, name);
                Assert.Equal(2 + Encoding.UTF8.GetByteCount(name) + 1, entrySize);
                if (scenes.Count >= WorldUnlockPacket.MaxEntries ||
                    size + entrySize > WorldUnlockPacket.MaxEncodedBytes)
                {
                    var chunk = new WorldUnlockPacket
                    {
                        Kind = (byte)WorldUnlockKind.DiscoveredLocations,
                        Count = scenes.Count,
                        Scenes = scenes.ToArray(),
                        LocationFlags = flags.ToArray()
                    };
                    Assert.True(PacketValidator.ValidateWorldUnlock(chunk));
                    byte[] buf = new byte[WorldUnlockPacket.MaxEncodedBytes];
                    var writer = new PacketWriter(buf);
                    chunk.Serialize(ref writer);
                    Assert.True(writer.Position <= WorldUnlockPacket.MaxEncodedBytes);
                    chunks++;
                    scenes.Clear();
                    flags.Clear();
                    size = WorldUnlockPacket.EncodedOverhead;
                }
                scenes.Add(name);
                flags.Add(WorldUnlockPacket.LocationFlagHasAppeared);
                size += entrySize;
            }
            if (scenes.Count > 0) chunks++;

            Assert.True(chunks >= 2);
        }
    }
}
