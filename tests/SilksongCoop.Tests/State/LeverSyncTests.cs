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
            Assert.Contains("StateRevision = transientPulse ? WorldEventPacket.EncodeLeverPulseRevision(pulseToken) : 0u", world);
            Assert.Contains("bool repeatableCosmetic = transientPulse || eventType == WorldEventType.GateClosed;", world);
            Assert.Contains("if (!repeatableCosmetic) RecordCosmeticHistory(packet);", world);
            Assert.Contains("bool transient = packet.IsTransientLeverPulse;", world);
            Assert.Contains("bool repeatable = transient || packet.EventType == WorldEventType.GateClosed;", world);
            Assert.Contains("if (!repeatable && _cosmeticHistory.ContainsKey((packet.EventType, packet.ObjectKey)))", world);
            Assert.Contains("else if (transient || !repeatable)", world);
            Assert.Contains("if (!pair.Value.IsNonHistoryLeverEvent) RecordCosmeticHistory(pair.Value);", world);
            Assert.Contains("if (!repeatable) RecordCosmeticHistory(packet);", world);
            Assert.Contains("StateRevision = packet.StateRevision", world);
        }

        [Fact]
        public void WorldEventPacket_LeverStateActions_UseExistingLeverActivatedPacket()
        {
            uint[] revisions =
            {
                WorldEventPacket.LeverInertOnRevision,
                WorldEventPacket.LeverInertOffRevision,
                WorldEventPacket.LeverInertAnimOnRevision,
                WorldEventPacket.LeverInertAnimOffRevision,
                WorldEventPacket.JoinedLeversActivateRevision,
                WorldEventPacket.JoinedLeversForceActivateRevision,
                WorldEventPacket.JoinedLeversResetRevision,
                WorldEventPacket.JoinedLeversForceResetRevision,
                WorldEventPacket.JoinedLeversPlayHitAnimRevision,
                WorldEventPacket.LeverSetActivatedRevision,
                WorldEventPacket.UnlockableOpenRevision,
                WorldEventPacket.UnlockableOpenedRevision,
                WorldEventPacket.ActivatingBaseSetActiveRevision,
                WorldEventPacket.TrapdoorOpenRevision,
                WorldEventPacket.TrapdoorCloseRevision,
                WorldEventPacket.TempGateBrokenRevision,
                WorldEventPacket.PersistentActivatorActivateRevision,
                WorldEventPacket.SimpleButtonDepressedRevision,
                WorldEventPacket.SimpleButtonUnlockActivateRevision,
                WorldEventPacket.TempPressurePlatePressRevision,
                WorldEventPacket.TempPressurePlateRaiseRevision,
                WorldEventPacket.BinarySwitcherToggleRevision,
                WorldEventPacket.HarpoonSlideLockHeroOnRingRevision,
                WorldEventPacket.HarpoonSliderActivateRingRevision,
                WorldEventPacket.CrankPlatDoHitRevision,
                WorldEventPacket.CrankPlatCompleteRevision,
                WorldEventPacket.BellShrineGroupActivationRevision,
                WorldEventPacket.BellShrineGroupCompletionRevision,
                WorldEventPacket.BellShrineGatePlayRevision,
                WorldEventPacket.TrapBridgeOpenRevision,
                WorldEventPacket.TrapBridgeFlipReportOpenedRevision,
                WorldEventPacket.CogCylinderCompleteRevision,
                WorldEventPacket.DialDoorBridgeLeverHitRevision,
                WorldEventPacket.BossStatueLeverToggleRevision
            };

            byte[] buffer = new byte[160];
            foreach (uint revision in revisions)
            {
                var packet = new WorldEventPacket
                {
                    Header = new PacketHeader(PacketType.WorldEvent, 4, 12, 123),
                    ObjectKey = 0x1234567890ABCDEFUL,
                    OriginScene = "Song_20b",
                    EventType = WorldEventType.LeverActivated,
                    StateRevision = revision,
                    OriginPeerId = 76561198000000003UL
                };

                Assert.True(packet.IsLeverStateAction, $"revision {revision} must be a lever state action");
                Assert.False(packet.IsTransientLeverPulse, $"revision {revision} must not be a one-shot pulse");
                Assert.True(packet.IsNonHistoryLeverEvent);
                Assert.True(PacketValidator.ValidateWorldEvent(packet));

                var writer = new PacketWriter(buffer);
                packet.Serialize(ref writer);
                var reader = new PacketReader(writer.WrittenSpan);
                var roundtrip = WorldEventPacket.Deserialize(ref reader);
                Assert.Equal(revision, roundtrip.StateRevision);
                Assert.True(roundtrip.IsLeverStateAction);
            }

            WorldEventPacket Make(WorldEventType type, uint revision) => new()
            {
                ObjectKey = 1,
                OriginScene = "Room",
                EventType = type,
                StateRevision = revision,
                OriginPeerId = 1
            };

            Assert.False(Make(WorldEventType.LeverActivated, 0).IsLeverStateAction);
            Assert.False(Make(WorldEventType.LeverActivated, 1).IsLeverStateAction);
            // 12 is the first generic world-activator action code (UnlockableOpenRevision),
            // 35 the last one; 36 is outside the known range and is treated as a plain lever event.
            Assert.True(Make(WorldEventType.LeverActivated, WorldEventPacket.UnlockableOpenRevision).IsLeverStateAction);
            Assert.True(Make(WorldEventType.LeverActivated, WorldEventPacket.MaxWorldActionRevision).IsLeverStateAction);
            Assert.False(Make(WorldEventType.LeverActivated, WorldEventPacket.MaxWorldActionRevision + 1).IsLeverStateAction);
            Assert.False(Make(WorldEventType.GateOpened, WorldEventPacket.JoinedLeversResetRevision).IsLeverStateAction);
            Assert.False(Make(WorldEventType.LeverActivated, 0).IsNonHistoryLeverEvent);
            Assert.True(Make(WorldEventType.LeverActivated, 1).IsNonHistoryLeverEvent);
            Assert.True(Make(WorldEventType.LeverActivated, WorldEventPacket.UnlockableOpenRevision).IsNonHistoryLeverEvent);
        }

        [Fact]
        public void ScriptedLeverStateHooks_BroadcastAndApplyGroupState()
        {
            string hooks = ReadRepoFile("src/SilksongCoop.Mod/Hooks/WorldSyncHooks.cs");
            Assert.Contains("public static void PostfixLeverSetActivatedInert(Lever __instance, bool value)", hooks);
            Assert.Contains("public static void PostfixLeverSetActivatedInertWithAnim(Lever __instance, bool value)", hooks);
            Assert.Contains("public static void PrefixJoinedLeversMethod()", hooks);
            Assert.Contains("public static void PostfixJoinedLeversMethod(JoinedLevers __instance, MethodBase __originalMethod)", hooks);
            Assert.Contains("nameof(JoinedLevers.SetLeversActivated) => WorldEventPacket.JoinedLeversActivateRevision", hooks);
            Assert.Contains("nameof(JoinedLevers.ForceActivateLevers) => WorldEventPacket.JoinedLeversForceActivateRevision", hooks);
            Assert.Contains("nameof(JoinedLevers.ResetLevers) => WorldEventPacket.JoinedLeversResetRevision", hooks);
            Assert.Contains("nameof(JoinedLevers.ForceResetLevers) => WorldEventPacket.JoinedLeversForceResetRevision", hooks);
            Assert.Contains("nameof(JoinedLevers.PlayHitAnim) => WorldEventPacket.JoinedLeversPlayHitAnimRevision", hooks);
            Assert.Contains("if (name == nameof(JoinedLevers.ResetLevers) &&", hooks);
            Assert.Contains("ReadBoolField(__instance, typeof(JoinedLevers), \"isForced\")", hooks);
            Assert.Contains("if (_leverHitDepth > 0 || _joinedLeversCallDepth > 0) return;", hooks);
            Assert.Contains("OnLocalLeverStateEvent(lever.transform, revision)", hooks);
            Assert.Contains("InstallExtraHook(AccessTools.Method(typeof(Lever), \"SetActivatedInert\", new[] { typeof(bool) }),", hooks);
            Assert.Contains("InstallExtraHook(AccessTools.Method(typeof(Lever), nameof(Lever.Hit)),", hooks);
            Assert.Contains("null, null, nameof(FinalizeLeverHit));", hooks);

            string world = ReadRepoFile("src/SilksongCoop.Mod/State/EnemySyncController.World.cs");
            Assert.Contains("public void OnLocalLeverStateEvent(Transform? transform, uint revision)", world);
            Assert.Contains("if (packet.IsLeverStateAction) return ApplyLeverStateAction(packet);", world);
            Assert.Contains("private bool ApplyLeverStateAction(WorldEventPacket packet)", world);
            Assert.Contains("lever.SetActivatedInertWithAnim(value);", world);
            Assert.Contains("lever.SetActivatedInert(value);", world);
            Assert.Contains("group.SetLeversActivated();", world);
            Assert.Contains("group.ForceActivateLevers();", world);
            Assert.Contains("group.ResetLevers();", world);
            Assert.Contains("group.ForceResetLevers();", world);
            Assert.Contains("group.PlayHitAnim();", world);
            Assert.Contains("StateRevision = revision,", world);
            Assert.Contains("if (eventType == WorldEventType.LeverActivated && !transientPulse &&", world);
            Assert.Contains("IsPersistentLeverTarget(transform))", world);
            Assert.Contains("if (packet.EventType == WorldEventType.LeverActivated && !packet.IsNonHistoryLeverEvent &&", world);
            Assert.Contains("FindPersistentLeverTarget(packet) != null)", world);
            Assert.Contains("private static bool IsPersistentLeverTarget(Transform? transform)", world);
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
