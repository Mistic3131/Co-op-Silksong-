using System;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests.Progression
{
    public class QuestProgressAndMapSyncTests
    {
        [Fact]
        public void ProgressMerge_IsMonotonicAndCompletionImpliesAcceptance()
        {
            var local = new QuestProgressValue { HasBeenSeen = true, IsAccepted = true, Count = 2 };
            var remote = new QuestProgressValue { IsAccepted = true, IsCompleted = true, Count = 1 };

            var merged = QuestProgressValue.Merge(local, remote);

            Assert.True(merged.HasBeenSeen);
            Assert.True(merged.IsAccepted);
            Assert.True(merged.IsCompleted);
            Assert.True(merged.WasEverCompleted);
            Assert.Equal(2, merged.Count);

            // A stale remote value never rolls the merged state back.
            var rolled = QuestProgressValue.Merge(merged, new QuestProgressValue { IsAccepted = true, Count = 0 });
            Assert.True(rolled.IsCompleted);
            Assert.Equal(2, rolled.Count);
        }

        [Fact]
        public void ProgressMerge_DefaultValueIsIdentity()
        {
            var value = new QuestProgressValue { HasBeenSeen = true, Count = 4 };
            Assert.True(default(QuestProgressValue).IsDefault);
            Assert.Equal(value, QuestProgressValue.Merge(default, value));
            Assert.Equal(value, QuestProgressValue.Merge(value, default));
        }

        [Fact]
        public void QuestProgressPacket_Roundtrip_PreservesEntries()
        {
            var original = new QuestProgressPacket
            {
                Header = new PacketHeader(PacketType.QuestProgress, 5, 3, 1234),
                Count = 2,
                Entries = new[]
                {
                    new QuestProgressEntry
                    {
                        Kind = QuestProgressKind.Completion,
                        Name = "Save Sherma",
                        Flags = QuestProgressPacket.FlagSeen | QuestProgressPacket.FlagAccepted | QuestProgressPacket.FlagCompleted,
                        Count = 6
                    },
                    new QuestProgressEntry
                    {
                        Kind = QuestProgressKind.Rumour,
                        Name = "Rumour about the Citadel",
                        Flags = QuestProgressPacket.FlagSeen,
                        Count = 0
                    }
                }
            };

            Span<byte> buffer = stackalloc byte[256];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = QuestProgressPacket.Deserialize(ref reader);

            Assert.Equal(2, roundtrip.Count);
            Assert.Equal(QuestProgressKind.Completion, roundtrip.Entries[0].Kind);
            Assert.Equal("Save Sherma", roundtrip.Entries[0].Name);
            Assert.Equal(original.Entries[0].Flags, roundtrip.Entries[0].Flags);
            Assert.Equal(6, roundtrip.Entries[0].Count);
            Assert.Equal(QuestProgressKind.Rumour, roundtrip.Entries[1].Kind);
            Assert.Equal(0, roundtrip.Entries[1].Count);
        }

        [Fact]
        public void QuestProgressPacket_Validator_AcceptsValidPacket()
        {
            var packet = new QuestProgressPacket
            {
                Count = 1,
                Entries = new[]
                {
                    new QuestProgressEntry
                    {
                        Kind = QuestProgressKind.Completion,
                        Name = "Great Gourmand",
                        Flags = QuestProgressPacket.FlagAccepted,
                        Count = 0
                    }
                }
            };
            Assert.True(PacketValidator.ValidateQuestProgress(packet));
        }

        [Fact]
        public void QuestProgressPacket_Validator_RejectsBadEntries()
        {
            var badKind = new QuestProgressPacket
            {
                Count = 1,
                Entries = new[] { new QuestProgressEntry { Kind = (QuestProgressKind)9, Name = "Quest", Flags = 0 } }
            };
            Assert.False(PacketValidator.ValidateQuestProgress(badKind));

            var badFlags = new QuestProgressPacket
            {
                Count = 1,
                Entries = new[] { new QuestProgressEntry { Kind = QuestProgressKind.Completion, Name = "Quest", Flags = 0x80 } }
            };
            Assert.False(PacketValidator.ValidateQuestProgress(badFlags));

            var negativeCount = new QuestProgressPacket
            {
                Count = 1,
                Entries = new[] { new QuestProgressEntry { Kind = QuestProgressKind.Completion, Name = "Quest", Count = -1 } }
            };
            Assert.False(PacketValidator.ValidateQuestProgress(negativeCount));

            var rumourCount = new QuestProgressPacket
            {
                Count = 1,
                Entries = new[] { new QuestProgressEntry { Kind = QuestProgressKind.Rumour, Name = "Rumour", Count = 1 } }
            };
            Assert.False(PacketValidator.ValidateQuestProgress(rumourCount));

            var duplicate = new QuestProgressPacket
            {
                Count = 2,
                Entries = new[]
                {
                    new QuestProgressEntry { Kind = QuestProgressKind.Completion, Name = "Quest" },
                    new QuestProgressEntry { Kind = QuestProgressKind.Completion, Name = "Quest" }
                }
            };
            Assert.False(PacketValidator.ValidateQuestProgress(duplicate));

            var emptyName = new QuestProgressPacket
            {
                Count = 1,
                Entries = new[] { new QuestProgressEntry { Kind = QuestProgressKind.Completion, Name = " " } }
            };
            Assert.False(PacketValidator.ValidateQuestProgress(emptyName));
        }

        [Fact]
        public void MapProgressPacket_Roundtrip_PreservesFlagAndScenes()
        {
            var original = new MapProgressPacket
            {
                Header = new PacketHeader(PacketType.MapProgress, 3, 1, 42),
                Flags = MapProgressPacket.FlagAllRooms,
                Count = 2,
                Scenes = new[] { "Bone_01", "Under_07b" }
            };

            Span<byte> buffer = stackalloc byte[256];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = MapProgressPacket.Deserialize(ref reader);

            Assert.Equal(MapProgressPacket.FlagAllRooms, roundtrip.Flags);
            Assert.Equal(2, roundtrip.Count);
            Assert.Equal("Bone_01", roundtrip.Scenes[0]);
            Assert.Equal("Under_07b", roundtrip.Scenes[1]);
        }

        [Fact]
        public void MapProgressPacket_Validator_RejectsBadScenes()
        {
            Assert.True(PacketValidator.ValidateMapProgress(new MapProgressPacket
            {
                Flags = MapProgressPacket.FlagAllRooms,
                Count = 1,
                Scenes = new[] { "Bone_01" }
            }));

            Assert.False(PacketValidator.ValidateMapProgress(new MapProgressPacket
            {
                Flags = 0x80,
                Count = 0,
                Scenes = Array.Empty<string>()
            }));

            Assert.False(PacketValidator.ValidateMapProgress(new MapProgressPacket
            {
                Count = 2,
                Scenes = new[] { "Bone_01", "Bone_01" }
            }));

            Assert.False(PacketValidator.ValidateMapProgress(new MapProgressPacket
            {
                Count = 1,
                Scenes = new[] { "Bad\nScene" }
            }));

            Assert.False(PacketValidator.ValidateMapProgress(new MapProgressPacket
            {
                Count = 1,
                Scenes = new[] { new string('a', MapProgressPacket.MaxSceneNameLength + 1) }
            }));
        }

        [Fact]
        public void QuestProgressPacket_Serialize_ClampsCountToTheEntryArray()
        {
            // Count larger than the array (or a null array) used to index past the array end
            // inside PacketSender; the clamp must make serialization safe instead.
            var packet = new QuestProgressPacket
            {
                Header = new PacketHeader(PacketType.QuestProgress, 5, 1, 0),
                Count = 5,
                Entries = new[]
                {
                    new QuestProgressEntry
                    {
                        Kind = QuestProgressKind.Completion,
                        Name = "Save Sherma",
                        Flags = QuestProgressPacket.FlagSeen,
                        Count = 1
                    }
                }
            };

            Span<byte> buffer = stackalloc byte[256];
            var writer = new PacketWriter(buffer);
            packet.Serialize(ref writer);
            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = QuestProgressPacket.Deserialize(ref reader);
            Assert.Equal(1, roundtrip.Count);
            Assert.Equal("Save Sherma", roundtrip.Entries[0].Name);

            var empty = new QuestProgressPacket
            {
                Header = new PacketHeader(PacketType.QuestProgress, 5, 2, 0),
                Count = 3,
                Entries = null!
            };
            writer = new PacketWriter(buffer);
            empty.Serialize(ref writer);
            var emptyReader = new PacketReader(writer.WrittenSpan);
            var emptyRoundtrip = QuestProgressPacket.Deserialize(ref emptyReader);
            Assert.Equal(0, emptyRoundtrip.Count);
        }

        [Fact]
        public void QuestProgressPacket_Validator_RejectsNameOverUtf8ByteBudget()
        {
            // 49 Cyrillic characters = 98 UTF-8 bytes: over the 96-byte budget even though
            // the character count (49) is far below it.
            string name = new string('я', 49);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(name) > QuestProgressPacket.MaxNameBytes);
            Assert.False(PacketValidator.ValidateQuestProgress(new QuestProgressPacket
            {
                Count = 1,
                Entries = new[] { new QuestProgressEntry { Kind = QuestProgressKind.Completion, Name = name, Flags = 0 } }
            }));
        }

        [Fact]
        public void MapProgressPacket_Validator_RejectsSceneNameOverUtf8ByteBudget()
        {
            // 33 Cyrillic characters = 66 UTF-8 bytes: within the 64-character limit but over
            // the 64-byte budget.
            string scene = new string('я', 33);
            Assert.True(scene.Length <= MapProgressPacket.MaxSceneNameLength);
            Assert.True(System.Text.Encoding.UTF8.GetByteCount(scene) > MapProgressPacket.MaxSceneNameBytes);
            Assert.False(PacketValidator.ValidateMapProgress(new MapProgressPacket
            {
                Count = 1,
                Scenes = new[] { scene }
            }));
        }

        [Theory]
        [InlineData(PacketType.QuestProgress)]
        [InlineData(PacketType.MapProgress)]
        public void NewPacketTypes_AreValidHeaders(PacketType type)
        {
            var header = new PacketHeader(type, 5, 1, 0);
            Assert.True(header.IsValidPacketType);
        }
    }
}
