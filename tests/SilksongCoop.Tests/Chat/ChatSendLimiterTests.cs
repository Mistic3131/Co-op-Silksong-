using System;
using SilksongCoop.Core.Chat;
using Xunit;

namespace SilksongCoop.Tests.Chat
{
    public class ChatSendLimiterTests
    {
        [Fact]
        public void TrySend_FirstMessage_Allowed()
        {
            var limiter = new ChatSendLimiter();
            Assert.True(limiter.TrySend(0.0));
        }

        [Fact]
        public void TrySend_EnforcesMinInterval()
        {
            var limiter = new ChatSendLimiter();
            Assert.True(limiter.TrySend(10.0));
            Assert.False(limiter.TrySend(10.1));
            Assert.False(limiter.TrySend(10.199));
            Assert.True(limiter.TrySend(10.2));
        }

        [Fact]
        public void TrySend_AllowsBurstOfFiveThenCapsAtFivePerSecond()
        {
            var limiter = new ChatSendLimiter();
            Assert.True(limiter.TrySend(0.0));
            Assert.True(limiter.TrySend(0.2));
            Assert.True(limiter.TrySend(0.4));
            Assert.True(limiter.TrySend(0.6));
            Assert.True(limiter.TrySend(0.8));
            Assert.True(limiter.TrySend(1.0));
            Assert.False(limiter.TrySend(1.1));
            Assert.True(limiter.TrySend(1.2));

            var limiter2 = new ChatSendLimiter();
            var accepted = new System.Collections.Generic.List<double>();
            for (int i = 0; i < 200; i++)
            {
                double t = i * 0.2;
                if (!limiter2.TrySend(t)) continue;
                accepted.Add(t);
                int inWindow = 0;
                foreach (double previous in accepted)
                {
                    if (t - previous < 1.0 - 1e-6) inWindow++;
                }
                Assert.True(inWindow <= ChatSendLimiter.MaxMessagesPerSecond);
            }
            Assert.True(accepted.Count > 100);
        }

        [Fact]
        public void TrySend_LongPause_AllowsImmediately()
        {
            var limiter = new ChatSendLimiter();
            Assert.True(limiter.TrySend(5.0));
            Assert.True(limiter.TrySend(100.0));
        }

        [Fact]
        public void TrySend_ClockGoingBackwards_Resets()
        {
            var limiter = new ChatSendLimiter();
            Assert.True(limiter.TrySend(10.0));
            Assert.True(limiter.TrySend(5.0));
            Assert.False(limiter.TrySend(5.1));
            Assert.True(limiter.TrySend(5.2));
        }

        [Theory]
        [InlineData(double.NaN)]
        [InlineData(double.PositiveInfinity)]
        [InlineData(double.NegativeInfinity)]
        public void TrySend_NonFiniteTimestamp_Rejected(double timestamp)
        {
            var limiter = new ChatSendLimiter();
            Assert.False(limiter.TrySend(timestamp));
        }

        [Fact]
        public void Reset_AllowsImmediateSend()
        {
            var limiter = new ChatSendLimiter();
            Assert.True(limiter.TrySend(0.0));
            Assert.False(limiter.TrySend(0.05));
            limiter.Reset();
            Assert.True(limiter.TrySend(0.05));
        }
    }
}
