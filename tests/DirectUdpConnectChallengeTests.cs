using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    // Direct UDP hosts reserve a wire only for a sender that answers an address-bound
    // cookie, limit unfinished joins per address and rate-limit handshake replies.
    [TestFixture, NonParallelizable]
    public class DirectUdpConnectChallengeTests
    {
        private const string Version = "TCAMP/test/challenge";
        private static TransportConfig Config(int max = 8) => new TransportConfig {
            ModVersion = Version, MaxConnections = max, KeepaliveInterval = 100,
            EndpointRefreshInterval = 0, TimeoutSeconds = 30 };

        [OneTimeSetUp]
        public void Logging()
        { if (!Log.IsInitialized) Log.Init(new ManualLogSource("ConnectChallengeTests")); }

        [Test]
        public void UnansweredConnects_NeverReserveWires_AndChallengesDoNotAmplify()
        {
            using (var host = new DirectUdpTransport(Config(max: 2)))
            using (var raw = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                host.StartHost(0);
                var destination = new IPEndPoint(IPAddress.Loopback, Port(host));
                // A spoofing sender never sees the challenges sent to its forged address.
                for (ulong token = 1; token <= 6; token++) { var connect = Connect(token); raw.Send(connect, connect.Length, destination); }
                Until(() => raw.Available > 0, host.Update);
                for (int i = 0; i < 20; i++) { host.Update(); Thread.Sleep(5); }
                Assert.AreEqual(0, host.ConnectedPeers.Count, "no wire without a returned cookie");
                var sender = new IPEndPoint(IPAddress.Any, 0);
                var challenge = raw.Receive(ref sender);
                Assert.AreEqual(0x09, challenge[0]);
                Assert.Less(challenge.Length, Connect(1).Length, "a challenge is smaller than the CONNECT it answers");

                using (var real = new DirectUdpTransport(Config()))
                {
                    real.Connect("127.0.0.1", Port(host));
                    Until(() => real.IsConnected, () => { host.Update(); real.Update(); });
                    Assert.AreEqual(1, host.ConnectedPeers.Count, "a genuine client still joins at once");
                }
            }
        }

        [Test]
        public void CookieIsBoundToAddressPortAndAttemptToken()
        {
            using (var host = new DirectUdpTransport(Config()))
            using (var first = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var second = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                host.StartHost(0);
                var destination = new IPEndPoint(IPAddress.Loopback, Port(host));
                var request = Connect(77); first.Send(request, request.Length, destination);
                Until(() => first.Available > 0, host.Update);
                var sender = new IPEndPoint(IPAddress.Any, 0);
                var cookie = new byte[16]; Array.Copy(first.Receive(ref sender), 9, cookie, 0, 16);

                var otherToken = Connect(78, cookie); first.Send(otherToken, otherToken.Length, destination);
                var otherPort = Connect(77, cookie); second.Send(otherPort, otherPort.Length, destination);
                Until(() => first.Available > 0 && second.Available > 0, host.Update);
                Assert.AreEqual(0x09, first.Receive(ref sender)[0], "another token cannot reuse the cookie");
                Assert.AreEqual(0x09, second.Receive(ref sender)[0], "another port cannot reuse the cookie");
                Assert.AreEqual(0, host.ConnectedPeers.Count);

                var answered = Connect(77, cookie); first.Send(answered, answered.Length, destination);
                Until(() => host.ConnectedPeers.Count == 1, host.Update);
                Until(() => first.Available > 0, host.Update);
                Assert.AreEqual(0x02, first.Receive(ref sender)[0], "the cookie's own attempt is admitted");
            }
        }

        [Test]
        public void OneAddressHoldsAtMostTwoUnfinishedJoins_LaterJoinerEntersAfterAdmission()
        {
            using (var host = new DirectUdpTransport(Config()))
            {
                var admitted = new HashSet<ulong>();
                ((ITransportAdmission)host).IsAdmittedWire = wire => admitted.Contains(wire);
                host.StartHost(0);
                var clients = new List<DirectUdpTransport>();
                try
                {
                    for (int i = 0; i < 3; i++) { var c = new DirectUdpTransport(Config()); clients.Add(c); c.Connect("127.0.0.1", Port(host)); }
                    Action pump = () => { host.Update(); foreach (var c in clients) c.Update(); };
                    // Arrival order decides which two joins take the address's slots.
                    Until(() => clients.FindAll(c => c.IsConnected).Count == 2, pump);
                    var settle = Stopwatch.StartNew();
                    while (settle.ElapsedMilliseconds < 1500) { pump(); Thread.Sleep(5); }
                    var waiting = clients.FindAll(c => !c.IsConnected);
                    Assert.AreEqual(1, waiting.Count, "a third unfinished join from one address waits");
                    Assert.AreEqual(2, host.ConnectedPeers.Count);
                    Assert.IsTrue(string.IsNullOrEmpty(waiting[0].StatusMessage) || !waiting[0].StatusMessage.Contains("rejected"));

                    admitted.Add(clients.Find(c => c.IsConnected).LocalPeerId);
                    Until(() => waiting[0].IsConnected, pump);
                    Assert.AreEqual(3, host.ConnectedPeers.Count, "its one-second retry enters once a slot is admitted");
                }
                finally { foreach (var c in clients) c.Dispose(); }
            }
        }

        [Test]
        public void HandshakeRepliesToOneAddressAreRateLimited()
        {
            using (var host = new DirectUdpTransport(Config()))
            using (var raw = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                host.StartHost(0);
                var destination = new IPEndPoint(IPAddress.Loopback, Port(host));
                for (ulong token = 1; token <= 100; token++) { var connect = Connect(token); raw.Send(connect, connect.Length, destination); }
                var window = Stopwatch.StartNew();
                while (window.ElapsedMilliseconds < 400) { host.Update(); Thread.Sleep(5); }
                int replies = 0; var sender = new IPEndPoint(IPAddress.Any, 0);
                while (raw.Available > 0) { raw.Receive(ref sender); replies++; }
                Assert.That(replies, Is.InRange(1, 8), "a CONNECT flood cannot turn the host into a reply flood");
            }
        }

        [Test]
        public void HandshakeRateLimitWindow_ResetsAfterOneSecond_AndPermitsSubsequentJoins()
        {
            using (var host = new DirectUdpTransport(Config()))
            using (var raw = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                host.StartHost(0);
                var destination = new IPEndPoint(IPAddress.Loopback, Port(host));
                for (ulong token = 1; token <= 32; token++)
                {
                    var connect = Connect(token);
                    raw.Send(connect, connect.Length, destination);
                }
                var drain = Stopwatch.StartNew();
                while (drain.ElapsedMilliseconds < 250) { host.Update(); Thread.Sleep(5); }
                var sender = new IPEndPoint(IPAddress.Any, 0);
                int firstWindowReplies = 0;
                while (raw.Available > 0) { raw.Receive(ref sender); firstWindowReplies++; }
                Assert.That(firstWindowReplies, Is.InRange(1, 8));

                // Wait past the 1-second window: before the long.MinValue overflow fix,
                // now - long.MinValue wrapped negative and this window never reset.
                Thread.Sleep(1100);
                using (var real = new DirectUdpTransport(Config()))
                {
                    real.Connect("127.0.0.1", Port(host));
                    Until(() => real.IsConnected, () => { host.Update(); real.Update(); });
                    Assert.AreEqual(1, host.ConnectedPeers.Count, "handshake replies must recover after the 1-second window");
                }
            }
        }

        [Test]
        public void PreCookieMismatchedConnect_GetsTinyChallenge_AndBlankClientVersionRejectedAfterCookie()
        {
            using (var host = new DirectUdpTransport(Config()))
            using (var raw = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                host.StartHost(0);
                var destination = new IPEndPoint(IPAddress.Loopback, Port(host));
                var spoofed = ConnectWithVersion(500, cookie: null, modVersion: "wrong-" + new string('X', 200));
                raw.Send(spoofed, spoofed.Length, destination);
                Until(() => raw.Available > 0, host.Update);
                var sender = new IPEndPoint(IPAddress.Any, 0);
                var challenge = raw.Receive(ref sender);
                Assert.AreEqual(0x09, challenge[0], "pre-cookie mismatched CONNECT must only receive a challenge");
                Assert.AreEqual(25, challenge.Length);
                var cookie = new byte[16];
                Array.Copy(challenge, 9, cookie, 0, 16);

                // Blank remote version must be rejected when host configures ModVersion.
                var blankVersion = ConnectWithVersion(500, cookie, "");
                raw.Send(blankVersion, blankVersion.Length, destination);
                Until(() => raw.Available > 0, host.Update);
                var reject = raw.Receive(ref sender);
                Assert.AreEqual(0x08, reject[0], "blank client version must be rejected after cookie");
                string reason = System.Text.Encoding.UTF8.GetString(reject, 9, reject.Length - 9);
                StringAssert.Contains("unknown/old build", reason);
                Assert.AreEqual(0, host.ConnectedPeers.Count);
            }
        }

        [Test]
        public void ConfiguredClient_RejectsLegacyAckWithoutHostVersion()
        {
            using (var fakeHost = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var client = new DirectUdpTransport(Config()))
            {
                int port = ((IPEndPoint)fakeHost.Client.LocalEndPoint).Port;
                client.Connect("127.0.0.1", port);
                Until(() => fakeHost.Available > 0, client.Update);
                var from = new IPEndPoint(IPAddress.Any, 0);
                fakeHost.Receive(ref from);

                var legacyAck = new byte[9];
                legacyAck[0] = 0x02;
                BitConverter.GetBytes(2UL).CopyTo(legacyAck, 1);
                fakeHost.Send(legacyAck, legacyAck.Length, from);

                Until(() => !Field<bool>(client, "_isRunning"), client.Update);
                Assert.IsFalse(client.IsConnected);
                StringAssert.Contains("version mismatch", client.StatusMessage);
            }
        }

        [Test]
        public void ZeroMaxConnections_EnforcesSoloHostInsteadOfUnlimited()
        {
            using (var host = new DirectUdpTransport(Config(max: 0)))
            using (var client = new DirectUdpTransport(Config()))
            {
                host.StartHost(0);
                client.Connect("127.0.0.1", Port(host));
                Until(() => !Field<bool>(client, "_isRunning"), () => { host.Update(); client.Update(); });
                Assert.IsFalse(client.IsConnected);
                Assert.AreEqual(0, host.ConnectedPeers.Count);
                StringAssert.Contains("full", client.StatusMessage);
            }
        }

        [Test]
        public void LegacyConnectFromAdmittedEndpoint_CannotDowngradeOrRefreshTheV2Peer()
        {
            using (var host = new DirectUdpTransport(Config()))
            using (var client = new DirectUdpTransport(Config()))
            {
                host.StartHost(0); client.Connect("127.0.0.1", Port(host));
                Until(() => client.IsConnected, () => { host.Update(); client.Update(); });
                ulong wire = client.LocalPeerId;
                var versions = Field<System.Collections.Concurrent.ConcurrentDictionary<ulong, byte>>(host, "_peerProtocolVersions");
                var lastReceived = Field<Dictionary<ulong, long>>(host, "_lastReceivedMs");
                long before = lastReceived[wire];
                Thread.Sleep(30);
                byte[] legacy = { 0x01, 0x54, 0x43, 0x41, 0x4D };
                var socket = Field<UdpClient>(client, "_udpClient");
                socket.Send(legacy, legacy.Length, new IPEndPoint(IPAddress.Loopback, Port(host)));
                var settle = Stopwatch.StartNew();
                while (settle.ElapsedMilliseconds < 200) { host.Update(); Thread.Sleep(5); }
                Assert.AreEqual(2, versions[wire], "a forged legacy CONNECT cannot downgrade the V2 route");
                Assert.AreEqual(before, lastReceived[wire], "a CONNECT without the peer's token is not proof of life");
                int received = 0; client.OnDataReceived += (_, __) => received++;
                host.Send(wire, new byte[] { 0x51 }, false);
                Until(() => received == 1, client.Update);
            }
        }

        private static byte[] Connect(ulong token, byte[] cookie = null)
            => ConnectWithVersion(token, cookie, Version);

        private static byte[] ConnectWithVersion(ulong token, byte[] cookie, string modVersion)
        {
            var version = System.Text.Encoding.UTF8.GetBytes(modVersion ?? "");
            int header = 14 + (cookie != null ? 16 : 0);
            var data = new byte[header + version.Length];
            data[0] = 0x01; data[1] = 0x54; data[2] = 0x43; data[3] = 0x41; data[4] = 0x4D;
            data[5] = cookie != null ? (byte)3 : (byte)2;
            BitConverter.GetBytes(token).CopyTo(data, 6);
            if (cookie != null) cookie.CopyTo(data, 14);
            version.CopyTo(data, header);
            return data;
        }
        private static T Field<T>(object value, string name) => (T)value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(value);
        private static int Port(DirectUdpTransport value) => ((IPEndPoint)Field<UdpClient>(value, "_udpClient").Client.LocalEndPoint).Port;
        private static void Until(Func<bool> done, Action pump = null)
        {
            var timer = Stopwatch.StartNew();
            while (!done() && timer.ElapsedMilliseconds < 4000) { pump?.Invoke(); Thread.Sleep(5); }
            Assert.IsTrue(done(), "Expected local UDP condition did not complete.");
        }
    }
}
