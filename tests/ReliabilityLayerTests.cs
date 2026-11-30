using System.Collections.Generic;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Tests.TestDoubles;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class ReliabilityLayerTests
    {
        [TestCase(1199)]
        [TestCase(1200)]
        [TestCase(1300)]
        [TestCase(8192)]
        public void TransportFrameLimit_IsRespectedAndPayloadReassembled(int payloadBytes)
        {
            int largestFrame = 0;
            var network = new FakeNetworkHarness(new PacketChaosSettings
            {
                DecidePacket = packet =>
                {
                    largestFrame = System.Math.Max(largestFrame, packet.Data.Length);
                    return new PacketChaosDecision();
                }
            });
            using (var senderTransport = network.CreateHost(1))
            using (var receiverTransport = network.CreateClient(2))
            {
                senderTransport.MaxFrameBytes = 1200;
                receiverTransport.MaxFrameBytes = 1200;
                network.Connect(senderTransport, receiverTransport);
                senderTransport.Update(); receiverTransport.Update();
                var config = new TransportConfig { MaxPacketSize = 1400 };
                var sender = new ReliabilityLayer(senderTransport, config);
                var receiver = new ReliabilityLayer(receiverTransport, config);
                senderTransport.OnDataReceived += sender.HandleReceived;
                receiverTransport.OnDataReceived += receiver.HandleReceived;
                byte[] received = null;
                receiver.OnDataReady += (_, data) => received = data;
                var payload = new byte[payloadBytes];
                for (int index = 0; index < payload.Length; index++) payload[index] = (byte)(index % 251);
                sender.SendReliable(2, payload);
                for (int frame = 0; frame < 20; frame++)
                { network.AdvanceFrame(); senderTransport.Update(); receiverTransport.Update(); }
                Assert.LessOrEqual(largestFrame, 1200);
                CollectionAssert.AreEqual(payload, received);
                Assert.AreEqual(1400, config.MaxPacketSize, "transport limit must not change shared config");
                Assert.AreEqual(0, sender.GetPendingCount(2));
            }
        }

        private sealed class Window
        {
            private static readonly System.Type StateType = typeof(ReliabilityLayer).GetNestedType("ReceiveState",
                System.Reflection.BindingFlags.NonPublic);
            private readonly object _state = System.Activator.CreateInstance(StateType, true);
            internal bool IsDuplicate(uint seq) => (bool)StateType.GetMethod("IsDuplicate").Invoke(_state, new object[] { seq });
            internal void Mark(uint seq) => StateType.GetMethod("MarkReceived").Invoke(_state, new object[] { seq });
        }

        [TestCase(0u)]
        [TestCase(0xFFFFF000u)] // crosses the 32-bit wrap
        public void ReceiveWindow_TracksExactlyTheLast65536Sequences(uint start)
        {
            const uint window = 65536;
            var w = new Window();
            for (uint i = 0; i < 70000; i++) { uint seq = unchecked(start + i); if (i != 50000) w.Mark(seq); }
            uint highest = unchecked(start + 69999);
            Assert.IsTrue(w.IsDuplicate(highest));
            Assert.IsTrue(w.IsDuplicate(unchecked(highest - (window - 1))), "oldest in-window sequence was received");
            Assert.IsTrue(w.IsDuplicate(unchecked(highest - window)), "below the window is treated as stale");
            Assert.IsFalse(w.IsDuplicate(unchecked(start + 50000)), "an in-window gap must still be accepted");
            Assert.IsFalse(w.IsDuplicate(unchecked(highest + 1)));
            Assert.IsFalse(w.IsDuplicate(unchecked(highest + window)), "a slot reused ahead of the window is not a duplicate");
            w.Mark(unchecked(start + 50000));
            Assert.IsTrue(w.IsDuplicate(unchecked(start + 50000)));
        }

        [Test]
        public void ReceiveWindow_LargeJumpForgetsOldSlots_AndKeepsNewGapsOpen()
        {
            var w = new Window();
            for (uint seq = 1; seq <= 1000; seq++) w.Mark(seq);
            w.Mark(200000);
            Assert.IsTrue(w.IsDuplicate(1000), "far below the new window");
            Assert.IsFalse(w.IsDuplicate(199999), "unreceived in-window sequence");
            Assert.IsFalse(w.IsDuplicate(65536 * 3 + 500), "in-window sequence sharing old sequence 500's slot");
            Assert.IsTrue(w.IsDuplicate(200000));
        }

        [Test]
        public void ReceiveWindow_SteadyStateCostIsBoundedPerPacket()
        {
            var w = new Window();
            var watch = System.Diagnostics.Stopwatch.StartNew();
            for (uint seq = 0; seq < 400000; seq++) { if (!w.IsDuplicate(seq)) w.Mark(seq); }
            watch.Stop();
            // The former full-window prune scanned 65,536 entries per new packet once full
            // (~72 us each on .NET Framework); 334k such packets would take tens of seconds.
            Assert.Less(watch.Elapsed.TotalSeconds, 5);
        }

        [OneTimeSetUp]
        public void SetupLogging()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("Test"));
        }

        [Test]
        public void SendReliable_LargePayload_FragmentsAndReassembles()
        {
            var network = new FakeNetworkHarness();
            var senderTransport = network.CreateHost(1);
            var receiverTransport = network.CreateClient(2);
            network.Connect(senderTransport, receiverTransport);
            senderTransport.Update();
            receiverTransport.Update();

            var config = new TransportConfig
            {
                MaxPacketSize = 512,
                RetransmitInterval = 10f,
                MaxRetransmitAttempts = 2
            };
            var sender = new ReliabilityLayer(senderTransport, config);
            var receiver = new ReliabilityLayer(receiverTransport, config);
            var received = new List<byte[]>();

            senderTransport.OnDataReceived += sender.HandleReceived;
            receiverTransport.OnDataReceived += receiver.HandleReceived;
            receiver.OnDataReady += (_, data) => received.Add(data);

            var payload = new byte[4096];
            for (int i = 0; i < payload.Length; i++)
                payload[i] = (byte)(i % 251);

            sender.SendReliable(2, payload);
            for (int i = 0; i < 20; i++)
            {
                network.AdvanceFrame();
                senderTransport.Update();
                receiverTransport.Update();
            }

            Assert.AreEqual(1, received.Count);
            CollectionAssert.AreEqual(payload, received[0]);
            Assert.AreEqual(0, sender.GetPendingCount(2));
        }

        [Test]
        public void RetransmitScheduler_RoundRobinsAcrossPeersWithoutStarvation()
        {
            var retransmitsPerPeer = new Dictionary<ulong, int>();
            bool recordRetransmits = false;
            var chaos = new PacketChaosSettings
            {
                DecidePacket = packet =>
                {
                    if (recordRetransmits && packet.SourcePeerId == 1)
                    {
                        retransmitsPerPeer.TryGetValue(packet.TargetPeerId, out int count);
                        retransmitsPerPeer[packet.TargetPeerId] = count + 1;
                    }
                    // Drop every packet so every reliable send becomes overdue.
                    return new PacketChaosDecision { Drop = true };
                }
            };
            var harness = new FakeNetworkHarness(chaos);

            using (var host = harness.CreateHost(1))
            {
                var config = new TransportConfig
                {
                    RetransmitInterval = 0.25f,
                    MaxRetransmitAttempts = 10,
                    MaxReliableRetransmitsPerUpdate = 8
                };
                var rel = new ReliabilityLayer(host, config);
                var clients = new List<FakeNetworkTransport>();
                for (ulong peer = 2; peer <= 8; peer++)
                {
                    var c = harness.CreateClient(peer);
                    clients.Add(c);
                    harness.Connect(host, c);
                }

                // Peer 2 accumulates a massive 200-packet backlog (e.g., blacked-out peer or bulk transfer).
                for (int i = 0; i < 200; i++)
                    rel.SendReliable(2, new byte[] { 42, (byte)(i & 0xFF) });
                // Peers 3..8 each have 2 reliable combat/control packets.
                for (ulong peer = 3; peer <= 8; peer++)
                {
                    rel.SendReliable(peer, new byte[] { 99, 1 });
                    rel.SendReliable(peer, new byte[] { 99, 2 });
                }

                recordRetransmits = true;

                // Two Update ticks past 0.25s with budget 8 => 16 total retransmits.
                // Under old insertion-order iteration, peer 2 consumed 16/16 and peers 3..8 got 0!
                // With round-robin scheduling, EVERY healthy peer 3..8 must be serviced immediately.
                rel.Update(0.26f);
                rel.Update(0.02f);

                for (ulong peer = 3; peer <= 8; peer++)
                {
                    Assert.That(retransmitsPerPeer.ContainsKey(peer) && retransmitsPerPeer[peer] >= 1, Is.True,
                        $"Peer {peer} was starved by peer 2's 200-packet backlog!");
                }

                foreach (var c in clients) c.Dispose();
            }
        }

        [Test]
        public void RttAdaptiveRtoAndExponentialBackoff_PreventsPrematureHighLatencyRetransmitStorm()
        {
            bool blackout = false;
            var chaos = new PacketChaosSettings
            {
                MinimumLatencySeconds = 0.11,
                MaximumLatencySeconds = 0.11, // 220 ms RTT < 250 ms floor -> clean Karn sample!
                DecidePacket = _ => new PacketChaosDecision { Drop = blackout }
            };
            var network = new FakeNetworkHarness(chaos);
            using (var host = network.CreateHost(1))
            using (var client = network.CreateClient(2))
            {
                network.Connect(host, client);
                var config = new TransportConfig
                {
                    RetransmitInterval = 0.25f,
                    MaxRetransmitAttempts = 10,
                    MaxReliableRetransmitsPerUpdate = 8
                };
                var sender = new ReliabilityLayer(host, config);
                var receiver = new ReliabilityLayer(client, config);
                host.OnDataReceived += sender.HandleReceived;
                client.OnDataReceived += receiver.HandleReceived;

                for (int i = 0; i < 6; i++)
                {
                    sender.SendReliable(2, new byte[] { 10, (byte)i });
                    for (int f = 0; f < 16; f++)
                    {
                        network.AdvanceFrame(0.02);
                        host.Update(); client.Update();
                        sender.Update(0.02f); receiver.Update(0.02f);
                    }
                }
                Assert.AreEqual(0, sender.GetPendingCount(2));
                float adaptedRto = sender.GetEstimatedRto(2);
                Assert.That(adaptedRto, Is.GreaterThanOrEqualTo(0.25f));

                // Push latency up to ~300 ms RTT -> SRTT/RTTVAR adapts and converges cleanly.
                chaos.MinimumLatencySeconds = 0.12;
                chaos.MaximumLatencySeconds = 0.18;
                sender.SendReliable(2, new byte[] { 20, 1 });
                for (int f = 0; f < 25; f++)
                {
                    network.AdvanceFrame(0.02);
                    host.Update(); client.Update();
                    sender.Update(0.02f); receiver.Update(0.02f);
                }
                Assert.AreEqual(0, sender.GetPendingCount(2));

                // Now trigger a 2.5-second blackout on 1 packet:
                // Fixed 250ms ARQ would hammer ~10 retries in 2.5s.
                // Exponential backoff (rto -> 2*rto -> 4*rto -> 1.5s cap) must send <= 4 retries!
                blackout = true;
                long retxAtBlackoutStart = sender.GetStats().ReliableRetransmitted;
                sender.SendReliable(2, new byte[] { 77, 1 });
                for (int f = 0; f < 125; f++) // 2.5 seconds
                {
                    network.AdvanceFrame(0.02);
                    host.Update(); client.Update();
                    sender.Update(0.02f); receiver.Update(0.02f);
                }
                long blackoutRetries = sender.GetStats().ReliableRetransmitted - retxAtBlackoutStart;
                Assert.That(blackoutRetries, Is.InRange(1, 4),
                    $"Expected exponential backoff <= 4 retries in 2.5s blackout, got {blackoutRetries}");

                // Blackout ends: packet recovers cleanly!
                blackout = false;
                for (int f = 0; f < 100; f++)
                {
                    network.AdvanceFrame(0.02);
                    host.Update(); client.Update();
                    sender.Update(0.02f); receiver.Update(0.02f);
                }
                Assert.AreEqual(0, sender.GetPendingCount(2), "Packet must converge once blackout ends");
            }
        }

        [Test]
        public void GetPeerSmoothedRttMs_IsolatesDegradedPeerFromHealthyPeer()
        {
            var chaos = new PacketChaosSettings
            {
                DecidePacket = packet =>
                {
                    bool involvesDegradedPeer = packet.SourcePeerId == 3 || packet.TargetPeerId == 3;
                    return new PacketChaosDecision
                    {
                        DelaySeconds = involvesDegradedPeer ? 0.12 : 0.008 // ~240ms RTT vs ~16ms RTT
                    };
                }
            };
            var network = new FakeNetworkHarness(chaos);
            using (var host = network.CreateHost(1))
            using (var cleanClient = network.CreateClient(2))
            using (var laggyObserver = network.CreateClient(3))
            {
                network.Connect(host, cleanClient);
                network.Connect(host, laggyObserver);
                var cfg = new TransportConfig { RetransmitInterval = 0.25f, MaxRetransmitAttempts = 10 };
                var hostRel = new ReliabilityLayer(host, cfg);
                var cleanRel = new ReliabilityLayer(cleanClient, cfg);
                var laggyRel = new ReliabilityLayer(laggyObserver, cfg);
                host.OnDataReceived += hostRel.HandleReceived;
                cleanClient.OnDataReceived += cleanRel.HandleReceived;
                laggyObserver.OnDataReceived += laggyRel.HandleReceived;

                for (int i = 0; i < 6; i++)
                {
                    hostRel.SendReliable(2, new byte[] { 10, (byte)i });
                    hostRel.SendReliable(3, new byte[] { 11, (byte)i });
                    for (int f = 0; f < 25; f++)
                    {
                        network.AdvanceFrame(0.02);
                        host.Update(); cleanClient.Update(); laggyObserver.Update();
                        hostRel.Update(0.02f); cleanRel.Update(0.02f); laggyRel.Update(0.02f);
                    }
                }

                float cleanRtt = hostRel.GetPeerSmoothedRttMs(2);
                float laggyRtt = hostRel.GetPeerSmoothedRttMs(3);
                Assert.That(cleanRtt, Is.GreaterThan(0f).And.LessThan(65f),
                    $"Healthy peer 2 RTT should remain isolated and low, got {cleanRtt:F1}ms");
                Assert.That(laggyRtt, Is.GreaterThan(150f),
                    $"Degraded peer 3 RTT should reflect ~240ms WAN delay, got {laggyRtt:F1}ms");
                Assert.AreEqual(-1f, hostRel.GetPeerSmoothedRttMs(999), "Unknown peer returns -1 sentinel");
            }
        }
    }
}
