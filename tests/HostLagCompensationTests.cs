using System;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class HostLagCompensationTests
    {
        [Test]
        public void PoseHistory_InterpolatesPositionVelocityAndRotationAcrossRingWrap()
        {
            var history = new AircraftPoseHistory();
            // Write 70 samples (> CapacityPerActor=48) to exercise circular wraparound at high absolute coordinates.
            for (int i = 0; i < 70; i++)
            {
                double t = 10.0 + i * 0.02;
                double x = 50000.0 + i * 4.0; // 200 m/s along +X
                history.Record(101, life: 1, t, x, 1200.0, -30000.0, 0f, 0f, 0f, 1f, 200f, 0f, 0f);
            }

            // Query halfway between sample 60 (t=11.20, x=50240) and sample 61 (t=11.22, x=50244).
            Assert.IsTrue(history.TrySample(101, life: 1, 11.21, out var sample));
            Assert.AreEqual(50242.0, sample.PosX, 1e-4);
            Assert.AreEqual(1200.0, sample.PosY, 1e-4);
            Assert.AreEqual(-30000.0, sample.PosZ, 1e-4);
            Assert.AreEqual(200f, sample.VelX, 1e-3f);
            Assert.AreEqual(1f, sample.RotW, 1e-4f);
        }

        [Test]
        public void PoseHistory_ResetsOnLifeChange_NeverInterpolatesAcrossRespawn()
        {
            var history = new AircraftPoseHistory();
            history.Record(101, life: 1, 10.0, 0, 500, 0, 0, 0, 0, 1, 150, 0, 0);
            history.Record(101, life: 1, 10.1, 15, 500, 0, 0, 0, 0, 1, 150, 0, 0);

            // Respawn with life=2 far away at x=5000.
            history.Record(101, life: 2, 10.2, 5000, 600, 0, 0, 0, 0, 1, 100, 0, 0);

            // Old life queries must fail cleanly.
            Assert.IsFalse(history.TrySample(101, life: 1, 10.05, out _));
            // New life queries clamp to life 2's spawn pose rather than interpolating from x=15.
            Assert.IsTrue(history.TrySample(101, life: 2, 10.15, out var sample));
            Assert.AreEqual(5000.0, sample.PosX, 1e-4);
        }

        [Test]
        public void ComputeBoundedRewind_Straight180msShot_UsesWireLagWithoutDoubleCompensation()
        {
            AircraftPoseHistory.ComputeBoundedRewind(
                hostNow: 20.090,
                shotHostTime: 20.000,
                reportedVisualLagSeconds: 0.0f,
                peerSmoothedRttMs: 180f,
                out double wireLag,
                out double visualRewind);

            Assert.AreEqual(0.090, wireLag, 1e-6);
            Assert.AreEqual(0.0, visualRewind, 1e-6);
        }

        [Test]
        public void ComputeBoundedRewind_Turning200msShot_BoundsVisualRewindFairly()
        {
            AircraftPoseHistory.ComputeBoundedRewind(
                hostNow: 20.100,
                shotHostTime: 20.000,
                reportedVisualLagSeconds: 0.140f,
                peerSmoothedRttMs: 200f,
                out double wireLag,
                out double visualRewind);

            Assert.AreEqual(0.100, wireLag, 1e-6);
            Assert.AreEqual(0.140, visualRewind, 1e-6);
            Assert.LessOrEqual(wireLag + visualRewind, AircraftPoseHistory.MaxTotalRewindSeconds + 1e-9);
        }

        [Test]
        public void ComputeBoundedRewind_ClampsLagSwitcherAndLowPingSpoofedClaims()
        {
            // Malicious 10 ms LAN peer claiming 5.0 s visual rewind is tightly clamped.
            AircraftPoseHistory.ComputeBoundedRewind(
                hostNow: 30.005,
                shotHostTime: 30.000,
                reportedVisualLagSeconds: 5.0f,
                peerSmoothedRttMs: 10f,
                out double lanWire,
                out double lanVisual);
            Assert.AreEqual(0.005, lanWire, 1e-6);
            Assert.LessOrEqual(lanVisual, 0.13, "LAN peer must not forge large visual rewind");

            // Extreme 1,500 ms lag-switcher is strictly bounded to MaxTotalRewindSeconds (0.32 s).
            AircraftPoseHistory.ComputeBoundedRewind(
                hostNow: 31.500,
                shotHostTime: 30.000,
                reportedVisualLagSeconds: 0.50f,
                peerSmoothedRttMs: 1500f,
                out double lagWire,
                out double lagVisual);
            Assert.AreEqual(AircraftPoseHistory.MaxWireLagSeconds, lagWire, 1e-6);
            Assert.LessOrEqual(lagWire + lagVisual, AircraftPoseHistory.MaxTotalRewindSeconds + 1e-9);

            // Invalid / NaN / negative inputs produce zero rewind safely.
            AircraftPoseHistory.ComputeBoundedRewind(30.0, 30.05, float.NaN, -1f, out double w0, out double v0);
            Assert.AreEqual(0.0, w0);
            Assert.AreEqual(0.0, v0);
        }

        [Test]
        public void DistanceSquaredPointToSegment_BroadphaseDistinguishesNearAndFarTargets()
        {
            // Bullet segment from (0,0,0) to (0,0,25)
            double nearSq = AircraftPoseHistory.DistanceSquaredPointToSegment(10, 0, 12, 0, 0, 0, 0, 0, 25);
            double farSq = AircraftPoseHistory.DistanceSquaredPointToSegment(60, 0, 12, 0, 0, 0, 0, 0, 25);
            double r2 = AircraftPoseHistory.BroadphaseRadiusMeters * AircraftPoseHistory.BroadphaseRadiusMeters;

            Assert.AreEqual(100.0, nearSq, 1e-6);
            Assert.LessOrEqual(nearSq, r2);
            Assert.Greater(farSq, r2);
        }

        [Test]
        public void InterpolationBuffer_TracksLastRenderedSourceHostTime()
        {
            var buf = new InterpolationBuffer(capacity: 32, interpolationDelay: 0.10f);
            buf.ConfigureAdaptiveDelay(enabled: false);
            buf.ConfigureLatencyCompensation(enabled: false);

            for (int i = 0; i < 10; i++)
            {
                float t = 1.0f + i * 0.02f;
                buf.AddSample(new InterpolationSample
                {
                    PosX = i * 3.0, PosY = 500, PosZ = 0,
                    RotW = 1f, VelX = 150f,
                    RemoteTimestamp = t, LocalReceiveTime = t + 0.08f, SourceHostTime = t
                });
            }

            // Without latency compensation, rendered source host time lags behind currentHostTime.
            buf.GetInterpolatedState(localTime: 1.26, currentHostTime: 1.26);
            Assert.Greater(buf.LastRenderedSourceHostTime, 0.0);
            double uncompensatedLag = 1.26 - buf.LastRenderedSourceHostTime;
            Assert.Greater(uncompensatedLag, 0.10);

            // With latency compensation enabled on straight cruise, rendered source host time advances toward currentHostTime.
            buf.ConfigureLatencyCompensation(enabled: true, maxLeadSeconds: 0.28f);
            buf.GetInterpolatedState(localTime: 1.28, currentHostTime: 1.28);
            double compensatedLag = 1.28 - buf.LastRenderedSourceHostTime;
            Assert.Less(compensatedLag, uncompensatedLag);
        }

        [Test, NonParallelizable]
        public void WorldInputChannel_ModerateRttImprovementAfterElevatedSeed_PullsHostTimeBackCleanly()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("HostLagCompTests"));
            // Start with 150 ms one-way (300 ms RTT), then drop to 85 ms one-way (170 ms RTT).
            // 170 ms is NOT < 0.5 * 300 ms, yet the seed was biased by a temporary spike and should recover cleanly.
            double oneWay = 0.15;
            var network = new FakeNetworkHarness(new PacketChaosSettings
            {
                DecidePacket = p => new PacketChaosDecision
                {
                    // Asymmetric initial spike (host->client delayed more than client->host) biases initial offset positive.
                    DelaySeconds = p.SourcePeerId == 1 ? oneWay : 0.04
                }
            });
            using (var host = new ConnectionManager(network.CreateHost(1)))
            using (var client = new ConnectionManager(network.CreateClient(2)))
            {
                host.HostSession("Host", 7997);
                client.JoinSession("fake", 7997);
                Action tick = () => { network.AdvanceFrame(0.02); host.Update(0.02f); client.Update(0.02f); };
                for (int i = 0; i < 30; i++) tick();
                client.TryCompleteLobbyWelcome(1, 2, host.Session.SessionId);
                client.Session.LocalPeerId = 2;
                client.Session.AddPlayer(2, "Owner");
                foreach (var s in new[] { host.Session, client.Session })
                {
                    s.MatchId = 1;
                    foreach (var st in new[] { GameState.Loading, GameState.Spawning, GameState.InGame })
                        s.StateMachine.TryTransition(st);
                }
                var scope = new WorldScope(host.Session.SessionId, 1);
                using (var server = new WorldInputChannel(host.Session, host, scope, () => network.Clock.TimeSeconds + 200))
                using (var owner = new WorldInputChannel(client.Session, client, scope, () => network.Clock.TimeSeconds + 5))
                {
                    Action<int> pump = n => { for (int i = 0; i < n; i++) { tick(); server.Update(); owner.Update(); } };
                    pump(25);
                    Assert.IsTrue(owner.HasClock);

                    // Now symmetric normal latency (0.04 s each way = 80 ms RTT -> 110 ms faster than initial 190 ms).
                    oneWay = 0.04;
                    pump(70);
                    Assert.AreEqual(server.HostTime, owner.HostTime, 0.06,
                        "clock should recover promptly when RTT improves by >40 ms after a spiked initial seed");
                }
            }
        }

        [Test]
        public void RearmQueue_SimultaneousBeltAndLoadout_PreservesBothChoicesInAllOrderings()
        {
            // Case 1: Belt-only request in flight (AP), player immediately hits Rearm (Strike) reading stale local belt (Mixed).
            var pendingBelt = new AmmoBeltRearmRequest { BeltOnly = true, Loadout = "Air Superiority", Belt = "AP" };
            var incomingLoadout = new AmmoBeltRearmRequest { BeltOnly = false, Loadout = "Strike", Belt = "Mixed" };
            var merged1 = NativeWorldReplication.MergeQueuedRearm(pendingBelt, null, incomingLoadout);
            Assert.IsFalse(merged1.BeltOnly);
            Assert.AreEqual("Strike", merged1.Loadout);
            Assert.AreEqual("AP", merged1.Belt);
            var dispatched1 = NativeWorldReplication.PrepareQueuedRearmForDispatch(merged1, "Air Superiority", "AP", "Mixed");
            Assert.AreEqual("AP", dispatched1.Belt, "Dispatched rearm must keep chosen AP belt instead of stale local Mixed belt");
            Assert.AreEqual("Strike", dispatched1.Loadout);

            // Case 2: Full loadout rearm in flight (Strike), player immediately clicks Belt (HE).
            var pendingLoadout = new AmmoBeltRearmRequest { BeltOnly = false, Loadout = "Strike", Belt = "Mixed" };
            var incomingBelt = new AmmoBeltRearmRequest { BeltOnly = true, Loadout = "Air Superiority", Belt = "HE" };
            var merged2 = NativeWorldReplication.MergeQueuedRearm(pendingLoadout, null, incomingBelt);
            Assert.IsTrue(merged2.BeltOnly);
            Assert.AreEqual("Strike", merged2.Loadout);
            Assert.AreEqual("HE", merged2.Belt);
            var dispatched2 = NativeWorldReplication.PrepareQueuedRearmForDispatch(merged2, "Strike", "Mixed", "Mixed");
            Assert.AreEqual("Strike", dispatched2.Loadout);
            Assert.AreEqual("HE", dispatched2.Belt);

            // Case 3: Dialog open (RearmPending=true): Belt (AP) queued first, then Loadout (Strike) clicked before dialog closes.
            var queuedBelt = new AmmoBeltRearmRequest { BeltOnly = true, Loadout = "Air Superiority", Belt = "AP" };
            var merged3 = NativeWorldReplication.MergeQueuedRearm(null, queuedBelt, incomingLoadout);
            Assert.IsFalse(merged3.BeltOnly);
            Assert.AreEqual("Strike", merged3.Loadout);
            Assert.AreEqual("AP", merged3.Belt);

            // Case 4: Dialog open (RearmPending=true): Loadout (Strike) queued first, then Belt (HE) clicked before dialog closes.
            var queuedLoadout = new AmmoBeltRearmRequest { BeltOnly = false, Loadout = "Strike", Belt = "Mixed" };
            var merged4 = NativeWorldReplication.MergeQueuedRearm(null, queuedLoadout, incomingBelt);
            Assert.IsFalse(merged4.BeltOnly);
            Assert.AreEqual("Strike", merged4.Loadout);
            Assert.AreEqual("HE", merged4.Belt);
        }
    }
}
