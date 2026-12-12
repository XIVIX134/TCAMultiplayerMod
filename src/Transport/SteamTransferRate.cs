using System;

namespace TCAMultiplayer.Transport
{
    // One instance per physical connection. Only count bytes that left both
    // native queues. A quiet interval is not evidence of a slow link.
    internal sealed class SteamTransferRate
    {
        internal int BytesPerSecond { get; private set; } = SteamSocketsNetwork.SendRateInitialBytesPerSec;
        internal int BufferBytes { get; private set; } = SteamSocketsNetwork.SendRateInitialBytesPerSec / 2;
        private long _lastSample, _lastDelivered, _nextProbe;
        private bool _hadBacklog;
        private double _peak;

        internal SteamTransferRate(long now) { _lastSample = now; }

        internal bool Observe(long now, long submitted, int pending, int unacked, int pingMs, float quality)
        {
            long elapsed = now - _lastSample;
            if (elapsed < 180) return false;
            long queued = Math.Max(0L, pending) + Math.Max(0L, unacked);
            long delivered = Math.Max(_lastDelivered, submitted - queued);
            double measured = (delivered - _lastDelivered) * 1000d / elapsed;
            bool busy = queued >= 256 * 1024 || pending >= 128 * 1024;
            bool sustained = busy && _hadBacklog;
            _lastSample = now;
            _lastDelivered = delivered;
            _hadBacklog = busy;
            if (!sustained && measured < BytesPerSecond * 0.90) return false;

            double rtt = Math.Max(20, Math.Min(pingMs, 1000)) * 0.001;
            double rate = BytesPerSecond;
            _peak = Math.Max(measured, _peak * 0.85 + measured * 0.15);
            if ((quality > 0 && quality < 0.92) || unacked > Math.Max(512 * 1024, Math.Max(rate, measured) * rtt * 2.5))
            {
                rate = Math.Min(rate * 0.72, Math.Max(measured * 0.95, _peak * 0.8));
                _nextProbe = now + 1500;
            }
            else if (sustained && measured < rate * 0.76)
            {
                rate = Math.Min(rate * 0.85, Math.Max(measured * 1.05, _peak * 0.94));
                _nextProbe = now + 800;
            }
            else if (now >= _nextProbe && measured >= rate * 0.82 && (quality <= 0 || quality >= 0.95))
            {
                rate = Math.Min(measured * 1.23, Math.Max(rate * 1.22, measured * 1.18));
                _nextProbe = now + 180;
            }
            int next = (int)Math.Max(SteamSocketsNetwork.SendRateMinFloorBytesPerSec,
                Math.Min(SteamSocketsNetwork.SendRateMaxBytesPerSec, rate));
            // Cover a round trip plus scheduling and disk jitter, leaving at
            // least 4 MiB of the native queue for non-transfer traffic.
            BufferBytes = (int)Math.Max(512 * 1024, Math.Min(12 * 1024 * 1024, next * (rtt + .16)));
            if (next == BytesPerSecond) return false;
            BytesPerSecond = next;
            return true;
        }
    }
}
