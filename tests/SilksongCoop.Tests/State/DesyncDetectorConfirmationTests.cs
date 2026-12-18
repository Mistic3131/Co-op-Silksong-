using System.Collections.Generic;
using SilksongCoop.Core.Events;
using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.State
{
    public class DesyncDetectorConfirmationTests
    {
        [Fact]
        public void DefaultConfirmation_FiresImmediately()
        {
            var bus = new EventBus();
            var detector = new DesyncDetector(bus);
            int events = 0;
            bus.Subscribe<DesyncDetector.DesyncDetectedEvent>(_ => events++);
            uint local = detector.ComputeChecksumValue("a");
            uint remote = detector.ComputeChecksumValue("b");
            detector.Update(10f, local, round: 1);
            Assert.True(detector.OnRemoteChecksumReceived(remote, round: 1, now: 11f));
            Assert.Equal(1, events);
        }

        [Fact]
        public void TwoConfirmations_RequireTwoDistinctMismatchRounds()
        {
            var bus = new EventBus();
            var detector = new DesyncDetector(bus) { MismatchConfirmationsRequired = 2 };
            var events = new List<DesyncDetector.DesyncDetectedEvent>();
            bus.Subscribe<DesyncDetector.DesyncDetectedEvent>(e => events.Add(e));
            uint local = detector.ComputeChecksumValue("local");
            uint remote = detector.ComputeChecksumValue("remote");

            detector.Update(10f, local, round: 50);
            // First mismatch: remembered, not reported.
            Assert.False(detector.OnRemoteChecksumReceived(remote, round: 50, now: 11f));
            Assert.Empty(events);

            // A repeat of the same round must not count twice.
            Assert.False(detector.OnRemoteChecksumReceived(remote, round: 50, now: 11.5f));
            Assert.Empty(events);

            // Next distinct mismatching round confirms.
            detector.Update(12f, local, round: 51);
            Assert.True(detector.OnRemoteChecksumReceived(remote, round: 51, now: 13f));
            var e = Assert.Single(events);
            Assert.Equal(51u, e.Round);
        }

        [Fact]
        public void Confirmation_SurvivesSamplingGapWithinWindow()
        {
            var bus = new EventBus();
            var detector = new DesyncDetector(bus) { MismatchConfirmationsRequired = 3 };
            int events = 0;
            bus.Subscribe<DesyncDetector.DesyncDetectedEvent>(_ => events++);
            uint local = detector.ComputeChecksumValue("local");
            uint remote = detector.ComputeChecksumValue("remote");

            detector.Update(10f, local, round: 100);
            Assert.False(detector.OnRemoteChecksumReceived(remote, round: 100, now: 11f));
            // A stalled frame skips round 101 entirely; 102 is still within the window.
            detector.Update(12f, local, round: 102);
            Assert.False(detector.OnRemoteChecksumReceived(remote, round: 102, now: 13f));
            detector.Update(14f, local, round: 103);
            Assert.True(detector.OnRemoteChecksumReceived(remote, round: 103, now: 15f));
            Assert.Equal(1, events);
        }

        [Fact]
        public void Confirmation_RestartsAfterGapOutsideWindow()
        {
            var bus = new EventBus();
            var detector = new DesyncDetector(bus)
            {
                MismatchConfirmationsRequired = 3,
                MismatchConfirmationWindowRounds = 4
            };
            int events = 0;
            bus.Subscribe<DesyncDetector.DesyncDetectedEvent>(_ => events++);
            uint local = detector.ComputeChecksumValue("local");
            uint remote = detector.ComputeChecksumValue("remote");

            detector.Update(10f, local, round: 10);
            Assert.False(detector.OnRemoteChecksumReceived(remote, round: 10, now: 11f));
            // Round 20 is 10 away — outside the window, so the streak restarts at count 1.
            detector.Update(20f, local, round: 20);
            Assert.False(detector.OnRemoteChecksumReceived(remote, round: 20, now: 21f));
            detector.Update(22f, local, round: 22);
            Assert.False(detector.OnRemoteChecksumReceived(remote, round: 22, now: 23f));
            Assert.Equal(0, events);
        }

        [Fact]
        public void Confirmation_ResetsWhenStateSettles()
        {
            var bus = new EventBus();
            var detector = new DesyncDetector(bus) { MismatchConfirmationsRequired = 2 };
            int events = 0;
            bus.Subscribe<DesyncDetector.DesyncDetectedEvent>(_ => events++);
            uint local = detector.ComputeChecksumValue("local");
            uint remote = detector.ComputeChecksumValue("remote");

            detector.Update(10f, local, round: 1);
            Assert.False(detector.OnRemoteChecksumReceived(remote, round: 1, now: 11f)); // count 1

            // The peers converge before the next sample: the tracker resets.
            detector.Update(12f, local, round: 2);
            Assert.False(detector.OnRemoteChecksumReceived(local, round: 2, now: 13f)); // matches -> reset

            // A fresh mismatch starts over at count 1 and must not fire on its own.
            detector.Update(14f, local, round: 3);
            Assert.False(detector.OnRemoteChecksumReceived(remote, round: 3, now: 15f));
            Assert.Equal(0, events);
        }

        [Fact]
        public void Event_CarriesComparedRound()
        {
            var bus = new EventBus();
            var detector = new DesyncDetector(bus) { MismatchConfirmationsRequired = 2, ReportCooldownSeconds = 0f };
            DesyncDetector.DesyncDetectedEvent? received = null;
            bus.Subscribe<DesyncDetector.DesyncDetectedEvent>(e => received = e);
            uint local = detector.ComputeChecksumValue("local");
            uint remote = detector.ComputeChecksumValue("remote");
            detector.Update(10f, local, round: 7);
            detector.OnRemoteChecksumReceived(remote, round: 7, now: 11f);
            detector.Update(12f, local, round: 8);
            detector.OnRemoteChecksumReceived(remote, round: 8, now: 13f);
            Assert.NotNull(received);
            Assert.Equal((uint)8, received!.Round);
        }
    }
}