using System;
using System.IO;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Tests for the additive WalletCocoonExtra packet (0x6A, scene size of a cocoon's room),
    /// the cocoon scene-size storage and the map marker / colour source guards (4.1.26).
    /// </summary>
    public class WalletCocoonExtraAndMapTests
    {
        private static WalletCocoonExtraPacket ExtraPacket(float width = 320f, float height = 180f)
        {
            return new WalletCocoonExtraPacket
            {
                Header = new PacketHeader(PacketType.WalletCocoonExtra, 5, 1, 1234),
                Owner = 7,
                CocoonId = Guid.NewGuid(),
                SceneWidth = width,
                SceneHeight = height
            };
        }

        [Fact]
        public void ExtraPacket_Roundtrip_PreservesFields()
        {
            var original = ExtraPacket();
            Span<byte> buffer = stackalloc byte[WalletCocoonExtraPacket.MaxWireSize];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);
            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = WalletCocoonExtraPacket.Deserialize(ref reader);

            Assert.Equal(0, reader.Remaining);
            Assert.Equal(original.Header, roundtrip.Header);
            Assert.Equal(original.Owner, roundtrip.Owner);
            Assert.Equal(original.CocoonId, roundtrip.CocoonId);
            Assert.Equal(original.SceneWidth, roundtrip.SceneWidth);
            Assert.Equal(original.SceneHeight, roundtrip.SceneHeight);
            Assert.True(WalletCocoonExtraPacket.Validate(roundtrip));
        }

        [Fact]
        public void ExtraPacket_Validate_RejectsInvalidFields()
        {
            Assert.False(WalletCocoonExtraPacket.Validate(ExtraPacket(0f, 100f)));
            Assert.False(WalletCocoonExtraPacket.Validate(ExtraPacket(100f, -5f)));
            Assert.False(WalletCocoonExtraPacket.Validate(ExtraPacket(float.NaN, 100f)));
            Assert.False(WalletCocoonExtraPacket.Validate(ExtraPacket(100f, float.PositiveInfinity)));
            Assert.False(WalletCocoonExtraPacket.Validate(ExtraPacket(WalletCocoonExtraPacket.MaxSceneSize + 1f, 100f)));

            var noOwner = ExtraPacket();
            noOwner.Owner = 0;
            Assert.False(WalletCocoonExtraPacket.Validate(noOwner));

            var noId = ExtraPacket();
            noId.CocoonId = Guid.Empty;
            Assert.False(WalletCocoonExtraPacket.Validate(noId));
        }

        [Fact]
        public void PacketType_WalletCocoonExtra_IsAdditiveAndMarkedExtended()
        {
            Assert.Equal((byte)0x6A, (byte)PacketType.WalletCocoonExtra);
            var extra = new PacketHeader(PacketType.WalletCocoonExtra, 5, 1, 0);
            Assert.True(extra.IsValidMagic);
            Assert.True(extra.IsValidPacketType);
            Assert.True(new PacketHeader(PacketType.WalletCocoon, 5, 1, 0).IsValidPacketType);
            Assert.True(new PacketHeader(PacketType.HostScene, 5, 1, 0).IsValidPacketType);
        }

        [Fact]
        public void CocoonState_StoresAndUpdatesSceneSize()
        {
            var state = new WalletCocoonState();
            var id = Guid.NewGuid();
            Assert.True(state.ApplySpawn(7, id, "Bone_04", "AAAA", 1f, 2f, 50, 0, out _, 320f, 180f));
            var entry = state.FindById(id);
            Assert.NotNull(entry);
            Assert.Equal(320f, entry!.SceneWidth);
            Assert.Equal(180f, entry.SceneHeight);

            Assert.True(state.ApplySceneSize(id, 640f, 360f));
            Assert.Equal(640f, state.FindById(id)!.SceneWidth);
            Assert.Equal(360f, state.FindById(id)!.SceneHeight);

            Assert.False(state.ApplySceneSize(id, 0f, 360f));
            Assert.False(state.ApplySceneSize(id, -1f, 360f));
            Assert.False(state.ApplySceneSize(id, float.NaN, 360f));
            Assert.False(state.ApplySceneSize(Guid.NewGuid(), 100f, 100f));
            Assert.False(state.ApplySceneSize(Guid.Empty, 100f, 100f));
            Assert.Equal(640f, state.FindById(id)!.SceneWidth);

            // Unknown/invalid size at spawn is stored as 0, not as garbage.
            var id2 = Guid.NewGuid();
            Assert.True(state.ApplySpawn(8, id2, "Bone_05", "BBBB", 1f, 2f, 50, 0, out _, -3f, 180f));
            Assert.Equal(0f, state.FindById(id2)!.SceneWidth);
            Assert.Equal(180f, state.FindById(id2)!.SceneHeight);
        }

        [Fact]
        public void MapCocoonMarker_IsWiredIntoControllerAndTintsOwnAndFriendColors()
        {
            string controller = ReadRepoFile("src/SilksongCoop.Mod/State/WalletCocoonController.cs");
            Assert.Contains("ExtendedPacketRouting.Register(PacketType.WalletCocoonExtra, HandleExtraPacket);", controller);
            Assert.Contains("ExtendedPacketRouting.Unregister(PacketType.WalletCocoonExtra);", controller);
            Assert.Contains("MapCocoonMarker.EnsureExists();", controller);
            Assert.Contains("MapCocoonMarker.DestroyExisting();", controller);
            Assert.Contains("OwnCocoonColor", controller);
            Assert.Contains("FriendCocoonColor", controller);
            Assert.Contains("SendExtraToAll(entry);", controller);

            string marker = ReadRepoFile("src/SilksongCoop.Mod/UI/MapCocoonMarker.cs");
            Assert.Contains("public sealed class MapCocoonMarker : MonoBehaviour", marker);
            Assert.Contains("public static void EnsureExists()", marker);
            Assert.Contains("public static void DestroyExisting()", marker);
            Assert.Contains("TintOwnVanillaMarkers(gameMap, wideMap, ownActive);", marker);
            Assert.Contains("WalletCocoonController.OwnCocoonColor", marker);
            Assert.Contains("WalletCocoonController.FriendCocoonColor", marker);
            Assert.Contains("if (entry.Owner == localOwner) continue;", marker);
        }

        [Fact]
        public void MapCocoonMarker_UsesVanillaMapApisForPosition()
        {
            string marker = ReadRepoFile("src/SilksongCoop.Mod/UI/MapCocoonMarker.cs");
            Assert.Contains("GetMapPosition", marker);
            Assert.Contains("GetMapZoneFromSceneName", marker);
            Assert.Contains("GetSceneInfo", marker);
            Assert.Contains("GetPositionLocalBounds", marker);
            Assert.Contains("shadeMarker", marker);
            Assert.Contains("compassIcon", marker);
            Assert.Contains("corpseIcon", marker);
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
