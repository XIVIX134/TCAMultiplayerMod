using System;
using System.Collections.Generic;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    /// <summary>
    /// Tests for the single-buffer unreliable frame send path
    /// (PERFORMANCE_PLAN Phase 1.2):
    /// - transports implementing <see cref="IFrameSendTransport"/> receive the
    ///   original buffer/offset/length with no copy, and
    /// - transports without the capability receive a byte-identical exact-size
    ///   array through the classic Broadcast path.
    /// </summary>
    [TestFixture]
    public class FrameSendPathTests
    {
        [OneTimeSetUp]
        public void SetupLogging()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("Test"));
        }

        private static byte[] MakeBufferWithHeadroom(out int offset, out int length)
        {
            offset = PacketWriter.FrameHeadroom;
            length = 5;
            var buffer = new byte[offset + length + 3]; // trailing junk must be ignored
            for (int i = 0; i < buffer.Length; i++)
                buffer[i] = (byte)(0xA0 + i);
            return buffer;
        }

        [Test]
        public void BroadcastUnreliableFrame_FrameTransport_PassesBufferWithoutCopy()
        {
            var transport = new RecordingFrameTransport();
            var layer = new ReliabilityLayer(transport, new TransportConfig());

            var buffer = MakeBufferWithHeadroom(out int offset, out int length);
            layer.BroadcastUnreliableFrame(buffer, offset, length, except: 7);

            Assert.AreEqual(1, transport.FrameBroadcasts.Count, "must use the frame path");
            Assert.AreEqual(0, transport.Broadcasts.Count, "must not fall back to Broadcast");

            var call = transport.FrameBroadcasts[0];
            Assert.AreSame(buffer, call.Buffer, "zero-copy path must pass the original buffer");
            Assert.AreEqual(offset, call.Offset);
            Assert.AreEqual(length, call.Length);
            Assert.IsFalse(call.Reliable);
            Assert.AreEqual((ulong?)7, call.Except);
        }

        [Test]
        public void BroadcastUnreliableFrame_PlainTransport_SendsExactSlice()
        {
            var transport = new RecordingTransport();
            var layer = new ReliabilityLayer(transport, new TransportConfig());

            var buffer = MakeBufferWithHeadroom(out int offset, out int length);
            layer.BroadcastUnreliableFrame(buffer, offset, length);

            Assert.AreEqual(1, transport.Broadcasts.Count);
            var call = transport.Broadcasts[0];
            Assert.IsFalse(call.Reliable);
            Assert.IsNull(call.Except);

            var expected = new byte[length];
            Array.Copy(buffer, offset, expected, 0, length);
            CollectionAssert.AreEqual(expected, call.Data,
                "fallback must send exactly the frame slice — no headroom, no trailing bytes");
        }

        [Test]
        public void BroadcastUnreliableFrame_NullOrEmpty_DoesNotSend()
        {
            var transport = new RecordingFrameTransport();
            var layer = new ReliabilityLayer(transport, new TransportConfig());

            layer.BroadcastUnreliableFrame(null, 0, 4);
            layer.BroadcastUnreliableFrame(new byte[32], PacketWriter.FrameHeadroom, 0);

            Assert.AreEqual(0, transport.FrameBroadcasts.Count);
            Assert.AreEqual(0, transport.Broadcasts.Count);
        }

        // ═══════════════════════════════════════════════════════════
        //  Recording fakes
        // ═══════════════════════════════════════════════════════════

        private class RecordingTransport : ITransport
        {
            public struct BroadcastCall
            {
                public byte[] Data;
                public bool Reliable;
                public ulong? Except;
            }

            public readonly List<BroadcastCall> Broadcasts = new List<BroadcastCall>();

#pragma warning disable CS0067 // events required by the interface, never raised here
            public event Action<ulong, byte[]> OnDataReceived;
            public event Action<ulong> OnPeerConnected;
            public event Action<ulong> OnPeerDisconnected;
#pragma warning restore CS0067

            public bool IsHost => true;
            public bool IsConnected => true;
            public ulong LocalPeerId => 1;
            public IReadOnlyCollection<ulong> ConnectedPeers { get; } = new List<ulong> { 2 };

            public void StartHost(int port) { }
            public void Connect(string address, int port) { }
            public void Disconnect() { }
            public void DisconnectPeer(ulong peerId) { }
            public void Send(ulong peerId, byte[] data, bool reliable) { }

            public void Broadcast(byte[] data, bool reliable, ulong? except = null)
            {
                Broadcasts.Add(new BroadcastCall { Data = data, Reliable = reliable, Except = except });
            }

            public void Update() { }
            public void Dispose() { }
        }

        private sealed class RecordingFrameTransport : RecordingTransport, IFrameSendTransport
        {
            public struct FrameBroadcastCall
            {
                public byte[] Buffer;
                public int Offset;
                public int Length;
                public bool Reliable;
                public ulong? Except;
            }

            public readonly List<FrameBroadcastCall> FrameBroadcasts = new List<FrameBroadcastCall>();

            public void SendFrame(ulong peerId, byte[] buffer, int offset, int length, bool reliable)
            {
                FrameBroadcasts.Add(new FrameBroadcastCall
                {
                    Buffer = buffer, Offset = offset, Length = length, Reliable = reliable, Except = null
                });
            }

            public void BroadcastFrame(byte[] buffer, int offset, int length, bool reliable, ulong? except = null)
            {
                FrameBroadcasts.Add(new FrameBroadcastCall
                {
                    Buffer = buffer, Offset = offset, Length = length, Reliable = reliable, Except = except
                });
            }
        }
    }
}
