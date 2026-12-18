using System;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Tests for the Act 1 shared-cutscene catalog and the pure cutscene/ride logic:
    /// CutsceneRidePacket roundtrip and validation, CutsceneRun, CutscenePress, SharedSkip,
    /// RideRule, MemoryReward and CutsceneSyncState.
    /// </summary>
    public class CutsceneRideTests
    {
        private static CutsceneRidePacket StatePacket(string scene = "Mosstown_02", string name = "shrine_silkspear",
            string state = "Look Back", ushort seq = 1)
        {
            return new CutsceneRidePacket
            {
                Header = new PacketHeader(PacketType.CutsceneRide, 1, 2, 3),
                Kind = (byte)CutsceneRideKind.State,
                Scene = scene,
                Name = name,
                State = state,
                Seq = seq
            };
        }

        private static byte[] Serialize(CutsceneRidePacket packet)
        {
            var buffer = new byte[CutsceneRidePacket.MaxEncodedBytes];
            var writer = new PacketWriter(buffer);
            packet.Serialize(ref writer);
            var result = new byte[writer.Position];
            Array.Copy(buffer, result, writer.Position);
            return result;
        }

        private static CutsceneRidePacket Deserialize(byte[] bytes)
        {
            var reader = new PacketReader(bytes);
            var packet = CutsceneRidePacket.Deserialize(ref reader);
            Assert.Equal(0, reader.Remaining);
            return packet;
        }

        [Fact]
        public void Packet_Roundtrip_PreservesFields()
        {
            var original = StatePacket(seq: 7);
            var roundtrip = Deserialize(Serialize(original));
            Assert.Equal(original.Kind, roundtrip.Kind);
            Assert.Equal(original.Scene, roundtrip.Scene);
            Assert.Equal(original.Name, roundtrip.Name);
            Assert.Equal(original.State, roundtrip.State);
            Assert.Equal(original.Seq, roundtrip.Seq);
            Assert.True(CutsceneRidePacket.Validate(roundtrip));
        }

        [Fact]
        public void Packet_Skip_Roundtrip_And_Valid()
        {
            var skip = new CutsceneRidePacket
            {
                Header = new PacketHeader(PacketType.CutsceneRide, 1, 1, 1),
                Kind = (byte)CutsceneRideKind.Skip,
                Scene = "Bone_East_11",
                Name = string.Empty,
                State = string.Empty,
                Seq = 2
            };
            Assert.True(CutsceneRidePacket.Validate(skip));
            var roundtrip = Deserialize(Serialize(skip));
            Assert.Equal((byte)CutsceneRideKind.Skip, roundtrip.Kind);
            Assert.Equal(2, roundtrip.Seq);
            Assert.Equal(string.Empty, roundtrip.Name);
        }

        [Fact]
        public void Packet_Validate_RejectsBadKindsAndFields()
        {
            Assert.False(CutsceneRidePacket.Validate(new CutsceneRidePacket { Kind = 0, Scene = "S", Name = "N", State = "X", Seq = 1 }));
            Assert.False(CutsceneRidePacket.Validate(new CutsceneRidePacket { Kind = 9, Scene = "S", Name = "N", State = "X", Seq = 1 }));

            var state = StatePacket();
            state.Seq = 0;
            Assert.False(CutsceneRidePacket.Validate(state));

            state = StatePacket();
            state.Scene = "";
            Assert.False(CutsceneRidePacket.Validate(state));

            state = StatePacket();
            state.Scene = new string('a', CutsceneRidePacket.MaxSceneLength + 1);
            Assert.False(CutsceneRidePacket.Validate(state));

            state = StatePacket();
            state.State = "bad\nstate";
            Assert.False(CutsceneRidePacket.Validate(state));

            state = StatePacket();
            state.Name = "";
            Assert.False(CutsceneRidePacket.Validate(state));

            var skip = new CutsceneRidePacket { Kind = (byte)CutsceneRideKind.Skip, Scene = "S", Name = "x", State = "", Seq = 1 };
            Assert.False(CutsceneRidePacket.Validate(skip));
        }

        [Fact]
        public void Packet_Deserialize_Truncated_Throws()
        {
            var bytes = Serialize(StatePacket());
            var truncated = new byte[bytes.Length - 3];
            Array.Copy(bytes, truncated, truncated.Length);
            Assert.ThrowsAny<Exception>(() =>
            {
                var reader = new PacketReader(truncated);
                CutsceneRidePacket.Deserialize(ref reader);
            });
        }

        [Fact]
        public void Catalog_HasAct1Rooms()
        {
            foreach (var scene in new[]
                     {
                         "Bone_East_11", "Bone_East_05", "Mosstown_02", "Crawl_05", "Greymoor_22", "Shellwood_10",
                         "Ant_19", "Chapel_Wanderer", "Greymoor_20c", "Belltown", "Bonetown"
                     })
            {
                Assert.NotEmpty(CutsceneCatalog.InRoom(scene));
            }

            Assert.Contains(CutsceneCatalog.InRoom("Bone_East_11"), e => e.Name == "greymoor_crash" && e.Follow);
            Assert.Contains(CutsceneCatalog.InRoom("Mosstown_02"), e => e.Name == "shrine_silkspear" && e.Follow);
            Assert.Contains(CutsceneCatalog.InRoom("Ant_19"), e => e.Name == "crest_beast" && e.Follow);
            Assert.Contains(CutsceneCatalog.InRoom("Belltown"), e => e.Name == "bellhart_arrival" && !e.Follow);
            // rides are catalogued but never followed as states
            Assert.True(CutsceneCatalog.Find("bellway_ride")!.KeepsHero);
            Assert.True(CutsceneCatalog.Find("caravan_ride")!.KeepsHero);
        }

        [Fact]
        public void Catalog_FollowedInRoom_ExcludesNotFollowed()
        {
            var followed = new System.Collections.Generic.List<CutsceneEntry>(CutsceneCatalog.FollowedInRoom("Bone_East_11"));
            Assert.Single(followed);
            Assert.Equal("greymoor_crash", followed[0].Name);
            // Bonetown's first story (Churchkeeper hail + collapse) is shared in the room now.
            Assert.Contains(CutsceneCatalog.FollowedInRoom("Bonetown"), e => e.Name == "churchkeeper_intro");
            Assert.Contains(CutsceneCatalog.FollowedInRoom("Bonetown"), e => e.Name == "bonetown_weakness");
            Assert.Empty(CutsceneCatalog.FollowedInRoom("Bone_05"));
        }

        [Fact]
        public void Run_Leader_SendsEachStateOnce_InOrder()
        {
            var entry = CutsceneCatalog.Find("shrine_silkspear")!;
            var run = new CutsceneRun(entry);
            Assert.False(run.Started);
            Assert.True(run.Entered("Look Back", false));
            Assert.True(run.Started && run.Leads);
            Assert.Equal(1, run.Sent);
            Assert.True(run.Entered("Bind Ready", false));
            Assert.Equal(2, run.Sent);
            Assert.False(run.Entered("Bind Ready", false)); // already entered
            Assert.False(run.Entered("Bind Ready", true));  // followed states are never sent
        }

        [Fact]
        public void Run_Follower_BeforeStart_OnlyStartStates()
        {
            var entry = CutsceneCatalog.Find("shrine_silkspear")!;
            var run = new CutsceneRun(entry);
            Assert.False(run.Follows(1, "Bind Ready", "Idle")); // not a start state
            Assert.False(run.Started);
            Assert.True(run.Follows(2, "Look Back", "Idle"));     // a start state
            run.Entered("Look Back", true);                       // the follower's FSM enters it
            Assert.True(run.Started && !run.Leads);
            Assert.False(run.Follows(2, "Look Back", "Idle"));    // same sequence again: ignored
            Assert.True(run.Follows(3, "Bind Ready", "Look Back"));
            run.Entered("Bind Ready", true);
            Assert.False(run.Follows(4, "Look Back", "Bind Ready")); // never back to an entered state
            Assert.False(run.Follows(5, "Bind Ready", "Bind Ready")); // current state: no move
        }

        [Fact]
        public void Run_Leader_IgnoresFollowerStates()
        {
            var entry = CutsceneCatalog.Find("greymoor_crash")!;
            var run = new CutsceneRun(entry);
            Assert.True(run.Entered("State 2", false));
            Assert.True(run.Leads);
            Assert.False(run.Follows(1, "State 3", "State 2")); // a leading run follows nobody
        }

        [Fact]
        public void Run_SkipStatesNeverFollowed()
        {
            var entry = CutsceneCatalog.Find("crest_beast")!;
            var run = new CutsceneRun(entry);
            Assert.True(run.Follows(1, "Jump Up", "Idle"));
            run.Entered("Jump Up", true);
            Assert.False(run.Follows(2, "To Memory", "Jump Up"));
            Assert.False(run.Follows(2, "End 2", "Jump Up")); // same sequence: ignored
            Assert.True(run.Follows(3, "End 2", "Jump Up"));
        }

        [Fact]
        public void Press_EncodeDecode_AndMoves()
        {
            string encoded = CutscenePress.Encode("Bind Ready", "Bind Prompt");
            var step = CutscenePress.Decode(encoded)!.Value;
            Assert.Equal("Bind Ready", step.From);
            Assert.Equal("Bind Prompt", step.To);
            Assert.True(CutscenePress.Moves(step, "Bind Ready"));
            Assert.False(CutscenePress.Moves(step, "Bind Prompt"));
            Assert.False(CutscenePress.Moves(step, "Idle"));
            Assert.Null(CutscenePress.Decode("no separator"));
            Assert.Null(CutscenePress.Decode("a\n"));
            Assert.True(CutscenePress.IsPress("BIND", new[] { "BIND", "CAST" }));
            Assert.False(CutscenePress.IsPress("CAST", new[] { "BIND" }));
        }

        [Fact]
        public void SharedSkip_BothPressOnce_AndLateCatchUp()
        {
            var a = new SharedSkip();
            var b = new SharedSkip();
            Assert.Equal(1, a.OwnSkip("Bone_East_11"));
            b.Received("Bone_East_11", 1, 10.0);
            Assert.False(b.TakeDue("Bone_East_11", true, false, 10.1)); // not skippable yet
            Assert.True(b.TakeDue("Bone_East_11", true, true, 11.0));
            Assert.False(b.TakeDue("Bone_East_11", true, true, 12.0)); // caught up

            // b's own skip is 2; a now catches up to 2 in one step
            Assert.Equal(2, b.OwnSkip("Bone_East_11"));
            a.Received("Bone_East_11", 2, 12.0);
            Assert.True(a.TakeDue("Bone_East_11", true, true, 12.5));
            Assert.False(a.TakeDue("Bone_East_11", true, true, 12.6));
        }

        [Fact]
        public void SharedSkip_OtherRoomOrHoldExpired_NotApplied()
        {
            var s = new SharedSkip();
            s.Received("Bone_East_11", 1, 10.0);
            Assert.False(s.TakeDue("Mosstown_02", true, true, 10.5)); // another room: counts reset
            s.Received("Mosstown_02", 1, 20.0);
            Assert.False(s.TakeDue("Mosstown_02", true, true, 31.0)); // past HoldSeconds
            Assert.False(s.TakeDue("Mosstown_02", true, true, 31.1));
            Assert.True(SharedSkip.Applies("Mosstown_02", "Mosstown_02", true));
            Assert.False(SharedSkip.Applies("Mosstown_02", "Bone_East_11", true));
            Assert.False(SharedSkip.Applies("Mosstown_02", "Mosstown_02", false));
        }

        [Fact]
        public void RideRule_TravelIsPersonal()
        {
            Assert.True(RideRule.IsTravelScene("Cinematic_Stag_travel"));
            Assert.True(RideRule.IsTravelScene("Cinematic_Submarine_travel"));
            Assert.False(RideRule.IsTravelScene("Bone_05"));
            Assert.True(RideRule.IsRideRoom("Bone_05"));
            Assert.True(RideRule.IsRideRoom("Bone_10"));
            var bellway = CutsceneCatalog.Find("bellway_ride")!;
            var caravan = CutsceneCatalog.Find("caravan_ride")!;
            Assert.False(RideRule.FollowsHere(bellway, "Bone_05"));
            Assert.False(RideRule.FollowsHere(caravan, "Bone_10"));
            var shrine = CutsceneCatalog.Find("shrine_silkspear")!;
            Assert.False(RideRule.FollowsHere(shrine, "Cinematic_Stag_travel"));
            Assert.True(RideRule.FollowsHere(shrine, "Mosstown_02"));
            Assert.True(RideRule.LeavesAt(caravan, "Sound With"));
            Assert.False(RideRule.LeavesAt(caravan, "Travel"));
        }

        [Fact]
        public void MemoryReward_HeldUntilOutOfMemory()
        {
            var reward = new MemoryReward();
            var heart = CutsceneCatalog.Find("silk_heart_bellbeast")!;
            reward.Followed(heart);
            Assert.True(reward.IsHeld);
            reward.Moved("Bone_05");          // the entry's own room keeps the hold
            Assert.True(reward.IsHeld);
            reward.Moved("Memory_Silk_Heart_BellBeast");
            Assert.True(reward.IsHeld);
            reward.Moved("Bone_05");
            Assert.True(reward.IsHeld);
            reward.Moved("Greymoor_01");
            Assert.False(reward.IsHeld);
            reward.Reset();
        }

        [Fact]
        public void SyncState_TracksRoomAndApplies()
        {
            var state = new CutsceneSyncState();
            state.EnterScene("Bone_East_11");
            Assert.True(state.Applies((byte)CutsceneRideKind.State, "Bone_East_11", "greymoor_crash",
                "State 3", 2, true, out var entry));
            Assert.NotNull(entry);
            Assert.Equal("greymoor_crash", entry!.Name);
            Assert.False(state.Applies((byte)CutsceneRideKind.State, "Bone_East_11", "greymoor_crash",
                "State 3", 2, false, out _)); // not in a cutscene here
            Assert.False(state.Applies((byte)CutsceneRideKind.State, "Mosstown_02", "shrine_silkspear",
                "Look Back", 1, true, out _)); // other room
            Assert.False(state.Applies((byte)CutsceneRideKind.Skip, "Bone_East_11", "", "", 1, true, out _));
            state.EnterScene("Cinematic_Stag_travel");
            Assert.False(state.Applies((byte)CutsceneRideKind.State, "Cinematic_Stag_travel", "bellway_ride",
                "Appear Delay", 1, true, out _));
        }

        [Fact]
        public void SyncState_ShouldFollow_AndPress()
        {
            var state = new CutsceneSyncState();
            state.EnterScene("Mosstown_02");
            var entry = CutsceneCatalog.Find("shrine_silkspear")!;
            Assert.True(state.ShouldFollow(entry, 1, "Look Back", "Idle"));
            var run = state.RunFor(entry);
            run.Entered("Look Back", true);
            Assert.False(state.ShouldFollow(entry, 2, "Look Back", "Bind Ready")); // entered already
            Assert.True(CutsceneSyncState.ShouldPress(CutscenePress.Encode("Bind Ready", "Bind Prompt"), "Bind Ready"));
            Assert.False(CutsceneSyncState.ShouldPress(CutscenePress.Encode("Bind Ready", "Bind Prompt"), "Idle"));
        }
    }
}
