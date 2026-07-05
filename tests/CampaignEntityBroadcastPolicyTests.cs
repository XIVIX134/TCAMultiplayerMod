using NUnit.Framework;
using TCAMultiplayer.Game;

namespace TCAMultiplayer.Tests
{
    /// <summary>
    /// Tests the pure send-cadence policy behind host campaign vehicle
    /// broadcasts (CampaignEntityStateManager.BroadcastHostVehicles):
    ///   - full 10 Hz for movement/rotation/flag transitions/active gunfire,
    ///   - ~5 Hz for engaged-but-not-firing turret aim tracking,
    ///   - ~1 Hz keepalive for idle vehicles.
    /// Despawn/destroyed packets never pass through this policy (they are
    /// always sent, reliably, by the stale-reconciliation loop).
    /// </summary>
    [TestFixture]
    public class CampaignEntityBroadcastPolicyTests
    {
        private const float EngagedInterval = CampaignEntityBroadcastPolicy.EngagedAimSendIntervalSeconds;
        private const float KeepaliveInterval = CampaignEntityBroadcastPolicy.IdleKeepaliveSeconds;

        // ── Tier classification ───────────────────────────────────────────

        [Test]
        public void MovementIsImmediate()
        {
            Assert.AreEqual(CampaignVehicleSendTier.Immediate,
                CampaignEntityBroadcastPolicy.ClassifyVehicleSendTier(
                    moved: true, rotated: false, flagsChanged: false, firing: false, turretEngaged: false));
        }

        [Test]
        public void RotationIsImmediate()
        {
            Assert.AreEqual(CampaignVehicleSendTier.Immediate,
                CampaignEntityBroadcastPolicy.ClassifyVehicleSendTier(
                    moved: false, rotated: true, flagsChanged: false, firing: false, turretEngaged: false));
        }

        [Test]
        public void FlagTransitionIsImmediate()
        {
            // Fire starting or stopping flips the flags byte — must go out at
            // full rate so clients start/stop mirroring gunfire promptly.
            Assert.AreEqual(CampaignVehicleSendTier.Immediate,
                CampaignEntityBroadcastPolicy.ClassifyVehicleSendTier(
                    moved: false, rotated: false, flagsChanged: true, firing: false, turretEngaged: true));
        }

        [Test]
        public void SustainedFiringStaysImmediate()
        {
            // While firing, flags no longer change pass-to-pass — the firing
            // bit itself must keep the full rate (aim tracks a moving target).
            Assert.AreEqual(CampaignVehicleSendTier.Immediate,
                CampaignEntityBroadcastPolicy.ClassifyVehicleSendTier(
                    moved: false, rotated: false, flagsChanged: false, firing: true, turretEngaged: true));
        }

        [Test]
        public void EngagedButNotFiringIsAimTier()
        {
            Assert.AreEqual(CampaignVehicleSendTier.EngagedAim,
                CampaignEntityBroadcastPolicy.ClassifyVehicleSendTier(
                    moved: false, rotated: false, flagsChanged: false, firing: false, turretEngaged: true));
        }

        [Test]
        public void FullyIdleIsKeepaliveTier()
        {
            Assert.AreEqual(CampaignVehicleSendTier.IdleKeepalive,
                CampaignEntityBroadcastPolicy.ClassifyVehicleSendTier(
                    moved: false, rotated: false, flagsChanged: false, firing: false, turretEngaged: false));
        }

        // ── Cadence gating ────────────────────────────────────────────────

        [Test]
        public void ImmediateTierSendsRegardlessOfElapsedTime()
        {
            Assert.IsTrue(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.Immediate, 0f));
            Assert.IsTrue(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.Immediate, 0.01f));
        }

        [Test]
        public void EngagedAimTierThrottlesBelowInterval()
        {
            Assert.IsFalse(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.EngagedAim, 0.10f));
            Assert.IsTrue(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.EngagedAim, EngagedInterval));
            Assert.IsTrue(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.EngagedAim, 0.20f));
        }

        [Test]
        public void IdleTierThrottlesBelowKeepalive()
        {
            Assert.IsFalse(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.IdleKeepalive, 0.10f));
            Assert.IsFalse(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.IdleKeepalive, KeepaliveInterval - 0.05f));
            Assert.IsTrue(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.IdleKeepalive, KeepaliveInterval));
        }

        // ── Cadence simulation over broadcast passes ──────────────────────

        [Test]
        public void EngagedAimSendsEveryOtherPassAtExactTenHz()
        {
            // Ideal 10 Hz passes: engaged-not-firing must settle at every
            // other pass (~5 Hz), never starving and never running full rate.
            int sends = SimulateEngagedPasses(passInterval: 0.1f, passes: 20);
            Assert.AreEqual(10, sends);
        }

        [Test]
        public void EngagedAimStaysNearFiveHzWithFrameQuantizedPasses()
        {
            // Real passes are frame-quantized (e.g. ~0.116 s at 60 FPS with a
            // 0.1 s minimum interval). Cadence must stay every-other-pass.
            int sends = SimulateEngagedPasses(passInterval: 0.116f, passes: 20);
            Assert.AreEqual(10, sends);
        }

        [Test]
        public void EngagedAimNeverStarves()
        {
            // Even with oddly spaced passes the turret aim keeps flowing: no
            // gap between sends may exceed two pass intervals.
            float time = 0f;
            float lastSent = 0f;
            float maxGap = 0f;
            for (int i = 0; i < 50; i++)
            {
                time += (i % 3 == 0) ? 0.13f : 0.1f;
                if (CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                        CampaignVehicleSendTier.EngagedAim, time - lastSent))
                {
                    maxGap = System.Math.Max(maxGap, time - lastSent);
                    lastSent = time;
                }
            }
            Assert.LessOrEqual(maxGap, 0.27f, "engaged turret aim updates must not starve");
        }

        [Test]
        public void TierTransitionsPreserveHysteresis()
        {
            // Idle vehicle whose turret engages mid-keepalive-window: the
            // engaged tier's shorter interval takes over immediately (sends as
            // soon as 0.15 s have elapsed instead of waiting the full 1 s).
            float sinceLastSend = 0.3f; // idle would wait until 1.0
            Assert.IsFalse(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.IdleKeepalive, sinceLastSend));
            Assert.IsTrue(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.EngagedAim, sinceLastSend));

            // Engaged turret going idle (no flag change): drops to keepalive
            // cadence rather than sticking at 5 Hz.
            Assert.IsFalse(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.IdleKeepalive, EngagedInterval));
        }

        private static int SimulateEngagedPasses(float passInterval, int passes)
        {
            float time = 0f;
            float lastSent = 0f; // first pass: long-elapsed, sends immediately
            int sends = 0;
            for (int i = 0; i < passes; i++)
            {
                time += passInterval;
                if (CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                        CampaignVehicleSendTier.EngagedAim, time - lastSent))
                {
                    sends++;
                    lastSent = time;
                }
            }
            return sends;
        }
    }
}
