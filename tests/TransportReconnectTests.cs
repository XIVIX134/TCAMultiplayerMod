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
    /// <summary>
    /// Loopback UDP tests for the reconnect grace window in DirectUdpTransport.
    /// A peer that goes silent past TimeoutSeconds must NOT be reported as
    /// disconnected until ReconnectGraceSeconds also elapses; if traffic resumes
    /// inside the window the connection survives. An explicit DISCONNECT packet
    /// still takes effect immediately.
    ///
    /// These tests use real sockets and wall-clock time with wide margins
    /// (grace window 3x the silence we inject), so they run serially.
    /// </summary>
    [TestFixture]
    [NonParallelizable]
    public class TransportReconnectTests
    {
        private const byte PktData = 0x00;
        private const byte PktConnect = 0x01;
        private const byte PktConnectAck = 0x02;
        private const byte PktDataV2 = 0x06;
        private static readonly byte[] ConnectMagic = { 0x54, 0x43, 0x41, 0x4D };

        private static int _nextPort = 27801;

        [OneTimeSetUp]
        public void SetUpLogging()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("Test"));
        }

        private static TransportConfig MakeConfig(ulong clientToken = 0) => new TransportConfig
        {
            KeepaliveInterval = 0.05f,
            TimeoutSeconds = 0.4f,
            ReconnectGraceSeconds = 1.6f,
            EndpointRefreshInterval = 0f,
            ClientToken = clientToken,
        };

        private static TransportConfig MakeVersionConfig(string modVersion, ulong clientToken = 0)
        {
            var config = MakeConfig(clientToken);
            config.ModVersion = modVersion;
            return config;
        }

        private static string EndpointAddressText(string endpoint)
        {
            int separator = endpoint?.LastIndexOf(':') ?? -1;
            return separator > 0 ? endpoint.Substring(0, separator) : endpoint;
        }

        /// <summary>Pump update loops for a fixed duration. Pass pumpB=false to simulate peer B going silent.</summary>
        private static void Pump(DirectUdpTransport a, DirectUdpTransport b, double seconds, bool pumpB = true)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < seconds)
            {
                a.Update();
                if (pumpB) b.Update();
                Thread.Sleep(10);
            }
        }

        private static bool PumpUntil(Func<bool> condition, DirectUdpTransport a, DirectUdpTransport b, double timeoutSeconds)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < timeoutSeconds)
            {
                a.Update();
                b.Update();
                if (condition()) return true;
                Thread.Sleep(10);
            }
            return condition();
        }

        private static bool PumpUntil(Func<bool> condition, DirectUdpTransport transport, double timeoutSeconds)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < timeoutSeconds)
            {
                transport.Update();
                if (condition()) return true;
                Thread.Sleep(10);
            }
            return condition();
        }

        private static bool PumpUntil(Func<bool> condition, ConnectionManager a, ConnectionManager b, double timeoutSeconds)
        {
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed.TotalSeconds < timeoutSeconds)
            {
                a.Update(0.01f);
                b.Update(0.01f);
                if (condition()) return true;
                Thread.Sleep(10);
            }
            return condition();
        }

        private static TransportConfig MakeQuietConfig() => new TransportConfig
        {
            KeepaliveInterval = 30f,
            TimeoutSeconds = 30f,
            ReconnectGraceSeconds = 30f,
            EndpointRefreshInterval = 0f,
        };

        private static T GetTransportField<T>(DirectUdpTransport transport, string name)
            => (T)typeof(DirectUdpTransport).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
                .GetValue(transport);

        [Test]
        public void FullHost_ExplainsRejectionImmediatelyWithoutDroppingExistingPlayer()
        {
            var config = MakeQuietConfig(); config.MaxConnections = 1;
            using (var host = new DirectUdpTransport(config))
            using (var first = new DirectUdpTransport(MakeQuietConfig()))
            using (var deniedTransport = new DirectUdpTransport(MakeQuietConfig()))
            using (var denied = new ConnectionManager(deniedTransport))
            {
                host.StartHost(0);
                int port = ((IPEndPoint)GetTransportField<UdpClient>(host, "_udpClient").Client.LocalEndPoint).Port;
                first.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => first.IsConnected, host, first, 2));
                denied.JoinSession("127.0.0.1", port);
                var elapsed = Stopwatch.StartNew();
                while (denied.HasSession && elapsed.Elapsed.TotalSeconds < 2)
                { host.Update(); first.Update(); denied.Update(.01f); Thread.Sleep(10); }
                Assert.IsFalse(denied.HasSession, "A full host must explain refusal instead of leaving the client waiting for an unreachable-host timeout");
                StringAssert.Contains("full", denied.StatusMessage);
                Assert.IsTrue(host.IsConnected); Assert.IsTrue(first.IsConnected);
                Assert.AreEqual(1, host.ConnectedPeers.Count);
            }
        }

        [Test]
        public void AutomaticRouting_DoesNotPinTheClientToTheFirstInterface()
        {
            using (var host = new DirectUdpTransport(MakeQuietConfig()))
            using (var client = new DirectUdpTransport(MakeQuietConfig()))
            {
                host.StartHost(0);
                int port = ((IPEndPoint)GetTransportField<UdpClient>(host, "_udpClient").Client.LocalEndPoint).Port;
                client.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 2));
                Assert.AreEqual(IPAddress.Any,
                    ((IPEndPoint)GetTransportField<UdpClient>(client, "_udpClient").Client.LocalEndPoint).Address,
                    "Automatic routing must remain free to follow a new OS route instead of pinning the startup adapter");
                byte[] received = null;
                host.OnDataReceived += (_, data) => received = data;
                client.Send(1, new byte[] { 42 }, false);
                Assert.IsTrue(PumpUntil(() => received != null, host, client, 2));
                CollectionAssert.AreEqual(new byte[] { 42 }, received);
            }
        }

        [TestCase("10.80.12.34")]
        [TestCase("26.80.12.34")]
        public void ManualInterface_AllowsRoutedDestinationsOutsideItsOwnSubnet(string destination)
        {
            IPAddress local = null;
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                if (nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                    foreach (var item in nic.GetIPProperties().UnicastAddresses)
                        if (item.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(item.Address))
                            local = item.Address;
            if (local == null) Assert.Ignore("This check requires an active IPv4 adapter");
            var arguments = new object[] { local, IPAddress.Parse(destination), null };
            bool accepted = (bool)typeof(DirectUdpTransport).GetMethod("ShouldUseManualBindAddress",
                BindingFlags.NonPublic | BindingFlags.Static).Invoke(null, arguments);
            Assert.IsTrue(accepted, "A valid explicit interface must not be rejected based on guessed address families: " + arguments[2]);
        }

        [Test]
        public void HostWithAutomaticPort_StillListensOnEveryInterface()
        {
            var config = MakeQuietConfig();
            config.LocalBindAddress = "127.0.0.1";
            using (var host = new DirectUdpTransport(config))
            {
                host.StartHost(0);
                Assert.AreEqual(IPAddress.Any,
                    ((IPEndPoint)GetTransportField<UdpClient>(host, "_udpClient").Client.LocalEndPoint).Address);
            }
        }

        [Test]
        public void AutomaticRouting_ExchangesDataThroughEveryActiveLocalIPv4Address()
        {
            var addresses = new HashSet<IPAddress> { IPAddress.Loopback };
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces())
                if (nic.OperationalStatus == System.Net.NetworkInformation.OperationalStatus.Up)
                    foreach (var item in nic.GetIPProperties().UnicastAddresses)
                        if (item.Address.AddressFamily == AddressFamily.InterNetwork) addresses.Add(item.Address);
            using (var host = new DirectUdpTransport(MakeQuietConfig()))
            {
                host.StartHost(0);
                int port = ((IPEndPoint)GetTransportField<UdpClient>(host, "_udpClient").Client.LocalEndPoint).Port;
                foreach (var address in addresses)
                {
                    using (var client = new DirectUdpTransport(MakeQuietConfig()))
                    {
                        client.Connect(address.ToString(), port);
                        Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 2), address.ToString());
                        byte[] response = null;
                        client.OnDataReceived += (_, data) => response = data;
                        host.Send(client.LocalPeerId, new byte[] { 42 }, false);
                        Assert.IsTrue(PumpUntil(() => response != null, host, client, 2), "No reply through " + address);
                        CollectionAssert.AreEqual(new byte[] { 42 }, response);
                        TestContext.WriteLine("UDP handshake and reply passed through " + address);
                    }
                    host.Update();
                }
            }
        }

        [Test]
        [Platform("Win")]
        public void ReceiveConnectionReset_AllowsSubsequentHandshakeAndData()
        {
            using (var host = new DirectUdpTransport(MakeQuietConfig()))
            using (var client = new DirectUdpTransport(MakeQuietConfig()))
            {
                host.StartHost(0);
                var socket = GetTransportField<UdpClient>(host, "_udpClient");
                int hostPort = ((IPEndPoint)socket.Client.LocalEndPoint).Port;
                int closedPort;
                using (var reserve = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
                    closedPort = ((IPEndPoint)reserve.Client.LocalEndPoint).Port;

                // Windows reports the ICMP port-unreachable response as a receive-side
                // ConnectionReset. The listening socket must remain usable afterward.
                socket.Send(new byte[] { 0 }, 1, new IPEndPoint(IPAddress.Loopback, closedPort));
                Thread.Sleep(150);

                client.Connect("127.0.0.1", hostPort);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 2.0),
                    "a receive-side connection reset stopped the listener from accepting a new peer");

                byte[] hostReceived = null, clientReceived = null;
                host.OnDataReceived += (peer, data) => hostReceived = data;
                client.OnDataReceived += (peer, data) => clientReceived = data;
                var payload = new byte[] { 102, 42 };
                client.Send(1, payload, reliable: false);
                host.Send(client.LocalPeerId, payload, reliable: false);
                Assert.IsTrue(PumpUntil(() => hostReceived != null && clientReceived != null, host, client, 2.0),
                    "connected peers could not exchange data after the socket error");
                CollectionAssert.AreEqual(payload, hostReceived);
                CollectionAssert.AreEqual(payload, clientReceived);
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void UnexpectedReceiveSocketClose_EndsSessionOnUpdateAndAllowsRetry(bool failHost)
        {
            var hostTransport = new DirectUdpTransport(MakeQuietConfig());
            var clientTransport = new DirectUdpTransport(MakeQuietConfig());
            using (var host = new ConnectionManager(hostTransport, MakeQuietConfig()))
            using (var client = new ConnectionManager(clientTransport, MakeQuietConfig()))
            {
                host.HostSession("Host", 0);
                int port = ((IPEndPoint)GetTransportField<UdpClient>(hostTransport, "_udpClient").Client.LocalEndPoint).Port;
                client.JoinSession("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 2.0));

                var failedTransport = failHost ? hostTransport : clientTransport;
                var failedConnection = failHost ? host : client;
                var receiver = GetTransportField<Thread>(failedTransport, "_receiveThread");
                int mainThread = Thread.CurrentThread.ManagedThreadId;
                int ended = 0;
                var disconnected = new List<ulong>();
                var callbackThreads = new List<int>();
                failedConnection.OnSessionEnded += () =>
                {
                    ended++;
                    callbackThreads.Add(Thread.CurrentThread.ManagedThreadId);
                };
                failedTransport.OnPeerDisconnected += peer =>
                {
                    disconnected.Add(peer);
                    callbackThreads.Add(Thread.CurrentThread.ManagedThreadId);
                };
                failedTransport.OnStatusChanged += message => callbackThreads.Add(Thread.CurrentThread.ManagedThreadId);

                GetTransportField<UdpClient>(failedTransport, "_udpClient").Close();
                Assert.IsTrue(receiver.Join(2000), "closing the socket did not stop the receive worker");
                Assert.IsTrue(failedConnection.HasSession, "the worker mutated session state outside Update");
                Assert.IsEmpty(callbackThreads, "the worker dispatched a callback outside Update");

                failedConnection.Update(0.01f);
                Assert.IsFalse(failedTransport.IsConnected, "dead receiver still reports connected");
                Assert.IsFalse(failedConnection.HasSession, "dead receiver left the session active");
                Assert.AreEqual(0, failedTransport.ConnectedPeers.Count);
                Assert.AreEqual(1, ended);
                CollectionAssert.AreEqual(new[] { failHost ? clientTransport.LocalPeerId : 1UL }, disconnected);
                Assert.That(callbackThreads, Is.All.EqualTo(mainThread));
                StringAssert.Contains("UDP receive failed", failedConnection.StatusMessage);
                failedConnection.Update(0.01f);
                Assert.AreEqual(1, ended, "failure was dispatched twice");

                host.Disconnect();
                client.Disconnect();
                host.HostSession("Retry", 0);
                port = ((IPEndPoint)GetTransportField<UdpClient>(hostTransport, "_udpClient").Client.LocalEndPoint).Port;
                client.JoinSession("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 2.0), "retry did not connect");
                byte[] received = null;
                host.Router.Register(TCAMultiplayer.Protocol.PacketType.Chat, (peer, data) => received = data);
                var payload = new byte[] { 102, 43 };
                client.SendUnreliable(1, payload);
                Assert.IsTrue(PumpUntil(() => received != null, host, client, 2.0), "retry could not deliver data");
                CollectionAssert.AreEqual(payload, received);
            }
        }

        [Test]
        public void UnexpectedReceiveSocketClose_EndsEmptyHostSessionAndAllowsRetry()
        {
            var transport = new DirectUdpTransport(MakeQuietConfig());
            using (var host = new ConnectionManager(transport, MakeQuietConfig()))
            using (var client = new DirectUdpTransport(MakeQuietConfig()))
            {
                host.HostSession("Empty host", 0);
                var receiver = GetTransportField<Thread>(transport, "_receiveThread");
                var failureThreads = new List<int>();
                int mainThread = Thread.CurrentThread.ManagedThreadId;
                host.OnConnectionFailed += reason => failureThreads.Add(Thread.CurrentThread.ManagedThreadId);
                GetTransportField<UdpClient>(transport, "_udpClient").Close();
                Assert.IsTrue(receiver.Join(2000));
                Assert.IsEmpty(failureThreads);

                host.Update(0.01f);
                Assert.IsFalse(host.HasSession, "empty host remained active after receiver failure");
                Assert.IsFalse(host.IsConnected);
                StringAssert.Contains("UDP receive failed", host.StatusMessage);
                CollectionAssert.AreEqual(new[] { mainThread }, failureThreads);

                host.HostSession("Retry", 0);
                int port = ((IPEndPoint)GetTransportField<UdpClient>(transport, "_udpClient").Client.LocalEndPoint).Port;
                client.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, transport, client, 2.0));
            }
        }

        [Test]
        public void UnexpectedReceiveSocketClose_EndsPendingJoinAndAllowsRetry()
        {
            var transport = new DirectUdpTransport(MakeQuietConfig());
            using (var client = new ConnectionManager(transport, MakeQuietConfig()))
            using (var silentHost = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var host = new DirectUdpTransport(MakeQuietConfig()))
            {
                int port = ((IPEndPoint)silentHost.Client.LocalEndPoint).Port;
                client.JoinSession("127.0.0.1", port);
                Assert.IsFalse(client.IsConnected);
                var receiver = GetTransportField<Thread>(transport, "_receiveThread");
                var callbackThreads = new List<int>();
                int mainThread = Thread.CurrentThread.ManagedThreadId;
                client.OnSessionEnded += () => callbackThreads.Add(Thread.CurrentThread.ManagedThreadId);

                GetTransportField<UdpClient>(transport, "_udpClient").Close();
                Assert.IsTrue(receiver.Join(2000));
                Assert.IsEmpty(callbackThreads);
                client.Update(0.01f);
                Assert.IsFalse(client.HasSession, "failed receiver left the unacknowledged join active");
                StringAssert.Contains("UDP receive failed", client.StatusMessage);
                CollectionAssert.AreEqual(new[] { mainThread }, callbackThreads);

                host.StartHost(0);
                port = ((IPEndPoint)GetTransportField<UdpClient>(host, "_udpClient").Client.LocalEndPoint).Port;
                client.JoinSession("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, transport, 2.0));
            }
        }

        [Test]
        public void NormalDisconnect_DoesNotReportReceiveFailureAfterRestart()
        {
            var transport = new DirectUdpTransport(MakeQuietConfig());
            using (var host = new ConnectionManager(transport, MakeQuietConfig()))
            using (var client = new DirectUdpTransport(MakeQuietConfig()))
            {
                var failures = new List<string>();
                host.OnConnectionFailed += failures.Add;
                host.OnStatusMessage += message =>
                {
                    if (message.Contains("UDP receive failed")) failures.Add(message);
                };
                host.HostSession("Host", 0);
                var receiver = GetTransportField<Thread>(transport, "_receiveThread");
                host.Disconnect();
                Assert.IsTrue(receiver.Join(2000));
                host.Update(0.01f);
                host.HostSession("Restart", 0);
                host.Update(0.01f);
                int port = ((IPEndPoint)GetTransportField<UdpClient>(transport, "_udpClient").Client.LocalEndPoint).Port;
                client.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, transport, client, 2.0));
                Assert.IsEmpty(failures, "normal shutdown leaked a receive failure into the next session");
            }
        }

        private static byte[] BuildLegacyConnect()
        {
            var packet = new byte[1 + ConnectMagic.Length];
            packet[0] = PktConnect;
            Buffer.BlockCopy(ConnectMagic, 0, packet, 1, ConnectMagic.Length);
            return packet;
        }

        private static byte[] BuildLegacyConnectAck(ulong assignedPeerId)
        {
            var packet = new byte[9];
            packet[0] = PktConnectAck;
            WriteUInt64LE(packet, 1, assignedPeerId);
            return packet;
        }

        private static byte[] ReceiveUdp(UdpClient socket, string description)
        {
            var endpoint = new IPEndPoint(IPAddress.Any, 0);
            try
            {
                return socket.Receive(ref endpoint);
            }
            catch (SocketException ex)
            {
                Assert.Fail($"{description}: {ex.SocketErrorCode}");
                return null;
            }
        }

        private static ulong ReadUInt64LE(byte[] buf, int offset)
        {
            return (ulong)buf[offset]
                 | ((ulong)buf[offset + 1] << 8)
                 | ((ulong)buf[offset + 2] << 16)
                 | ((ulong)buf[offset + 3] << 24)
                 | ((ulong)buf[offset + 4] << 32)
                 | ((ulong)buf[offset + 5] << 40)
                 | ((ulong)buf[offset + 6] << 48)
                 | ((ulong)buf[offset + 7] << 56);
        }

        private static void WriteUInt64LE(byte[] buf, int offset, ulong value)
        {
            buf[offset]     = (byte)(value);
            buf[offset + 1] = (byte)(value >> 8);
            buf[offset + 2] = (byte)(value >> 16);
            buf[offset + 3] = (byte)(value >> 24);
            buf[offset + 4] = (byte)(value >> 32);
            buf[offset + 5] = (byte)(value >> 40);
            buf[offset + 6] = (byte)(value >> 48);
            buf[offset + 7] = (byte)(value >> 56);
        }

        [Test]
        public void HostSilence_WithinGrace_ClientStaysConnectedAndRecovers()
        {
            int port = _nextPort++;
            var host = new DirectUdpTransport(MakeConfig());
            var client = new DirectUdpTransport(MakeConfig());
            var clientDisconnects = new List<ulong>();
            client.OnPeerDisconnected += id => clientDisconnects.Add(id);

            try
            {
                host.StartHost(port);
                client.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 5.0), "client failed to connect");

                // Host goes silent: past TimeoutSeconds (0.4s) but inside the grace window
                Pump(client, host, 0.7, pumpB: false);
                Assert.IsTrue(client.IsConnected, "client gave up during the grace window");
                Assert.IsEmpty(clientDisconnects, "client fired disconnect during the grace window");

                // Host resumes — connection must recover with no disconnect event
                Pump(client, host, 0.5);
                Assert.IsTrue(client.IsConnected, "client did not recover after host resumed");
                Assert.IsEmpty(clientDisconnects, "client disconnected despite recovery");

                // And stays healthy well past the original silence
                Pump(client, host, 0.6);
                Assert.IsEmpty(clientDisconnects, "client disconnected after recovery");
            }
            finally
            {
                client.Dispose();
                host.Dispose();
            }
        }

        [Test]
        public void HostSilence_PastGrace_ClientFinallyDisconnects()
        {
            int port = _nextPort++;
            var host = new DirectUdpTransport(MakeConfig());
            var client = new DirectUdpTransport(MakeConfig());
            var clientDisconnects = new List<ulong>();
            client.OnPeerDisconnected += id => clientDisconnects.Add(id);

            try
            {
                host.StartHost(port);
                client.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 5.0), "client failed to connect");

                // Host stays silent past TimeoutSeconds + ReconnectGraceSeconds (2.0s total)
                Pump(client, host, 2.6, pumpB: false);

                Assert.IsFalse(client.IsConnected, "client still connected after grace expired");
                CollectionAssert.Contains(clientDisconnects, 1UL, "client never reported the host as disconnected");
            }
            finally
            {
                client.Dispose();
                host.Dispose();
            }
        }

        [Test]
        public void HostnameConnect_ResolvesOffMainThread_AndCompletesHandshake()
        {
            int port = _nextPort++;
            var host = new DirectUdpTransport(MakeConfig());
            var client = new DirectUdpTransport(MakeConfig());

            try
            {
                host.StartHost(port);

                // Hostname input takes the async DNS path: Connect() must return
                // without blocking on resolution, then Update() finishes the connect.
                var sw = Stopwatch.StartNew();
                client.Connect("localhost", port);
                Assert.Less(sw.ElapsedMilliseconds, 2000,
                    "Connect(hostname) blocked the calling thread on DNS resolution");

                Assert.IsFalse(client.IsConnected, "client cannot be connected before pumping Update()");
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 5.0),
                    "client failed to connect via hostname");
                Assert.AreEqual(1, host.ConnectedPeers.Count, "host did not register the hostname client");
            }
            finally
            {
                client.Dispose();
                host.Dispose();
            }
        }

        [Test]
        public void HostnameConnect_DisconnectDuringResolve_IsSafe()
        {
            int port = _nextPort++;
            var client = new DirectUdpTransport(MakeConfig());

            try
            {
                client.Connect("localhost", port);
                // Tear down immediately — a resolve may still be in flight on the
                // worker thread. The stale result must be discarded, not applied.
                client.Disconnect();

                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < 1.0)
                {
                    client.Update();
                    Thread.Sleep(10);
                }

                Assert.IsFalse(client.IsConnected, "client connected after Disconnect() cancelled the attempt");

                // Transport must remain reusable for a fresh IP-literal connect
                var host = new DirectUdpTransport(MakeConfig());
                try
                {
                    host.StartHost(port);
                    client.Connect("127.0.0.1", port);
                    Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 5.0),
                        "client failed to reconnect after a cancelled hostname resolve");
                }
                finally
                {
                    host.Dispose();
                }
            }
            finally
            {
                client.Dispose();
            }
        }

        [Test]
        public void HostnameConnect_UnresolvableHost_ShutsDownWithStatus()
        {
            var client = new DirectUdpTransport(MakeConfig());
            var statuses = new List<string>();
            client.OnStatusChanged += s => statuses.Add(s);

            try
            {
                // RFC 6761 reserves .invalid — guaranteed NXDOMAIN.
                client.Connect("host.invalid", 27999);

                Assert.IsTrue(PumpUntil(() => statuses.Exists(
                        s => s.StartsWith("Could not resolve", StringComparison.Ordinal)),
                    client, 15.0), "no resolve-failure status was reported");
                Assert.IsFalse(client.IsConnected, "client claims connected after failed resolve");
            }
            finally
            {
                client.Dispose();
            }
        }

        [Test]
        public void ExplicitHostDisconnect_BypassesGrace()
        {
            int port = _nextPort++;
            var host = new DirectUdpTransport(MakeConfig());
            var client = new DirectUdpTransport(MakeConfig());
            var clientDisconnects = new List<ulong>();
            client.OnPeerDisconnected += id => clientDisconnects.Add(id);

            try
            {
                host.StartHost(port);
                client.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 5.0), "client failed to connect");

                // Host shuts down cleanly — sends DISCONNECT, no grace applies
                host.Disconnect();

                var sw = Stopwatch.StartNew();
                while (sw.Elapsed.TotalSeconds < 1.0 && clientDisconnects.Count == 0)
                {
                    client.Update();
                    Thread.Sleep(10);
                }

                CollectionAssert.Contains(clientDisconnects, 1UL, "explicit DISCONNECT was not honored immediately");
                Assert.IsFalse(client.IsConnected);
            }
            finally
            {
                client.Dispose();
                host.Dispose();
            }
        }

        [Test]
        public void ClientSilence_WithinGrace_HostKeepsPeerRegistered()
        {
            int port = _nextPort++;
            var host = new DirectUdpTransport(MakeConfig());
            var client = new DirectUdpTransport(MakeConfig());
            var hostDisconnects = new List<ulong>();
            host.OnPeerDisconnected += id => hostDisconnects.Add(id);

            try
            {
                host.StartHost(port);
                client.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 5.0), "client failed to connect");

                // Client goes silent past TimeoutSeconds but inside the grace window
                Pump(host, client, 0.7, pumpB: false);
                Assert.IsEmpty(hostDisconnects, "host dropped the client during the grace window");
                Assert.AreEqual(1, host.ConnectedPeers.Count, "host removed the client during the grace window");

                // Client resumes — roster must be unchanged, no disconnect event
                Pump(host, client, 0.5);
                Assert.IsEmpty(hostDisconnects, "host disconnected the client despite recovery");
                Assert.AreEqual(1, host.ConnectedPeers.Count);
            }
            finally
            {
                client.Dispose();
                host.Dispose();
            }
        }

        [Test]
        public void SameClientToken_FromNewUdpEndpoint_ReusesPeerId()
        {
            int port = _nextPort++;
            const ulong token = 0x123456789ABCDEF0UL;
            var host = new DirectUdpTransport(MakeConfig());
            var firstClient = new DirectUdpTransport(MakeConfig(token));
            var migratedClient = new DirectUdpTransport(MakeConfig(token));
            var hostConnectedPeers = new List<ulong>();
            var received = new List<(ulong PeerId, byte[] Data)>();
            host.OnPeerConnected += id => hostConnectedPeers.Add(id);
            host.OnDataReceived += (id, data) => received.Add((id, data));

            try
            {
                host.StartHost(port);
                firstClient.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => firstClient.IsConnected, host, firstClient, 5.0),
                    "first client failed to connect");
                Assert.AreEqual(2UL, firstClient.LocalPeerId);
                Assert.AreEqual(1, host.ConnectedPeers.Count);
                CollectionAssert.AreEqual(new[] { 2UL }, hostConnectedPeers);

                migratedClient.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => migratedClient.IsConnected, host, migratedClient, 5.0),
                    "migrated client failed to connect");
                Assert.AreEqual(2UL, migratedClient.LocalPeerId,
                    "host assigned a new peer ID instead of recognizing the client token");
                Assert.AreEqual(1, host.ConnectedPeers.Count,
                    "host kept a ghost peer after endpoint migration");
                CollectionAssert.AreEqual(new[] { 2UL }, hostConnectedPeers,
                    "endpoint migration should not fire a second peer-connected event");

                var payload = new byte[] { 42, 24 };
                migratedClient.Send(1, payload, reliable: false);
                Assert.IsTrue(PumpUntil(() => received.Count > 0, host, migratedClient, 2.0),
                    "host did not receive data from migrated endpoint");
                Assert.AreEqual(2UL, received[0].PeerId);
                CollectionAssert.AreEqual(payload, received[0].Data);
            }
            finally
            {
                migratedClient.Dispose();
                firstClient.Dispose();
                host.Dispose();
            }
        }

        [Test]
        public void Connect_WithMatchingModVersion_CompletesHandshake()
        {
            int port = _nextPort++;
            var host = new DirectUdpTransport(MakeVersionConfig("0.2.1"));
            var client = new DirectUdpTransport(MakeVersionConfig("0.2.1"));

            try
            {
                host.StartHost(port);
                client.Connect("127.0.0.1", port);

                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 5.0),
                    "client failed to connect with matching mod version");
                Assert.AreEqual(2UL, client.LocalPeerId);
                Assert.AreEqual(1, host.ConnectedPeers.Count);
            }
            finally
            {
                client.Dispose();
                host.Dispose();
            }
        }

        [Test]
        public void Connect_WithMismatchedModVersion_IsRejectedBeforePeerJoins()
        {
            int port = _nextPort++;
            var host = new DirectUdpTransport(MakeVersionConfig("0.2.1"));
            var client = new DirectUdpTransport(MakeVersionConfig("0.3.0"));
            var clientStatuses = new List<string>();
            var hostConnectedPeers = new List<ulong>();
            client.OnStatusChanged += message => clientStatuses.Add(message);
            host.OnPeerConnected += id => hostConnectedPeers.Add(id);

            try
            {
                host.StartHost(port);
                client.Connect("127.0.0.1", port);

                Assert.IsTrue(PumpUntil(
                        () => clientStatuses.Exists(s => s.Contains("TCAMP version mismatch")),
                        host,
                        client,
                        5.0),
                    "client did not receive a version mismatch rejection");

                Assert.IsFalse(client.IsConnected, "client should not be connected after version rejection");
                Assert.AreEqual(0, host.ConnectedPeers.Count, "host accepted a mismatched-version peer");
                CollectionAssert.IsEmpty(hostConnectedPeers, "host fired peer-connected for a rejected client");
                Assert.IsTrue(clientStatuses.Exists(s => s.Contains("host 0.2.1, client 0.3.0")));
            }
            finally
            {
                client.Dispose();
                host.Dispose();
            }
        }

        [Test]
        public void JoinSession_WithMismatchedModVersion_PreservesRejectionStatusForUi()
        {
            int port = _nextPort++;
            var hostTransport = new DirectUdpTransport(MakeVersionConfig("0.2.1"));
            var clientTransport = new DirectUdpTransport(MakeVersionConfig("0.3.0"));

            using (var host = new ConnectionManager(hostTransport, MakeVersionConfig("0.2.1")))
            using (var client = new ConnectionManager(clientTransport, MakeVersionConfig("0.3.0")))
            {
                host.HostSession("Host", port);
                client.JoinSession("127.0.0.1", port);

                Assert.IsTrue(PumpUntil(
                        () => client.StatusMessage.Contains("TCAMP version mismatch"),
                        host,
                        client,
                        5.0),
                    "client UI status did not keep the version mismatch rejection");

                Assert.IsFalse(client.IsConnected, "client should not be connected after version rejection");
                Assert.IsFalse(client.HasSession, "client session should be torn down after version rejection");
                Assert.IsTrue(client.StatusMessage.Contains("host 0.2.1, client 0.3.0"));
                Assert.AreEqual(0, host.ConnectedPeers.Count, "host accepted a mismatched-version peer");
            }
        }

        [Test]
        public void LegacyClientHandshake_IsRefusedWithoutReservingAWire()
        {
            int port = _nextPort++;
            var host = new DirectUdpTransport(MakeQuietConfig());
            using (var legacyClient = new UdpClient(0))
            {
                legacyClient.Client.ReceiveTimeout = 2000;
                legacyClient.Connect(IPAddress.Loopback, port);

                try
                {
                    host.StartHost(port);
                    byte[] connect = BuildLegacyConnect();
                    legacyClient.Send(connect, connect.Length);

                    // A legacy CONNECT has no attempt token to challenge, so the
                    // host answers with the unscoped legacy refusal and keeps no state.
                    Assert.IsTrue(PumpUntil(() => legacyClient.Available > 0, host, 2.0),
                        "legacy client received no refusal");
                    byte[] refusal = ReceiveUdp(legacyClient, "legacy client did not receive a refusal");
                    Assert.AreEqual(0x07, refusal[0]);
                    StringAssert.Contains("newer TCAMP version", System.Text.Encoding.UTF8.GetString(refusal, 1, refusal.Length - 1));
                    Assert.AreEqual(0, host.ConnectedPeers.Count);
                }
                finally
                {
                    host.Dispose();
                }
            }
        }

        [Test]
        public void LegacyHostAck_ClientFallsBackToLegacyDataFrames()
        {
            int port = _nextPort++;
            var client = new DirectUdpTransport(MakeQuietConfig());
            using (var legacyHost = new UdpClient(new IPEndPoint(IPAddress.Loopback, port)))
            {
                legacyHost.Client.ReceiveTimeout = 2000;

                try
                {
                    client.Connect("127.0.0.1", port);

                    var clientEndpoint = new IPEndPoint(IPAddress.Any, 0);
                    byte[] connect = legacyHost.Receive(ref clientEndpoint);
                    Assert.AreEqual(PktConnect, connect[0]);

                    byte[] ack = BuildLegacyConnectAck(2UL);
                    legacyHost.Send(ack, ack.Length, clientEndpoint);

                    Assert.IsTrue(PumpUntil(() => client.IsConnected, client, 2.0),
                        "client did not accept legacy CONNECT_ACK");
                    Assert.AreEqual(2UL, client.LocalPeerId);

                    var payload = new byte[] { 10, 11, 12 };
                    client.Send(1, payload, reliable: false);

                    byte[] data = ReceiveUdp(legacyHost, "legacy host did not receive client data");
                    Assert.AreEqual(PktData, data[0], "client sent v2 data after a legacy CONNECT_ACK");
                    Assert.AreNotEqual(PktDataV2, data[0]);
                    Assert.AreEqual(2 + payload.Length, data.Length);
                    CollectionAssert.AreEqual(payload, new ArraySegment<byte>(data, 2, payload.Length));
                }
                finally
                {
                    client.Dispose();
                }
            }
        }

        [Test]
        public void Host_IgnoresLocalBindAddress_AndListensOnAllAdapters()
        {
            int port = _nextPort++;
            var host = new DirectUdpTransport(new TransportConfig
            {
                LocalBindAddress = "127.0.0.1",
                EndpointRefreshInterval = 0f,
            });

            try
            {
                host.StartHost(port);

                var quality = host.GetNetworkQuality();
                Assert.AreEqual("0.0.0.0", EndpointAddressText(quality.LocalEndpoint),
                    "host should listen on all IPv4 adapters for LAN, VPN, and port-forwarded public joins");
                Assert.AreEqual("listening on all IPv4 adapters", quality.RouteDescription);
            }
            finally
            {
                host.Dispose();
            }
        }

        [Test]
        public void ClientLocalBindAddress_AllowsBindingToSelectedAdapterIp()
        {
            int port = _nextPort++;
            var host = new DirectUdpTransport(new TransportConfig
            {
                LocalBindAddress = "127.0.0.1",
                EndpointRefreshInterval = 0f,
            });
            var client = new DirectUdpTransport(new TransportConfig
            {
                LocalBindAddress = "127.0.0.1",
                EndpointRefreshInterval = 0f,
            });

            try
            {
                host.StartHost(port);
                client.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 5.0),
                    "client failed to connect over explicitly bound loopback adapter");
            }
            finally
            {
                client.Dispose();
                host.Dispose();
            }
        }

        [Test]
        public void LocalBindAddress_StaleVpnBind_IsIgnoredForLoopbackTarget()
        {
            int port = _nextPort++;
            var host = new DirectUdpTransport(MakeConfig());
            var client = new DirectUdpTransport(new TransportConfig
            {
                LocalBindAddress = "26.166.25.187",
                KeepaliveInterval = 0.05f,
                TimeoutSeconds = 0.4f,
                ReconnectGraceSeconds = 1.6f,
                EndpointRefreshInterval = 0f,
            });

            try
            {
                host.StartHost(port);
                client.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 5.0),
                    "stale VPN bind should not block loopback connections");

                var quality = client.GetNetworkQuality();
                Assert.IsTrue(quality.LocalEndpoint.StartsWith("0.0.0.0:", StringComparison.Ordinal),
                    "client did not return to automatic routing after ignoring stale VPN bind");
                Assert.IsTrue(quality.RouteDescription.Contains("ignored LocalBindAddress 26.166.25.187"),
                    "route diagnostics did not explain the ignored stale bind");
            }
            finally
            {
                client.Dispose();
                host.Dispose();
            }
        }

        [Test]
        public void ReceiveBurst_IsBudgetedAcrossFrames_WithoutDroppingOrReordering()
        {
            // A burst larger than the per-Update budget (256) must be spread across
            // frames: the first Update processes at most the budget, the remainder
            // carries over (in order, nothing dropped) to subsequent Updates.
            const int burstSize = 300;
            const int budget = 256;

            int port = _nextPort++;
            var host = new DirectUdpTransport(MakeQuietConfig());
            var client = new DirectUdpTransport(MakeQuietConfig());
            var receivedSeqs = new List<uint>();
            host.OnDataReceived += (peerId, payload) =>
            {
                if (payload != null && payload.Length >= 4)
                    receivedSeqs.Add((uint)(payload[0] | (payload[1] << 8) | (payload[2] << 16) | (payload[3] << 24)));
            };

            try
            {
                host.StartHost(port);
                client.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 5.0), "client failed to connect");

                // Send the whole burst while the host is NOT pumping Update, so the
                // receive thread queues everything before the first budgeted drain.
                for (uint seq = 0; seq < burstSize; seq++)
                {
                    var payload = new byte[8];
                    payload[0] = (byte)seq;
                    payload[1] = (byte)(seq >> 8);
                    payload[2] = (byte)(seq >> 16);
                    payload[3] = (byte)(seq >> 24);
                    client.Send(1, payload, reliable: false);
                }

                // Give the loopback datagrams time to land in the host's receive queue.
                Thread.Sleep(500);

                // First frame: budget caps processing; the rest must remain queued.
                host.Update();
                int firstFrameCount = receivedSeqs.Count;
                Assert.LessOrEqual(firstFrameCount, budget,
                    $"first Update processed {firstFrameCount} packets, exceeding the {budget}-packet budget");
                Assert.AreEqual(budget, firstFrameCount,
                    "first Update did not fill the budget — burst was not queued before the drain");

                // Subsequent frames: the carried-over backlog drains with no drops.
                Assert.IsTrue(PumpUntil(() => receivedSeqs.Count >= burstSize, host, client, 5.0),
                    $"backlog never fully drained: {receivedSeqs.Count}/{burstSize} packets delivered");
                Assert.AreEqual(burstSize, receivedSeqs.Count, "burst packets were dropped or duplicated");

                for (int i = 0; i < receivedSeqs.Count; i++)
                    Assert.AreEqual((uint)i, receivedSeqs[i], $"packet order broken at index {i}");
            }
            finally
            {
                client.Dispose();
                host.Dispose();
            }
        }

        [Test]
        public void AutoRoute_LoopbackConnect_UsesLoopbackAndReportsQuality()
        {
            int port = _nextPort++;
            var host = new DirectUdpTransport(MakeConfig());
            var client = new DirectUdpTransport(MakeConfig());
            var statuses = new List<string>();
            client.OnStatusChanged += message => statuses.Add(message);

            try
            {
                host.StartHost(port);
                client.Connect("127.0.0.1", port);
                Assert.IsTrue(PumpUntil(() => client.IsConnected, host, client, 5.0),
                    "client failed to connect over automatically selected loopback route");

                Pump(host, client, 0.2);
                var quality = client.GetNetworkQuality();

                Assert.IsTrue(quality.LocalEndpoint.StartsWith("0.0.0.0:", StringComparison.Ordinal),
                    "automatic client was pinned to a single interface");
                Assert.AreEqual("OS automatic routing", quality.RouteDescription);
                Assert.AreEqual(1, quality.ConnectedPeerCount);
                Assert.IsTrue(quality.SmoothedRttMs >= 0f, "quality snapshot did not expose RTT");
                Assert.IsTrue(statuses.Exists(s => s.StartsWith("Connected to host at 127.0.0.1:", StringComparison.Ordinal)),
                    "client did not emit a clear connected status");
            }
            finally
            {
                client.Dispose();
                host.Dispose();
            }
        }
    }
}
