using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Compatibility;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class FragmentReassemblyTests
    {
        private RecordingTransport _transport;
        private ReliabilityLayer _receiver;
        private List<(ulong Peer, byte[] Data)> _delivered;
        private uint _sequence;
        private FragmentReassembly State => _receiver.FragmentState;

        [SetUp]
        public void Setup()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("FragmentReassemblyTests"));
            _transport = new RecordingTransport();
            _receiver = new ReliabilityLayer(_transport, new TransportConfig());
            _delivered = new List<(ulong, byte[])>();
            _receiver.OnDataReady += (peer, data) => _delivered.Add((peer, data));
            _sequence = 0;
        }

        // Each case supplies at most a small datagram, including the reported
        // 128-MiB declaration. No test allocates the claimed giant payload.
        [TestCase(1u, 0, 1, 128 * 1024 * 1024, 1)]
        [TestCase(1u, 0, 1, 4096, 1)] // Safe frozen-before reproduction, same malformed shape.
        [TestCase(1u, 0, 1, FragmentReassembly.MaxPayloadBytes, 1)]
        [TestCase(1u, 0, int.MaxValue, 128, 1)]
        [TestCase(1u, 0, int.MinValue, 128, 1)]
        [TestCase(1u, 0, 0, 128, 1)]
        [TestCase(1u, 0, FragmentReassembly.MaxFragmentCount + 1, 128, 1)]
        [TestCase(1u, 0, 2, int.MaxValue, 128)]
        [TestCase(1u, 0, 2, FragmentReassembly.MaxPayloadBytes + 1, 128)]
        [TestCase(1u, 0, 2, -1, 128)]
        [TestCase(1u, 0, 2, 0, 128)]
        [TestCase(1u, -1, 2, 256, 128)]
        [TestCase(1u, 2, 2, 256, 128)]
        [TestCase(0u, 0, 2, 256, 128)]
        [TestCase(1u, 0, 2, 128, 0)]
        [TestCase(1u, 0, 8192, 1, 1)]
        [TestCase(1u, 0, FragmentReassembly.MaxFragmentCount, FragmentReassembly.MaxPayloadBytes, FragmentReassembly.MaxChunkBytes)]
        [TestCase(1u, 2, 3, 300, 1)]
        [TestCase(1u, 0, 3, 256, 128)]
        [TestCase(1u, 1, 2, 257, 129)]
        [TestCase(1u, 0, 2, 254, 127)]
        [TestCase(1u, 0, 1, FragmentReassembly.MaxChunkBytes + 1, FragmentReassembly.MaxChunkBytes + 1)]
        public void MalformedDeclarationsAreConsumedWithoutRetainingOrDelivering(
            uint id, int index, int count, int total, int chunkBytes)
        {
            Assert.DoesNotThrow(() => Receive(id, index, count, total, Data(chunkBytes)));
            AssertEmpty();
            Assert.IsEmpty(_delivered);
            Assert.AreEqual(1, _transport.Sent.Count, "Malformed data is discarded, not retried indefinitely.");
            Assert.AreEqual(0xFF, _transport.Sent[0].Data[0]);
        }

        [Test]
        public void EveryTruncatedFragmentHeaderIsBoundedAndNextApplicationPacketStillDelivers()
        {
            var frame = Frame(1, 1, 0, 2, 256, Data(128));
            for (int length = 6; length < 22; length++)
            {
                var truncated = frame.Take(length).ToArray();
                Write(truncated, 1, _sequence++);
                Assert.DoesNotThrow(() => _receiver.HandleReceived(2, truncated));
            }
            _receiver.HandleReceived(2, Reliable(_sequence++, new byte[] { 42, 3 }));
            Assert.AreEqual(1, _delivered.Count);
            CollectionAssert.AreEqual(new byte[] { 42, 3 }, _delivered[0].Data);
            AssertEmpty();
        }

        [Test]
        public void SingleFragmentMustMatchActualTotalAndCleansUpBeforeDelivery()
        {
            _receiver.OnDataReady += (_, __) => AssertEmpty();
            Receive(1, 0, 1, 7, Data(7));
            Assert.AreEqual(1, _delivered.Count);
            CollectionAssert.AreEqual(Data(7), _delivered[0].Data);
            AssertEmpty();
        }

        [Test]
        public void TailFirstAndExactDuplicatesReassembleOnceWithoutGrowingReservation()
        {
            var tail = Frame(_sequence++, 1, 2, 3, 257, new byte[] { 9 });
            _receiver.HandleReceived(2, tail);
            long reservation = State.ReservedBytes;
            _receiver.HandleReceived(2, tail); // Same reliable sequence: re-ACK.
            Receive(1, 2, 3, 257, new byte[] { 9 }); // New sequence, identical chunk.
            Assert.AreEqual(reservation, State.ReservedBytes);
            Receive(1, 1, 3, 257, Data(128, 2));
            Receive(1, 0, 3, 257, Data(128, 1));
            _receiver.HandleReceived(2, tail); // ACK was lost after completion.
            Assert.AreEqual(1, _delivered.Count);
            CollectionAssert.AreEqual(Data(128, 1).Concat(Data(128, 2)).Concat(new byte[] { 9 }), _delivered[0].Data);
            AssertEmpty();
            Assert.AreEqual(6, _transport.Sent.Count);
        }

        [TestCase(3, 384, 128)] // Changed count and total, independently feasible.
        [TestCase(2, 258, 129)] // Changed stride and total, independently feasible.
        [TestCase(2, 255, 128)] // Same count/stride, changed total.
        [TestCase(1, 128 * 1024 * 1024, 1)] // Invalid header against an existing transfer.
        public void InconsistentHeadersReleaseOnlyTheirOwnPeerAssembly(int count, int total, int bytes)
        {
            Receive(7, 0, 2, 256, Data(128), 2);
            Receive(7, 0, 2, 256, Data(128), 3);
            Receive(7, 0, count, total, Data(bytes), 2);
            Assert.AreEqual(0, State.CountFor(2));
            Assert.AreEqual(0, State.BytesFor(2));
            Assert.AreEqual(1, State.CountFor(3));
            Receive(7, 1, 2, 256, Data(128), 3);
            Assert.AreEqual(3ul, _delivered.Single().Peer);
            AssertEmpty();
        }

        [Test]
        public void ConflictingDuplicateContentReleasesAssemblyWithoutDelivering()
        {
            Receive(1, 0, 2, 256, Data(128, 1));
            Receive(1, 0, 2, 256, Data(128, 2));
            AssertEmpty();
            Assert.IsEmpty(_delivered);
        }

        [Test]
        public void PerPeerCountFloodDoesNotEvictAdmittedTransfersOrBlockAnotherPeer()
        {
            for (uint id = 1; id <= FragmentReassembly.MaxTransfersPerPeer; id++)
                Receive(id, 0, 2, 129, Data(128));
            var blocked = Frame(_sequence++, 99, 0, 2, 129, Data(128));
            int ackCount = _transport.Sent.Count;
            _receiver.HandleReceived(2, blocked);
            Assert.AreEqual(ackCount, _transport.Sent.Count, "Capacity refusal must not ACK.");
            Assert.AreEqual(FragmentReassembly.MaxTransfersPerPeer, State.CountFor(2));
            Receive(1, 0, 2, 129, Data(128), 3);
            Receive(1, 1, 2, 129, new byte[] { 4 }, 3);
            Receive(1, 1, 2, 129, new byte[] { 4 }, 2);
            _receiver.HandleReceived(2, blocked); // Same sequence can now be admitted.
            Assert.AreEqual(FragmentReassembly.MaxTransfersPerPeer, State.CountFor(2));
            Assert.AreEqual(2, _delivered.Count);
            Assert.AreEqual(3ul, _delivered[0].Peer);
        }

        [Test]
        public void GlobalCountFloodWaitsForCapacityAndDoesNotDiscardValidProgress()
        {
            for (int slot = 0; slot < FragmentReassembly.MaxTransfersGlobal; slot++)
                Receive((uint)(slot % FragmentReassembly.MaxTransfersPerPeer + 1), 0, 2, 129,
                    Data(128), (ulong)(slot / FragmentReassembly.MaxTransfersPerPeer + 2));
            Assert.AreEqual(FragmentReassembly.MaxTransfersGlobal, State.Count);
            var blocked = Frame(_sequence++, 1, 0, 2, 129, Data(128));
            int ackCount = _transport.Sent.Count;
            _receiver.HandleReceived(100, blocked);
            Assert.AreEqual(ackCount, _transport.Sent.Count);
            Assert.AreEqual(0, State.CountFor(100));
            Receive(1, 1, 2, 129, new byte[] { 4 });
            _receiver.HandleReceived(100, blocked);
            Assert.AreEqual(FragmentReassembly.MaxTransfersGlobal, State.Count);
            Assert.AreEqual(1, State.CountFor(100));
            Assert.AreEqual(1, _delivered.Count);
        }

        [Test]
        public void PerPeerByteBudgetReservesUnreceivedDataBeforeAllocatingChunkTables()
        {
            long cost = FragmentReassembly.Reservation(FragmentReassembly.MaxPayloadBytes, FragmentReassembly.MaxFragmentCount);
            int capacity = (int)(FragmentReassembly.MaxBytesPerPeer / cost);
            for (uint id = 1; id <= capacity; id++) StartMaximumDeclaration(id);
            Assert.AreEqual(capacity * cost, State.BytesFor(2));
            int ackCount = _transport.Sent.Count;
            StartMaximumDeclaration(100);
            Assert.AreEqual(ackCount, _transport.Sent.Count);
            Assert.AreEqual(capacity, State.CountFor(2));
            Assert.Less(State.CountFor(2), FragmentReassembly.MaxTransfersPerPeer);
            // Capacity pressure on one peer leaves room for a normal message from another.
            Receive(1, 0, 2, 129, Data(128), 3);
            Receive(1, 1, 2, 129, new byte[] { 4 }, 3);
            Assert.AreEqual(3ul, _delivered.Single().Peer);
            _receiver.RemovePeer(2);
            AssertEmpty();
        }

        [Test]
        public void GlobalByteBudgetIsBoundedAndDisconnectMakesRefusedSequenceRetryable()
        {
            long cost = FragmentReassembly.Reservation(FragmentReassembly.MaxPayloadBytes, FragmentReassembly.MaxFragmentCount);
            int perPeer = (int)(FragmentReassembly.MaxBytesPerPeer / cost);
            int capacity = (int)(FragmentReassembly.MaxBytesGlobal / cost);
            for (int i = 0; i < capacity; i++)
                StartMaximumDeclaration((uint)(i % perPeer + 1), (ulong)(i / perPeer + 2));
            var blocked = Frame(_sequence++, 1, 0, FragmentReassembly.MaxFragmentCount,
                FragmentReassembly.MaxPayloadBytes, Data(128));
            int ackCount = _transport.Sent.Count;
            _receiver.HandleReceived(100, blocked);
            Assert.AreEqual(ackCount, _transport.Sent.Count);
            Assert.AreEqual(capacity * cost, State.ReservedBytes);
            Assert.LessOrEqual(State.ReservedBytes, FragmentReassembly.MaxBytesGlobal);
            Assert.Less(State.Count, FragmentReassembly.MaxTransfersGlobal);
            _receiver.RemovePeer(2);
            _receiver.HandleReceived(100, blocked);
            Assert.AreEqual(1, State.CountFor(100));
            _receiver.Clear();
            AssertEmpty();
        }

        [Test]
        public void TimeoutReleasesAllAccountingAndDuplicatesDoNotKeepFragmentsAlive()
        {
            var first = Frame(_sequence++, 1, 0, 2, 256, Data(128));
            _receiver.HandleReceived(2, first);
            _receiver.Update((float)State.TimeoutSeconds - 1);
            _receiver.HandleReceived(2, first);
            Receive(1, 0, 2, 256, Data(128));
            Assert.AreEqual(1, State.Count);
            _receiver.Update(1);
            AssertEmpty();
            Assert.IsEmpty(_delivered);
        }

        [Test]
        public void FortyIncompleteTransfersAreBoundedAndExpireUnlikeTheFrozenControl()
        {
            for (uint id = 2; id < 42; id++) Receive(id, 0, 2, 129, Data(128));
            Assert.AreEqual(FragmentReassembly.MaxTransfersPerPeer, State.Count);
            Assert.AreEqual(FragmentReassembly.MaxTransfersPerPeer, _transport.Sent.Count);
            _receiver.Update(121);
            AssertEmpty();
            Assert.IsEmpty(_delivered);
        }

        [Test]
        public void NewProgressExtendsTimeoutWhileOtherStalledAssembliesExpire()
        {
            Receive(1, 0, 3, 257, Data(128));
            Receive(2, 0, 2, 256, Data(128));
            _receiver.Update((float)State.TimeoutSeconds - 1);
            Receive(1, 1, 3, 257, Data(128));
            _receiver.Update(1);
            Assert.AreEqual(1, State.Count);
            Receive(1, 2, 3, 257, new byte[] { 3 });
            Assert.AreEqual(1, _delivered.Count);
            AssertEmpty();
        }

        [Test]
        public void TimeoutRespectsConfiguredRetryHorizonAndInvalidClockDeltasDoNotPoisonExpiry()
        {
            _receiver = new ReliabilityLayer(_transport, new TransportConfig { MaxRetransmitAttempts = 600, RetransmitInterval = 1 });
            Receive(1, 0, 2, 256, Data(128));
            Assert.GreaterOrEqual(State.TimeoutSeconds, 1202);
            _receiver.Update(120);
            _receiver.Update(float.NaN); _receiver.Update(float.PositiveInfinity); _receiver.Update(-1);
            Assert.AreEqual(1, State.Count);
            _receiver.Update((float)State.TimeoutSeconds - 120);
            AssertEmpty();
        }

        [Test]
        public void DisconnectAndClearReleaseCountsBytesAndPeerMapsAndAllowNewSessions()
        {
            var first = Frame(0, 1, 0, 2, 256, Data(128));
            _receiver.HandleReceived(2, first);
            Receive(1, 0, 2, 256, Data(128), 3);
            long remaining = State.BytesFor(3);
            _receiver.RemovePeer(2); _receiver.RemovePeer(2);
            Assert.AreEqual(1, State.Count);
            Assert.AreEqual(remaining, State.ReservedBytes);
            Assert.AreEqual(1, State.PeerCount);
            _receiver.HandleReceived(2, first);
            Assert.AreEqual(2, State.Count);
            _receiver.Clear(); _receiver.Clear();
            AssertEmpty();
            _receiver.HandleReceived(2, first);
            Assert.AreEqual(1, State.Count, "Receive sequences and transfer IDs can restart in a fresh session.");
        }

        [TestCase(166)] // 128-byte chunks, 32,832 fragments; fully reversed below.
        [TestCase(512)] // Exceeds the old 8,192-fragment limit for a legal manifest.
        [TestCase(1400)]
        public void MaximumAcceptedModSyncFrameRoundTripsInReverseWithAllAcksAndNoRetainedData(int packetBytes)
        {
            Assert.AreEqual(ModProfileManifest.MaxManifestBytes + 8192, FragmentReassembly.MaxPayloadBytes,
                "Update the reliability limit if the application manifest contract changes.");
            var message = new ModSyncMessage { Session = 1, Client = Guid.NewGuid().ToString("N"), Kind = "error", Error = "" };
            int overhead = ModSyncProtocol.Encode(PacketType.ModCompatibilityResult, message).Length;
            message.Error = new string('x', FragmentReassembly.MaxPayloadBytes - overhead);
            var payload = ModSyncProtocol.Encode(PacketType.ModCompatibilityResult, message);
            Assert.AreEqual(FragmentReassembly.MaxPayloadBytes, payload.Length);
            Assert.AreEqual(message.Error.Length, ModSyncProtocol.Decode(payload).Error.Length);
            RoundTripReverse(payload, packetBytes);
        }

        [Test]
        public void MaximumWorldInventoryRecordAndModContentChunkFitTheReassemblyContract()
        {
            var scope = new WorldScope(1, 1);
            // Worst-case uncompressible inventory (every adjacent entry has a distinct large
            // version and wide ID gaps, falling back to raw 12-byte encoding) must still fit
            // within the reassembly contract.
            var rawWorstCase = new WorldInventory { Scope = scope, Sequence = 1, HighWater = ulong.MaxValue,
                Objects = Enumerable.Range(1, ReplicatedWorld.MaxInventoryObjects)
                    .Select(i => new WorldVersion((ulong)i * (1ul << 40), 0x80000000u + (uint)i)).ToArray() };
            var rawInventoryFrame = WorldCodec.Inventory(rawWorstCase);
            Assert.AreEqual(393246, rawInventoryFrame.Length);
            Assert.AreEqual(ReplicatedWorld.MaxInventoryObjects, WorldCodec.ReadInventory(rawInventoryFrame).Objects.Length);
            RoundTripReverse(rawInventoryFrame, 1400);

            // Contiguous-ID alternating-version inventory compresses 4x via delta-varint runs.
            var alternating = new WorldInventory { Scope = scope, Sequence = 2, HighWater = ReplicatedWorld.MaxInventoryObjects,
                Objects = Enumerable.Range(1, ReplicatedWorld.MaxInventoryObjects).Select(i => new WorldVersion((ulong)i, (uint)(i & 1) + 1)).ToArray() };
            var inventoryFrame = WorldCodec.Inventory(alternating);
            Assert.That(inventoryFrame.Length, Is.LessThan(120000));
            Assert.AreEqual(ReplicatedWorld.MaxInventoryObjects, WorldCodec.ReadInventory(inventoryFrame).Objects.Length);
            RoundTripReverse(inventoryFrame, 1400);

            // Typical map inventory (contiguous Version=1 static objects) must compress
            // into a single unfragmented packet while round-tripping identically.
            var pristine = new WorldInventory { Scope = scope, Sequence = 2, HighWater = ReplicatedWorld.MaxInventoryObjects,
                Objects = Enumerable.Range(1, ReplicatedWorld.MaxInventoryObjects).Select(i => new WorldVersion((ulong)i, 1)).ToArray() };
            var compactFrame = WorldCodec.Inventory(pristine);
            Assert.That(compactFrame.Length, Is.LessThan(128));
            var decodedCompact = WorldCodec.ReadInventory(compactFrame);
            Assert.AreEqual(ReplicatedWorld.MaxInventoryObjects, decodedCompact.Objects.Length);
            Assert.AreEqual(1UL, decodedCompact.Objects[0].Id);
            Assert.AreEqual((ulong)ReplicatedWorld.MaxInventoryObjects, decodedCompact.Objects[ReplicatedWorld.MaxInventoryObjects - 1].Id);
            var record = new WorldRecord(scope, 1, 1, WorldObjectKind.Aircraft, 1, 1,
                new string('\u0800', WorldRecord.MaxArchetypeChars), Data(WorldRecord.MaxPayloadBytes));
            var recordFrame = WorldCodec.Record(record);
            Assert.IsNotNull(WorldCodec.ReadRecord(recordFrame));
            RoundTripReverse(recordFrame, 1400);
            var chunkScope = new ModSyncMessage { Session = 1, Client = Guid.NewGuid().ToString("N"),
                Offer = Guid.NewGuid().ToString("N"), Operation = Guid.NewGuid().ToString("N"), File = 0, Chunk = 0 };
            var chunkFrame = ModSyncProtocol.Chunk(chunkScope, Data(ModProfileManifest.ChunkBytes), allowCompress: false);
            Assert.AreEqual(65606, chunkFrame.Length);
            Assert.AreEqual(ModProfileManifest.ChunkBytes, ModSyncProtocol.ReadChunk(chunkFrame).Data.Length);
            RoundTripReverse(chunkFrame, 1400);
        }

        [Test]
        public void LostFragmentRetransmitsThroughExistingReliabilityAndCompletesExactlyOnce()
        {
            var config = new TransportConfig { MaxPacketSize = 512, RetransmitInterval = .1f };
            var transport = new RecordingTransport();
            var sender = new ReliabilityLayer(transport, config);
            var payload = Data(4097);
            sender.SendReliable(2, payload);
            var frames = transport.Sent.Select(packet => packet.Data).ToArray();
            for (int i = frames.Length - 1; i >= 0; i--)
                if (i != 1) { _receiver.HandleReceived(1, frames[i]); _receiver.HandleReceived(1, frames[i]); }
            Assert.IsEmpty(_delivered);
            foreach (var ack in _transport.Sent) sender.HandleReceived(2, ack.Data);
            Assert.AreEqual(1, sender.GetPendingCount(2));
            transport.Sent.Clear();
            sender.Update(.1f);
            Assert.AreEqual(1, transport.Sent.Count);
            _transport.Sent.Clear();
            _receiver.HandleReceived(1, transport.Sent[0].Data);
            _receiver.HandleReceived(1, transport.Sent[0].Data);
            foreach (var ack in _transport.Sent) sender.HandleReceived(2, ack.Data);
            Assert.AreEqual(0, sender.GetPendingCount(2));
            Assert.AreEqual(1, _delivered.Count);
            CollectionAssert.AreEqual(payload, _delivered[0].Data);
            AssertEmpty();
        }

        [Test]
        public void OversizeOutgoingMessageIsRejectedBeforeAnyFragmentOrPendingPacket()
        {
            _receiver.SendReliable(2, Data(FragmentReassembly.MaxPayloadBytes + 1));
            Assert.IsEmpty(_transport.Sent);
            Assert.AreEqual(0, _receiver.GetTotalPendingCount());
        }

        private void RoundTripReverse(byte[] payload, int packetBytes)
        {
            var transport = new RecordingTransport();
            var sender = new ReliabilityLayer(transport, new TransportConfig { MaxPacketSize = packetBytes });
            // A fresh receive session allows each independently created sender to start at zero.
            _receiver.Clear(); _transport.Sent.Clear(); _delivered.Clear();
            sender.SendReliable(2, payload);
            Assert.Greater(transport.Sent.Count, 1);
            for (int i = transport.Sent.Count - 1; i >= 0; i--) _receiver.HandleReceived(1, transport.Sent[i].Data);
            _receiver.HandleReceived(1, transport.Sent[0].Data);
            foreach (var ack in _transport.Sent) sender.HandleReceived(2, ack.Data);
            Assert.AreEqual(1, _delivered.Count);
            Assert.AreEqual(0, sender.GetPendingCount(2));
            CollectionAssert.AreEqual(payload, _delivered[0].Data);
            AssertEmpty();
        }

        private void StartMaximumDeclaration(uint id, ulong peer = 2) => Receive(id, 0,
            FragmentReassembly.MaxFragmentCount, FragmentReassembly.MaxPayloadBytes, Data(128), peer);

        private void Receive(uint id, int index, int count, int total, byte[] bytes, ulong peer = 2) =>
            _receiver.HandleReceived(peer, Frame(_sequence++, id, index, count, total, bytes));

        private void AssertEmpty()
        {
            Assert.AreEqual(0, State.Count);
            Assert.AreEqual(0, State.ReservedBytes);
            Assert.AreEqual(0, State.PeerCount);
        }

        private static byte[] Data(int length, int salt = 1)
        {
            var bytes = new byte[length];
            for (int i = 0; i < length; i++) bytes[i] = (byte)((i + salt) % 251);
            return bytes;
        }
        private static byte[] Frame(uint seq, uint id, int index, int count, int total, byte[] chunk)
        {
            var frame = new byte[22 + chunk.Length];
            frame[0] = 0xFE; Write(frame, 1, seq); frame[5] = 0xFD;
            Write(frame, 6, id); Write(frame, 10, unchecked((uint)index));
            Write(frame, 14, unchecked((uint)count)); Write(frame, 18, unchecked((uint)total));
            Buffer.BlockCopy(chunk, 0, frame, 22, chunk.Length);
            return frame;
        }
        private static byte[] Reliable(uint seq, byte[] payload)
        {
            var frame = new byte[5 + payload.Length];
            frame[0] = 0xFE; Write(frame, 1, seq); Buffer.BlockCopy(payload, 0, frame, 5, payload.Length);
            return frame;
        }
        private static void Write(byte[] frame, int offset, uint value)
        {
            for (int i = 0; i < 4; i++) frame[offset + i] = (byte)(value >> (8 * i));
        }

        private sealed class RecordingTransport : ITransport
        {
            internal readonly List<(ulong Peer, byte[] Data)> Sent = new List<(ulong, byte[])>();
            public event Action<ulong, byte[]> OnDataReceived { add { } remove { } }
            public event Action<ulong> OnPeerConnected { add { } remove { } }
            public event Action<ulong> OnPeerDisconnected { add { } remove { } }
            public bool IsHost => true;
            public bool IsConnected => true;
            public ulong LocalPeerId => 1;
            public IReadOnlyCollection<ulong> ConnectedPeers => new ulong[] { 2, 3 };
            public void Send(ulong peerId, byte[] data, bool reliable) => Sent.Add((peerId, data));
            public void Broadcast(byte[] data, bool reliable, ulong? except = null) => throw new NotSupportedException();
            public void StartHost(int port) { }
            public void Connect(string address, int port) { }
            public void Disconnect() { }
            public void DisconnectPeer(ulong peerId) { }
            public void Update() { }
            public void Dispose() { }
        }
    }
}
