using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class DirectUdpRetiredTokenTests
    {
        [Test]
        public void RetiredTokensHaveFixedCapacityExactExpiryAndResetWithHostSession()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("RetiredTokenTests"));
            using (var host = new DirectUdpTransport(new TransportConfig()))
            {
                host.StartHost(0);
                var tokens = Field<HashSet<ulong>>(host, "_retiredClientTokens");
                var order = Field<Queue<(ulong Token, long RetiredAt)>>(host, "_retiredClientTokenOrder");
                var retire = Method("RetireClientToken");
                for (ulong token = 1; token <= (ulong)DirectUdpTransport.MaxRetiredClientTokens + 37; token++)
                {
                    retire.Invoke(host, new object[] { token });
                    Assert.LessOrEqual(tokens.Count, DirectUdpTransport.MaxRetiredClientTokens);
                    Assert.LessOrEqual(order.Count, DirectUdpTransport.MaxRetiredClientTokens);
                }
                Assert.AreEqual(DirectUdpTransport.MaxRetiredClientTokens, tokens.Count);
                Assert.AreEqual(tokens.Count, order.Count);
                Assert.IsFalse(tokens.Contains(1));
                var oldest = order.Peek();
                var expire = Method("ExpireRetiredClientTokens");
                expire.Invoke(host, new object[] { oldest.RetiredAt + DirectUdpTransport.RetiredClientTokenMilliseconds - 1 });
                Assert.IsTrue(tokens.Contains(oldest.Token));
                expire.Invoke(host, new object[] { oldest.RetiredAt + DirectUdpTransport.RetiredClientTokenMilliseconds });
                Assert.IsFalse(tokens.Contains(oldest.Token));
                expire.Invoke(host, new object[] { long.MaxValue });
                Assert.IsEmpty(tokens); Assert.IsEmpty(order);
                retire.Invoke(host, new object[] { 123UL });
                host.Disconnect(); Assert.IsEmpty(tokens); Assert.IsEmpty(order);
                host.StartHost(0);
                Assert.IsEmpty(tokens); Assert.IsEmpty(order);
            }
        }

        [Test]
        public void ExplicitConnectRotatesConfiguredTokenButIgnoredConnectAndLiveRefreshKeepIt()
        {
            const ulong configured = 12345;
            using (var silentHost = new UdpClient(new IPEndPoint(IPAddress.Loopback, 0)))
            using (var client = new DirectUdpTransport(new TransportConfig { ClientToken = configured }))
            {
                int port = ((IPEndPoint)silentHost.Client.LocalEndPoint).Port;
                client.Connect("127.0.0.1", port);
                Assert.AreEqual(configured, Field<ulong>(client, "_clientToken"));
                client.Connect("127.0.0.1", port); // Already running: not an explicit new attempt.
                Assert.AreEqual(configured, Field<ulong>(client, "_clientToken"));
                var retry = Method("SendConnectPacket");
                retry.Invoke(client, new object[] { true }); retry.Invoke(client, new object[] { false });
                Assert.AreEqual(configured, Field<ulong>(client, "_clientToken"));
                client.Disconnect(); client.Connect("127.0.0.1", port);
                ulong second = Field<ulong>(client, "_clientToken");
                Assert.AreNotEqual(0UL, second); Assert.AreNotEqual(configured, second);
                retry.Invoke(client, new object[] { true }); retry.Invoke(client, new object[] { false });
                Assert.AreEqual(second, Field<ulong>(client, "_clientToken"));
                client.Disconnect(); client.Connect("localhost", port);
                ulong third = Field<ulong>(client, "_clientToken");
                Assert.AreNotEqual(0UL, third); Assert.AreNotEqual(second, third);
                client.Disconnect(); // Also cancels the pending hostname attempt.
            }
        }

        private static T Field<T>(DirectUdpTransport transport, string name) =>
            (T)typeof(DirectUdpTransport).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).GetValue(transport);
        private static MethodInfo Method(string name) =>
            typeof(DirectUdpTransport).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic);
    }
}
