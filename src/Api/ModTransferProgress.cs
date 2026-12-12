using System;

namespace TCAMultiplayer.Api
{
    public enum ModTransferStage { Idle, Checking, Downloading, Verifying, Prepared, Cancelled, Failed }

    /// <summary>Local download counters. EncodedBytes excludes network headers and retransmits.</summary>
    public readonly struct ModTransferProgress
    {
        public readonly ModTransferStage Stage;
        public readonly long CompletedBytes, TotalBytes, EncodedBytes;
        public readonly double BytesPerSecond;
        public double? SecondsRemaining => Stage == ModTransferStage.Downloading && BytesPerSecond > 0
            ? Math.Max(0, TotalBytes - CompletedBytes) / BytesPerSecond : (double?)null;

        internal ModTransferProgress(ModTransferStage stage, long completed, long total, long encoded, double rate)
        { Stage = stage; CompletedBytes = completed; TotalBytes = total; EncodedBytes = encoded; BytesPerSecond = rate; }
    }
}
