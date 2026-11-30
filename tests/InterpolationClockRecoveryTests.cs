using System;
using System.Collections.Generic;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class InterpolationClockRecoveryTests
    {
        private const double PositionOrigin = 1000000.0;
        private const float Speed = 200f;
        private const float Delay = 0.18f;

        [OneTimeSetUp]
        public void InitializeLogging()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("InterpolationClockRecoveryTests"));
        }

        [Test]
        public void BackwardLocalTime_ReturnToPreviousTimeDoesNotReplayElapsedTime()
        {
            var buffer = WarmBuffer();
            float previousTime = buffer.LastRenderTime;
            double previousPosition = buffer.GetInterpolatedState(2f).PosX;

            buffer.GetInterpolatedState(1.5f);
            var returned = buffer.GetInterpolatedState(2f);

            Assert.AreEqual(previousTime, buffer.LastRenderTime);
            Assert.AreEqual(previousPosition, returned.PosX);
            Assert.AreEqual(0f, buffer.LastRenderClockDelta);

            buffer.AddSample(Sample(2.02f, 2.02f));
            var resumed = buffer.GetInterpolatedState(2.02f);
            Assert.That(resumed.PosX - previousPosition, Is.InRange(2.4, 5.6));
        }

        [Test]
        public void RepeatedPhysicsTime_NewBacklogDoesNotAdvanceUntilNextPhysicsStep()
        {
            var buffer = WarmBuffer();
            float previousTime = buffer.LastRenderTime;
            double previousX = buffer.GetInterpolatedState(2f).PosX;
            buffer.AddSample(Sample(5f, 2f));

            var sameStep = buffer.GetInterpolatedState(2f);
            Assert.AreEqual(previousTime, buffer.LastRenderTime);
            Assert.AreEqual(previousX, sameStep.PosX, 0.00001);
            Assert.AreEqual(0f, buffer.LastRenderClockDelta);

            buffer.GetInterpolatedState(2.02f);
            Assert.IsTrue(buffer.LastRenderClockLargeError);
            Assert.That(buffer.LastRenderTime, Is.GreaterThan(previousTime));
        }

        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        [TestCase(float.NegativeInfinity)]
        public void NonfiniteLocalTime_HoldsWithoutPoisoningFutureRenders(float invalidTime)
        {
            var buffer = WarmBuffer();
            float previousTime = buffer.LastRenderTime;
            double previousPosition = buffer.GetInterpolatedState(2f).PosX;

            var held = buffer.GetInterpolatedState(invalidTime);
            Assert.AreEqual(previousTime, buffer.LastRenderTime);
            Assert.AreEqual(previousPosition, held.PosX);
            Assert.AreEqual(0f, buffer.LastRenderClockDelta);

            buffer.AddSample(Sample(2.02f, 2.02f));
            var resumed = buffer.GetInterpolatedState(2.02f);
            Assert.That(buffer.LastRenderTime, Is.GreaterThan(previousTime));
            Assert.That(resumed.PosX - previousPosition, Is.InRange(2.4, 5.6));
        }

        [TestCase(float.NaN)]
        [TestCase(float.PositiveInfinity)]
        [TestCase(float.NegativeInfinity)]
        public void NonfiniteFirstRender_UsesValidReceiptTimeForBootstrap(float invalidTime)
        {
            var buffer = NewBuffer();
            buffer.AddSample(Sample(8f, 10f));
            var result = buffer.GetInterpolatedState(invalidTime);

            Assert.AreEqual(8f - Delay, buffer.LastRenderTime, 0.00001f);
            Assert.AreEqual(PositionOrigin + Speed * 8, result.PosX);

            buffer.AddSample(Sample(8.04f, 10.04f));
            buffer.GetInterpolatedState(10.04f);
            Assert.That(buffer.LastRenderTime, Is.InRange(7.84f, 7.88f));
        }

        [TestCase(0f)]
        [TestCase(65536f)]
        [TestCase(1048576f)]
        public void LongRunningSenderClock_RetainsSubTimestampPhysicsStepProgress(float remoteEpoch)
        {
            var buffer = NewBuffer();
            double previousX = 0;
            double minStep = double.MaxValue;
            double maxStep = double.MinValue;
            double rateSum = 0;
            for (int i = 0; i <= 3000; i++)
            {
                float now = i * 0.02f;
                if (i % 2 == 0)
                    buffer.AddSample(Sample(remoteEpoch + now, now, remoteEpoch));

                var result = buffer.GetInterpolatedState(now);
                if (i > 2000)
                {
                    double step = result.PosX - previousX;
                    minStep = Math.Min(minStep, step);
                    maxStep = Math.Max(maxStep, step);
                    rateSum += buffer.LastRenderClockRate;
                }
                previousX = result.PosX;
            }

            // A 20 ms physics step at 200 m/s is 4 m. Even a coarse incoming
            // timestamp must not quantize every render to that timestamp's spacing.
            Assert.That(minStep, Is.GreaterThan(3.7));
            Assert.That(maxStep, Is.LessThan(4.3));
            Assert.AreEqual(1.0, rateSum / 1000, 0.01);
        }

        [TestCase(0.8f, 12345)]
        [TestCase(1f, 24680)]
        [TestCase(1.2f, 97531)]
        public void SeededLossJitterAndReordering_KeepMonotonicMotionAndLearnSenderRate(float senderRate, int seed)
        {
            var random = new Random(seed);
            var arrivals = new List<Arrival>();
            for (int i = 0; i <= 2500; i++)
            {
                if (random.NextDouble() < 0.08)
                    continue;
                float sentAt = i * 0.04f;
                double receivedAt = sentAt + 0.03 + random.NextDouble() * 0.08;
                arrivals.Add(new Arrival { At = receivedAt, RemoteTime = sentAt * senderRate });
                if (random.NextDouble() < 0.12)
                    arrivals.Add(new Arrival { At = receivedAt + 0.01, RemoteTime = sentAt * senderRate });
            }
            arrivals.Sort((a, b) => a.At.CompareTo(b.At));

            var buffer = NewBuffer();
            int next = 0;
            float previousTime = float.MinValue;
            double previousX = double.MinValue;
            double rateSum = 0;
            int rateCount = 0;
            for (int frame = 0; frame <= 5000; frame++)
            {
                float now = frame * 0.02f;
                while (next < arrivals.Count && arrivals[next].At <= now)
                {
                    buffer.AddSample(Sample(arrivals[next].RemoteTime, now));
                    next++;
                }
                if (buffer.Count == 0)
                    continue;
                var result = buffer.GetInterpolatedState(now);
                Assert.That(buffer.LastRenderTime, Is.GreaterThanOrEqualTo(previousTime), "frame " + frame);
                Assert.That(result.PosX, Is.GreaterThanOrEqualTo(previousX - 0.00001), "frame " + frame);
                Assert.That(buffer.LastExtrapolationSeconds, Is.InRange(0f, 0.100001f));
                if (now >= 80f)
                {
                    rateSum += buffer.LastRenderClockRate;
                    rateCount++;
                }
                previousTime = buffer.LastRenderTime;
                previousX = result.PosX;
            }

            Assert.That(buffer.DroppedOutOfOrderSamples, Is.GreaterThan(0));
            Assert.AreEqual(senderRate, rateSum / rateCount, 0.015);
            Assert.That(buffer.LastBufferedLeadSeconds, Is.InRange(0.03f, 0.30f));
        }

        [Test]
        public void ReceiveBlackout_ExtrapolationStaysBoundedAndRecoveryCanJump()
        {
            var buffer = NewBuffer();
            double previousX = 0;
            double maxRecoveryStep = 0;
            double rateSum = 0;
            int rateCount = 0;
            for (int frame = 0; frame <= 5000; frame++)
            {
                float now = frame * 0.02f;
                if (frame % 2 == 0 && !(now >= 50f && now < 50.42f))
                    buffer.AddSample(Sample(now, now));
                var result = buffer.GetInterpolatedState(now);
                Assert.That(buffer.LastExtrapolationSeconds, Is.InRange(0f, 0.100001f));
                if (now >= 50f && now <= 51f)
                    maxRecoveryStep = Math.Max(maxRecoveryStep, result.PosX - previousX);
                if (now > 80f)
                {
                    rateSum += buffer.LastRenderClockRate;
                    rateCount++;
                }
                previousX = result.PosX;
            }

            // No data for 420 ms exceeds delay + maximum extrapolation. The
            // missing trajectory cannot be hidden by extending prediction forever.
            Assert.That(maxRecoveryStep, Is.InRange(25.0, 40.0));
            Assert.AreEqual(1.0, rateSum / rateCount, 0.01);
        }

        [Test]
        public void RenderFrameHitch_AdvancesByElapsedPhysicsTimeAndRecovers()
        {
            var buffer = WarmBuffer();
            double before = buffer.GetInterpolatedState(2f).PosX;
            for (int i = 101; i <= 111; i++)
                buffer.AddSample(Sample(i * 0.02f, 2.239f));

            double after = buffer.GetInterpolatedState(2.239f).PosX;
            // At 200 m/s a 239 ms unsampled interval covers 47.8 m. The
            // established 0.6..1.4 clock-rate limits still apply to that interval.
            Assert.That(after - before, Is.InRange(200 * 0.239 * 0.6, 200 * 0.239 * 1.4));
            Assert.That(after - before, Is.GreaterThan(20));

            buffer.AddSample(Sample(2.26f, 2.259f));
            double resumed = buffer.GetInterpolatedState(2.259f).PosX;
            Assert.That(resumed - after, Is.InRange(2.4, 5.6));
        }

        [Test]
        public void InvalidAndOldPackets_DoNotChangeAcceptedHistoryOrClock()
        {
            var buffer = WarmBuffer();
            float previousTime = buffer.LastRenderTime;
            int count = buffer.Count;
            float offset = buffer.ClockOffset;
            var invalid = Sample(3f, 3f);
            invalid.PosX = double.NaN;
            buffer.AddSample(invalid);
            invalid = Sample(3f, 3f);
            invalid.VelX = float.PositiveInfinity;
            buffer.AddSample(invalid);
            invalid = Sample(3f, 3f);
            invalid.RotW = float.NaN;
            buffer.AddSample(invalid);
            invalid = Sample(float.PositiveInfinity, 3f);
            buffer.AddSample(invalid);
            invalid = Sample(3f, float.NaN);
            buffer.AddSample(invalid);
            buffer.AddSample(Sample(2f, 20f));
            buffer.AddSample(Sample(1.5f, 20f));

            buffer.GetInterpolatedState(2f);
            Assert.AreEqual(count, buffer.Count);
            Assert.AreEqual(previousTime, buffer.LastRenderTime);
            Assert.AreEqual(offset, buffer.ClockOffset);
            Assert.AreEqual(5, buffer.DroppedInvalidSamples);
            Assert.AreEqual(2, buffer.DroppedOutOfOrderSamples);
        }

        [Test]
        public void ExplicitClear_AllowsNewClockEpochWithoutOldHistory()
        {
            var buffer = NewBuffer();
            buffer.AddSample(Sample(1048576f, 65536f));
            buffer.GetInterpolatedState(65536f);
            buffer.Clear();

            buffer.AddSample(Sample(1f, 1f));
            var result = buffer.GetInterpolatedState(1f);
            Assert.AreEqual(1f - Delay, buffer.LastRenderTime, 0.00001f);
            Assert.AreEqual(PositionOrigin + Speed, result.PosX);
            Assert.AreEqual(1, buffer.Count);
            Assert.AreEqual(0, buffer.DroppedOutOfOrderSamples);
        }

        [Test]
        public void LargeForwardResynchronization_ReportsActualClockAdvance()
        {
            var buffer = WarmBuffer();
            float previousTime = buffer.LastRenderTime;
            buffer.AddSample(Sample(5f, 5f));
            buffer.GetInterpolatedState(5f);

            Assert.IsTrue(buffer.LastRenderClockLargeError);
            Assert.AreEqual(buffer.LastRenderTime - previousTime, buffer.LastRenderClockDelta, 0.000001f);
            Assert.That(buffer.LastRenderTime, Is.GreaterThan(previousTime));
        }

        private static InterpolationBuffer NewBuffer()
        {
            return new InterpolationBuffer(120, Delay);
        }

        [TestCase(0.6)]
        [TestCase(1.0)]
        public void NetworkStall_DoesNotWindUpRenderRate_OrRushAfterRecovery(double stall)
        {
            // 60 Hz sender, 30 ms latency, 50 Hz physics. No arrivals during the stall,
            // then the held samples land together, as after a real outage.
            var buffer = NewBuffer();
            var arrivals = new List<Arrival>();
            for (int i = 0; i < 60 * 40; i++)
            {
                double sent = i / 60.0, at = sent + 0.03;
                if (at >= 10 && at < 10 + stall) at = 10 + stall;
                arrivals.Add(new Arrival { At = at, RemoteTime = (float)sent });
            }
            int next = 0; double minRate = double.MaxValue, maxRate = 0, nominal = 0, rush = 0; int nominalSamples = 0;
            for (int step = 1; step * 0.02 < 40; step++)
            {
                double now = step * 0.02;
                while (next < arrivals.Count && arrivals[next].At <= now)
                { buffer.AddSample(Sample(arrivals[next].RemoteTime, (float)arrivals[next].At)); next++; }
                if (next == 0) continue;
                buffer.GetInterpolatedState(now);
                double lag = (now - 0.03) - buffer.LastRenderTime;
                if (now >= 2 && now < 9) { nominal += lag; nominalSamples++; }
                if (now >= 10)
                {
                    minRate = Math.Min(minRate, buffer.LastRenderClockRate);
                    maxRate = Math.Max(maxRate, buffer.LastRenderClockRate);
                    if (now >= 10 + stall) rush = Math.Min(rush, lag - nominal / nominalSamples);
                }
            }
            // Before: integrating the stall and its catch-up burst reached ~0.70x then
            // ~1.13x and, after recovery, ran ahead of the normal delay by ~70 ms.
            Assert.That(minRate, Is.GreaterThanOrEqualTo(0.84), "stall slowed the remote aircraft too far");
            Assert.That(maxRate, Is.LessThanOrEqualTo(1.11), "recovery sped the remote aircraft up too far");
            Assert.That(rush, Is.GreaterThan(-0.055), "the aircraft overshot its normal delay after recovery");
        }

        [Test]
        public void HoursOfUptime_RenderClockStepsDoNotInheritFloatGameTimeRounding()
        {
            // Unity float fixedTime has ~2 ms spacing after 4.6 hours.
            const double start = 16600.0;
            var buffer = NewBuffer();
            int sample = 0; double maxStepError = 0;
            for (int step = 0; step < 1000; step++)
            {
                double now = start + step * 0.02;
                while ((start + sample / 60.0 + 0.03) <= now)
                { buffer.AddSample(Sample((float)(start + sample / 60.0), (float)now, (float)start)); sample++; }
                if (sample == 0) continue;
                buffer.GetInterpolatedState(now);
                if (step > 600) maxStepError = Math.Max(maxStepError,
                    Math.Abs(buffer.LastRenderClockDelta - 0.02 * buffer.LastRenderClockRate));
            }
            Assert.That(maxStepError, Is.LessThan(0.0001), "each 20 ms physics step must advance by 20 ms, not by float-rounded time");
        }

        private static InterpolationBuffer WarmBuffer()
        {
            var buffer = NewBuffer();
            for (int i = 0; i <= 100; i++)
            {
                float now = i * 0.02f;
                buffer.AddSample(Sample(now, now));
                buffer.GetInterpolatedState(now);
            }
            return buffer;
        }

        private static InterpolationSample Sample(float remoteTime, float receivedAt, float remoteEpoch = 0f)
        {
            return new InterpolationSample
            {
                PosX = PositionOrigin + ((double)remoteTime - remoteEpoch) * Speed,
                VelX = Speed,
                RotW = 1f,
                RemoteTimestamp = remoteTime,
                LocalReceiveTime = receivedAt
            };
        }

        private struct Arrival
        {
            public double At;
            public float RemoteTime;
        }
    }
}
