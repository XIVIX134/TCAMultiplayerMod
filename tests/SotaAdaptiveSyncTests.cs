using System;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class SotaAdaptiveSyncTests
    {
        [OneTimeSetUp]
        public void InitializeLogging()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("SotaAdaptiveSyncTests"));
        }

        [Test]
        public void AdaptiveDelay_TightensOnCleanLan_AndExpandsUnderWanJitter()
        {
            var buffer = NewSotaBuffer();
            var rng = new Random(4242);
            double cleanDelaySum = 0; int cleanCount = 0;
            double wanDelayMax = 0;
            double recoveredDelay = 0;

            int nextSendIdx = 0;
            for (int tick = 0; tick < 2000; tick++) // 20 seconds at 100 Hz physics
            {
                double now = tick * 0.01;
                bool isWan = now >= 5.0 && now < 12.0;

                // Exact 60 Hz sender (every 16.667 ms)
                while (nextSendIdx / 60.0 <= now + 1e-6)
                {
                    double sent = nextSendIdx / 60.0;
                    nextSendIdx++;
                    if (isWan && rng.NextDouble() < 0.05) continue; // 5% loss
                    double jitter = isWan ? (rng.NextDouble() * 0.050 - 0.025) : 0.0;
                    double oneWay = isWan ? 0.090 + jitter : 0.002;
                    double recv = Math.Max(0.0, sent + oneWay);
                    buffer.AddSample(StraightSample(sent, recv, sent, speed: 150.0));
                }

                if (buffer.Count == 0) continue;
                buffer.GetInterpolatedState(now, now);

                if (now >= 3.0 && now < 5.0) { cleanDelaySum += buffer.LastEffectiveInterpolationDelay; cleanCount++; }
                if (now >= 6.0 && now < 12.0) wanDelayMax = Math.Max(wanDelayMax, buffer.LastEffectiveInterpolationDelay);
                if (now >= 19.5) recoveredDelay = buffer.LastEffectiveInterpolationDelay;
            }

            double cleanMean = cleanDelaySum / cleanCount;
            Assert.That(cleanMean, Is.InRange(0.035, 0.050), "clean 60 Hz LAN delay should tighten near ~38-45 ms");
            Assert.That(wanDelayMax, Is.GreaterThanOrEqualTo(0.090), "WAN jitter + 5% loss must expand adaptive delay");
            Assert.That(recoveredDelay, Is.LessThan(0.060), "adaptive delay should contract smoothly after WAN jitter ends");
        }

        [TestCase(0.002, "LAN")]
        [TestCase(0.090, "180ms_WAN")]
        public void LatencyCompensation_StraightCruise_AlignsNoseToNose(double oneWayLatency, string label)
        {
            var buffer = NewSotaBuffer();
            const double speed = 150.0;
            double maxAlongErr = 0;

            for (int tick = 0; tick < 600; tick++) // 6 seconds at 100 Hz
            {
                double now = tick * 0.01;
                double sent = now - oneWayLatency;
                if (sent >= 0.0 && tick % 2 == 0) // 50 Hz arrival
                    buffer.AddSample(StraightSample(sent, now, sent, speed));

                if (buffer.Count < 2) continue;
                var state = buffer.GetInterpolatedState(now, now);
                if (now >= 2.5)
                {
                    double trueZ = speed * now;
                    maxAlongErr = Math.Max(maxAlongErr, Math.Abs(state.PosZ - trueZ));
                }
            }

            Assert.That(maxAlongErr, Is.LessThan(1.2), $"{label}: nose-to-nose along-track error should be < 1.2 m");
        }

        [Test]
        public void LatencyCompensation_HighGTurn_CurvatureProjectionTracksTrueArc()
        {
            var buffer = NewSotaBuffer();
            const double speed = 150.0;
            const double yawDegPerSec = 12.0; // ~3.2G turn
            double omega = yawDegPerSec * Math.PI / 180.0;
            double radius = speed / omega;
            const double oneWay = 0.090; // 180 ms RTT

            double maxPosErr = 0;
            double maxRotErrDeg = 0;

            for (int tick = 0; tick < 800; tick++) // 8 seconds
            {
                double now = tick * 0.01;
                double sent = now - oneWay;
                if (sent >= 0.0 && tick % 2 == 0)
                    buffer.AddSample(TurnSample(sent, now, sent, speed, omega));

                if (buffer.Count < 3) continue;
                var state = buffer.GetInterpolatedState(now, now);
                if (now >= 3.0)
                {
                    double ang = omega * now;
                    double trueX = radius * (1.0 - Math.Cos(ang));
                    double trueZ = radius * Math.Sin(ang);
                    double err = Math.Sqrt((state.PosX - trueX) * (state.PosX - trueX) + (state.PosZ - trueZ) * (state.PosZ - trueZ));
                    maxPosErr = Math.Max(maxPosErr, err);

                    double half = 0.5 * ang;
                    double dot = Math.Abs(state.RotY * Math.Sin(half) + state.RotW * Math.Cos(half));
                    dot = Math.Min(1.0, dot);
                    double rotErrDeg = 2.0 * Math.Acos(dot) * 180.0 / Math.PI;
                    maxRotErrDeg = Math.Max(maxRotErrDeg, rotErrDeg);
                }
            }

            // Naive linear projection over ~150-200ms in a 12 deg/s turn would overshoot by >4 m and >2.4 deg.
            Assert.That(maxPosErr, Is.LessThan(1.5), "circular-arc projection should track 12 deg/s turn closely even at 180 ms RTT");
            Assert.That(maxRotErrDeg, Is.LessThan(1.0), "angular-velocity rotation projection should keep heading lag < 1 deg");
        }

        [Test]
        public void LatencyCompensation_AbruptBreakTurnReversal_DialsConfidenceAndStaysSmooth()
        {
            var buffer = NewSotaBuffer();
            const double speed = 150.0;
            double omegaRight = 4.0 * Math.PI / 180.0;
            double omegaLeft = -12.0 * Math.PI / 180.0;
            const double oneWay = 0.060;
            const double reversalAt = 3.0;

            // Track ground-truth piecewise circular arc.
            double r1 = speed / omegaRight;
            double a1 = omegaRight * reversalAt;
            double xRev = r1 * (1.0 - Math.Cos(a1));
            double zRev = r1 * Math.Sin(a1);

            double minConfidence = 1.0;
            double maxStepDeviation = 0.0;
            double prevX = 0, prevZ = 0; bool hasPrev = false;

            for (int tick = 0; tick < 700; tick++)
            {
                double now = tick * 0.01;
                double sent = now - oneWay;
                if (sent >= 0.0 && tick % 2 == 0)
                {
                    InterpolationSample s;
                    if (sent <= reversalAt)
                    {
                        s = TurnSample(sent, now, sent, speed, omegaRight);
                    }
                    else
                    {
                        double dt = sent - reversalAt;
                        double ang = a1 + omegaLeft * dt;
                        double r2 = speed / Math.Abs(omegaLeft);
                        // Center of left turn lies to the left of heading a1: (-cos(a1), +sin(a1))
                        double cx = xRev - r2 * Math.Cos(a1);
                        double cz = zRev + r2 * Math.Sin(a1);
                        double px = cx + r2 * Math.Cos(ang);
                        double pz = cz - r2 * Math.Sin(ang);
                        s = new InterpolationSample
                        {
                            PosX = px, PosY = 500.0, PosZ = pz,
                            VelX = (float)(speed * Math.Sin(ang)), VelY = 0f, VelZ = (float)(speed * Math.Cos(ang)),
                            AngVelY = (float)omegaLeft,
                            RotY = (float)Math.Sin(0.5 * ang), RotW = (float)Math.Cos(0.5 * ang),
                            RemoteTimestamp = (float)sent, LocalReceiveTime = (float)now, SourceHostTime = sent
                        };
                    }
                    buffer.AddSample(s);
                }

                if (buffer.Count < 3) continue;
                var state = buffer.GetInterpolatedState(now, now);
                if (now >= reversalAt && now <= reversalAt + 1.0)
                    minConfidence = Math.Min(minConfidence, buffer.LastManeuverConfidence);
                if (hasPrev && now >= 1.0)
                {
                    double step = Math.Sqrt((state.PosX - prevX) * (state.PosX - prevX) + (state.PosZ - prevZ) * (state.PosZ - prevZ));
                    maxStepDeviation = Math.Max(maxStepDeviation, Math.Abs(step - speed * 0.01));
                }
                prevX = state.PosX; prevZ = state.PosZ; hasPrev = true;
            }

            Assert.That(minConfidence, Is.LessThan(0.75), "abrupt +4 -> -12 deg/s reversal should reduce maneuver confidence");
            Assert.That(maxStepDeviation, Is.LessThan(3.5), "residual smoother must prevent single-frame jumps during reversal");
        }

        [Test]
        public void LatencyCompensation_UdpBlackout_FadesFreshnessAndRecoversCleanly()
        {
            var buffer = NewSotaBuffer();
            const double speed = 160.0;
            double leadDuringBlackout = 1.0;
            double maxRecoveredErr = 0.0;

            for (int tick = 0; tick < 1000; tick++) // 10 seconds
            {
                double now = tick * 0.01;
                bool blackout = now >= 3.0 && now < 6.0;
                if (!blackout && tick % 2 == 0)
                    buffer.AddSample(StraightSample(now, now, now, speed));

                if (buffer.Count < 2) continue;
                var state = buffer.GetInterpolatedState(now, now);
                if (now >= 3.6 && now < 5.9)
                    leadDuringBlackout = Math.Min(leadDuringBlackout, buffer.LastLatencyCompensationSeconds);
                if (now >= 8.0)
                    maxRecoveredErr = Math.Max(maxRecoveredErr, Math.Abs(state.PosZ - speed * now));
            }

            Assert.That(leadDuringBlackout, Is.LessThan(0.005), "freshness gate must zero compensation during a UDP blackout");
            Assert.That(maxRecoveredErr, Is.LessThan(1.5), "nose-to-nose compensation must recover cleanly after blackout");
        }

        [Test]
        public void LocalFrameHitch_DoesNotOvershootOrLeaveLagStuckAfterRecovery()
        {
            // Reproduces the 0.96s local GPU/disk frame hitch caught at 00:25-00:31 in video capture.
            var buffer = NewSotaBuffer();
            const double speed = 160.0;
            double maxOvershootDuringHitch = 0;
            double maxPostRecoveryLagSec = 0;

            for (int tick = 0; tick < 1000; tick++)
            {
                double now = tick * 0.01;
                // Simulate a 0.90s local frame freeze between t=4.00 and t=4.90: no FixedUpdate calls run,
                // and buffered packets arrive at the end of the freeze.
                if (now > 4.00 && now < 4.90) continue;

                if (Math.Abs(now - 4.90) < 0.001)
                {
                    // On the very first tick right after the freeze before UDP drain delivers fresh packets,
                    // _renderClock must NOT shoot 0.9s into the future past newestRemoteTime + MaxExtrapolation.
                    var hitchState = buffer.GetInterpolatedState(now, now);
                    double overshoot = buffer.LastRenderTime - 4.00;
                    maxOvershootDuringHitch = Math.Max(maxOvershootDuringHitch, overshoot);
                    // Now packets caught up during the freeze arrive.
                    for (int k = 402; k <= 490; k += 2)
                        buffer.AddSample(StraightSample(k * 0.01, now, k * 0.01, speed));
                    continue;
                }

                if (tick % 2 == 0)
                    buffer.AddSample(StraightSample(now, now, now, speed));

                if (buffer.Count < 2) continue;
                buffer.GetInterpolatedState(now, now);

                // Within 2 seconds after the hitch (t >= 6.9), buffered lead must be back near nominal (~40ms),
                // not stuck at ~280ms slow-motion lag like before.
                if (now >= 6.9)
                    maxPostRecoveryLagSec = Math.Max(maxPostRecoveryLagSec, buffer.LastBufferedLeadSeconds);
            }

            Assert.That(maxOvershootDuringHitch, Is.LessThanOrEqualTo(0.11), "local frame freeze must not push renderClock far into future");
            Assert.That(maxPostRecoveryLagSec, Is.LessThan(0.08), "buffered lag must drain back cleanly after frame hitch");
        }

        private static InterpolationBuffer NewSotaBuffer()
        {
            var b = new InterpolationBuffer(capacity: 120, interpolationDelay: 0.18f);
            b.ConfigureAdaptiveDelay(minDelay: 0.038f, maxDelay: 0.22f, enabled: true);
            b.ConfigureLatencyCompensation(enabled: true, maxLeadSeconds: 0.28f);
            return b;
        }

        private static InterpolationSample StraightSample(double remoteTime, double recvTime, double hostTime, double speed)
        {
            return new InterpolationSample
            {
                PosX = 0.0, PosY = 500.0, PosZ = speed * remoteTime,
                VelX = 0f, VelY = 0f, VelZ = (float)speed,
                RotW = 1f,
                RemoteTimestamp = (float)remoteTime,
                LocalReceiveTime = (float)recvTime,
                SourceHostTime = hostTime
            };
        }

        private static InterpolationSample TurnSample(double remoteTime, double recvTime, double hostTime, double speed, double omega)
        {
            double ang = omega * remoteTime;
            double r = speed / omega;
            return new InterpolationSample
            {
                PosX = r * (1.0 - Math.Cos(ang)),
                PosY = 500.0,
                PosZ = r * Math.Sin(ang),
                VelX = (float)(speed * Math.Sin(ang)),
                VelY = 0f,
                VelZ = (float)(speed * Math.Cos(ang)),
                AngVelY = (float)omega,
                RotY = (float)Math.Sin(0.5 * ang),
                RotW = (float)Math.Cos(0.5 * ang),
                RemoteTimestamp = (float)remoteTime,
                LocalReceiveTime = (float)recvTime,
                SourceHostTime = hostTime
            };
        }
    }
}
