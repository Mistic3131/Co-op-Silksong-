using System;
using System.IO;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Regression coverage for the cuttable vine/platform world event
    /// (<c>SuspendedPlatformCut.Cut</c> in Mosstown_02 and similar rooms).
    /// </summary>
    public class VinePlatformSyncTests
    {
        [Fact]
        public void WorldEventPacket_SuspendedPlatformCut_RoundtripsAndValidates()
        {
            var original = new WorldEventPacket
            {
                Header = new PacketHeader(PacketType.WorldEvent, 4, 11, 123),
                ObjectKey = 0x1122334455667788UL,
                OriginScene = "Mosstown_02",
                EventType = WorldEventType.SuspendedPlatformCut,
                PositionX = 12.5f,
                PositionY = -3.25f,
                StateRevision = 0,
                OriginPeerId = 76561198000000003UL
            };

            Span<byte> buffer = stackalloc byte[128];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = WorldEventPacket.Deserialize(ref reader);

            Assert.Equal(WorldEventType.SuspendedPlatformCut, roundtrip.EventType);
            Assert.Equal(11, (byte)WorldEventType.SuspendedPlatformCut);
            Assert.Equal(original.ObjectKey, roundtrip.ObjectKey);
            Assert.Equal(original.OriginScene, roundtrip.OriginScene);
            Assert.Equal(original.PositionX, roundtrip.PositionX);
            Assert.Equal(original.PositionY, roundtrip.PositionY);
            Assert.Equal(original.OriginPeerId, roundtrip.OriginPeerId);
            Assert.True(PacketValidator.ValidateWorldEvent(roundtrip));
            Assert.True(roundtrip.TargetsScene("Mosstown_02"));
        }

        [Fact]
        public void AllDefinedWorldEventTypes_AreAcceptedByValidator()
        {
            foreach (WorldEventType value in Enum.GetValues(typeof(WorldEventType)))
            {
                var packet = new WorldEventPacket
                {
                    ObjectKey = 1,
                    OriginScene = "Room",
                    EventType = value,
                    PositionX = 0f,
                    PositionY = 0f,
                    StateRevision = 0,
                    OriginPeerId = 1
                };

                Assert.True(PacketValidator.ValidateWorldEvent(packet), $"WorldEventType.{value} must be accepted by the validator.");
            }
        }

        [Fact]
        public void ModHooksAndContract_CoverSuspendedPlatformCutInBothDirections()
        {
            string hooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/WorldSyncHooks.cs");
            string contract = ReadRepoFile("src/SilksongCoop.Mod/Hooks/GameBindingContract.cs");
            string world = ReadRepoFile("src/SilksongCoop.Mod/State/EnemySyncController.World.cs");

            Assert.Contains("[HarmonyPatch(typeof(SuspendedPlatformCut), nameof(SuspendedPlatformCut.Cut))]", hooks);
            Assert.Contains("PostfixSuspendedPlatformCut(SuspendedPlatformCut __instance)", hooks);
            Assert.Contains("OnLocalCosmeticWorldEvent(WorldEventType.SuspendedPlatformCut", hooks);

            Assert.Contains("new(OptionalHooks, \"SuspendedPlatformCut\", \"Cut\", \"void()\", true,", contract);
            Assert.Contains("\"WorldSyncHooks.PostfixSuspendedPlatformCut\"", contract);

            Assert.Contains("eventType == WorldEventType.SuspendedPlatformCut", world);
            Assert.Contains("case WorldEventType.SuspendedPlatformCut:", world);
            Assert.Contains("ApplySuspendedPlatformCut(WorldEventPacket packet)", world);
            Assert.Contains("SuspendedPlatformCutMethod.Invoke(cut, null)", world);
            Assert.Contains("RelayGuestCosmeticWorldChangeOnHost(packet);", world);
            Assert.Contains("ApplySuspendedPlatformPersistentState(packet.ItemKey, value);", world);
        }

        private static string ReadRepoFile(string relativePath)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "SilksongCoop.sln")))
                {
                    string fullPath = Path.Combine(directory.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
                    Assert.True(File.Exists(fullPath), $"Expected file at {fullPath}");
                    return File.ReadAllText(fullPath);
                }
                directory = directory.Parent;
            }
            throw new InvalidOperationException("Could not find repository root.");
        }
    }
}
