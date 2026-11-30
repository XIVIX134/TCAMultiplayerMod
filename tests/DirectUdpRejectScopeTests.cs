using System;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class DirectUdpRejectScopeTests
    {
        private static TransportConfig Config(string version = "") => new TransportConfig {
            ModVersion = version, MaxConnections = 1, KeepaliveInterval = 100,
            EndpointRefreshInterval = 0, TimeoutSeconds = 30 };

        [OneTimeSetUp]
        public void Logging()
        { if (!Log.IsInitialized) Log.Init(new ManualLogSource("RejectScopeTests")); }

        // Keep both endpoints bound, capture a real host rejection of attempt A,
        // and replay the exact bytes to attempt B's socket from its expected host.
        private sealed class Relay : IDisposable
        {
            private readonly UdpClient _front = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            private readonly UdpClient _back = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            private readonly IPEndPoint _host;
            private IPEndPoint _client;
            internal byte[] RetainedReject, HeldAck;
            internal bool HoldAck;
            internal int Port => ((IPEndPoint)_front.Client.LocalEndPoint).Port;
            internal Relay(int port) { _host = new IPEndPoint(IPAddress.Loopback, port); }
            internal void Pump()
            {
                while (_front.Available > 0)
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    var data = _front.Receive(ref from); _client = from;
                    _back.Send(data, data.Length, _host);
                }
                while (_back.Available > 0)
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    var data = _back.Receive(ref from);
                    if (data[0] == 7 || data[0] == 8) RetainedReject = (byte[])data.Clone();
                    if (HoldAck && data[0] == 2) HeldAck = data;
                    else Deliver(data);
                }
            }
            internal void Deliver(byte[] data) => _front.Send(data, data.Length, _client);
            internal void ReleaseAck() { HoldAck = false; Deliver(HeldAck); }
            public void Dispose() { _front.Dispose(); _back.Dispose(); }
        }

        [TestCase("full", false), TestCase("full", true)]
        [TestCase("version", false), TestCase("version", true)]
        public void RetainedRealReject_CannotTerminateNextAttemptAtSameEndpoint(string refusal, bool afterAck)
        {
            var hostConfig = Config(refusal == "version" ? "host-A" : "");
            using (var host = new DirectUdpTransport(hostConfig))
            using (var occupant = new DirectUdpTransport(Config()))
            using (var client = new DirectUdpTransport(Config(refusal == "version" ? "client-B" : "")))
            {
                host.StartHost(0);
                if (refusal == "full")
                {
                    occupant.Connect("127.0.0.1", Port(host));
                    Until(() => occupant.IsConnected, () => { host.Update(); occupant.Update(); });
                }
                using (var proxy = new Relay(Port(host)))
                {
                    Action pump = () => { proxy.Pump(); host.Update(); client.Update(); Thread.Sleep(2); };
                    client.Connect("127.0.0.1", proxy.Port);
                    ulong oldToken = Field<ulong>(client, "_clientToken");
                    Until(() => proxy.RetainedReject != null && !Field<bool>(client, "_isRunning"), pump);
                    StringAssert.Contains(refusal == "full" ? "full" : "version mismatch", client.StatusMessage);
                    if (refusal == "full")
                    { occupant.Disconnect(); Until(() => host.ConnectedPeers.Count == 0, host.Update); }
                    else hostConfig.ModVersion = "client-B";

                    proxy.HoldAck = true;
                    client.Connect("127.0.0.1", proxy.Port);
                    Assert.AreNotEqual(oldToken, Field<ulong>(client, "_clientToken"));
                    Until(() => proxy.HeldAck != null, pump);
                    if (afterAck)
                    { proxy.ReleaseAck(); Until(() => client.IsConnected, pump); }
                    int departed = 0; client.OnPeerDisconnected += _ => departed++;
                    string status = client.StatusMessage;
                    proxy.Deliver(proxy.RetainedReject);
                    Until(() => Ingress(client).Retained.Count > 0);
                    client.Update();
                    TestContext.WriteLine($"refusal={refusal}; afterAck={afterAck}; oldType={proxy.RetainedReject[0]}; runningAfterReplay={Field<bool>(client, "_isRunning")}; departures={departed}");
                    Assert.IsTrue(Field<bool>(client, "_isRunning"), "Retained attempt-A rejection must not terminate attempt B.");
                    Assert.AreEqual(0, departed); Assert.AreEqual(status, client.StatusMessage);
                    if (!afterAck)
                    { proxy.ReleaseAck(); Until(() => client.IsConnected, pump); }
                    Assert.IsTrue(client.IsConnected);
                    int delivered = 0; client.OnDataReceived += (_, d) => { Assert.AreEqual(0x42, d[0]); delivered++; };
                    host.Send(client.LocalPeerId, new byte[] { 0x42 }, false);
                    Until(() => delivered == 1, pump);
                    Assert.AreEqual(1, host.ConnectedPeers.Count);
                }
            }
        }

        [TestCase(false, false), TestCase(false, true)]
        [TestCase(true, false), TestCase(true, true)]
        public void UnrelatedSender_CannotRejectPendingOrEstablishedClient(bool scoped, bool afterAck)
        {
            using (var expectedHost = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var unrelated = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var client = new DirectUdpTransport(Config()))
            {
                client.Connect("127.0.0.1", ((IPEndPoint)expectedHost.Client.LocalEndPoint).Port);
                ulong token = Field<ulong>(client, "_clientToken");
                if (afterAck) SendAndDrain(expectedHost, client, Ack(token));
                int departed = 0; client.OnPeerDisconnected += _ => departed++;
                string status = client.StatusMessage;
                SendAndDrain(unrelated, client, Reject(scoped ? (ulong?)token : null, "unrelated sender"));
                Assert.IsTrue(Field<bool>(client, "_isRunning"));
                Assert.AreEqual(afterAck, client.IsConnected); Assert.AreEqual(0, departed);
                Assert.AreEqual(status, client.StatusMessage);
            }
        }

        [TestCase(false), TestCase(true)]
        public void ExpectedHost_UnscopedRejectCannotAddressOurV2Attempt(bool afterAck)
        {
            using (var host = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var client = new DirectUdpTransport(Config()))
            {
                client.Connect("127.0.0.1", ((IPEndPoint)host.Client.LocalEndPoint).Port);
                if (afterAck) SendAndDrain(host, client, Ack(Field<ulong>(client, "_clientToken")));
                string status = client.StatusMessage;
                SendAndDrain(host, client, Reject(null, "old unscoped reason"));
                Assert.IsTrue(Field<bool>(client, "_isRunning"));
                Assert.AreEqual(afterAck, client.IsConnected); Assert.AreEqual(status, client.StatusMessage);
            }
        }

        [TestCase("Current full lobby — retry later"), TestCase("")]
        public void PendingCurrentScopedReject_PreservesReasonAndNotifiesOnce(string reason)
        {
            using (var host = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var client = new DirectUdpTransport(Config()))
            {
                client.Connect("127.0.0.1", ((IPEndPoint)host.Client.LocalEndPoint).Port);
                ulong token = Field<ulong>(client, "_clientToken");
                int departed = 0; client.OnPeerDisconnected += peer => { Assert.AreEqual(1UL, peer); departed++; };
                foreach (var invalid in new[] { new byte[] { 8 }, new byte[8] { 8, 1, 2, 3, 4, 5, 6, 7 },
                    Reject(0, "zero"), Reject(token ^ 1UL, "wrong attempt") })
                    SendAndDrain(host, client, invalid);
                Assert.AreEqual(0, departed); Assert.IsTrue(Field<bool>(client, "_isRunning"));
                byte[] current = Reject(token, reason);
                var destination = new IPEndPoint(IPAddress.Loopback, Port(client));
                host.Send(current, current.Length, destination); host.Send(current, current.Length, destination);
                Until(() => !Field<bool>(client, "_isRunning"), client.Update);
                Assert.AreEqual(1, departed); Assert.IsFalse(client.IsConnected);
                Assert.AreEqual(reason.Length == 0 ? "Connection rejected by host" : reason, client.StatusMessage);
            }
        }

        [Test]
        public void EstablishedClient_RejectsEvenCurrentTokenAndSourceRejection()
        {
            using (var host = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var client = new DirectUdpTransport(Config()))
            {
                client.Connect("127.0.0.1", ((IPEndPoint)host.Client.LocalEndPoint).Port);
                ulong token = Field<ulong>(client, "_clientToken");
                SendAndDrain(host, client, Ack(token));
                string status = client.StatusMessage;
                SendAndDrain(host, client, Reject(token, "too late"));
                Assert.IsTrue(client.IsConnected); Assert.AreEqual(status, client.StatusMessage);
            }
        }

        [Test]
        public void LegacyConnect_KeepsOriginalUnscopedRejectionShape_AndCannotReserveAWire()
        {
            using (var host = new DirectUdpTransport(Config()))
            using (var occupant = new DirectUdpTransport(Config()))
            using (var legacy = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                host.StartHost(0); occupant.Connect("127.0.0.1", Port(host));
                Until(() => occupant.IsConnected, () => { host.Update(); occupant.Update(); });
                byte[] connect = { 1, 0x54, 0x43, 0x41, 0x4D };
                legacy.Send(connect, connect.Length, new IPEndPoint(IPAddress.Loopback, Port(host)));
                Until(() => legacy.Available > 0, host.Update);
                var sender = new IPEndPoint(IPAddress.Any, 0);
                var rejection = legacy.Receive(ref sender);
                Assert.AreEqual(7, rejection[0]);
                StringAssert.StartsWith("This host needs a newer TCAMP version.", Encoding.UTF8.GetString(rejection, 1, rejection.Length - 1));
                Assert.IsTrue(occupant.IsConnected); Assert.AreEqual(1, host.ConnectedPeers.Count);
            }
        }

        private static byte[] Reject(ulong? token, string reason)
        {
            byte[] text = Encoding.UTF8.GetBytes(reason); int header = token.HasValue ? 9 : 1;
            var data = new byte[header + text.Length]; data[0] = token.HasValue ? (byte)8 : (byte)7;
            if (token.HasValue) BitConverter.GetBytes(token.Value).CopyTo(data, 1);
            text.CopyTo(data, header); return data;
        }
        private static byte[] Ack(ulong token)
        { var data = new byte[17]; data[0] = 2; data[1] = 2; BitConverter.GetBytes(token).CopyTo(data, 9); return data; }
        private static T Field<T>(object value, string name) => (T)value.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(value);
        private static int Port(DirectUdpTransport value) => ((IPEndPoint)Field<UdpClient>(value, "_udpClient").Client.LocalEndPoint).Port;
        private static BoundedDatagramQueue Ingress(DirectUdpTransport value) => Field<BoundedDatagramQueue>(Field<object>(value, "_receiveState"), "Queue");
        private static void SendAndDrain(UdpClient source, DirectUdpTransport recipient, byte[] data)
        {
            source.Send(data, data.Length, new IPEndPoint(IPAddress.Loopback, Port(recipient)));
            Until(() => Ingress(recipient).Retained.Count > 0); recipient.Update();
        }
        private static void Until(Func<bool> done, Action pump = null)
        {
            var clock = Stopwatch.StartNew();
            while (!done() && clock.Elapsed.TotalSeconds < 3) { pump?.Invoke(); Thread.Sleep(2); }
            Assert.IsTrue(done(), "Expected bounded real UDP condition did not complete.");
        }
    }
}
