using System;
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
    [TestFixture, NonParallelizable]
    public class DirectUdpDisconnectScopeTests
    {
        [OneTimeSetUp]
        public void Logging()
        { if (!Log.IsInitialized) Log.Init(new ManualLogSource("DisconnectScopeTests")); }

        [TestCase(true), TestCase(false)]
        public void V2HostAndClientRejectBareWrongTokenAndMalformedDepartureButAcceptCurrentScope(bool hostReceives)
        {
            var config = new TransportConfig { KeepaliveInterval = 100, EndpointRefreshInterval = 0 };
            using (var host = new DirectUdpTransport(config))
            using (var client = new DirectUdpTransport(config))
            {
                host.StartHost(0); client.Connect("127.0.0.1", Port(host));
                Until(() => client.IsConnected, () => { host.Update(); client.Update(); });
                var recipient = hostReceives ? host : client;
                var sender = Socket(hostReceives ? client : host);
                var destination = new IPEndPoint(IPAddress.Loopback, Port(recipient));
                ulong token = Field<ulong>(client, "_clientToken");
                int disconnected = 0; recipient.OnPeerDisconnected += _ => disconnected++;
                var bare = new byte[] { 0x03 };
                var wrong = Departure(token ^ 1UL);
                var malformed = new byte[10]; Departure(token).CopyTo(malformed, 0);
                foreach (var invalid in new[] { bare, wrong, malformed }) sender.Send(invalid, invalid.Length, destination);
                Until(() => Ingress(recipient).Retained.Count == 3);
                recipient.Update();
                Assert.AreEqual(0, disconnected);
                Assert.IsTrue(client.IsConnected); Assert.AreEqual(1, host.ConnectedPeers.Count);
                var current = Departure(token); sender.Send(current, current.Length, destination);
                Until(() => Ingress(recipient).Retained.Count == 1);
                recipient.Update();
                Assert.AreEqual(1, disconnected);
                if (hostReceives) Assert.IsEmpty(host.ConnectedPeers);
                else Assert.IsFalse(client.IsConnected);
            }
        }

        [Test]
        public void LegacyConnectNeverCreatesAHostWire_SoLegacyDeparturesHaveNothingToEnd()
        {
            using (var host = new DirectUdpTransport(new TransportConfig { KeepaliveInterval = 100 }))
            using (var legacy = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            {
                legacy.Client.ReceiveTimeout = 2000;
                host.StartHost(0);
                var destination = new IPEndPoint(IPAddress.Loopback, Port(host));
                var endpoint = new IPEndPoint(IPAddress.Any, 0);
                var connect = new byte[] { 0x01, 0x54, 0x43, 0x41, 0x4D };
                legacy.Send(connect, connect.Length, destination);
                Until(() => legacy.Available > 0, host.Update);
                Assert.AreEqual(0x07, legacy.Receive(ref endpoint)[0], "a legacy CONNECT is refused");
                Assert.AreEqual(0, host.ConnectedPeers.Count);
                foreach (var departure in new[] { Departure(123), new byte[] { 0x03 } })
                {
                    legacy.Send(departure, departure.Length, destination);
                    Until(() => Ingress(host).Retained.Count == 1); host.Update();
                    Assert.AreEqual(0, host.ConnectedPeers.Count);
                }
            }
        }

        private static byte[] Departure(ulong token)
        { var data = new byte[9]; data[0] = 0x03; BitConverter.GetBytes(token).CopyTo(data, 1); return data; }
        private static UdpClient Socket(DirectUdpTransport transport) => Field<UdpClient>(transport, "_udpClient");
        private static int Port(DirectUdpTransport transport) => ((IPEndPoint)Socket(transport).Client.LocalEndPoint).Port;
        private static BoundedDatagramQueue Ingress(DirectUdpTransport transport)
        {
            var state = Field<object>(transport, "_receiveState");
            return (BoundedDatagramQueue)state.GetType().GetField("Queue", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(state);
        }
        private static T Field<T>(DirectUdpTransport transport, string name) =>
            (T)typeof(DirectUdpTransport).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(transport);
        private static void Until(Func<bool> done, Action pump = null)
        {
            var watch = Stopwatch.StartNew();
            while (!done() && watch.Elapsed.TotalSeconds < 3) { pump?.Invoke(); Thread.Sleep(2); }
            Assert.IsTrue(done(), "Expected local UDP condition did not complete.");
        }
    }
}
