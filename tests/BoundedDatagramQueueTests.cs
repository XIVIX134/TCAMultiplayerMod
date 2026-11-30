using System;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class BoundedDatagramQueueTests
    {
        private static readonly IPEndPoint Sender = new IPEndPoint(IPAddress.Loopback, 1);

        [Test]
        public void SustainedUndrainedIngressStopsAtPacketLimitWithoutReservingRejectedWork()
        {
            var queue = new BoundedDatagramQueue(() => 0, maxPackets: 32, maxBytes: 4096);
            var payload = new byte[3]; // Reuse immutable input instead of allocating a flood.
            int accepted = 0;
            for (int i = 0; i < 200000; i++)
                if (queue.TryEnqueue(Sender, payload)) accepted++;
            Assert.AreEqual(32, accepted);
            Assert.AreEqual((32, 96), queue.Retained);
            Assert.IsTrue(queue.TryDequeue(out _));
            Assert.IsTrue(queue.TryEnqueue(Sender, payload));
            Assert.AreEqual((32, 96), queue.Retained);
        }

        [Test]
        public void ByteLimitIsIndependentAndRejectedLargePacketsLeaveRoomForSmallPackets()
        {
            var queue = new BoundedDatagramQueue(() => 0, maxPackets: 10, maxBytes: 1024);
            var large = new byte[768];
            var doesNotFit = new byte[257];
            var oversized = new byte[1025];
            var small = new byte[256];
            Assert.IsTrue(queue.TryEnqueue(Sender, large));
            for (int i = 0; i < 10000; i++)
            {
                Assert.IsFalse(queue.TryEnqueue(Sender, oversized));
                Assert.IsFalse(queue.TryEnqueue(Sender, doesNotFit));
            }
            Assert.AreEqual((1, 768), queue.Retained);
            Assert.IsTrue(queue.TryEnqueue(Sender, small));
            Assert.AreEqual((2, 1024), queue.Retained);
            Assert.IsFalse(queue.TryEnqueue(Sender, new byte[1]));
            Assert.IsTrue(queue.TryDequeue(out var first)); Assert.AreSame(large, first.Data);
            Assert.IsTrue(queue.TryDequeue(out var second)); Assert.AreSame(small, second.Data);
            Assert.AreEqual((0, 0), queue.Retained);
        }

        [Test]
        public void DefaultBoundsAdmitLargestIpv4DatagramAndBoundTinyPacketMetadata()
        {
            var bytes = new BoundedDatagramQueue(() => 0);
            var maximumUdp = new byte[65507];
            int accepted = 0;
            while (bytes.TryEnqueue(Sender, maximumUdp)) accepted++;
            Assert.AreEqual(BoundedDatagramQueue.MaxBytes / maximumUdp.Length, accepted);
            Assert.AreEqual((accepted, accepted * maximumUdp.Length), bytes.Retained);
            Assert.IsTrue(bytes.TryEnqueue(Sender, new byte[1]));

            var count = new BoundedDatagramQueue(() => 0);
            var tiny = new byte[1];
            for (int i = 0; i < BoundedDatagramQueue.MaxPackets; i++) Assert.IsTrue(count.TryEnqueue(Sender, tiny));
            Assert.IsFalse(count.TryEnqueue(Sender, tiny));
            Assert.AreEqual((BoundedDatagramQueue.MaxPackets, BoundedDatagramQueue.MaxPackets), count.Retained);
        }

        [Test]
        public void InvalidInputDoesNotTakeCapacityOrEvictAcceptedDatagrams()
        {
            var queue = new BoundedDatagramQueue(() => 0, maxPackets: 1, maxBytes: 3);
            var accepted = new byte[2];
            Assert.IsTrue(queue.TryEnqueue(Sender, accepted));
            Assert.IsFalse(queue.TryEnqueue(null, new byte[1]));
            Assert.IsFalse(queue.TryEnqueue(Sender, null));
            Assert.IsFalse(queue.TryEnqueue(Sender, Array.Empty<byte>()));
            Assert.IsFalse(queue.TryEnqueue(Sender, new byte[4]));
            Assert.AreEqual((1, 2), queue.Retained);
            Assert.IsTrue(queue.TryDequeue(out var item));
            Assert.AreSame(accepted, item.Data);
            Assert.IsFalse(queue.TryDequeue(out item)); Assert.IsNull(item.Data); Assert.IsNull(item.Sender);
        }

        [Test]
        public void FifoAndExactAccountingSurviveRingWrapAndInterleavedDrain()
        {
            var queue = new BoundedDatagramQueue(() => 0, maxPackets: 3, maxBytes: 10);
            var a = new byte[1]; var b = new byte[2]; var c = new byte[3]; var d = new byte[4];
            queue.TryEnqueue(Sender, a); queue.TryEnqueue(Sender, b); queue.TryEnqueue(Sender, c);
            queue.TryDequeue(out var item); Assert.AreSame(a, item.Data);
            Assert.IsTrue(queue.TryEnqueue(Sender, d));
            Assert.AreEqual((3, 9), queue.Retained);
            foreach (var expected in new[] { b, c, d })
            { Assert.IsTrue(queue.TryDequeue(out item)); Assert.AreSame(expected, item.Data); Assert.AreSame(Sender, item.Sender); }
            Assert.AreEqual((0, 0), queue.Retained);
            AssertNoStoredReferences(queue);
        }

        [Test]
        public void IngressExpiresFullStaleBacklogBeforeConsideringFreshAdmission()
        {
            long now = 0;
            var queue = new BoundedDatagramQueue(() => now, maxPackets: 2, maxBytes: 8);
            var stale = new byte[4];
            queue.TryEnqueue(Sender, stale); queue.TryEnqueue(Sender, stale);
            now = BoundedDatagramQueue.MaxAgeMilliseconds - 1;
            Assert.IsFalse(queue.TryEnqueue(Sender, new byte[1]));
            now++;
            var fresh = new byte[1];
            Assert.IsTrue(queue.TryEnqueue(Sender, fresh), "No main-thread drain is needed to free expired capacity.");
            Assert.AreEqual((1, 1), queue.Retained);
            Assert.IsTrue(queue.TryDequeue(out var item)); Assert.AreSame(fresh, item.Data);
            AssertNoStoredReferences(queue);
        }

        [Test]
        public void DequeueSkipsExpiredEntriesWithoutSpendingProcessingBudgetOnThem()
        {
            long now = 0;
            var queue = new BoundedDatagramQueue(() => now, maxPackets: 4, maxBytes: 16);
            queue.TryEnqueue(Sender, new byte[7]);
            now = 1000;
            var fresh = new byte[3]; queue.TryEnqueue(Sender, fresh);
            now = 2000;
            Assert.IsTrue(queue.TryDequeue(out var item)); Assert.AreSame(fresh, item.Data);
            Assert.AreEqual((0, 0), queue.Retained);
            queue.TryEnqueue(Sender, fresh); now += BoundedDatagramQueue.MaxAgeMilliseconds;
            Assert.IsFalse(queue.TryDequeue(out item));
            Assert.AreEqual((0, 0), queue.Retained);
            AssertNoStoredReferences(queue);
        }

        [Test]
        public void CloseReleasesOwnershipAndOldWriterCannotFillReplacementQueue()
        {
            var old = new BoundedDatagramQueue(() => 0, maxPackets: 2, maxBytes: 8);
            var data = new byte[4]; old.TryEnqueue(Sender, data);
            old.Close(); old.Close();
            Assert.IsTrue(old.IsClosed); Assert.AreEqual((0, 0), old.Retained);
            Assert.IsFalse(old.TryEnqueue(Sender, data)); Assert.IsFalse(old.TryDequeue(out _));
            AssertNoStoredReferences(old);
            var replacement = new BoundedDatagramQueue(() => 0, maxPackets: 2, maxBytes: 8);
            Assert.IsTrue(replacement.TryEnqueue(Sender, data));
            Assert.IsFalse(old.TryEnqueue(Sender, data));
            Assert.AreEqual((1, 4), replacement.Retained);
            Assert.IsTrue(replacement.TryDequeue(out var item)); Assert.AreSame(data, item.Data);
            AssertNoStoredReferences(replacement);
        }

        [Test]
        public void ConcurrentProducersAndConsumerPreserveBothBoundsAndExactAcceptedTotals()
        {
            var queue = new BoundedDatagramQueue(() => 0, maxPackets: 64, maxBytes: 512);
            long acceptedCount = 0, acceptedBytes = 0, consumedCount = 0, consumedBytes = 0;
            int remaining = 4;
            using (var start = new ManualResetEventSlim())
            {
                var producers = Enumerable.Range(0, remaining).Select(index => Task.Run(() => {
                    var data = new byte[7 + index * 6];
                    start.Wait();
                    try
                    {
                        for (int i = 0; i < 20000; i++)
                        {
                            if (queue.TryEnqueue(Sender, data))
                            { Interlocked.Increment(ref acceptedCount); Interlocked.Add(ref acceptedBytes, data.Length); }
                            var retained = queue.Retained;
                            if (retained.Count < 0 || retained.Count > 64 || retained.Bytes < 0 || retained.Bytes > 512)
                                throw new InvalidOperationException("Ingress exceeded a bound.");
                        }
                    }
                    finally { Interlocked.Decrement(ref remaining); }
                })).ToArray();
                var consumer = Task.Factory.StartNew(() => {
                    start.Wait();
                    while (Volatile.Read(ref remaining) != 0 || queue.Retained.Count != 0)
                    {
                        if (queue.TryDequeue(out var item))
                        { consumedCount++; consumedBytes += item.Data.Length; }
                        else Thread.Yield();
                    }
                }, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
                start.Set();
                Assert.IsTrue(Task.WaitAll(producers.Concat(new[] { consumer }).ToArray(), TimeSpan.FromSeconds(15)));
            }
            Assert.Greater(acceptedCount, 64);
            Assert.AreEqual(acceptedCount, consumedCount); Assert.AreEqual(acceptedBytes, consumedBytes);
            Assert.AreEqual((0, 0), queue.Retained); AssertNoStoredReferences(queue);
        }

        [Test]
        public void CloseRacingWithProducerPermanentlyRevokesRetention()
        {
            var queue = new BoundedDatagramQueue(() => 0, maxPackets: 32, maxBytes: 128);
            var data = new byte[4];
            using (var entered = new ManualResetEventSlim())
            using (var closed = new ManualResetEventSlim())
            {
                var producer = Task.Run(() => {
                    queue.TryEnqueue(Sender, data); entered.Set();
                    while (!closed.IsSet) queue.TryEnqueue(Sender, data);
                    for (int i = 0; i < 10000; i++)
                        if (queue.TryEnqueue(Sender, data)) throw new InvalidOperationException("Closed writer retained a buffer.");
                });
                Assert.IsTrue(entered.Wait(TimeSpan.FromSeconds(5)));
                queue.Close(); closed.Set();
                Assert.IsTrue(producer.Wait(TimeSpan.FromSeconds(5)));
            }
            Assert.AreEqual((0, 0), queue.Retained); AssertNoStoredReferences(queue);
        }

        [Test, NonParallelizable]
        public void TransportDrainShutdownReopenAndDisposeUseSeparateQueueOwnership()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("IngressTests"));
            using (var transport = new DirectUdpTransport(new TransportConfig()))
            {
                transport.StartHost(0);
                var oldState = ReceiveState(transport);
                var old = Queue(oldState);
                var data = new byte[] { 0xFF };
                for (int i = 0; i < 300; i++) Assert.IsTrue(old.TryEnqueue(Sender, data));
                transport.Update(); Assert.AreEqual((44, 44), old.Retained);
                transport.Disconnect();
                Assert.IsTrue(old.IsClosed); Assert.AreEqual((0, 0), old.Retained); AssertNoStoredReferences(old);
                transport.StartHost(0);
                var fresh = Queue(ReceiveState(transport));
                Assert.AreNotSame(old, fresh); Assert.IsFalse(old.TryEnqueue(Sender, data));
                oldState.GetType().GetField("Failure", BindingFlags.Instance | BindingFlags.NonPublic)
                    .SetValue(oldState, new InvalidOperationException("delayed old worker"));
                transport.Update(); Assert.IsTrue(transport.IsConnected, "An old worker cannot fault its replacement.");
                Assert.IsTrue(fresh.TryEnqueue(Sender, data));
                transport.Dispose();
                Assert.IsTrue(fresh.IsClosed); Assert.AreEqual((0, 0), fresh.Retained); AssertNoStoredReferences(fresh);
                Assert.Throws<ObjectDisposedException>(() => transport.StartHost(0));
                Assert.Throws<ObjectDisposedException>(() => transport.Connect("127.0.0.1", 1));
            }
        }

        private static object ReceiveState(DirectUdpTransport transport) => typeof(DirectUdpTransport)
            .GetField("_receiveState", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(transport);
        private static BoundedDatagramQueue Queue(object state) => (BoundedDatagramQueue)state.GetType()
            .GetField("Queue", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(state);

        private static void AssertNoStoredReferences(BoundedDatagramQueue queue)
        {
            var entries = (Array)typeof(BoundedDatagramQueue).GetField("_entries", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(queue);
            foreach (var entry in entries)
            {
                var type = entry.GetType();
                Assert.IsNull(type.GetField("Data", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(entry));
                Assert.IsNull(type.GetField("Sender", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(entry));
            }
        }
    }
}
