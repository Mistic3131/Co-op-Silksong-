using SilksongCoop.Core.State;
using Xunit;

namespace SilksongCoop.Tests.State
{
    public class HostAutoSaveScheduleTests
    {
        private const double Interval = 300.0; // 5 minutes

        [Fact]
        public void PeriodicSave_NotDueBeforeInterval()
        {
            Assert.False(HostAutoSaveSchedule.ShouldRequest(
                enabled: true, intervalSeconds: Interval, now: 100 + 299, lastSaveAt: 100,
                lastWorldChangeAt: 0, pendingSince: 0, saving: false, friendsPresent: true, inControl: true));
        }

        [Fact]
        public void PeriodicSave_DueAtInterval()
        {
            Assert.True(HostAutoSaveSchedule.ShouldRequest(
                enabled: true, intervalSeconds: Interval, now: 100 + 300, lastSaveAt: 100,
                lastWorldChangeAt: 0, pendingSince: 0, saving: false, friendsPresent: true, inControl: true));
        }

        [Fact]
        public void PeriodicSave_DisabledWhenMinutesZero()
        {
            Assert.False(HostAutoSaveSchedule.ShouldRequest(
                enabled: false, intervalSeconds: 0, now: 1000, lastSaveAt: 100,
                lastWorldChangeAt: 0, pendingSince: 0, saving: false, friendsPresent: true, inControl: true));
        }

        [Fact]
        public void PeriodicSave_RequiresFriends()
        {
            Assert.False(HostAutoSaveSchedule.ShouldRequest(
                enabled: true, intervalSeconds: Interval, now: 1000, lastSaveAt: 100,
                lastWorldChangeAt: 0, pendingSince: 0, saving: false, friendsPresent: false, inControl: true));
        }

        [Fact]
        public void PeriodicSave_WaitsForHeroInControl()
        {
            Assert.False(HostAutoSaveSchedule.ShouldRequest(
                enabled: true, intervalSeconds: Interval, now: 1000, lastSaveAt: 100,
                lastWorldChangeAt: 0, pendingSince: 0, saving: false, friendsPresent: true, inControl: false));
        }

        [Fact]
        public void PeriodicSave_WaitsWhileSaving()
        {
            Assert.False(HostAutoSaveSchedule.ShouldRequest(
                enabled: true, intervalSeconds: Interval, now: 1000, lastSaveAt: 100,
                lastWorldChangeAt: 0, pendingSince: 0, saving: true, friendsPresent: true, inControl: true));
        }

        [Fact]
        public void PeriodicSave_WaitsForWorldChangeToSettle()
        {
            Assert.False(HostAutoSaveSchedule.ShouldRequest(
                enabled: true, intervalSeconds: Interval, now: 1000, lastSaveAt: 100,
                lastWorldChangeAt: 999, pendingSince: 0, saving: false, friendsPresent: true, inControl: true));

            Assert.True(HostAutoSaveSchedule.ShouldRequest(
                enabled: true, intervalSeconds: Interval, now: 1000, lastSaveAt: 100,
                lastWorldChangeAt: 1000 - HostAutoSaveSchedule.SettleSeconds,
                pendingSince: 0, saving: false, friendsPresent: true, inControl: true));
        }

        [Fact]
        public void PeerLeft_SavesWithoutWaitingForInterval()
        {
            // A peer leaves 10 seconds after the last save: minimum gap not yet passed, so it waits.
            Assert.False(HostAutoSaveSchedule.ShouldRequest(
                enabled: true, intervalSeconds: Interval, now: 110, lastSaveAt: 100,
                lastWorldChangeAt: 0, pendingSince: 110, saving: false, friendsPresent: false, inControl: true));

            // Once the minimum gap is over it saves, even with no friends left and interval not reached.
            Assert.True(HostAutoSaveSchedule.ShouldRequest(
                enabled: true, intervalSeconds: Interval, now: 130, lastSaveAt: 100,
                lastWorldChangeAt: 0, pendingSince: 110, saving: false, friendsPresent: false, inControl: true));
        }

        [Fact]
        public void PeerLeft_SavesEvenWhenPeriodicIsDisabled()
        {
            Assert.True(HostAutoSaveSchedule.ShouldRequest(
                enabled: false, intervalSeconds: 0, now: 200, lastSaveAt: 100,
                lastWorldChangeAt: 0, pendingSince: 190, saving: false, friendsPresent: false, inControl: true));
        }

        [Fact]
        public void PeerLeft_PendingExpiresWhileHeroIsNeverInControl()
        {
            Assert.False(HostAutoSaveSchedule.ShouldRequest(
                enabled: false, intervalSeconds: 0, now: 110 + HostAutoSaveSchedule.MaxPendingSeconds + 1,
                lastSaveAt: 100, lastWorldChangeAt: 0, pendingSince: 110, saving: false,
                friendsPresent: false, inControl: true));

            Assert.True(HostAutoSaveSchedule.PendingExpired(
                110 + HostAutoSaveSchedule.MaxPendingSeconds + 1, 110));
            Assert.False(HostAutoSaveSchedule.PendingExpired(110 + 10, 110));
            Assert.False(HostAutoSaveSchedule.PendingExpired(500, 0));
        }

        [Fact]
        public void FirstPeriodicSave_DoesNotFireImmediately()
        {
            Assert.False(HostAutoSaveSchedule.ShouldRequest(
                enabled: true, intervalSeconds: Interval, now: 50, lastSaveAt: 50,
                lastWorldChangeAt: 0, pendingSince: 0, saving: false, friendsPresent: true, inControl: true));
        }

        [Fact]
        public void GuestPostSessionSave_FiresOnceHeroIsInControl()
        {
            Assert.True(HostAutoSaveSchedule.ShouldSaveGuestAfterSession(
                now: 110, pendingSince: 100, saving: false, sameLoadedSave: true, inControl: true));
        }

        [Fact]
        public void GuestPostSessionSave_WaitsForHeroInControl()
        {
            Assert.False(HostAutoSaveSchedule.ShouldSaveGuestAfterSession(
                now: 110, pendingSince: 100, saving: false, sameLoadedSave: true, inControl: false));
        }

        [Fact]
        public void GuestPostSessionSave_RequiresSameLoadedSaveAndNoSaveInFlight()
        {
            Assert.False(HostAutoSaveSchedule.ShouldSaveGuestAfterSession(
                now: 110, pendingSince: 100, saving: false, sameLoadedSave: false, inControl: true));
            Assert.False(HostAutoSaveSchedule.ShouldSaveGuestAfterSession(
                now: 110, pendingSince: 100, saving: true, sameLoadedSave: true, inControl: true));
            Assert.False(HostAutoSaveSchedule.ShouldSaveGuestAfterSession(
                now: 110, pendingSince: 0, saving: false, sameLoadedSave: true, inControl: true));
        }

        [Fact]
        public void GuestPostSessionSave_ExpiresWhileHeroIsNeverInControl()
        {
            double expiredAt = 100 + HostAutoSaveSchedule.MaxPendingSeconds + 1;
            Assert.False(HostAutoSaveSchedule.ShouldSaveGuestAfterSession(
                now: expiredAt, pendingSince: 100, saving: false, sameLoadedSave: true, inControl: true));
            Assert.True(HostAutoSaveSchedule.PendingExpired(expiredAt, 100));
            Assert.True(HostAutoSaveSchedule.ShouldSaveGuestAfterSession(
                now: 100 + HostAutoSaveSchedule.MaxPendingSeconds, pendingSince: 100,
                saving: false, sameLoadedSave: true, inControl: true));
        }

        [Fact]
        public void IntervalMinutes_Conversion()
        {
            Assert.Equal(0.0, HostAutoSaveSchedule.IntervalSecondsFromMinutes(0));
            Assert.Equal(0.0, HostAutoSaveSchedule.IntervalSecondsFromMinutes(-3));
            Assert.Equal(300.0, HostAutoSaveSchedule.IntervalSecondsFromMinutes(5));
            Assert.Equal(1440 * 60.0, HostAutoSaveSchedule.IntervalSecondsFromMinutes(int.MaxValue));
        }
    }
}
