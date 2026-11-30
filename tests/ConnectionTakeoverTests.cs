using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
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
    public class ConnectionTakeoverTests
    {
        private static TransportConfig Config(int capacity = 1) => new TransportConfig {
            MaxConnections = capacity, TimeoutSeconds = 10, ReconnectGraceSeconds = 30,
            KeepaliveInterval = .1f, EndpointRefreshInterval = 0 };

        private sealed class Client : IDisposable
        {
            internal readonly ConnectionManager Connection;
            internal LobbyManager Lobby;
            internal bool Pump = true;
            internal Client(string recovery, TransportConfig transportConfig = null)
            {
                var config = transportConfig ?? Config();
                Connection = new ConnectionManager(new DirectUdpTransport(config), config);
                if (recovery != null) Connection.ConfigureRecoveryStore(recovery);
                Connection.OnSessionCreated += s => Lobby = new LobbyManager(s, Connection, Connection.Router);
                Connection.OnSessionEnded += () => Lobby?.Dispose();
            }
            public void Dispose() { Lobby?.Dispose(); Connection.Dispose(); }
        }

        private sealed class Rig : IDisposable
        {
            internal readonly string Recovery = Path.Combine(Path.GetTempPath(), "tcamp-takeover-" + Guid.NewGuid().ToString("N"));
            internal readonly ConnectionManager Host;
            internal readonly LobbyManager Lobby;
            internal readonly List<Client> Clients = new List<Client>();
            internal readonly int Port;
            internal Action BeforePump;
            private readonly TransportConfig _clientConfig;
            internal Rig(int capacity = 1, TransportConfig transportConfig = null)
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("TakeoverTests"));
                LobbyManager.TimeProvider = () => 0;
                var config = transportConfig ?? Config(capacity);
                _clientConfig = transportConfig;
                Host = new ConnectionManager(new DirectUdpTransport(config), config);
                Host.HostSession("Host", 0); Host.Session.MaxPlayersTotal = capacity + 1;
                Lobby = new LobbyManager(Host.Session, Host, Host.Router);
                var udp = (UdpClient)typeof(DirectUdpTransport).GetField("_udpClient", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(Host.Transport);
                Port = ((IPEndPoint)udp.Client.LocalEndPoint).Port;
            }
            internal Client Join(bool returning = false, int? port = null)
            {
                var client = new Client(Recovery, _clientConfig); Clients.Add(client);
                if (returning) { Assert.IsTrue(client.Connection.CanReconnect); client.Connection.Reconnect(); }
                else client.Connection.JoinSession("127.0.0.1", port ?? Port);
                return client;
            }
            internal void Pump()
            {
                BeforePump?.Invoke();
                Host.Update(.01f); Lobby.Update();
                foreach (var c in Clients.Where(c => c.Pump)) { c.Connection.Update(.01f); if (c.Connection.HasSession) c.Lobby.Update(); }
                Thread.Sleep(5);
            }
            internal void Until(Func<bool> done, string message, double seconds = 3)
            {
                var watch = Stopwatch.StartNew();
                while (!done() && watch.Elapsed.TotalSeconds < seconds) Pump();
                Assert.IsTrue(done(), message);
            }
            public void Dispose()
            {
                foreach (var c in Clients) c.Dispose();
                Lobby.Dispose(); Host.Dispose();
                if (Directory.Exists(Recovery)) Directory.Delete(Recovery, true);
            }
        }

        // Real UDP forwarding, driven by the fixture's main-thread pump. Only
        // client DISCONNECT is dropped; handshake, reliability and admission run
        // unchanged. Retain the first route to replay delayed old wire data.
        private sealed class LostDisconnectProxy : IDisposable
        {
            private readonly UdpClient _front = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
            private readonly IPEndPoint _host;
            private readonly List<UdpClient> _routes = new List<UdpClient>();
            private readonly Dictionary<UdpClient, IPEndPoint> _clients = new Dictionary<UdpClient, IPEndPoint>();
            private UdpClient _route;
            internal readonly List<byte[]> Connects = new List<byte[]>();
            internal byte[] OldReport;
            internal byte[] OldDisconnect;
            internal int DroppedDisconnects;
            internal bool DropClientTraffic;
            internal int DroppedClientPackets;
            internal int Port => ((IPEndPoint)_front.Client.LocalEndPoint).Port;

            internal LostDisconnectProxy(int hostPort)
            { _host = new IPEndPoint(IPAddress.Loopback, hostPort); ChangeHostRoute(); }

            internal void ChangeHostRoute()
            {
                _route = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0));
                _routes.Add(_route);
            }

            internal void Pump()
            {
                while (_front.Available > 0)
                {
                    var sender = new IPEndPoint(IPAddress.Any, 0);
                    var data = Receive(_front, ref sender);
                    if (data == null) continue;
                    if (DropClientTraffic) { DroppedClientPackets++; continue; }
                    if (data.Length > 0 && data[0] == 0x03)
                    { OldDisconnect = data; DroppedDisconnects++; continue; }
                    _clients[_route] = sender;
                    if (data.Length >= 14 && data[0] == 0x01) Connects.Add(data);
                    if (data.Length == 12 && data[0] == 0x06 && data[10] == (byte)PacketType.PerfReport && data[11] == 0x11)
                        OldReport = data;
                    _route.Send(data, data.Length, _host);
                }
                foreach (var route in _routes)
                    while (route.Available > 0)
                    {
                        var sender = new IPEndPoint(IPAddress.Any, 0);
                        var data = Receive(route, ref sender);
                        if (data == null) continue;
                        if (data.Length == 25 && data[0] == 0x09) Challenges[BitConverter.ToUInt64(data, 1)] = data;
                        if (_clients.TryGetValue(route, out var client)) _front.Send(data, data.Length, client);
                    }
            }

            private static byte[] Receive(UdpClient socket, ref IPEndPoint sender)
            {
                try { return socket.Receive(ref sender); }
                catch (SocketException ex) when (ex.SocketErrorCode == SocketError.ConnectionReset
                    || ex.SocketErrorCode == SocketError.ConnectionRefused)
                { return null; } // ICMP for the locally closed old client socket.
            }

            internal void ReplayOldReport() => _routes[0].Send(OldReport, OldReport.Length, _host);
            internal void ReplayOldConnect() => _routes[0].Send(Connects[0], Connects[0].Length, _host);
            internal void ReplayOldDisconnect()
            {
                _routes[0].Send(OldDisconnect, OldDisconnect.Length, _host);
                // Both directions use the same incarnation scope. Deliver the
                // retained old scope from the client's recognized host endpoint too.
                _front.Send(OldDisconnect, OldDisconnect.Length, _clients[_route]);
            }
            internal void RefreshCurrentConnect() => _route.Send(Connects[Connects.Count - 1], Connects[Connects.Count - 1].Length, _host);
            internal readonly Dictionary<ulong, byte[]> Challenges = new Dictionary<ulong, byte[]>();
            // A sender at the admitted player's own route can answer the host's
            // address-bound cookie, so this still models an unproven new attempt.
            internal ulong SendUnprovenConnect()
            {
                var last = Connects[Connects.Count - 1];
                int cookieBytes = last[5] == 3 ? 16 : 0;
                var connect = new byte[last.Length - cookieBytes];
                Array.Copy(last, connect, 14); connect[5] = 2;
                Array.Copy(last, 14 + cookieBytes, connect, 14, last.Length - 14 - cookieBytes);
                ulong token = BitConverter.ToUInt64(connect, 6) ^ 0x12345678UL;
                if (token == 0) token = 1;
                BitConverter.GetBytes(token).CopyTo(connect, 6);
                _route.Send(connect, connect.Length, _host);
                return token;
            }
            internal bool CompleteUnprovenConnect(ulong token)
            {
                if (!Challenges.TryGetValue(token, out var challenge)) return false;
                var last = Connects[Connects.Count - 1];
                int cookieBytes = last[5] == 3 ? 16 : 0;
                var connect = new byte[last.Length - cookieBytes + 16];
                Array.Copy(last, connect, 14); connect[5] = 3;
                BitConverter.GetBytes(token).CopyTo(connect, 6);
                Array.Copy(challenge, 9, connect, 14, 16);
                Array.Copy(last, 14 + cookieBytes, connect, 30, last.Length - 14 - cookieBytes);
                _route.Send(connect, connect.Length, _host);
                return true;
            }
            internal void SendUnprovenData(ulong token, byte[] payload)
            {
                var data = new byte[10 + payload.Length]; data[0] = 0x06;
                BitConverter.GetBytes(token).CopyTo(data, 1); payload.CopyTo(data, 10);
                _route.Send(data, data.Length, _host);
            }
            public void Dispose()
            { _front.Dispose(); foreach (var route in _routes) route.Dispose(); }
        }

        [Test]
        public void OneWayBlackoutPastHostGrace_HealedTrafficStillDetectsLostWireWithoutManualReconnect()
        {
            var config = Config();
            config.TimeoutSeconds = .15f; config.ReconnectGraceSeconds = .3f;
            config.KeepaliveInterval = .03f; config.EndpointRefreshInterval = .05f;
            using (var rig = new Rig(transportConfig: config))
            using (var proxy = new LostDisconnectProxy(rig.Port))
            {
                rig.BeforePump = proxy.Pump;
                var client = rig.Join(port: proxy.Port);
                rig.Until(() => client.Connection.Session?.LocalPeerId == 2, "initial proxy admission");
                var player = rig.Host.Session.GetPlayer(2);
                proxy.DropClientTraffic = true;
                rig.Until(() => rig.Host.Transport.ConnectedPeers.Count == 0, "host must expire the one-way-silent wire");
                Assert.Greater(proxy.DroppedClientPackets, 0);
                Assert.IsFalse(player.IsConnected);
                Assert.IsTrue(client.Connection.IsConnected, "Host-to-client keepalives continued during the one-way outage.");
                proxy.DropClientTraffic = false;
                // The old token/route no longer belongs to this session. Unknown
                // PINGs must not keep manufacturing liveness after traffic heals.
                // No manual disconnect/reconnect is used to reveal the split.
                rig.Until(() => !client.Connection.HasSession, "healed old wire must report loss instead of remaining connected forever", seconds: 2);
                Assert.IsFalse(client.Connection.IsConnected);
                Assert.IsTrue(client.Connection.CanReconnect, "Normal proof-based recovery remains available.");
                Assert.IsEmpty(rig.Host.Transport.ConnectedPeers);
                Assert.AreSame(player, rig.Host.Session.GetPlayer(2));
            }
        }

        [Test]
        public void UnprovenNewTokenAtSameEndpoint_CannotRevokeOrImpersonateAdmittedWire()
        {
            using (var rig = new Rig())
            using (var proxy = new LostDisconnectProxy(rig.Port))
            {
                rig.BeforePump = proxy.Pump;
                var current = rig.Join(port: proxy.Port);
                rig.Until(() => current.Connection.Session?.LocalPeerId == 2, "initial proxy admission");
                var player = rig.Host.Session.GetPlayer(2);
                ulong admittedWire = current.Connection.Transport.LocalPeerId;
                int departures = 0, reports = 0;
                rig.Host.OnPeerLeft += _ => departures++;
                rig.Host.Router.Register(PacketType.PerfReport, (_, data) => {
                    Assert.AreEqual(0x11, data[1], "Pending wire data cannot impersonate the admitted player."); reports++; });
                ulong pendingToken = proxy.SendUnprovenConnect();
                rig.Until(() => proxy.CompleteUnprovenConnect(pendingToken), "the new attempt answers its address-bound cookie");
                rig.Until(() => rig.Host.Transport.ConnectedPeers.Count == 2, "new token must become a separate pending wire");
                Assert.IsTrue(player.IsConnected); Assert.AreEqual(0, departures);
                Assert.IsTrue(rig.Host.Transport.ConnectedPeers.Contains(admittedWire));
                proxy.SendUnprovenData(pendingToken, new[] { (byte)PacketType.PerfReport, (byte)0x33 });
                proxy.SendUnprovenData(pendingToken, new SessionHello { Attempt = Guid.NewGuid().ToString("N"),
                    Session = rig.Host.Session.SessionId, ResumeToken = "" }.Encode());
                current.Connection.SendUnreliable(1, new[] { (byte)PacketType.PerfReport, (byte)0x11 });
                rig.Until(() => reports == 1, "the admitted token must still route while another token is pending");
                for (int i = 0; i < 10; i++) rig.Pump();
                Assert.IsTrue(player.IsConnected); Assert.AreEqual(0, departures);
                rig.Host.Update(16); // Pending admission expires; its disconnect must not hit the shared old endpoint.
                for (int i = 0; i < 10; i++) rig.Pump();
                CollectionAssert.AreEquivalent(new[] { admittedWire }, rig.Host.Transport.ConnectedPeers);
                Assert.IsTrue(player.IsConnected); Assert.IsTrue(current.Connection.IsConnected);
                Assert.AreEqual(0, departures);
            }
        }

        [TestCase(false), TestCase(true)]
        public void SameManager_ReconnectAfterLostDisconnect_UsesFreshWireAndPreservesReservedPlayer(bool reuseHostEndpoint)
        {
            using (var rig = new Rig())
            using (var proxy = new LostDisconnectProxy(rig.Port))
            {
                rig.BeforePump = proxy.Pump;
                var current = rig.Join(port: proxy.Port);
                rig.Until(() => current.Connection.Session?.LocalPeerId == 2, "initial proxy admission");
                var manager = current.Connection;
                var transport = (DirectUdpTransport)manager.Transport;
                var oldWire = transport.LocalPeerId;
                string oldAttempt = manager.JoinAttempt;
                var player = rig.Host.Session.GetPlayer(2);
                rig.Host.Session.BeginPlayerLife(2); player.AwaitingFirstAircraft = false;
                player.Kills = 7; player.Assists = 3; rig.Host.Session.AllowMidSessionJoin = false;
                var reports = new List<byte>();
                rig.Host.Router.Register(PacketType.PerfReport, (peer, data) => {
                    Assert.AreEqual(2UL, peer); reports.Add(data[1]); });
                manager.SendUnreliable(1, new[] { (byte)PacketType.PerfReport, (byte)0x11 });
                rig.Until(() => reports.Count == 1 && proxy.OldReport != null, "original route exercised");
                Assert.AreEqual(0x11, reports[0]);
                var oldSocket = (UdpClient)typeof(DirectUdpTransport).GetField("_udpClient", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(transport);
                int oldPort = ((IPEndPoint)oldSocket.Client.LocalEndPoint).Port;
                int contactsBefore = proxy.Connects.Count;
                var elapsed = Stopwatch.StartNew();
                manager.Disconnect();
                proxy.Pump(); // Retain the departure for delayed replay after takeover.
                Assert.AreEqual(1, proxy.DroppedDisconnects);
                Assert.AreEqual(9, proxy.OldDisconnect.Length, "V2 departure must carry its incarnation.");
                Assert.IsTrue(player.IsConnected, "Host has not received a departure or expired the original wire.");
                Assert.IsTrue(rig.Host.Transport.ConnectedPeers.Contains(oldWire));
                if (!reuseHostEndpoint) proxy.ChangeHostRoute();
                // Keep the retired client port occupied so replies to an old route
                // cannot accidentally reach a newly OS-assigned socket.
                using (var reserve = new UdpClient(oldPort))
                {
                    Assert.IsTrue(manager.CanReconnect);
                    manager.Reconnect();
                    Assert.AreSame(manager, current.Connection); Assert.AreSame(transport, manager.Transport);
                    Assert.AreNotEqual(oldAttempt, manager.JoinAttempt);
                    rig.Until(() => manager.Session?.LocalPeerId == 2,
                        "same manager must reclaim its player before host timeout after losing DISCONNECT");
                    Assert.Less(elapsed.Elapsed.TotalSeconds, 10, "Must complete before the host's original timeout.");
                    Assert.Greater(proxy.Connects.Count, contactsBefore);
                    Assert.AreNotEqual(BitConverter.ToUInt64(proxy.Connects[0], 6),
                        BitConverter.ToUInt64(proxy.Connects[contactsBefore], 6), "Explicit reconnect needs a new wire token.");
                    Assert.AreNotEqual(oldWire, transport.LocalPeerId);
                    Assert.IsTrue(manager.Session.IsReturningPlayer);
                    Assert.AreSame(player, rig.Host.Session.GetPlayer(2));
                    Assert.AreEqual(1u, player.LifeId); Assert.IsTrue(player.IsAlive);
                    Assert.AreEqual(7, player.Kills); Assert.AreEqual(3, player.Assists);
                    Assert.AreEqual(2, rig.Host.Session.PlayerCount);
                    CollectionAssert.AreEquivalent(new[] { transport.LocalPeerId }, rig.Host.Transport.ConnectedPeers);
                    manager.SendReliable(1, new[] { (byte)PacketType.PerfReport, (byte)0x22 });
                    rig.Until(() => reports.Count == 2, "replacement reliable data must survive restarted sequence numbers");
                    Assert.AreEqual(0x22, reports[1]);
                    // Replay CONNECT first: it must not recreate A or retire B
                    // before old DATA_V2 arrives, including at the reused endpoint.
                    for (int i = 0; i < 5; i++)
                    { proxy.ReplayOldConnect(); proxy.ReplayOldReport(); proxy.ReplayOldDisconnect(); rig.Pump(); }
                    for (int i = 0; i < 15; i++) rig.Pump();
                    CollectionAssert.AreEqual(new byte[] { 0x11, 0x22 }, reports, "Retired token/route cannot control the replacement player.");
                    Assert.IsTrue(player.IsConnected); Assert.IsTrue(manager.IsConnected);
                    CollectionAssert.AreEquivalent(new[] { transport.LocalPeerId }, rig.Host.Transport.ConnectedPeers);
                    ulong replacementWire = transport.LocalPeerId;
                    proxy.RefreshCurrentConnect();
                    for (int i = 0; i < 10; i++) rig.Pump();
                    Assert.AreEqual(replacementWire, transport.LocalPeerId, "Duplicate current CONNECT must re-ACK its existing wire.");
                    Assert.IsTrue(manager.IsConnected); Assert.IsTrue(player.IsConnected);
                }
            }
        }

        [TestCase(1), TestCase(3)]
        public void FreshProcess_ReplacesActiveConnectionBeforeTimeout_AndOldPacketsCannotControlPlayer(int repeats)
        {
            using (var rig = new Rig())
            {
                var current = rig.Join();
                rig.Until(() => current.Connection.Session?.LocalPeerId == 2, "initial admission");
                var player = rig.Host.Session.GetPlayer(2);
                rig.Host.Session.BeginPlayerLife(2); player.AwaitingFirstAircraft = false;
                player.Kills = 7; player.Assists = 3;
                rig.Host.Session.AllowMidSessionJoin = false;
                int received = 0; ulong receivedPeer = 0;
                rig.Host.Router.Register(PacketType.PerfReport, (peer, _) => { receivedPeer = peer; received++; });
                for (int attempt = 0; attempt < repeats; attempt++)
                {
                    var old = current; old.Pump = false; // abrupt loss: no disconnect reaches the host
                    ulong oldWire = old.Connection.Transport.LocalPeerId;
                    Assert.IsTrue(player.IsConnected);
                    current = rig.Join(returning: true);
                    rig.Until(() => current.Connection.Session?.LocalPeerId == 2,
                        "A fresh process must reclaim its full-lobby place without waiting for the 40-second timeout");
                    Assert.IsTrue(current.Connection.Session.IsReturningPlayer);
                    Assert.AreSame(player, rig.Host.Session.GetPlayer(2));
                    Assert.AreEqual(1u, player.LifeId); Assert.IsTrue(player.IsAlive);
                    Assert.AreEqual(7, player.Kills); Assert.AreEqual(3, player.Assists);
                    Assert.AreEqual(2, rig.Host.Session.PlayerCount);
                    CollectionAssert.AreEquivalent(new[] { current.Connection.Transport.LocalPeerId }, rig.Host.Transport.ConnectedPeers);
                    Assert.AreNotEqual(oldWire, current.Connection.Transport.LocalPeerId);
                    int before = received;
                    old.Connection.SendUnreliable(1, new[] { (byte)PacketType.PerfReport });
                    current.Connection.SendUnreliable(1, new[] { (byte)PacketType.PerfReport });
                    rig.Until(() => received == before + 1, "replacement input must reach the existing logical player");
                    for (int i = 0; i < 10; i++) rig.Pump();
                    Assert.AreEqual(before + 1, received, "retired connection must not route any input");
                    Assert.AreEqual(2UL, receivedPeer);
                    old.Pump = true;
                    rig.Until(() => !old.Connection.HasSession, "the old process must be disconnected");
                    Assert.IsTrue(player.IsConnected, "a delayed old disconnect cannot remove its replacement");
                }
            }
        }

        [TestCase("new"), TestCase("proof"), TestCase("session")]
        public void UnauthenticatedFullLobbyJoin_CannotReplaceTheActivePlayer(string kind)
        {
            using (var rig = new Rig())
            {
                var original = rig.Join();
                rig.Until(() => original.Connection.Session?.LocalPeerId == 2, "initial admission");
                var player = rig.Host.Session.GetPlayer(2);
                var guest = new Client(null); rig.Clients.Add(guest);
                if (kind != "new")
                {
                    // The transport contact is deliberately real; only the saved
                    // application proof/session is invalid in this attempt.
                    foreach (var field in new[] { "_resumeAddress", "_resumePort", "_resumeSession", "_resumeToken", "_resumeTransport" })
                    {
                        var f = typeof(ConnectionManager).GetField(field, BindingFlags.Instance | BindingFlags.NonPublic);
                        f.SetValue(guest.Connection, f.GetValue(original.Connection));
                    }
                    string changed = kind == "proof" ? "_resumeToken" : "_resumeSession";
                    typeof(ConnectionManager).GetField(changed, BindingFlags.Instance | BindingFlags.NonPublic)
                        .SetValue(guest.Connection, kind == "proof" ? (object)new string('0', 64) : rig.Host.Session.SessionId ^ 1UL);
                }
                guest.Connection.JoinSession("127.0.0.1", rig.Port);
                rig.Until(() => !guest.Connection.HasSession, "invalid/new claims must receive a full-lobby refusal");
                StringAssert.Contains("full", guest.Connection.StatusMessage);
                Assert.IsTrue(original.Connection.HasSession); Assert.IsTrue(player.IsConnected);
                Assert.AreSame(player, rig.Host.Session.GetPlayer(2)); Assert.AreEqual(2, rig.Host.Session.PlayerCount);
                Assert.IsTrue(rig.Host.Transport.ConnectedPeers.Contains(original.Connection.Transport.LocalPeerId));
            }
        }

        [Test]
        public void PendingHandshakes_AreBoundedTimedOutAndExcludedFromGameTraffic()
        {
            using (var rig = new Rig())
            using (var one = new DirectUdpTransport(Config()))
            using (var two = new DirectUdpTransport(Config()))
            using (var overflow = new DirectUdpTransport(Config()))
            {
                var original = rig.Join();
                rig.Until(() => original.Connection.Session?.LocalPeerId == 2, "initial admission");
                one.Connect("127.0.0.1", rig.Port); two.Connect("127.0.0.1", rig.Port);
                rig.Until(() => { one.Update(); two.Update(); return one.IsConnected && two.IsConnected; }, "bounded pending handshakes");
                Assert.AreEqual(3, rig.Host.Transport.ConnectedPeers.Count);
                int leaked = 0, routed = 0;
                one.OnDataReceived += (_, __) => leaked++;
                two.OnDataReceived += (_, __) => leaked++;
                rig.Host.Router.Register(PacketType.PerfReport, (_, __) => routed++);
                one.Send(1, new[] { (byte)PacketType.PerfReport }, false);
                var frame = new byte[32]; frame[20] = (byte)PacketType.PerfReport;
                rig.Host.BroadcastUnreliableFrame(frame, 20, 1);
                rig.Host.BroadcastReliable(new[] { (byte)PacketType.PerfReport });
                overflow.Connect("127.0.0.1", rig.Port);
                for (int i = 0; i < 25; i++) { rig.Pump(); one.Update(); two.Update(); overflow.Update(); }
                Assert.IsFalse(overflow.IsConnected); StringAssert.Contains("full", overflow.StatusMessage);
                Assert.AreEqual(0, leaked); Assert.AreEqual(0, routed);
                // A raw peer never ACKs its refusal; expiry must discard that
                // reliable response as well as releasing the pending socket.
                one.Send(1, new SessionHello { Attempt = Guid.NewGuid().ToString("N"), ResumeToken = "" }.Encode(), false);
                rig.Until(() => rig.Host.GetReliablePendingCount() > 0, "reliable refusal queued");
                rig.Host.Update(16);
                Assert.AreEqual(1, rig.Host.Transport.ConnectedPeers.Count, "silent pending handshakes must expire");
                for (int i = 0; i < 10; i++) rig.Pump();
                Assert.AreEqual(0, rig.Host.GetReliablePendingCount(), "expired handshakes must not retain reliable sends");
                Assert.IsTrue(rig.Host.Session.GetPlayer(2).IsConnected);
            }
        }

        [Test]
        public void RejectedWire_FreesPendingSlotImmediately_BlocksHelloFlood_AndBlocksFragmentReassembly()
        {
            using (var rig = new Rig())
            using (var attacker = new DirectUdpTransport(Config()))
            {
                var original = rig.Join();
                rig.Until(() => original.Connection.Session?.LocalPeerId == 2, "initial admission");
                attacker.Connect("127.0.0.1", rig.Port);
                rig.Until(() => { attacker.Update(); return attacker.IsConnected; }, "pending wire connected");

                // Unadmitted wire must not enter FragmentReassembly via RELIABLE_FRAGMENT.
                var frag = new byte[5 + 17 + 128];
                frag[0] = 0xFE; // RELIABLE_DATA
                BitConverter.GetBytes(1u).CopyTo(frag, 1);
                frag[5] = 0xFD; // RELIABLE_FRAGMENT
                BitConverter.GetBytes(1u).CopyTo(frag, 6);
                BitConverter.GetBytes(0u).CopyTo(frag, 10);
                BitConverter.GetBytes(2u).CopyTo(frag, 14);
                BitConverter.GetBytes(256u).CopyTo(frag, 18);
                attacker.Send(1, frag, false);
                for (int i = 0; i < 8; i++) { rig.Pump(); attacker.Update(); }
                var rel = (ReliabilityLayer)typeof(ConnectionManager).GetField("_reliability", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(rig.Host);
                Assert.AreEqual(0, rel.FragmentState.Count, "unadmitted wire cannot allocate FragmentReassembly transfers");
                Assert.AreEqual(0L, rel.FragmentState.ReservedBytes, "unadmitted wire cannot reserve FragmentReassembly bytes");

                // Flooding SessionHello from a full-lobby rejected wire must queue only 1 reliable refusal.
                byte[] hello = new SessionHello { Attempt = Guid.NewGuid().ToString("N"), ResumeToken = "" }.Encode();
                for (int i = 0; i < 30; i++) attacker.Send(1, hello, false);
                for (int i = 0; i < 10; i++) { rig.Pump(); attacker.Update(); }
                Assert.AreEqual(1, rig.Host.GetReliablePendingCount(), "SessionHello flood must not grow host reliable queue unboundedly");

                // Returning player must still reclaim immediately without waiting 15s for rejected wire expiry.
                original.Pump = false;
                var returning = rig.Join(returning: true);
                rig.Until(() => returning.Connection.Session?.LocalPeerId == 2, "returning player must not be locked out by rejected wire");
            }
        }
    }
}
