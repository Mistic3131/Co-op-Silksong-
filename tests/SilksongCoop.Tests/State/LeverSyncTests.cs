using System;
using System.IO;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Regression coverage for lever sync: Lever.Hit must broadcast even when the game's
    /// hit path does not set <c>activated</c> (doesNotActivate / Trapdoor levers), and the
    /// receiver must replay the game's own Hit instead of SetActivated. One-shot pulses
    /// carry StateRevision 1 (WorldEventPacket.IsTransientLeverPulse) so they are never
    /// deduplicated or replayed from the room history.
    /// </summary>
    public class LeverSyncTests
    {
        [Fact]
        public void WorldEventPacket_LeverActivated_TransientPulse_RoundtripsAndValidates()
        {
            var original = new WorldEventPacket
            {
                Header = new PacketHeader(PacketType.WorldEvent, 4, 12, 123),
                ObjectKey = 0xABCDEF0123456789UL,
                OriginScene = "Bone_East_12",
                EventType = WorldEventType.LeverActivated,
                PositionX = 10.5f,
                PositionY = -2.25f,
                StateRevision = WorldEventPacket.TransientLeverRevision,
                OriginPeerId = 76561198000000003UL
            };

            Assert.True(original.IsTransientLeverPulse);
            Assert.Equal(1u, WorldEventPacket.TransientLeverRevision);

            Span<byte> buffer = stackalloc byte[160];
            var writer = new PacketWriter(buffer);
            original.Serialize(ref writer);

            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = WorldEventPacket.Deserialize(ref reader);

            Assert.Equal(WorldEventType.LeverActivated, roundtrip.EventType);
            Assert.Equal(WorldEventPacket.TransientLeverRevision, roundtrip.StateRevision);
            Assert.True(roundtrip.IsTransientLeverPulse);
            Assert.Equal(original.ObjectKey, roundtrip.ObjectKey);
            Assert.Equal(original.OriginScene, roundtrip.OriginScene);
            Assert.Equal(original.PositionX, roundtrip.PositionX);
            Assert.Equal(original.PositionY, roundtrip.PositionY);
            Assert.Equal(original.OriginPeerId, roundtrip.OriginPeerId);
            Assert.True(PacketValidator.ValidateWorldEvent(roundtrip));
        }

        [Fact]
        public void TransientPulseFlag_OnlyAppliesToLeverActivatedWithRevisionOne()
        {
            WorldEventPacket Packet(WorldEventType type, uint revision) => new()
            {
                ObjectKey = 1,
                OriginScene = "Room",
                EventType = type,
                StateRevision = revision,
                OriginPeerId = 1
            };

            Assert.True(Packet(WorldEventType.LeverActivated, 1).IsTransientLeverPulse);
            Assert.False(Packet(WorldEventType.LeverActivated, 0).IsTransientLeverPulse);
            Assert.False(Packet(WorldEventType.LeverActivated, 2).IsTransientLeverPulse);
            Assert.False(Packet(WorldEventType.GateOpened, 1).IsTransientLeverPulse);
            Assert.False(Packet(WorldEventType.SuspendedPlatformCut, 1).IsTransientLeverPulse);
        }

        [Fact]
        public void LeverHooks_BroadcastOnHitResult_NotOnlyOnActivatedFlag()
        {
            string hooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/WorldSyncHooks.cs");

            // The old postfix only looked at Lever.activated; doesNotActivate levers never
            // set it, so every Trapdoor lever hit was silently dropped.
            Assert.Contains("PostfixLeverHit(Lever __instance, bool __state, IHitResponder.HitResponse __result)", hooks);
            Assert.Contains("if (__result.response == IHitResponder.Response.None) return;", hooks);
            Assert.Contains("bool activatedNow = ReadBoolField(__instance, typeof(Lever), \"activated\");", hooks);
            Assert.Contains("bool transient = !activatedNow;", hooks);
            Assert.Contains("WorldEventType.LeverActivated, __instance.transform, transient", hooks);

            Assert.Contains("PostfixLeverTk2dHit(Lever_tk2d __instance, bool __state, IHitResponder.HitResponse __result)", hooks);
            Assert.Contains("PostfixBridgeLeverTrigger(BridgeLever __instance, bool __state)", hooks);

            string contract = ReadRepoFile("src/SilksongCoop.Mod/Hooks/GameBindingContract.cs");
            Assert.Contains("\"WorldSyncHooks.PrefixLeverHit\", \"WorldSyncHooks.PostfixLeverHit\"", contract);
        }

        [Fact]
        public void Receiver_ReplaysGameHit_AndDoesNotHistoryDedupeTransientPulses()
        {
            string world = ReadRepoFile("src/SilksongCoop.Mod/State/EnemySyncController.World.cs");

            Assert.Contains("lever.Hit(CreateSyntheticNailHit())", world);
            Assert.Contains("private static bool TryReplayLeverHit(Lever lever)", world);
            Assert.Contains("private static bool TryReplayLeverTk2dHit(Lever_tk2d lever)", world);
            Assert.Contains("LeverCanHitTriggerField", world);
            Assert.Contains("LeverTk2dCanHitTriggerField", world);
            Assert.Contains("TryStartLeverExecute(lever, LeverExecuteMethod)", world);
            Assert.Contains("ReadBoolComponentField(lever, typeof(Lever), \"doesNotActivate\")", world);
            Assert.Contains("StateRevision = transientPulse ? WorldEventPacket.TransientLeverRevision : 0u", world);
            Assert.Contains("if (!transientPulse) RecordCosmeticHistory(packet);", world);
            Assert.Contains("bool transient = packet.IsTransientLeverPulse;", world);
            Assert.Contains("if (!transient && _cosmeticHistory.ContainsKey((packet.EventType, packet.ObjectKey)))", world);
            Assert.Contains("else if (!transient)", world);
            Assert.Contains("if (!pair.Value.IsTransientLeverPulse) RecordCosmeticHistory(pair.Value);", world);
            Assert.Contains("if (!transient) RecordCosmeticHistory(packet);", world);
            Assert.Contains("StateRevision = packet.StateRevision", world);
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
