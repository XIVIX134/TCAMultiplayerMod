using System;

namespace TCAMultiplayer.Sync
{
    // Receipt for one existing world view, not a second copy of world state.
    // Only an adapter's successful native readback establishes verification.
    internal sealed class NativeApplicationState
    {
        internal const double AuditInterval = 1, RetryInterval = .1;
        internal uint VerifiedVersion { get; private set; }
        internal uint LastAttemptVersion { get; private set; }
        internal double VerifiedAt { get; private set; } = -1;
        internal double FailureSince { get; private set; } = -1;
        internal double NextAttemptAt { get; private set; }
        internal bool Deferred { get; private set; }
        internal bool Pending { get; private set; } = true;
        internal int Checks { get; private set; }
        internal int Mismatches { get; private set; }
        internal int Repairs { get; private set; }
        private bool _repairPending;

        internal bool IsVerified(uint version) => !Pending && !Deferred && version != 0 && VerifiedVersion == version;

        internal void Invalidate()
        {
            VerifiedVersion = 0; Pending = true; Deferred = false;
            LastAttemptVersion = 0; NextAttemptAt = 0;
        }

        internal bool ShouldAttempt(uint version, double now)
        {
            if (version == 0 || double.IsNaN(now) || double.IsInfinity(now) || now < 0) return false;
            if (LastAttemptVersion == 0) return true;
            if (Pending || Deferred) return now >= NextAttemptAt;
            return version != LastAttemptVersion || now >= NextAttemptAt;
        }

        internal void Complete(uint version, bool verified, bool deferred, bool mismatch, double now)
        {
            if (version == 0 || double.IsNaN(now) || double.IsInfinity(now) || now < 0)
                throw new ArgumentOutOfRangeException(nameof(now));
            Checks++;
            LastAttemptVersion = version;
            if (mismatch && !_repairPending) { Mismatches++; _repairPending = true; }
            Deferred = deferred;
            Pending = !verified || deferred;
            if (!Pending)
            {
                VerifiedVersion = version; VerifiedAt = now; FailureSince = -1;
                NextAttemptAt = now + AuditInterval;
                if (_repairPending) { Repairs++; _repairPending = false; }
            }
            else
            {
                VerifiedVersion = 0;
                NextAttemptAt = now + RetryInterval;
                if (deferred) FailureSince = -1;
                else if (FailureSince < 0) FailureSince = now;
            }
        }
    }
}
