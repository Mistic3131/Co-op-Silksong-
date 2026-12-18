using System;
using System.Collections.Generic;
using System.Linq;
using SilksongCoop.Core.Coop;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests.Progression
{
    /// <summary>
    /// Pure logic tests for the boss co-op feature: the 15-boss Act 1 catalog, health scaling,
    /// the BossCoop packet (0x62), the wait-for-all rule and wave arena synchronization.
    /// </summary>
    public class BossCoopTests
    {
        [Fact]
        public void Catalog_Has15Act1Bosses_WithUniqueKeysAndWhitelistedFlags()
        {
            Assert.Equal(15, BossCatalog.Act1.Count);
            Assert.Equal(BossCatalog.Act1BossCount, BossCatalog.Act1.Count);
            var keys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in BossCatalog.Act1)
            {
                Assert.True(keys.Add(entry.Key), $"duplicate key {entry.Key}");
                Assert.False(string.IsNullOrWhiteSpace(entry.DisplayName));
                Assert.True(entry.Scenes.Length > 0);
                Assert.True(entry.BaseHp > 0);
                Assert.True(SharedBossDefeatPolicy.IsAllowed(entry.Flag), $"{entry.Key}: flag {entry.Flag} missing from whitelist");
                foreach (var extra in entry.ExtraFlags)
                    Assert.True(SharedBossDefeatPolicy.IsAllowed(extra), $"{entry.Key}: extra flag {extra} missing from whitelist");
            }

            var expected = new[]
            {
                "mossMother", "bellBeast", "skullKing", "lace", "dockForemen", "fourthChorus",
                "savageBeastfly", "antTrapper", "farFieldsGuard", "moorwing", "crawfather",
                "widow", "sisterSplinter", "phantom", "lastJudge"
            };
            foreach (var key in expected) Assert.NotNull(BossCatalog.FindByKey(key));
        }

        [Fact]
        public void Catalog_LooksUpBySceneFlagAndObject()
        {
            Assert.Equal("mossMother", BossCatalog.FindBySceneObject("Tut_03", "Mossbone Mother")?.Key);
            Assert.Equal("mossMother", BossCatalog.FindBySceneObject("Tut_03", "Mossbone Mother (Clone)")?.Key);
            Assert.Equal("mossMother", BossCatalog.FindByBattleScene("Tut_03", "Battle Scene")?.Key);
            Assert.Equal("mossMother", BossCatalog.FindByFlag("defeatedMossMother")?.Key);

            Assert.Equal("bellBeast", BossCatalog.FindBySceneObject("Bone_05", "Bone Beast")?.Key);
            Assert.Equal("lace", BossCatalog.FindBySceneObject("Bone_East_12", "Lace Boss1")?.Key);
            Assert.Equal("skullKing", BossCatalog.FindByFlag("skullKingDefeatedBlackThreaded")?.Key);
            Assert.Equal("widow", BossCatalog.FindByFlag("spinnerDefeated")?.Key);
            Assert.Null(BossCatalog.FindByFlag("defeatedNotABoss"));

            var east08 = BossCatalog.FindAllByScene("Bone_East_08");
            Assert.Equal(2, east08.Count);
            Assert.Contains(east08, e => e.Key == "fourthChorus");
            Assert.Contains(east08, e => e.Key == "savageBeastfly");

            Assert.True(BossCatalog.FindByKey("moorwing")!.MatchesScene("Greymoor_08"));
            Assert.True(BossCatalog.FindByKey("moorwing")!.MatchesScene("Greymoor_05"));
        }

        [Fact]
        public void Catalog_MatchesFsmStartConditions()
        {
            Assert.Equal("lace",
                BossCatalog.FindByFsmStart("Bone_East_12", "Lace Boss1", "Control", "Dormant", "ENTER")?.Key);
            Assert.Equal("dockForemen",
                BossCatalog.FindByFsmStart("Dock_09", "Boss Scene", "Control", "Battle Ready", "MINION DAMAGED")?.Key);
            Assert.Equal("lastJudge",
                BossCatalog.FindByFsmStart("Coral_Judge_Arena", "Boss Scene", "Control", "Out of Range", "ENTER")?.Key);
            Assert.Null(BossCatalog.FindByFsmStart("Bone_East_12", "Lace Boss1", "Control", "Dormant", "WAKE"));
            Assert.Null(BossCatalog.FindByFsmStart("Bone_East_12", "Lace Boss1", "Other", "Dormant", "ENTER"));
            Assert.Null(BossCatalog.FindByFsmStart("Unknown_Scene", "Lace Boss1", "Control", "Dormant", "ENTER"));
        }

        [Fact]
        public void Catalog_BodyHp_UsesPerBodyValue()
        {
            var dock = BossCatalog.FindByKey("dockForemen")!;
            Assert.Equal(720, dock.BaseHpFor("Dock Guard Slasher"));
            Assert.Equal(520, dock.BaseHpFor("Dock Guard Thrower"));
            var moss = BossCatalog.FindByKey("mossMother")!;
            Assert.Equal(120, moss.BaseHpFor("Mossbone Mother"));
            Assert.Equal(120, moss.BaseHpFor(null));
        }

        [Fact]
        public void Catalog_RoomArenas_UseNearBossArea_WhileTriggerArenasStayTriggers()
        {
            var nearBossKeys = new[]
            {
                "bellBeast", "skullKing", "lace", "antTrapper", "farFieldsGuard", "widow", "phantom"
            };
            foreach (var key in nearBossKeys)
            {
                var entry = BossCatalog.FindByKey(key);
                Assert.NotNull(entry);
                Assert.Equal(BossAreaKind.NearBoss, entry!.Area.Kind);
                Assert.True(entry.Area.Radius > 0f);
                Assert.Equal(BossAreaInfo.DefaultNearBossRadius, entry.Area.Radius);
            }

            var triggerKeys = new[]
            {
                "mossMother", "dockForemen", "fourthChorus", "savageBeastfly",
                "moorwing", "crawfather", "sisterSplinter", "lastJudge"
            };
            foreach (var key in triggerKeys)
            {
                var entry = BossCatalog.FindByKey(key);
                Assert.NotNull(entry);
                Assert.Equal(BossAreaKind.Trigger, entry!.Area.Kind);
                Assert.NotEmpty(entry.Area.Objects);
            }
            Assert.Equal(new[] { "Battle Scene" }, BossCatalog.FindByKey("mossMother")!.Area.Objects);
            Assert.Equal(new[] { "Needolin Range", "Refight Range" }, BossCatalog.FindByKey("lastJudge")!.Area.Objects);
        }

        [Fact]
        public void BossAreaRule_FallsBackToRoomOnlyWhenTheAnchorIsUnresolved()
        {
            var near = BossCatalog.FindByKey("lace")!.Area;
            Assert.True(BossAreaRule.IsInside(near, anchorResolved: true, insideAnchor: true));
            Assert.False(BossAreaRule.IsInside(near, anchorResolved: true, insideAnchor: false));
            Assert.True(BossAreaRule.IsInside(near, anchorResolved: false, insideAnchor: false));

            var trigger = BossCatalog.FindByKey("mossMother")!.Area;
            Assert.True(BossAreaRule.IsInside(trigger, anchorResolved: true, insideAnchor: true));
            Assert.False(BossAreaRule.IsInside(trigger, anchorResolved: true, insideAnchor: false));
            Assert.True(BossAreaRule.IsInside(trigger, anchorResolved: false, insideAnchor: false));

            var room = new BossAreaInfo(BossAreaKind.Room, Array.Empty<string>());
            Assert.True(BossAreaRule.IsInside(room, anchorResolved: false, insideAnchor: false));

            Assert.True(BossAreaRule.IsWithinProximity(0f, 0f, 22f));
            Assert.True(BossAreaRule.IsWithinProximity(22f, 0f, 22f));
            Assert.False(BossAreaRule.IsWithinProximity(22.1f, 0f, 22f));
            Assert.True(BossAreaRule.IsWithinProximity(3f, 4f, 5f));
            Assert.False(BossAreaRule.IsWithinProximity(3f, 4.1f, 5f));
            Assert.False(BossAreaRule.IsWithinProximity(0f, 0f, 0f));
        }

        [Fact]
        public void ArenaSyncRule_PendingLocalStart_SuppressesBothStartAndNextWave()
        {
            Assert.Equal(ArenaSyncStep.None,
                ArenaSyncRule.WaveStep(started: false, completed: false, kicked: -1, hostWave: 0, canStart: true,
                    pending: true, waveCount: 3));
            Assert.Equal(ArenaSyncStep.None,
                ArenaSyncRule.WaveStep(started: false, completed: false, kicked: -1, hostWave: 2, canStart: true,
                    pending: true, waveCount: 3));
            Assert.Equal(ArenaSyncStep.None,
                ArenaSyncRule.WaveStep(started: true, completed: false, kicked: 0, hostWave: 2, canStart: true,
                    pending: true, waveCount: 3));
            Assert.Equal(ArenaSyncStep.Wave,
                ArenaSyncRule.WaveStep(started: true, completed: false, kicked: 0, hostWave: 2, canStart: true,
                    pending: false, waveCount: 3));
            Assert.Equal(ArenaSyncStep.None,
                ArenaSyncRule.WaveStep(started: true, completed: false, kicked: 0, hostWave: 3, canStart: true,
                    pending: false, waveCount: 3));
        }

        [Theory]
        [InlineData(1, 50, 0, 100)]
        [InlineData(2, 50, 0, 150)]
        [InlineData(3, 50, 0, 200)]
        [InlineData(4, 50, 0, 250)]
        [InlineData(2, 0, 0, 100)]
        [InlineData(4, 0, 0, 100)]
        [InlineData(2, 50, 120, 120)]
        [InlineData(4, 50, 300, 300)]
        [InlineData(0, 50, 0, 100)]
        [InlineData(2, 5, 0, 105)]
        [InlineData(2, 2000, 0, 1000)]
        [InlineData(2, -10, -5, 100)]
        public void Scaling_PercentFor_MatchesRules(int players, int perExtra, int fixedPercent, int expected)
        {
            Assert.Equal(expected, BossScaling.PercentFor(players, perExtra, fixedPercent));
        }

        [Fact]
        public void Scaling_ScaleHp_RoundsAndClamps()
        {
            Assert.Equal(180, BossScaling.ScaleHp(120, 150));
            Assert.Equal(900, BossScaling.ScaleHp(450, 200));
            Assert.Equal(120, BossScaling.ScaleHp(120, 100));
            Assert.Equal(1, BossScaling.ScaleHp(1, 10));
            Assert.Equal(1, BossScaling.ScaleHp(0, 100));
            Assert.Equal(2, BossScaling.ScaleHp(1, 150));
            Assert.Equal(450f, BossScaling.ScaleThreshold(300f, 150));
        }

        [Fact]
        public void Packet_Roundtrip_PreservesAllKinds()
        {
            var go = BossCoopPacket.Go("Bone_05", "bellBeast", 2, 150, 0x1122334455667788UL);
            go.Header = new PacketHeader(PacketType.BossCoop, 5, 7, 999);
            Span<byte> buffer = stackalloc byte[512];
            var writer = new PacketWriter(buffer);
            go.Serialize(ref writer);
            var reader = new PacketReader(writer.WrittenSpan);
            var roundtrip = BossCoopPacket.Deserialize(ref reader);

            Assert.Equal(0, reader.Remaining);
            Assert.Equal(go.Kind, roundtrip.Kind);
            Assert.Equal(go.Flags, roundtrip.Flags);
            Assert.Equal(go.PlayerCount, roundtrip.PlayerCount);
            Assert.Equal(go.HpPercent, roundtrip.HpPercent);
            Assert.Equal(go.BattleKey, roundtrip.BattleKey);
            Assert.Equal(go.Wave, roundtrip.Wave);
            Assert.Equal("Bone_05", roundtrip.SceneName);
            Assert.Equal("bellBeast", roundtrip.BossKey);
            Assert.True(BossCoopPacket.Validate(roundtrip));

            var presence = BossCoopPacket.Presence("Tut_03", "mossMother", inArena: true, holding: true, playerCount: 2);
            Assert.True(BossCoopPacket.Validate(presence));
            Assert.True((presence.Flags & BossCoopPacket.PresenceFlagInArena) != 0);
            Assert.True((presence.Flags & BossCoopPacket.PresenceFlagHolding) != 0);

            var state = BossCoopPacket.State("Tut_03", "mossMother", BossCoopPacket.StateFlagWon);
            Assert.True(BossCoopPacket.Validate(state));
            Assert.Equal(BossCoopPacket.StateFlagWon, state.Flags);
        }

        [Fact]
        public void Packet_Validator_RejectsMalformedPackets()
        {
            var valid = BossCoopPacket.Go("Bone_05", "bellBeast", 2, 150);
            Assert.True(BossCoopPacket.Validate(valid));

            var unknownKind = valid; unknownKind.Kind = 9;
            Assert.False(BossCoopPacket.Validate(unknownKind));

            var zeroPlayers = valid; zeroPlayers.PlayerCount = 0;
            Assert.False(BossCoopPacket.Validate(zeroPlayers));

            var tooManyPlayers = valid; tooManyPlayers.PlayerCount = BossCoopPacket.MaxPlayers + 1;
            Assert.False(BossCoopPacket.Validate(tooManyPlayers));

            var lowPercent = valid; lowPercent.HpPercent = 1;
            Assert.False(BossCoopPacket.Validate(lowPercent));

            var highPercent = valid; highPercent.HpPercent = 1001;
            Assert.False(BossCoopPacket.Validate(highPercent));

            var emptyScene = valid; emptyScene.SceneName = string.Empty;
            Assert.False(BossCoopPacket.Validate(emptyScene));

            var longScene = valid; longScene.SceneName = new string('a', BossCoopPacket.MaxSceneNameLength + 1);
            Assert.False(BossCoopPacket.Validate(longScene));

            var emptyBoss = valid; emptyBoss.BossKey = string.Empty;
            Assert.False(BossCoopPacket.Validate(emptyBoss));

            var longBoss = valid; longBoss.BossKey = new string('a', BossCoopPacket.MaxBossKeyLength + 1);
            Assert.False(BossCoopPacket.Validate(longBoss));

            var badGoFlags = valid; badGoFlags.Flags = BossCoopPacket.StateFlagStarted;
            Assert.False(BossCoopPacket.Validate(badGoFlags));

            var badPresenceFlags = BossCoopPacket.Presence("Tut_03", "mossMother", true, false, 2);
            badPresenceFlags.Flags |= 0x80;
            Assert.False(BossCoopPacket.Validate(badPresenceFlags));

            var emptyState = BossCoopPacket.State("Tut_03", "mossMother", 0);
            Assert.False(BossCoopPacket.Validate(emptyState));

            var badStateFlags = BossCoopPacket.State("Tut_03", "mossMother", 0x80);
            Assert.False(BossCoopPacket.Validate(badStateFlags));

            var badWave = valid; badWave.Wave = BossCoopPacket.MaxWave + 1;
            Assert.False(BossCoopPacket.Validate(badWave));
        }

        [Fact]
        public void WaitRule_AllowsOnlyWhenEveryConnectedPlayerIsInArena()
        {
            var players = new[]
            {
                new PlayerPresence(1, "Host", true, true),
                new PlayerPresence(2, "Bob", true, false),
                new PlayerPresence(3, "Alice", true, false),
                new PlayerPresence(4, "Gone", false, false)
            };
            var result = BossWaitRule.Evaluate(players);
            Assert.False(result.Allowed);
            Assert.Equal(1, result.Present);
            Assert.Equal(3, result.Total);
            Assert.Equal(new[] { "Alice", "Bob" }, result.Missing);
            Assert.Equal("Waiting for Alice, Bob (1 of 3 in the arena)", BossWaitRule.Message(result));

            players[1] = new PlayerPresence(2, "Bob", true, true);
            players[2] = new PlayerPresence(3, "Alice", true, true);
            var ready = BossWaitRule.Evaluate(players);
            Assert.True(ready.Allowed);
            Assert.Empty(ready.Missing);
            Assert.Equal(3, ready.Present);

            Assert.False(BossWaitRule.ShouldWait(false, 2));
            Assert.False(BossWaitRule.ShouldWait(true, 1));
            Assert.True(BossWaitRule.ShouldWait(true, 2));
        }

        [Fact]
        public void WaitTracker_AnnouncesOnlyWhenTheLineChanges()
        {
            var tracker = new BossWaitTracker();
            tracker.Begin("mossMother");
            var r1 = new WaitResult(false, new[] { "Bob" }, 1, 2);
            var r2 = new WaitResult(false, new[] { "Bob" }, 1, 2);
            var r3 = new WaitResult(true, Array.Empty<string>(), 2, 2);

            Assert.Equal("Waiting for Bob (1 of 2 in the arena)", tracker.Observe(r1));
            Assert.Null(tracker.Observe(r2));
            Assert.Null(tracker.Observe(r3));
            Assert.True(tracker.Waiting);

            tracker.Begin("mossMother");
            Assert.Equal("Waiting for Bob (1 of 2 in the arena)", tracker.Observe(r1));
            tracker.Reset();
            Assert.False(tracker.Waiting);
            Assert.Null(tracker.Observe(r1));
        }

        [Fact]
        public void ArenaHold_WaitsUpToFiveSeconds()
        {
            var hold = new ArenaHold();
            Assert.Equal(5f, hold.TimeoutSeconds);
            Assert.False(hold.MayGo(false, 10f));
            Assert.False(hold.MayGo(false, 14.9f));
            Assert.True(hold.MayGo(true, 14.95f));
            Assert.False(hold.IsWaiting);

            Assert.False(hold.MayGo(false, 20f));
            Assert.True(hold.MayGo(false, 25f));

            hold.Reset();
            Assert.False(hold.MayGo(false, 100f));
            Assert.Equal(0f, hold.Waited(100f));
            Assert.Equal(2f, hold.Waited(102f));
        }

        [Fact]
        public void ArenaSyncRule_FollowsHostStartWavesAndEnd()
        {
            Assert.Equal(ArenaSyncStep.Start,
                ArenaSyncRule.WaveStep(started: false, completed: false, kicked: -1, hostWave: 0, canStart: true, pending: false, waveCount: 3));
            Assert.Equal(ArenaSyncStep.None,
                ArenaSyncRule.WaveStep(started: false, completed: false, kicked: -1, hostWave: 0, canStart: false, pending: false, waveCount: 3));
            Assert.Equal(ArenaSyncStep.Wave,
                ArenaSyncRule.WaveStep(started: true, completed: false, kicked: 0, hostWave: 1, canStart: true, pending: false, waveCount: 3));
            Assert.Equal(ArenaSyncStep.None,
                ArenaSyncRule.WaveStep(started: true, completed: false, kicked: 1, hostWave: 1, canStart: true, pending: false, waveCount: 3));
            Assert.Equal(ArenaSyncStep.None,
                ArenaSyncRule.WaveStep(started: true, completed: false, kicked: 0, hostWave: 1, canStart: true, pending: true, waveCount: 3));
            Assert.Equal(ArenaSyncStep.None,
                ArenaSyncRule.WaveStep(started: true, completed: true, kicked: 0, hostWave: 1, canStart: true, pending: false, waveCount: 3));
            Assert.Equal(ArenaSyncStep.None,
                ArenaSyncRule.WaveStep(started: true, completed: false, kicked: 1, hostWave: -1, canStart: true, pending: false, waveCount: 3));

            Assert.Equal(ArenaSyncStep.End, ArenaSyncRule.EndStep(started: true, completed: false, won: true));
            Assert.Equal(ArenaSyncStep.End, ArenaSyncRule.EndStep(started: false, completed: false, won: true));
            Assert.Equal(ArenaSyncStep.Open, ArenaSyncRule.EndStep(started: true, completed: true, won: false));
            Assert.Equal(ArenaSyncStep.None, ArenaSyncRule.EndStep(started: false, completed: true, won: false));
            Assert.Equal(ArenaSyncStep.None, ArenaSyncRule.EndStep(started: true, completed: false, won: false));

            Assert.True(ArenaSyncRule.ShouldHoldTriggeredStart(true, 2, allInArena: false, waitedSeconds: 0f));
            Assert.True(ArenaSyncRule.ShouldHoldTriggeredStart(true, 2, allInArena: false, waitedSeconds: 4.9f));
            Assert.False(ArenaSyncRule.ShouldHoldTriggeredStart(true, 2, allInArena: false, waitedSeconds: 5f));
            Assert.False(ArenaSyncRule.ShouldHoldTriggeredStart(true, 2, allInArena: true, waitedSeconds: 0f));
            Assert.False(ArenaSyncRule.ShouldHoldTriggeredStart(false, 2, allInArena: false, waitedSeconds: 0f));
            Assert.False(ArenaSyncRule.ShouldHoldTriggeredStart(true, 1, allInArena: false, waitedSeconds: 0f));
        }
    }
}
