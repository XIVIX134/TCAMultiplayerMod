using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class DirectUdpClientIncarnationTests
    {
        private static TransportConfig Config() => new TransportConfig {
            KeepaliveInterval = 100, EndpointRefreshInterval = 0, TimeoutSeconds = 30,
            RetransmitInterval = .2f, MaxConnections = 1 };

        [OneTimeSetUp]
        public void Logging()
        { if (!Log.IsInitialized) Log.Init(new ManualLogSource("ClientIncarnationTests")); }

        // Both proxy endpoints remain bound across reconnect. The new client
        // socket gets actual retained host bytes from its recognized host endpoint.
        private sealed class Relay : IDisposable
        {
            private readonly UdpClient _front = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            private readonly UdpClient _back = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            private readonly IPEndPoint _host;
            private IPEndPoint _client;
            internal byte[] OldWelcome, OldAck, HeldConnectAck, HeldWelcome;
            internal readonly List<byte[]> HeldClientData = new List<byte[]>();
            internal bool HoldConnectAck, HoldHostData, HoldClientData, DuplicateHostData;
            internal int WelcomeAcks;
            internal int Port => ((IPEndPoint)_front.Client.LocalEndPoint).Port;
            internal Relay(int port) { _host = new IPEndPoint(IPAddress.Loopback, port); }

            internal void Pump()
            {
                while (_front.Available > 0)
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    var data = _front.Receive(ref from);
                    if (data[0] == 3) continue; // Lost one-shot departure, as with a NAT route reuse.
                    _client = from;
                    if (IsAck(data) && BitConverter.ToUInt32(data, 11) == 0) WelcomeAcks++;
                    if (HoldClientData && data[0] == 6) HeldClientData.Add(data);
                    else _back.Send(data, data.Length, _host);
                }
                while (_back.Available > 0)
                {
                    var from = new IPEndPoint(IPAddress.Any, 0);
                    var data = _back.Receive(ref from);
                    if (IsWelcome(data))
                    {
                        if (OldWelcome == null) OldWelcome = (byte[])data.Clone();
                        if (HoldHostData) HeldWelcome = data;
                    }
                    if (IsAck(data) && OldAck == null) OldAck = (byte[])data.Clone();
                    if (HoldConnectAck && data[0] == 2) HeldConnectAck = data;
                    else if (!(HoldHostData && data[0] == 6))
                    { Deliver(data); if (DuplicateHostData && data[0] == 6) Deliver(data); }
                }
            }
            internal void Deliver(byte[] data) => _front.Send(data, data.Length, _client);
            internal void ReleaseAck() { HoldConnectAck = false; Deliver(HeldConnectAck); }
            internal void ReleaseHello()
            {
                HoldClientData = false;
                foreach (var data in HeldClientData) _back.Send(data, data.Length, _host);
                HeldClientData.Clear();
            }
            public void Dispose() { _front.Dispose(); _back.Dispose(); }
        }

        private sealed class Rig : IDisposable
        {
            internal readonly ConnectionManager Host, Client;
            internal readonly LobbyManager HostLobby;
            internal LobbyManager ClientLobby;
            internal readonly Relay Proxy;
            internal Rig()
            {
                LobbyManager.TimeProvider = () => 0;
                var hc = Config(); var cc = Config();
                Host = new ConnectionManager(new DirectUdpTransport(hc), hc);
                Client = new ConnectionManager(new DirectUdpTransport(cc), cc);
                Client.OnSessionCreated += s => ClientLobby = new LobbyManager(s, Client, Client.Router);
                Client.OnSessionEnded += () => ClientLobby?.Dispose();
                Host.HostSession("Host", 0); Host.Session.MaxPlayersTotal = 2;
                HostLobby = new LobbyManager(Host.Session, Host, Host.Router);
                Proxy = new Relay(Port((DirectUdpTransport)Host.Transport));
                Client.JoinSession("127.0.0.1", Proxy.Port);
                Until(() => Client.Session?.LocalPeerId == 2 && Proxy.OldAck != null && Proxy.OldWelcome != null, Pump);
                For(20);
            }
            internal void Pump()
            {
                Proxy.Pump(); Host.Update(.005f); HostLobby.Update();
                Client.Update(.005f); if (Client.HasSession) ClientLobby.Update();
                Thread.Sleep(2);
            }
            internal void For(int count) { for (int i = 0; i < count; i++) Pump(); }
            internal void Reconnect()
            {
                Proxy.HoldConnectAck = Proxy.HoldHostData = true;
                var transport = Client.Transport;
                string oldAttempt = Client.JoinAttempt;
                Client.Disconnect(); Client.Reconnect();
                Assert.AreSame(transport, Client.Transport);
                Assert.AreNotEqual(oldAttempt, Client.JoinAttempt);
                Until(() => Proxy.HeldConnectAck != null, Pump);
                Assert.IsFalse(Client.Transport.IsConnected);
            }
            public void Dispose()
            { ClientLobby?.Dispose(); Client.Dispose(); HostLobby.Dispose(); Host.Dispose(); Proxy.Dispose(); }
        }

        [Test]
        public void RetainedHostWelcome_CannotConsumeFreshSequenceZero_AcrossSameManagerReconnect()
        {
            using (var rig = new Rig())
            {
                var reserved = rig.Host.Session.GetPlayer(2);
                reserved.Kills = 7;
                rig.Host.Session.AllowMidSessionJoin = false;
                int incomingWelcomes = 0, admittedWelcomes = 0, reports = 0;
                Field<ReliabilityLayer>(rig.Client, "_reliability").OnDataReady += (_, data) => {
                    if (data[0] == (byte)PacketType.LobbyWelcome) admittedWelcomes++;
                };
                rig.Client.Transport.OnDataReceived += (_, data) => {
                    if (data.Length > 5 && data[0] == 0xFE && data[5] == (byte)PacketType.LobbyWelcome) incomingWelcomes++;
                };
                rig.Reconnect();
                rig.Client.Router.Register(PacketType.PerfReport, (_, data) => { Assert.AreEqual(0x42, data[1]); reports++; });
                rig.Proxy.Deliver(rig.Proxy.OldWelcome); rig.For(15); // Before the current ACK.
                Assert.AreEqual(0, incomingWelcomes);
                rig.Proxy.ReleaseAck();
                Until(() => rig.Proxy.HeldWelcome != null, rig.Pump);
                Assert.AreEqual(0u, BitConverter.ToUInt32(rig.Proxy.HeldWelcome, 11));
                int acks = rig.Proxy.WelcomeAcks;
                rig.Proxy.Deliver(rig.Proxy.OldWelcome); rig.For(15); // After the current ACK.
                int staleIngress = incomingWelcomes, staleAcks = rig.Proxy.WelcomeAcks - acks;
                rig.Proxy.HoldHostData = false;
                rig.Proxy.Deliver(rig.Proxy.HeldWelcome); rig.Proxy.Deliver(rig.Proxy.HeldWelcome);
                rig.For(100);
                TestContext.WriteLine($"staleIngress={staleIngress}; staleWelcomeAcks={staleAcks}; admitted={rig.Client.Session?.LocalPeerId == 2}; freshWelcomeIngress={incomingWelcomes - staleIngress}");
                Assert.AreEqual(0, staleIngress, "Retained host Welcome must be rejected before reliability sees sequence zero.");
                Assert.AreEqual(0, staleAcks, "A stale sequence cannot cause an ACK for the fresh Welcome.");
                Assert.AreEqual(2UL, rig.Client.Session?.LocalPeerId);
                Assert.AreEqual(1, admittedWelcomes, "The current Welcome must dispatch exactly once despite duplicate UDP delivery.");
                Assert.IsTrue(rig.Client.Session.IsReturningPlayer);
                Assert.AreSame(reserved, rig.Host.Session.GetPlayer(2)); Assert.AreEqual(7, reserved.Kills);
                int deliveries = 0;
                var reliability = Field<ReliabilityLayer>(rig.Client, "_reliability");
                reliability.OnDataReady += (_, data) => { if (data[0] == (byte)PacketType.PerfReport) deliveries++; };
                rig.Proxy.DuplicateHostData = true;
                rig.Host.SendReliable(2, new[] { (byte)PacketType.PerfReport, (byte)0x42 });
                Until(() => reports == 1 && rig.Host.GetReliablePendingCount() == 0, rig.Pump);
                rig.For(30);
                Assert.AreEqual(1, reports); Assert.AreEqual(1, deliveries);
                Assert.AreEqual(0, rig.Client.GetReliablePendingCount());
            }
        }

        [Test]
        public void RetainedHostAck_CannotRemoveFreshHelloPendingAtSequenceZero()
        {
            using (var rig = new Rig())
            {
                rig.Proxy.HoldClientData = true;
                rig.Reconnect();
                rig.Proxy.Deliver(rig.Proxy.OldAck); rig.For(10);
                rig.Proxy.ReleaseAck();
                Until(() => rig.Proxy.HeldClientData.Count > 0, rig.Pump);
                Assert.AreEqual(1, rig.Client.GetReliablePendingCount());
                rig.Proxy.Deliver(rig.Proxy.OldAck); rig.For(20);
                TestContext.WriteLine("pendingHelloAfterStaleHostAck=" + rig.Client.GetReliablePendingCount());
                Assert.AreEqual(1, rig.Client.GetReliablePendingCount(), "Old host ACK must not retire this attempt's Hello sequence zero.");
                rig.Proxy.HoldHostData = false; rig.Proxy.ReleaseHello();
                Until(() => rig.Client.Session?.LocalPeerId == 2 && rig.Client.GetReliablePendingCount() == 0, rig.Pump);
                Assert.IsTrue(rig.Client.Session.IsReturningPlayer);
            }
        }

        [Test]
        public void ClientHandshake_RejectsInvalidAcksAndPreAckData_ThenAllowsAuthenticatedRouteRefresh()
        {
            using (var host = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var movedHost = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var client = new DirectUdpTransport(Config()))
            {
                client.Connect("127.0.0.1", ((IPEndPoint)host.Client.LocalEndPoint).Port);
                var destination = new IPEndPoint(IPAddress.Loopback, Port(client));
                ulong token = Field<ulong>(client, "_clientToken");
                int deliveries = 0, connections = 0;
                client.OnDataReceived += (_, __) => deliveries++;
                client.OnPeerConnected += _ => connections++;
                foreach (var invalid in new[] { Ack(2, 0), Ack(2, token ^ 1), Ack(0, token), Ack(1, token), Ack(2, token).Take(12).ToArray() })
                    SendAndDrain(host, destination, client, invalid);
                SendAndDrain(movedHost, destination, client, Ack(2, null)); // Unauthenticated wrong endpoint.
                SendAndDrain(host, destination, client, Data(token, 0x21));
                Assert.IsFalse(client.IsConnected); Assert.AreEqual(0, deliveries);
                SendAndDrain(host, destination, client, Ack(2, token));
                Assert.IsTrue(client.IsConnected); Assert.AreEqual(1, connections);
                SendAndDrain(host, destination, client, Ack(2, null)); // No downgrade after V2 negotiation.
                SendAndDrain(host, destination, client, new byte[] { 0, 0, 0x22 });
                SendAndDrain(host, destination, client, Data(0, 0x23));
                SendAndDrain(host, destination, client, Data(token ^ 1, 0x24));
                Assert.AreEqual(0, deliveries);
                SendAndDrain(host, destination, client, Data(token, 0x25));
                Assert.AreEqual(1, deliveries);
                SendAndDrain(movedHost, destination, client, Ack(2, token));
                SendAndDrain(host, destination, client, Data(token, 0x26)); // Old endpoint no longer owns the route.
                SendAndDrain(movedHost, destination, client, Data(token, 0x27));
                Assert.AreEqual(2, deliveries); Assert.AreEqual(1, connections);
                client.Send(1, new byte[] { 0x28 }, false);
                movedHost.Client.ReceiveTimeout = 2000;
                var sender = new IPEndPoint(IPAddress.Any, 0);
                var sent = movedHost.Receive(ref sender);
                Assert.AreEqual(6, sent[0]); Assert.AreEqual(token, BitConverter.ToUInt64(sent, 1));
            }
        }

        [TestCase(false), TestCase(true)]
        public void HostBroadcast_RestampsEveryV2Recipient_AndNeverAdmitsLegacy(bool frame)
        {
            using (var host = new DirectUdpTransport(Config()))
            using (var a = new DirectUdpTransport(Config()))
            using (var b = new DirectUdpTransport(Config()))
            using (var legacy = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                ((ITransportAdmission)host).CanAcceptPendingConnection = () => true;
                host.StartHost(0); a.Connect("127.0.0.1", Port(host)); b.Connect("127.0.0.1", Port(host));
                Until(() => a.IsConnected && b.IsConnected, () => { host.Update(); a.Update(); b.Update(); });
                var destination = new IPEndPoint(IPAddress.Loopback, Port(host));
                byte[] connect = { 1, 0x54, 0x43, 0x41, 0x4D };
                legacy.Send(connect, connect.Length, destination);
                legacy.Client.ReceiveTimeout = 2000;
                var sender = new IPEndPoint(IPAddress.Any, 0);
                Until(() => legacy.Available > 0, host.Update);
                Assert.AreEqual(7, legacy.Receive(ref sender)[0], "a legacy CONNECT is refused, not admitted");
                Assert.AreEqual(2, host.ConnectedPeers.Count);
                int one = 0, two = 0;
                a.OnDataReceived += (_, d) => { CollectionAssert.AreEqual(new byte[] { 0x31, 0x32 }, d); one++; };
                b.OnDataReceived += (_, d) => { CollectionAssert.AreEqual(new byte[] { 0x31, 0x32 }, d); two++; };
                var buffer = new byte[22]; buffer[20] = 0x31; buffer[21] = 0x32;
                if (frame) host.BroadcastFrame(buffer, 20, 2, false);
                else host.Broadcast(new byte[] { 0x31, 0x32 }, false);
                Until(() => Ingress(a).Retained.Count == 1 && Ingress(b).Retained.Count == 1);
                Assert.AreEqual(Field<ulong>(a, "_clientToken"), BitConverter.ToUInt64(PeekRaw(a), 1));
                Assert.AreEqual(Field<ulong>(b, "_clientToken"), BitConverter.ToUInt64(PeekRaw(b), 1));
                a.Update(); b.Update(); Assert.AreEqual(1, one); Assert.AreEqual(1, two);
                Assert.AreEqual(0, legacy.Available, "no game data reaches a refused legacy sender");
                int hostData = 0; host.OnDataReceived += (_, __) => hostData++;
                SendAndDrain(Socket(a), destination, host, new byte[] { 0, 0, 0x33 });
                Assert.AreEqual(0, hostData, "A V2 sender cannot bypass incarnation checks with a legacy frame.");
            }
        }

        [Test]
        public void NegotiatedLegacyHost_StillDeliversLegacyDataAndKeepsRefreshScopedToItsEndpoint()
        {
            using (var host = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var client = new DirectUdpTransport(Config()))
            {
                client.Connect("127.0.0.1", ((IPEndPoint)host.Client.LocalEndPoint).Port);
                var destination = new IPEndPoint(IPAddress.Loopback, Port(client));
                int received = 0; client.OnDataReceived += (_, __) => received++;
                SendAndDrain(host, destination, client, Ack(2, null));
                Assert.IsTrue(client.IsConnected);
                SendAndDrain(host, destination, client, new byte[] { 0, 0, 0x41 });
                Assert.AreEqual(1, received);
                SendAndDrain(host, destination, client, Data(Field<ulong>(client, "_clientToken"), 0x42));
                Assert.AreEqual(1, received, "V2 data needs a confirmed V2 handshake.");
                SendAndDrain(host, destination, client, Ack(2, null));
                client.Send(1, new byte[] { 0x43 }, false);
                host.Client.ReceiveTimeout = 2000;
                var sender = new IPEndPoint(IPAddress.Any, 0);
                Assert.AreEqual(1, host.Receive(ref sender)[0]); // Original CONNECT.
                CollectionAssert.AreEqual(new byte[] { 0, 0, 0x43 }, host.Receive(ref sender));
            }
        }

        [TestCase("8", false), TestCase("9", true)]
        public void DestinationScopedRevision_RejectsOldVersionBeforeAdmission(string clientRevision, bool accepts)
        {
            string suffix = "/" + PluginMetadata.SupportedGameVersion + "/" + PluginMetadata.SupportedGameModuleId;
            var hc = Config(); hc.ModVersion = "TCAMP/9" + suffix;
            var cc = Config(); cc.ModVersion = "TCAMP/" + clientRevision + suffix;
            using (var host = new DirectUdpTransport(hc))
            using (var client = new DirectUdpTransport(cc))
            {
                int accepted = 0; host.OnPeerConnected += _ => accepted++;
                host.StartHost(0); client.Connect("127.0.0.1", Port(host));
                Until(() => client.IsConnected || client.StatusMessage.Contains("version mismatch"),
                    () => { host.Update(); client.Update(); });
                Assert.AreEqual(accepts, client.IsConnected);
                Assert.AreEqual(accepts ? 1 : 0, accepted);
                if (!accepts) StringAssert.Contains("host TCAMP/9/", client.StatusMessage);
            }
        }

        private static bool IsWelcome(byte[] d) => d.Length > 15 && d[0] == 6 && d[10] == 0xFE && d[15] == (byte)PacketType.LobbyWelcome;
        private static bool IsAck(byte[] d) => d.Length == 15 && d[0] == 6 && d[10] == 0xFF;
        private static byte[] Ack(ulong id, ulong? token)
        { var d = new byte[token.HasValue ? 17 : 9]; d[0] = 2; BitConverter.GetBytes(id).CopyTo(d, 1); if (token.HasValue) BitConverter.GetBytes(token.Value).CopyTo(d, 9); return d; }
        private static byte[] Data(ulong token, byte value)
        { var d = new byte[11]; d[0] = 6; BitConverter.GetBytes(token).CopyTo(d, 1); d[10] = value; return d; }
        private static T Field<T>(object o, string name) => (T)o.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(o);
        private static UdpClient Socket(DirectUdpTransport t) => Field<UdpClient>(t, "_udpClient");
        private static int Port(DirectUdpTransport t) => ((IPEndPoint)Socket(t).Client.LocalEndPoint).Port;
        private static BoundedDatagramQueue Ingress(DirectUdpTransport t) => Field<BoundedDatagramQueue>(Field<object>(t, "_receiveState"), "Queue");
        private static byte[] PeekRaw(DirectUdpTransport t)
        { var q = Ingress(t); return Field<byte[]>(((Array)Field<object>(q, "_entries")).GetValue(Field<int>(q, "_head")), "Data"); }
        private static void SendAndDrain(UdpClient from, IPEndPoint destination, DirectUdpTransport recipient, byte[] data)
        { from.Send(data, data.Length, destination); Until(() => Ingress(recipient).Retained.Count > 0); recipient.Update(); }
        private static void Until(Func<bool> done, Action pump = null)
        {
            var watch = Stopwatch.StartNew();
            while (!done() && watch.Elapsed.TotalSeconds < 4) { pump?.Invoke(); Thread.Sleep(2); }
            Assert.IsTrue(done(), "Expected local UDP condition did not complete.");
        }
    }
}
