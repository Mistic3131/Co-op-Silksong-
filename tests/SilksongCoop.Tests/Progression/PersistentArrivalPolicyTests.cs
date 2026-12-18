using System;
using System.Collections.Generic;
using System.IO;
using SilksongCoop.Core.Progression;
using Xunit;

namespace SilksongCoop.Tests
{
    /// <summary>
    /// Arrival rules for persistent world values ported from Silkbound (Dahshan228/silkbound,
    /// PersistentApply / LeverHit): a lever value arriving live plays the lever's own hit, a
    /// gate value is left to its own lever, a StateChangeSequence plays its states forward and
    /// a saved object whose FSM only checks Activated on load is sent along its done event.
    /// </summary>
    public class PersistentArrivalPolicyTests
    {
        [Theory]
        [InlineData(false, false, LeverArrival.Load)]
        [InlineData(false, true, LeverArrival.Load)]
        [InlineData(true, false, LeverArrival.Hit)]
        [InlineData(true, true, LeverArrival.Nothing)]
        public void ForLever_PlaysHitOnlyWhenArrivingForLeverThatIsOff(bool arriving, bool activated, LeverArrival expected)
        {
            Assert.Equal(expected, PersistentArrivalPolicy.ForLever(arriving, activated));
        }

        [Theory]
        [InlineData(false, false, false)]
        [InlineData(false, true, false)]
        [InlineData(true, false, false)]
        [InlineData(true, true, true)]
        public void LeftToItsLever_OnlyWhenArrivingAndLeverOn(bool arriving, bool leverOn, bool expected)
        {
            Assert.Equal(expected, PersistentArrivalPolicy.LeftToItsLever(arriving, leverOn));
        }

        [Theory]
        [InlineData(2, 1, false, SequenceArrival.Load)]
        [InlineData(2, 1, true, SequenceArrival.Play)]
        [InlineData(1, 1, true, SequenceArrival.Nothing)]
        [InlineData(0, 1, true, SequenceArrival.Nothing)]
        [InlineData(0, -1, true, SequenceArrival.Play)]
        [InlineData(0, -1, false, SequenceArrival.Load)]
        public void ForSequence_PlaysForwardOnlyForLiveSequenceBehindValue(int arriving, int current, bool live, SequenceArrival expected)
        {
            Assert.Equal(expected, PersistentArrivalPolicy.ForSequence(arriving, current, live));
        }

        private static PersistentFsmState State(string name, string? doneEvent, params (string Event, string To)[] transitions)
        {
            var map = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (ev, to) in transitions) map[ev] = to;
            return new PersistentFsmState(name, doneEvent, map);
        }

        [Fact]
        public void DoneState_SendsWaitingFsmAlongActivatedCheckToDoneState()
        {
            var states = new List<PersistentFsmState>
            {
                State("Check Activated", "TAKEN", ("FINISHED", "Waiting"), ("TAKEN", "Taken")),
                State("Waiting", null, ("TAKEN", "Taken")),
                State("Taken", null)
            };

            Assert.Equal("Taken", PersistentArrivalPolicy.DoneState("Waiting", states));
        }

        [Fact]
        public void DoneState_LeavesBusyFsmAlone()
        {
            var states = new List<PersistentFsmState>
            {
                State("Check Activated", "TAKEN", ("FINISHED", "Waiting"), ("TAKEN", "Taken")),
                State("Waiting", null),
                State("Taken", null),
                State("Being Taken", null, ("FINISHED", "Taken"))
            };

            Assert.Null(PersistentArrivalPolicy.DoneState("Being Taken", states));
            Assert.Null(PersistentArrivalPolicy.DoneState("Check Activated", states));
            Assert.Null(PersistentArrivalPolicy.DoneState("Taken", states));
        }

        [Fact]
        public void DoneState_RequiresWaitingDestinationOfFinishedAndDoneTransition()
        {
            var noFinished = new List<PersistentFsmState>
            {
                State("Check Activated", "TAKEN", ("TAKEN", "Taken")),
                State("Waiting", null)
            };
            Assert.Null(PersistentArrivalPolicy.DoneState("Waiting", noFinished));

            var finishedElsewhere = new List<PersistentFsmState>
            {
                State("Check Activated", "TAKEN", ("FINISHED", "Other"), ("TAKEN", "Taken")),
                State("Waiting", null)
            };
            Assert.Null(PersistentArrivalPolicy.DoneState("Waiting", finishedElsewhere));

            var noDoneTransition = new List<PersistentFsmState>
            {
                State("Check Activated", "TAKEN", ("FINISHED", "Waiting")),
                State("Waiting", null)
            };
            Assert.Null(PersistentArrivalPolicy.DoneState("Waiting", noDoneTransition));
        }

        [Fact]
        public void DoneState_IgnoresStatesWithoutCheckAndNullInputs()
        {
            var states = new List<PersistentFsmState>
            {
                State("Waiting", null, ("FINISHED", "Waiting")),
                State("Check Activated", "TAKEN", ("FINISHED", "Waiting"), ("TAKEN", "Taken"))
            };

            Assert.Equal("Taken", PersistentArrivalPolicy.DoneState("Waiting", states));
            Assert.Null(PersistentArrivalPolicy.DoneState(null, states));
            Assert.Null(PersistentArrivalPolicy.DoneState(string.Empty, states));
            Assert.Null(PersistentArrivalPolicy.DoneState("Waiting", null));
        }

        [Fact]
        public void DoneState_EventNamesAreCaseSensitive()
        {
            var states = new List<PersistentFsmState>
            {
                State("Check Activated", "ACTIVATED", ("FINISHED", "Waiting"), ("ACTIVATED", "Done")),
                State("Waiting", null),
                State("Done", null)
            };

            Assert.Equal("Done", PersistentArrivalPolicy.DoneState("Waiting", states));

            var lowercase = new List<PersistentFsmState>
            {
                State("Check Activated", "ACTIVATED", ("finished", "Waiting"), ("ACTIVATED", "Done")),
                State("Waiting", null),
                State("Done", null)
            };
            Assert.Null(PersistentArrivalPolicy.DoneState("Waiting", lowercase));
        }

        [Fact]
        public void ArrivalRules_AreWiredIntoThePersistentApplyPath()
        {
            string world = ReadRepoFile("src/SilksongCoop.Mod/State/EnemySyncController.World.cs");
            Assert.Contains("if (value && TryApplyArrivedLeverValue(item))", world);
            Assert.Contains("if (value && IsGateLeftToItsLever(item))", world);
            Assert.Contains("if (value) ScheduleDoneFsmCheck(item);", world);
            Assert.Contains("var sequence = item.GetComponent<StateChangeSequence>();", world);
            Assert.Contains("PersistentArrivalPolicy.ForSequence(packet.Value, currentState, sequence.isActiveAndEnabled)", world);
            Assert.Contains("TryPlayStateChangeSequence(item, sequence, packet.Value)", world);
            Assert.Contains("PersistentArrivalPolicy.ForLever(arriving: true, activated)", world);
            Assert.Contains("PersistentArrivalPolicy.LeftToItsLever(arriving: true, leverOn: true)", world);
            Assert.Contains("PersistentArrivalPolicy.DoneState(entry.Fsm.ActiveStateName, states)", world);
            Assert.Contains("CutsceneFollower.SetStateSafe(entry.Fsm, done);", world);
            Assert.Contains("StateChangeSequenceSetStateMethod.Invoke(sequence, new object[] { value });", world);

            string controller = ReadRepoFile("src/SilksongCoop.Mod/State/EnemySyncController.cs");
            Assert.Contains("PumpPendingDoneFsms();", controller);
            Assert.Contains("_pendingDoneFsm.Clear();", controller);

            Assert.True(File.Exists(FindRepoFile("src/SilksongCoop.Core/Progression/PersistentArrivalPolicy.cs")));
        }

        private static string FindRepoFile(string relativePath)
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(Path.Combine(directory.FullName, "SilksongCoop.sln")))
                    return Path.Combine(directory.FullName, relativePath.Replace('/', Path.DirectorySeparatorChar));
                directory = directory.Parent;
            }
            throw new InvalidOperationException("Could not find repository root.");
        }

        private static string ReadRepoFile(string relativePath)
        {
            string fullPath = FindRepoFile(relativePath);
            Assert.True(File.Exists(fullPath), $"Expected file at {fullPath}");
            return File.ReadAllText(fullPath);
        }
    }
}
