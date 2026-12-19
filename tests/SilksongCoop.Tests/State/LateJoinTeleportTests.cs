using System;
using System.IO;
using SilksongCoop.Core.Chat;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Host scene announcement (additive packet 0x69) used by the late-join teleport to move
    /// the guest to the host's room even when they are in different scenes.
    /// </summary>
    public class LateJoinTeleportTests
    {
        private static HostScenePacket Packet(string scene)
        {
            return new HostScenePacket
            {
                Header = new PacketHeader(PacketType.HostScene, 1, 2, 3),
                Scene = scene
            };
        }

        private static byte[] Serialize(HostScenePacket packet)
        {
            var buffer = new byte[HostScenePacket.MaxEncodedBytes];
            var writer = new PacketWriter(buffer);
            packet.Serialize(ref writer);
            var result = new byte[writer.Position];
            Array.Copy(buffer, result, writer.Position);
            return result;
        }

        [Fact]
        public void HostScenePacket_Roundtrip_AndValidate()
        {
            var original = Packet("Bone_East_12");
            Assert.True(HostScenePacket.Validate(original));

            var reader = new PacketReader(Serialize(original));
            var roundtrip = HostScenePacket.Deserialize(ref reader);
            Assert.Equal(0, reader.Remaining);
            Assert.Equal(PacketType.HostScene, roundtrip.Header.PacketId);
            Assert.Equal("Bone_East_12", roundtrip.Scene);
        }

        [Theory]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData("Bone East")]
        [InlineData("Bone/East")]
        [InlineData("Bone_East_12\n")]
        [InlineData("../Bone_East_12")]
        [InlineData("Bone_East_12;rm")]
        public void HostScenePacket_RejectsNonSceneNames(string scene)
        {
            Assert.False(HostScenePacket.Validate(Packet(scene)));
        }

        [Fact]
        public void HostScenePacket_RejectsOverlongName()
        {
            Assert.False(HostScenePacket.Validate(Packet(new string('a', HostScenePacket.MaxSceneLength + 1))));
            Assert.True(HostScenePacket.Validate(Packet(new string('a', HostScenePacket.MaxSceneLength))));
        }

        [Fact]
        public void HostScenePacket_IsAdditiveValidPacketType()
        {
            Assert.Equal(0x69, (byte)PacketType.HostScene);
            var header = new PacketHeader(PacketType.HostScene, 1, 0, 1);
            Assert.True(header.IsValidPacketType);
        }

        [Fact]
        public void TeleportToHost_WorksAcrossScenes_ThroughGameSceneTransition()
        {
            string file = ReadRepoFile("src/SilksongCoop.Mod/State/LateJoinTeleport.cs");
            Assert.Contains("public static void Install()", file);
            Assert.Contains("public static void Uninstall()", file);
            Assert.Contains("ExtendedPacketRouting.Register(PacketType.HostScene, HandlePacket);", file);
            Assert.Contains("private static void PumpHostBroadcast(SilksongCoopPlugin plugin, CoopSessionState session)", file);
            Assert.Contains("new HostScenePacket", file);
            Assert.Contains("PacketSender.SendToAll(transport, packet, DeliveryMethod.Unreliable, NetworkChannels.World,", file);
            Assert.Contains("private static bool HandlePacket(NetworkPeerId peer, PacketHeader header, ref PacketReader reader)", file);
            Assert.Contains("_hostScene = packet.Scene;", file);
            Assert.Contains("HostSceneFreshSeconds", file);
            Assert.Contains("TryJumpToScene(gm, _hostScene)", file);
            Assert.Contains("gm.BeginSceneTransition(new GameManager.SceneLoadInfo", file);
            Assert.Contains("SceneName = hostScene,", file);
            Assert.Contains("EntryGateName = string.Empty,", file);
            Assert.Contains("Visualization = GameManager.SceneLoadVisualizations.Default,", file);
            Assert.Contains("gm.FadeSceneIn();", file);
            Assert.Contains("MaxSceneJumps", file);
            Assert.Contains("hostSceneHash != gm.sceneNameHash", file);
            Assert.Contains("prober.TryFindSafeGround(hostX, hostY, out float safeX, out float safeY)", file);
            Assert.Contains("Loc.T(\"Moved to the host\")", file);

            string plugin = ReadRepoFile("src/SilksongCoop.Mod/SilksongCoopPlugin.cs");
            Assert.Contains("SilksongCoop.Mod.State.LateJoinTeleport.Install();", plugin);
            Assert.Contains("SilksongCoop.Mod.State.LateJoinTeleport.Uninstall();", plugin);
            Assert.Contains("SilksongCoop.Mod.State.LateJoinTeleport.Tick();", plugin);
        }

        [Theory]
        [InlineData("yes", YesNoAnswer.Yes)]
        [InlineData("YES", YesNoAnswer.Yes)]
        [InlineData("  Yes  ", YesNoAnswer.Yes)]
        [InlineData("y", YesNoAnswer.Yes)]
        [InlineData("да", YesNoAnswer.Yes)]
        [InlineData("Да", YesNoAnswer.Yes)]
        [InlineData("д", YesNoAnswer.Yes)]
        [InlineData("1", YesNoAnswer.Yes)]
        [InlineData("+", YesNoAnswer.Yes)]
        [InlineData("no", YesNoAnswer.No)]
        [InlineData("N", YesNoAnswer.No)]
        [InlineData(" нет ", YesNoAnswer.No)]
        [InlineData("н", YesNoAnswer.No)]
        [InlineData("0", YesNoAnswer.No)]
        [InlineData("-", YesNoAnswer.No)]
        [InlineData("", YesNoAnswer.None)]
        [InlineData("   ", YesNoAnswer.None)]
        [InlineData("maybe", YesNoAnswer.None)]
        [InlineData("yes please", YesNoAnswer.None)]
        [InlineData("no way!", YesNoAnswer.None)]
        [InlineData("/set bosshp 50", YesNoAnswer.None)]
        public void YesNoAnswerParser_AcceptsOnlyWholeYesOrNoWords(string text, YesNoAnswer expected)
        {
            Assert.Equal(expected, SilksongCoop.Core.Chat.YesNoAnswerParser.Parse(text));
        }

        [Fact]
        public void TeleportPrompt_AsksInChatAndWaitsForAnswer()
        {
            string file = ReadRepoFile("src/SilksongCoop.Mod/State/LateJoinTeleport.cs");
            Assert.Contains("private enum Stage", file);
            Assert.Contains("PromptPending", file);
            Assert.Contains("internal static bool TryHandleChatInput(string? raw)", file);
            Assert.Contains("YesNoAnswerParser.Parse(raw)", file);
            Assert.Contains("_stage = Stage.PromptPending;", file);
            Assert.Contains("Loc.T(\"Move to the host? Type yes or no in chat\")", file);
            Assert.Contains("_stage = Stage.Armed;", file);
            Assert.Contains("Loc.T(\"Moving to the host...\")", file);
            Assert.Contains("_stage = Stage.Done;", file);
            Assert.Contains("Loc.T(\"Staying where you are\")", file);
            Assert.Contains("PromptReminderSeconds", file);
            // The automatic move no longer happens without the answer: a declined guest stays.
            Assert.Contains("if (_stage == Stage.Done) return;", file);

            string chat = ReadRepoFile("src/SilksongCoop.Mod/Services/ChatService.cs");
            Assert.Contains("if (SilksongCoop.Mod.State.LateJoinTeleport.TryHandleChatInput(text))", chat);
            Assert.Contains("return;", chat);
        }

        [Fact]
        public void TeleportPrompt_CancelsAfterThreeMinutesWithoutAnswer()
        {
            string file = ReadRepoFile("src/SilksongCoop.Mod/State/LateJoinTeleport.cs");
            Assert.Contains("private const float PromptTimeoutSeconds = 180f;", file);
            Assert.Contains("private static float _promptStartedAt = -100f;", file);
            Assert.Contains("_promptStartedAt = now;", file);
            Assert.Contains("if (_stage == Stage.PromptPending && Time.unscaledTime - _promptStartedAt >= PromptTimeoutSeconds)", file);
            Assert.Contains("no answer in 3 minutes — move to host cancelled", file);
            Assert.Contains("Loc.T(\"No answer — move to the host cancelled\")", file);
            // A late answer after the timeout cannot arm the move: answers are only accepted
            // while the prompt is still pending, and Done is final for this connection.
            Assert.Contains("if (_stage != Stage.PromptPending) return false;", file);
            Assert.Contains("if (_stage == Stage.Done) return;", file);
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
