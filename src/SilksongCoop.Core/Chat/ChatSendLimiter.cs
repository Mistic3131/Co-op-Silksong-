using System;

namespace SilksongCoop.Core.Chat
{
    /// <summary>
    /// Outgoing chat rate limiter: at least <see cref="MinIntervalSeconds"/> between messages
    /// and at most <see cref="MaxMessagesPerSecond"/> messages in any one-second window.
    /// </summary>
    public sealed class ChatSendLimiter
    {
        /// <summary>Minimum delay between two outgoing player messages, seconds.</summary>
        public const double MinIntervalSeconds = 0.2;

        /// <summary>Maximum number of outgoing player messages per rolling second.</summary>
        public const int MaxMessagesPerSecond = 5;

        private const double WindowSeconds = 1.0;
        private const double Tolerance = 1e-6;

        private readonly double[] _timestamps = new double[MaxMessagesPerSecond];
        private int _nextIndex;
        private int _count;
        private double _lastTimestamp = double.NegativeInfinity;

        /// <summary>
        /// Records a send attempt at <paramref name="nowSeconds"/> and returns true when the
        /// message is allowed. Timestamps must use a monotonic clock (for example
        /// <c>Time.unscaledTime</c>); a clock that moves backwards resets the limiter.
        /// </summary>
        public bool TrySend(double nowSeconds)
        {
            if (double.IsNaN(nowSeconds) || double.IsInfinity(nowSeconds)) return false;

            if (_count > 0 && nowSeconds < _lastTimestamp)
            {
                Reset();
            }

            if (_count > 0 && nowSeconds - _lastTimestamp < MinIntervalSeconds - Tolerance)
            {
                return false;
            }

            if (_count == MaxMessagesPerSecond)
            {
                int live = 0;
                for (int i = 0; i < _count; i++)
                {
                    if (nowSeconds - _timestamps[i] < WindowSeconds - Tolerance) live++;
                }
                if (live >= MaxMessagesPerSecond) return false;
            }

            _timestamps[_nextIndex] = nowSeconds;
            _nextIndex = (_nextIndex + 1) % MaxMessagesPerSecond;
            if (_count < MaxMessagesPerSecond) _count++;
            _lastTimestamp = nowSeconds;
            return true;
        }

        /// <summary>Drops all recorded timestamps (used on session start and uninstall).</summary>
        public void Reset()
        {
            Array.Clear(_timestamps, 0, _timestamps.Length);
            _nextIndex = 0;
            _count = 0;
            _lastTimestamp = double.NegativeInfinity;
        }
    }
}
