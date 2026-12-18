using System;
using System.IO;
using SilksongCoop.Core.Progression;
using SilksongCoop.Core.Protocol;
using SilksongCoop.Core.Protocol.Packets;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Regression coverage for the shared Act 1 cutscene fixes: press steps pass packet
    /// validation, a follower's own transitions are not remembered as entered, a leading
    /// run can yield to the host's run, and the follow queue / execution-stack set state
    /// are wired into the Mod.
    /// </summary>
    public class CutsceneSyncRegressionTests
    {
        [Fact]
        public void PressPacket_SeqZeroWithEncodedStep_Validates()
        {
            var press = new CutsceneRidePacket
            {
                Header = new PacketHeader(PacketType.CutsceneRide, 1, 1, 1),
                Kind = (byte)CutsceneRideKind.State,
                Scene = "Bone_East_12",
                Name = "lace_intro",
                State = CutscenePress.Encode("Bind Ready", "Bind Prompt"),
                Seq = 0
            };
            Assert.True(CutscenePress.Decode(press.State) != null);
            Assert.True(CutsceneRidePacket.Validate(press));

            var badPress = press;
            badPress.State = "just a state";
            Assert.False(CutsceneRidePacket.Validate(badPress));

            var controlPress = press;
            controlPress.State = "from\nto";
            Assert.False(CutsceneRidePacket.Validate(controlPress));

            var regularZero = press;
            regularZero.Seq = 0;
            regularZero.State = "Jump Up";
            Assert.False(CutsceneRidePacket.Validate(regularZero));
        }

        [Fact]
        public void PressEncoded_ContainsNoControlCharacters()
        {
            string encoded = CutscenePress.Encode("State A", "State B");
            Assert.DoesNotContain("\n", encoded);
            Assert.DoesNotContain("\r", encoded);
            foreach (char c in encoded)
                Assert.False(char.IsControl(c));
        }

        [Fact]
        public void FollowerLocalTransitions_AreNotRememberedOrTold()
        {
            var run = new CutsceneRun(new[] { "Start" }, new[] { "Skip" });
            Assert.True(run.Follows(1, "Start", "Idle"));
            run.Entered("Start", true); // start by a follow: this game does not lead
            Assert.False(run.Leads);

            // A local transition of a followed run is this game's own: not told, not entered.
            Assert.False(run.Entered("Middle", false));
            Assert.Equal((ushort)0, run.Sent);

            // As the state was not remembered, the partner's later report of it still applies.
            Assert.True(run.Follows(2, "Middle", "Start"));
        }

        [Fact]
        public void LeadingRun_YieldsToHostRun_AndFollowsHostStates()
        {
            var run = new CutsceneRun(new[] { "Start" });
            Assert.True(run.Entered("Start", false));
            Assert.True(run.Leads);
            Assert.True(run.Entered("Middle", false));
            Assert.Equal((ushort)2, run.Sent);
            Assert.False(run.Follows(1, "Middle", "Start")); // own leading run ignores followers

            run.Yield();
            Assert.False(run.Leads);
            Assert.True(run.Started);

            // After the yield the host's state (even one this game already passed) applies.
            Assert.True(run.Follows(1, "Middle", "Start"));
        }

        [Fact]
        public void ReleaseState_IsNotBlockedBySkipList()
        {
            var entry = CutsceneCatalog.Find("bay_town_assault_outro")!;
            var run = new CutsceneRun(entry);
            Assert.False(run.Follows(1, "End", "Idle")); // End is listed in skip: Follows refuses it
            run.Entered("Bay Outro 1", true);
            run.Reset(); // the follower applies release/cancel separately and resets the run
            Assert.False(run.Started);
            Assert.Equal("End", entry.Release);
        }

        [Fact]
        public void ModWiresPendingQueuePressRetryAndExecutionStack()
        {
            string follower = ReadRepoFile("src/SilksongCoop.Mod/State/CutsceneFollower.cs");
            Assert.Contains("public readonly List<(ushort Seq, string State, bool FromHost)> Pending =", follower);
            Assert.Contains("private static void PumpPending(Watched w)", follower);
            Assert.Contains("internal static void EnsureActiveScene()", follower);
            Assert.Contains("public static void Follow(CutsceneEntry entry, ushort seq, string state, bool fromHost = false)", follower);
            Assert.Contains("if (fromHost && w.Run.Leads)", follower);
            Assert.Contains("PendingPresses", follower);
            Assert.Contains("FsmExecutionStack.PushFsm(fsm.Fsm);", follower);
            Assert.Contains("fsm.Fsm.UpdateStateChanges();", follower);
            Assert.Contains("FsmExecutionStack.PopFsm();", follower);
            Assert.Contains("BindingFlags.Instance | BindingFlags.IgnoreCase", follower);

            string sync = ReadRepoFile("src/SilksongCoop.Mod/State/CutsceneSync.cs");
            Assert.Contains("CutsceneFollower.Follow(entry, packet.Seq, packet.State, FromHost(peer));", sync);
            Assert.Contains("CutsceneFollower.Press(entry, pressedFsm, step);", sync);

            string run = ReadRepoFile("src/SilksongCoop.Core/Progression/CutsceneRun.cs");
            Assert.Contains("public void Yield()", run);
        }

        [Fact]
        public void LateJoinTeleport_IsWiredAndLocalised()
        {
            string file = ReadRepoFile("src/SilksongCoop.Mod/State/LateJoinTeleport.cs");
            Assert.Contains("internal static class LateJoinTeleport", file);
            Assert.Contains("public static void Tick()", file);
            Assert.Contains("IsOpeningScene(scene)", file);
            Assert.Contains("Opening_Sequence", file);
            Assert.Contains("prober.TryFindSafeGround(hostX, hostY, out float safeX, out float safeY)", file);
            Assert.Contains("if (!hero.acceptingInput || hero.controlReqlinquished) return;", file);
            Assert.Contains("spawner.IsRemoteInSameScene(host)", file);
            Assert.Contains("Loc.T(\"Moved to the host\")", file);

            string plugin = ReadRepoFile("src/SilksongCoop.Mod/SilksongCoopPlugin.cs");
            Assert.Contains("SilksongCoop.Mod.State.LateJoinTeleport.Tick();", plugin);
            Assert.Contains("internal bool IsSaveReady", plugin);
        }

        [Fact]
        public void StoryProgressionFlags_AreAllowedAtHandshake()
        {
            foreach (string flag in new[]
                     {
                         "enteredTutorialFirstTime", "crashedIntoGreymoor", "bellShrineBoneForest",
                         "completedMemory_beast", "visitedFleatopia", "act2Started"
                     })
            {
                Assert.True(SharedDialogueFlagPolicy.IsAllowed(flag), flag);
            }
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
