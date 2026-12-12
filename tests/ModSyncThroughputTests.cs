using System;
using System.Diagnostics;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Compatibility;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Tests.TestDoubles;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    // Use an explicit filter on an otherwise idle machine. Treat timings as local
    // observations. Correctness checks remain deterministic across machines.
    [TestFixture, NonParallelizable]
    public sealed class ModSyncThroughputTests
    {
        private static TransportConfig Config() => new TransportConfig {
            MaxConnections = 1, TimeoutSeconds = 10, ReconnectGraceSeconds = 30, KeepaliveInterval = 2
        };

        [Test, Explicit("Wall-clock Mod Sync measurement with real cache I/O and simulated links")]
        public void MeasureVerifiedDownloads()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("ModSyncThroughput"));
            var previousTime = LobbyManager.TimeProvider;
            var root = Directory.CreateDirectory(Path.Combine(Path.GetTempPath(), "TCAMP-speed-" + Guid.NewGuid().ToString("N")));
            try
            {
                LobbyManager.TimeProvider = () => 0;
                var source = root.CreateSubdirectory("source");
                File.WriteAllText(Path.Combine(source.FullName, "Mod.json"), "{\"Name\":\"Transfer Sample\",\"Description\":\"Test\"}");
                byte[] data = new byte[32 * 1024 * 1024];
                new Random(2718).NextBytes(data);
                File.WriteAllBytes(Path.Combine(source.FullName, "asset.bin"), data);
                var store = new ModContentStore(Path.Combine(root.FullName, "host"));
                var manifest = ModProfileManifest.Capture("test-game/transfer", new[] {
                    new ModProfileSource { Id = "native:Transfer Sample", Name = "Transfer Sample", Source = "Local", Root = source.FullName }
                }, store, CancellationToken.None);
                var host = new ModSyncContext { Store = store, Game = manifest.Game, Snapshot = _ => Task.FromResult(manifest) };
                TestContext.WriteLine("link,Mbps,RTT_ms,verified_ms,verified_Mbps,retransmits");
                foreach (var link in new[] { (100, 100), (100, 20) })
                    Direct(link.Item1, link.Item2, host, manifest);
                foreach (var link in new[] { (20, 100), (100, 100), (300, 100), (500, 100), (500, 20) })
                    Steam(link.Item1, link.Item2, host, manifest);
            }
            finally
            {
                LobbyManager.TimeProvider = previousTime;
                ModManifestCollector.RestartRequired = false;
                root.Delete(recursive: true);
            }
        }

        private static void Direct(int rate, int rtt, ModSyncContext source, ModProfileManifest manifest)
        {
            // Serialize each direction independently, including IPv4 and UDP headers.
            var available = new double[3];
            var network = new FakeNetworkHarness(new PacketChaosSettings { DecidePacket = packet =>
            {
                int peer = (int)packet.SourcePeerId;
                double sent = packet.SendTimeSeconds;
                available[peer] = Math.Max(available[peer], sent) + (packet.Data.Length + 28) / (rate * 125000d);
                return new PacketChaosDecision { DelaySeconds = rtt / 2000d + available[peer] - sent };
            } });
            var server = network.CreateHost();
            var visitor = network.CreateClient(2);
            using var host = new ConnectionManager(server, Config());
            using var client = new ConnectionManager(visitor, Config());
            using var hs = new GameSession(true) { LocalPeerId = 1 };
            using var cs = new GameSession(false) { LocalPeerId = 2, SessionId = hs.SessionId };
            network.Connect(server, visitor);
            hs.AddPlayer(1, "Host");
            hs.AddPlayer(2, "Client");
            cs.AddPlayer(2, "Client");
            Measure("UDP", rate, rtt, source, manifest, host, hs, client, cs, _ =>
            {
                network.AdvanceFrame(1d / 60);
                network.UpdateAll();
            });
        }

        private static void Steam(int rate, int rtt, ModSyncContext source, ModProfileManifest manifest)
        {
            var hub = new FakeSteamHub();
            var server = hub.Create(101);
            var visitor = hub.Create(202);
            foreach (var backend in new[] { server, visitor })
            {
                backend.PacedBytesPerSec = rate * 125000;
                backend.OneWayLatencyMs = rtt / 2;
                backend.SendBufferCapBytes = SteamSocketsNetwork.SendBufferSizeBytes;
                // Exercise the application window at a fixed line rate. The real
                // Steam rate estimator and relay routing are outside this fixture.
                backend.RespectSendRateCap = false;
            }
            using var host = new ConnectionManager(new SteamP2PTransport(Config(), server, () => hub.Now), Config());
            using var client = new ConnectionManager(new SteamP2PTransport(Config(), visitor, () => hub.Now), Config());
            host.HostSession("Host", 0);
            using var hl = new LobbyManager(host.Session, host, host.Router);
            host.Update(.02f);
            client.JoinSession("101", 0);
            using var cl = new LobbyManager(client.Session, client, client.Router);
            for (int i = 0; i < 120 && !client.IsConnected; i++)
            {
                hub.Now += 20;
                host.Update(.02f);
                client.Update(.02f);
            }
            Assert.IsTrue(client.IsConnected, client.StatusMessage);
            Measure("Steam", rate, rtt, source, manifest, host, host.Session, client, client.Session, ms => hub.Now += ms);
            Assert.AreEqual(0, server.LimitExceededDrops);
        }

        private static void Measure(string transport, int rate, int rtt, ModSyncContext source, ModProfileManifest manifest,
            ConnectionManager host, GameSession hs, ConnectionManager client, GameSession cs, Action<long> advance)
        {
            ModManifestCollector.RestartRequired = false;
            var destination = new ModContentStore(source.Store.Root + $"-{transport}-{rate}-{rtt}");
            var empty = new ModProfileManifest { Game = manifest.Game };
            using var sender = new ModManifestCollector(hs, host, host.Router, source);
            using var receiver = new ModManifestCollector(cs, client, client.Router, new ModSyncContext {
                Store = destination, Game = manifest.Game, Snapshot = _ => Task.FromResult(empty)
            });
            void Pump(long ms)
            {
                advance(ms);
                float dt = ms / 1000f;
                host.Update(dt);
                client.Update(dt);
                sender.Update(dt);
                receiver.Update(dt);
            }

            receiver.SendManifest();
            for (int i = 0; i < 500 && receiver.CurrentReview?.CanSync != true; i++) { Pump(20); Thread.Sleep(1); }
            Assert.IsTrue(receiver.CurrentReview?.CanSync == true, receiver.Status);
            long previous = 0;
            var clock = Stopwatch.StartNew();
            receiver.RequestSyncFromHost();
            for (int frame = 1; receiver.PreparedProfile == null; frame++)
            {
                if (clock.ElapsedMilliseconds > 65000) Assert.Fail(receiver.Status);
                long target = frame * 1000L / 60;
                int delay = (int)(target - clock.ElapsedMilliseconds);
                if (delay > 0) Thread.Sleep(delay);
                Pump(target - previous);
                previous = target;
            }
            clock.Stop();
            Assert.IsTrue(destination.VerifyProfile(manifest, CancellationToken.None));
            Assert.AreEqual(manifest.TotalBytes, receiver.ContentBytesReceived);
            double actual = manifest.TotalBytes * .008 / clock.ElapsedMilliseconds;
            var retries = host.GetReliabilityStats().ReliableRetransmitted;
            TestContext.WriteLine(FormattableString.Invariant($"{transport},{rate},{rtt},{clock.ElapsedMilliseconds},{actual:F2},{retries}"));
        }
    }
}
