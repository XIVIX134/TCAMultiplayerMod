using System;
using System.Collections.Concurrent;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using NUnit.Framework;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    public class SteamNativeBoundaryTests
    {
        private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;
        private sealed class OfflineNetwork : SteamSocketsNetwork { internal override bool IsReady => false; }

        [Test]
        public void CallbackCopiesLargeMessageBeforeNativeBufferIsReleased()
        {
            var network = new OfflineNetwork();
            byte[] payload = Enumerable.Range(0, 5000).Select(i => (byte)(i % 251)).ToArray();
            IntPtr pointer = Marshal.AllocHGlobal(payload.Length);
            try
            {
                Marshal.Copy(payload, 0, pointer, payload.Length);
                typeof(SteamSocketsNetwork).GetMethod("Message", Private).Invoke(network,
                    new object[] { 0, 1u, 101UL, pointer, payload.Length });
            }
            finally { Marshal.FreeHGlobal(pointer); }
            Assert.IsTrue(network.TryRead(out var message));
            CollectionAssert.AreEqual(payload, message.Data);
            Assert.IsFalse(network.TryRead(out _));
        }

        [Test]
        public void OversizedNativeMessage_IsRejectedBeforeCopying()
        {
            var network = new OfflineNetwork();
            typeof(SteamSocketsNetwork).GetMethod("Message", Private).Invoke(network,
                new object[] { 0, 1u, 101UL, new IntPtr(1), SteamSocketsNetwork.MaxMessageBytes + 1 });
            Assert.IsFalse(network.TryRead(out _));
        }

        [Test]
        public void CallbackRacingWithStop_CannotEnterTheNextSession()
        {
            var network = new OfflineNetwork(); network.Stop();
            var queue = (ConcurrentQueue<SteamSocketEvent>)typeof(SteamSocketsNetwork).GetField("_events", Private).GetValue(network);
            queue.Enqueue(new SteamSocketEvent { Generation = 0, Kind = SteamSocketEventKind.Closed, Connection = 1 });
            Assert.IsFalse(network.TryRead(out _));
        }

        [Test]
        public void EarlyConnectedCallback_IsDeliveredOnceTheNativeHandleIsAttached()
        {
            var network = new OfflineNetwork();
            var callbackType = typeof(SteamSocketsNetwork).GetNestedType("Client", BindingFlags.NonPublic);
            object callback = Activator.CreateInstance(callbackType, Private, null, new object[] { network, 0, 101UL }, null);
            ((Steamworks.IConnectionManager)callback).OnConnected(default(Steamworks.Data.ConnectionInfo));
            Assert.IsFalse(network.TryRead(out _));
            callbackType.GetMethod("Attach", Private).Invoke(callback, new object[] {
                new Steamworks.ConnectionManager { Connection = (Steamworks.Data.Connection)7u } });
            Assert.IsTrue(network.TryRead(out var message));
            Assert.AreEqual(SteamSocketEventKind.Connected, message.Kind);
            Assert.AreEqual(7u, message.Connection);
            Assert.AreEqual(101UL, message.SteamId);
            Assert.IsFalse(network.TryRead(out _));
        }

        [Test]
        public void InboundDataQueue_EnforcesByteBudgetAndRestoresOnRead()
        {
            var network = new OfflineNetwork();
            int chunk = SteamSocketsNetwork.MaxMessageBytes;
            IntPtr pointer = Marshal.AllocHGlobal(chunk);
            var msgMethod = typeof(SteamSocketsNetwork).GetMethod("Message", Private);
            try
            {
                int maxMessages = (int)(SteamSocketsNetwork.MaxQueuedDataBytes / chunk);
                for (int i = 0; i < maxMessages + 4; i++)
                    msgMethod.Invoke(network, new object[] { 0, 1u, 101UL, pointer, chunk });

                int read = 0;
                while (network.TryRead(out _)) read++;
                Assert.AreEqual(maxMessages, read, "excess inbound data beyond byte cap must be dropped before copying");

                // After draining, new messages are accepted again.
                msgMethod.Invoke(network, new object[] { 0, 1u, 101UL, pointer, 128 });
                Assert.IsTrue(network.TryRead(out var next));
                Assert.AreEqual(128, next.Data.Length);
            }
            finally { Marshal.FreeHGlobal(pointer); }
        }
    }
}
