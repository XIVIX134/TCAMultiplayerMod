using System;

namespace TCAMultiplayer.Compatibility
{
    // Datagram reliability counts individual fragments. Keep a few of the 32
    // per-peer reassembly slots free for other traffic. At the default MTU a
    // full chunk costs about 49 datagrams, sent in one call.
    internal sealed class ModTransferWindow
    {
        internal const int MaxUdpRanges = 28;
        internal const int MaxSteamRanges = 224;
        internal const int MaxUdpBurst = 160;
        internal int DatagramLimit { get; private set; } = 196;
        private int _atEnd;
        private float _bestRtt, _nextAdjustment, _lastDrain;

        internal void Observe(int pending, float rttMs, float now)
        {
            if (rttMs > 0 && (_bestRtt == 0 || rttMs < _bestRtt)) _bestRtt = rttMs;
            int drained = _atEnd - pending;
            if (drained > 0 || _atEnd == 0) _lastDrain = now;
            if (now < _nextAdjustment) return;
            bool delayed = _bestRtt > 0 && rttMs > _bestRtt * 1.6f + 45;
            bool stalled = pending > 0 && now - _lastDrain > Math.Max(.4f, _bestRtt * .003f);
            if (delayed || stalled)
            {
                DatagramLimit = Math.Max(48, DatagramLimit / 2);
                _nextAdjustment = now + Math.Max(.25f, rttMs * .002f);
            }
            else if (drained > 0)
                DatagramLimit = Math.Min(1152, DatagramLimit + drained);
        }

        internal void EndFrame(int pending) => _atEnd = pending;

        internal static int RequestCount(bool steam, double bytesPerSecond, float rttMs)
        {
            if (!steam) return MaxUdpRanges;
            if (bytesPerSecond <= 0) return 160;
            double seconds = Math.Max(.4, Math.Min(2, rttMs * .002 + .2));
            return (int)Math.Min(MaxSteamRanges, Math.Max(16, Math.Ceiling(
                bytesPerSecond * seconds / ModProfileManifest.ChunkBytes) + 8));
        }
    }
}
