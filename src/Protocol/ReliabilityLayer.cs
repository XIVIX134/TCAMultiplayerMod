using System;
using System.Collections.Generic;
using System.Threading;
using TCAMultiplayer.Core;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Protocol
{
    /// <summary>
    /// Adds reliability on top of <see cref="ITransport"/> for reliable packets.
    /// Unreliable packets pass through unchanged.
    ///
    /// Reliable packet flow:
    ///   Send:    assign sequence number → store in pending → send via transport
    ///   Receive: check sequence → if new, deliver + send ACK → if duplicate, re-ACK
    ///   Update:  check pending for timeout → retransmit if needed
    ///
    /// Internal framing (prepended to reliable data):
    ///   0xFE = RELIABLE_DATA  [seq:uint32 LE][payload…]
    ///   0xFF = ACK             [seq:uint32 LE]
    /// </summary>
    public class ReliabilityLayer
    {
        private const string Tag = "REL";

        // Internal packet type markers (never collide with PacketType enum which is 0–102)
        private const byte RELIABLE_DATA = 0xFE;
        private const byte ACK          = 0xFF;
        private const byte RELIABLE_FRAGMENT = 0xFD;

        // ACK packet is always: marker(1) + seq(4) = 5 bytes
        private const int AckPacketSize = 5;
        // Reliable header: marker(1) + seq(4) = 5 bytes before payload
        private const int ReliableHeaderSize = 5;
        // Unadmitted wires may only transmit SessionHello (<= 160 bytes) and ACKs.
        internal const int MaxUnadmittedFrameBytes = 512;

        internal static bool IsAckFrame(byte[] data)
            => data != null && data.Length == AckPacketSize && data[0] == ACK;

        internal static bool IsAllowedUnadmittedFrame(byte[] data)
        {
            if (data == null || data.Length == 0) return false;
            if (data[0] == ACK) return data.Length == AckPacketSize;
            if (data.Length > MaxUnadmittedFrameBytes) return false;
            if (data[0] == RELIABLE_DATA)
                return data.Length > ReliableHeaderSize && data[ReliableHeaderSize] != RELIABLE_FRAGMENT;
            return true;
        }
        // Fragment payload header: marker(1) + transferId(4) + index(4) + count(4) + totalBytes(4)
        private const int FragmentHeaderSize = 17;
        private const int TransportEnvelopeBytes = 16;
        private const int MinFragmentChunkBytes = FragmentReassembly.MinChunkBytes;

        // Dedup window: sequences within [highestReceived - WindowSize + 1, highestReceived] are tracked
        // Covers a maximum-size manifest even with the minimum 128-byte chunks.
        private const int DedupWindowSize = 65536;

        private readonly ITransport _transport;
        private readonly TransportConfig _config;
        private readonly IReliableFrameTransport _reliableTransport;
        // The native stream only confirms delivery to the socket. Our bounded
        // receive queue can still refuse a frame, or the return ACK can fail.
        private const float NativeAckTimeoutSeconds = 30f;

        // ── Per-peer send state ───────────────────────────────────────
        private readonly Dictionary<ulong, uint> _sendSequences = new Dictionary<ulong, uint>();
        private readonly Dictionary<ulong, uint> _sendTransferIds = new Dictionary<ulong, uint>();
        private readonly Dictionary<ulong, Dictionary<uint, PendingPacket>> _pendingByPeer =
            new Dictionary<ulong, Dictionary<uint, PendingPacket>>();
        private readonly Dictionary<ulong, PeerRttState> _peerRtt = new Dictionary<ulong, PeerRttState>();
        private readonly Dictionary<ulong, uint> _peerRetransmitCursor = new Dictionary<ulong, uint>();
        private readonly List<ulong> _peerScratch = new List<ulong>();
        private readonly List<List<PendingPacket>> _overduePerPeer = new List<List<PendingPacket>>();
        private int _roundRobinPeerOffset;

        private const float MaxAdaptiveRtoSeconds = 1.5f;

        // ── Per-peer receive state ────────────────────────────────────
        private readonly Dictionary<ulong, ReceiveState> _receiveStates = new Dictionary<ulong, ReceiveState>();
        private readonly FragmentReassembly _fragments;

        private long _totalReliableSent;
        private long _totalReliableAcked;
        private long _totalReliableRetransmitted;
        private long _totalReliableDropped;

        /// <summary>
        /// Fired when processed data is ready for the application layer.
        /// Args: (peerId, data) where data is the original payload (no reliability framing).
        /// </summary>
        public event Action<ulong, byte[]> OnDataReady;

        public ReliabilityLayer(ITransport transport, TransportConfig config)
        {
            _transport = transport ?? throw new ArgumentNullException(nameof(transport));
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _reliableTransport = transport as IReliableFrameTransport;
            // Leave abandoned data longer than the normal sender retry horizon.
            double retryHorizon = Math.Max(0, config.MaxRetransmitAttempts + 1d)
                * Math.Max(0, config.RetransmitInterval);
            _fragments = new FragmentReassembly(double.IsNaN(retryHorizon) || double.IsInfinity(retryHorizon)
                ? 120 : Math.Max(120, retryHorizon * 2));
        }

        // ═══════════════════════════════════════════════════════════════
        //  Send API
        // ═══════════════════════════════════════════════════════════════

        /// <summary>Send data reliably to a specific peer (will retransmit until ACKed).</summary>
        public void SendReliable(ulong peerId, byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                Log.Warning(Tag, "SendReliable called with null/empty data");
                return;
            }

            int maxReliablePayloadBytes = GetMaxReliablePayloadBytes();
            if (data.Length > maxReliablePayloadBytes)
            {
                SendReliableFragmented(peerId, data, maxReliablePayloadBytes);
                return;
            }

            SendReliableFrame(peerId, data);
        }

        private void SendReliableFrame(ulong peerId, byte[] data)
        {
            uint seq = NextSendSequence(peerId);
            byte[] framed = FrameReliable(seq, data);

            // Store for retransmit
            if (!_pendingByPeer.TryGetValue(peerId, out var pending))
            {
                pending = new Dictionary<uint, PendingPacket>();
                _pendingByPeer[peerId] = pending;
            }

            var packet = new PendingPacket
            {
                PeerId = peerId,
                SequenceNumber = seq,
                FramedData = framed
            };
            pending[seq] = packet;
            Interlocked.Increment(ref _totalReliableSent);
            SendFrame(packet);
        }

        private void SendFrame(PendingPacket packet)
        {
            if (_reliableTransport == null)
            {
                _transport.Send(packet.PeerId, packet.FramedData, false);
                return;
            }
            ulong epoch = _reliableTransport.GetReliableConnectionEpoch(packet.PeerId);
            packet.SentEpoch = epoch != 0 && _reliableTransport.TrySendReliableFrame(packet.PeerId, packet.FramedData)
                ? epoch : 0UL;
        }

        private void SendReliableFragmented(ulong peerId, byte[] data, int maxReliablePayloadBytes)
        {
            int chunkSize = Math.Min(FragmentReassembly.MaxChunkBytes,
                Math.Max(MinFragmentChunkBytes, maxReliablePayloadBytes - FragmentHeaderSize));
            long fragmentCountLong = (data.Length + (long)chunkSize - 1) / chunkSize;
            if (data.Length > FragmentReassembly.MaxPayloadBytes
                || chunkSize > FragmentReassembly.MaxChunkBytes
                || fragmentCountLong > FragmentReassembly.MaxFragmentCount)
            {
                Log.Warning(Tag, $"Reliable payload to peer {peerId} is too large to fragment: " +
                                 $"{data.Length} bytes in {fragmentCountLong} fragments");
                return;
            }
            int fragmentCount = (int)fragmentCountLong;

            uint transferId = NextTransferId(peerId);
            Log.Info(Tag, $"Fragmenting reliable payload to peer {peerId}: " +
                          $"{data.Length} bytes in {fragmentCount} fragments");

            for (int index = 0; index < fragmentCount; index++)
            {
                int offset = index * chunkSize;
                int length = Math.Min(chunkSize, data.Length - offset);
                var fragment = new byte[FragmentHeaderSize + length];
                fragment[0] = RELIABLE_FRAGMENT;
                WriteUInt32LE(fragment, 1, transferId);
                WriteInt32LE(fragment, 5, index);
                WriteInt32LE(fragment, 9, fragmentCount);
                WriteInt32LE(fragment, 13, data.Length);
                Buffer.BlockCopy(data, offset, fragment, FragmentHeaderSize, length);

                SendReliableFrame(peerId, fragment);
            }
        }

        /// <summary>Send data unreliably to a specific peer (pass-through).</summary>
        public void SendUnreliable(ulong peerId, byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                Log.Warning(Tag, "SendUnreliable called with null/empty data");
                return;
            }

            _transport.Send(peerId, data, false);
        }

        /// <summary>
        /// Broadcast a payload that lives inside a larger buffer unreliably.
        /// The payload is buffer[offset .. offset + length) and the caller must
        /// guarantee <see cref="PacketWriter.FrameHeadroom"/> writable bytes
        /// before <paramref name="offset"/> (see <see cref="IFrameSendTransport"/>).
        /// Uses the transport's in-place frame path when supported; otherwise
        /// copies the exact slice into a new array — wire bytes are identical
        /// either way.
        /// </summary>
        public void BroadcastUnreliableFrame(byte[] buffer, int offset, int length, ulong? except = null)
        {
            if (buffer == null || length <= 0)
            {
                Log.Warning(Tag, "BroadcastUnreliableFrame called with null/empty data");
                return;
            }

            if (_transport is IFrameSendTransport frameTransport)
            {
                frameTransport.BroadcastFrame(buffer, offset, length, false, except);
                return;
            }

            // Fallback for transports without the frame capability (e.g. Steam P2P):
            // copy the slice so the transport sees a plain exact-size packet.
            var copy = new byte[length];
            Buffer.BlockCopy(buffer, offset, copy, 0, length);
            _transport.Broadcast(copy, false, except);
        }

        // ═══════════════════════════════════════════════════════════════
        //  Receive path
        // ═══════════════════════════════════════════════════════════════

        /// <summary>
        /// Called when the transport delivers raw data.
        /// Inspects the first byte — if it's a reliability marker (0xFE/0xFF),
        /// process it; otherwise forward to application as-is (unreliable passthrough).
        /// </summary>
        public void HandleReceived(ulong peerId, byte[] data)
        {
            if (data == null || data.Length == 0)
                return;

            byte marker = data[0];

            switch (marker)
            {
                case RELIABLE_DATA:
                    HandleReliableData(peerId, data);
                    break;

                case ACK:
                    HandleAck(peerId, data);
                    break;

                default:
                    // Not a reliability-layer packet — pass through to application
                    OnDataReady?.Invoke(peerId, data);
                    break;
            }
        }

        // ═══════════════════════════════════════════════════════════════
        //  Update (called every frame)
        // ═══════════════════════════════════════════════════════════════

        /// <summary>
        /// Called every frame. Checks pending reliable packets for timeout and retransmits.
        /// </summary>
        public void Update(float deltaTime)
        {
            _fragments.Update(deltaTime);
            if (_pendingByPeer.Count == 0)
                return;

            List<(ulong peerId, uint seq)> toRemove = null;
            int retransmitBudget = _config.MaxReliableRetransmitsPerUpdate;

            _peerScratch.Clear();
            foreach (ulong peerId in _pendingByPeer.Keys)
                _peerScratch.Add(peerId);
            _peerScratch.Sort();

            // Phase 1: advance timers, expire exhausted packets, and collect overdue packets per peer.
            int activePeers = 0;
            for (int pIdx = 0; pIdx < _peerScratch.Count; pIdx++)
            {
                ulong peerId = _peerScratch[pIdx];
                var pending = _pendingByPeer[peerId];
                if (pending.Count == 0) continue;

                List<PendingPacket> overdue = null;
                ulong currentEpoch = _reliableTransport != null ? _reliableTransport.GetReliableConnectionEpoch(peerId) : 0UL;
                bool? nativeQueueHasRoom = null;
                foreach (var pkvp in pending)
                {
                    var packet = pkvp.Value;
                    packet.TimeSinceSend += deltaTime;
                    if (packet.RetryCount == 0)
                        packet.FirstSendAge += deltaTime;

                    if (_reliableTransport != null)
                    {
                        if (currentEpoch == 0) continue;
                        if (packet.SentEpoch == currentEpoch)
                        {
                            // Avoid normal UDP retries while Steam is still draining a slow link.
                            if (packet.TimeSinceSend < NativeAckTimeoutSeconds) continue;
                            nativeQueueHasRoom ??= _reliableTransport.GetPendingReliableBytes(peerId)
                                < _reliableTransport.ReliableBufferBytes(peerId);
                            if (!nativeQueueHasRoom.Value) continue;
                        }
                        else if (packet.SentEpoch != 0)
                        {
                            packet.TimeSinceSend = Math.Max(packet.TimeSinceSend, GetRetransmitTimeout(peerId, packet.RetryCount));
                        }
                    }

                    float rto = GetRetransmitTimeout(peerId, packet.RetryCount);
                    if (packet.TimeSinceSend < rto)
                        continue;

                    if (packet.RetryCount >= _config.MaxRetransmitAttempts)
                    {
                        Log.Warning(Tag,
                            $"Reliable packet seq={packet.SequenceNumber} to peer {peerId} " +
                            $"dropped after {_config.MaxRetransmitAttempts} retries. " +
                            "If the peer appears connected but never ACKs, check UDP route/firewall/NAT.");

                        if (toRemove == null)
                            toRemove = new List<(ulong, uint)>();
                        toRemove.Add((peerId, pkvp.Key));
                        Interlocked.Increment(ref _totalReliableDropped);
                    }
                    else
                    {
                        if (overdue == null)
                        {
                            if (activePeers < _overduePerPeer.Count)
                            {
                                overdue = _overduePerPeer[activePeers];
                                overdue.Clear();
                            }
                            else
                            {
                                overdue = new List<PendingPacket>();
                                _overduePerPeer.Add(overdue);
                            }
                            activePeers++;
                        }
                        overdue.Add(packet);
                    }
                }

                // Order overdue packets per peer starting past that peer's last
                // retransmit sequence cursor so deep queues rotate and expire fairly.
                if (overdue != null && overdue.Count > 1)
                {
                    uint cursor = _peerRetransmitCursor.TryGetValue(peerId, out uint c) ? c : 0u;
                    overdue.Sort((a, b) =>
                    {
                        uint da = unchecked(a.SequenceNumber - cursor);
                        uint db = unchecked(b.SequenceNumber - cursor);
                        return da.CompareTo(db);
                    });
                }
            }

            // Phase 2: fair round-robin 1-packet-per-peer retransmission across all overdue peers
            // so one stalled/blacked-out peer can never starve other peers' reliable traffic.
            if (activePeers > 0)
            {
                int retransmitsThisUpdate = 0;
                int startOffset = _roundRobinPeerOffset % activePeers;
                _roundRobinPeerOffset = (startOffset + 1) % activePeers;

                var peerIndices = new int[activePeers];
                bool progress = true;
                while (progress && (retransmitBudget <= 0 || retransmitsThisUpdate < retransmitBudget))
                {
                    progress = false;
                    for (int step = 0; step < activePeers; step++)
                    {
                        if (retransmitBudget > 0 && retransmitsThisUpdate >= retransmitBudget)
                            break;
                        int slot = (startOffset + step) % activePeers;
                        var queue = _overduePerPeer[slot];
                        int idx = peerIndices[slot];
                        if (idx >= queue.Count)
                            continue;

                        var packet = queue[idx];
                        peerIndices[slot] = idx + 1;
                        progress = true;

                        packet.RetryCount++;
                        packet.TimeSinceSend = 0f;
                        _peerRetransmitCursor[packet.PeerId] = unchecked(packet.SequenceNumber + 1u);
                        retransmitsThisUpdate++;
                        Interlocked.Increment(ref _totalReliableRetransmitted);
                        SendFrame(packet);

                        if (packet.RetryCount == 5 || packet.RetryCount % 25 == 0)
                        {
                            Log.Warning(Tag,
                                $"Reliable packet seq={packet.SequenceNumber} to peer {packet.PeerId} still unacked " +
                                $"after {packet.RetryCount}/{_config.MaxRetransmitAttempts} attempts");
                        }
                        else
                        {
                            Log.Debug(Tag,
                                $"Retransmit seq={packet.SequenceNumber} to peer {packet.PeerId}, " +
                                $"attempt {packet.RetryCount}/{_config.MaxRetransmitAttempts}");
                        }
                    }
                }
            }

            if (toRemove != null)
            {
                foreach (var (peerId, seq) in toRemove)
                {
                    if (_pendingByPeer.TryGetValue(peerId, out var pending))
                    {
                        pending.Remove(seq);
                    }
                }
            }
        }

        private float GetRetransmitTimeout(ulong peerId, int retryCount)
        {
            float floor = Math.Max(0.01f, _config.RetransmitInterval);
            float baseRto = floor;
            if (_peerRtt.TryGetValue(peerId, out var rtt) && rtt.Initialized)
            {
                // RFC 6298: RTO = SRTT + max(G, 4 * RTTVAR), bounded below by config floor
                // so low-latency LAN still respects RetransmitInterval while high-RTT WAN
                // avoids premature retransmissions before ACKs can return.
                float adaptive = rtt.Srtt + Math.Max(0.04f, 4f * rtt.RttVar);
                baseRto = Math.Max(floor, Math.Min(MaxAdaptiveRtoSeconds, adaptive));
            }
            if (retryCount <= 0)
                return baseRto;
            float backoff = 1 << Math.Min(retryCount, 3);
            float cap = Math.Max(baseRto, MaxAdaptiveRtoSeconds);
            return Math.Min(cap, baseRto * backoff);
        }

        internal float GetEstimatedRto(ulong peerId) => GetRetransmitTimeout(peerId, 0);

        // ═══════════════════════════════════════════════════════════════
        //  Peer cleanup
        // ═══════════════════════════════════════════════════════════════

        /// <summary>
        /// Remove all state for a disconnected peer.
        /// </summary>
        public void RemovePeer(ulong peerId)
        {
            _sendSequences.Remove(peerId);
            _sendTransferIds.Remove(peerId);
            _pendingByPeer.Remove(peerId);
            _peerRtt.Remove(peerId);
            _peerRetransmitCursor.Remove(peerId);
            _receiveStates.Remove(peerId);
            _fragments.RemovePeer(peerId);
        }

        /// <summary>
        /// Remove all reliability state across peers for a fresh session boundary.
        /// </summary>
        public void Clear()
        {
            _sendSequences.Clear();
            _sendTransferIds.Clear();
            _pendingByPeer.Clear();
            _peerRtt.Clear();
            _peerRetransmitCursor.Clear();
            _roundRobinPeerOffset = 0;
            _receiveStates.Clear();
            _fragments.Clear();
        }

        /// <summary>Number of reliable packets awaiting ACK for a peer.</summary>
        public int GetPendingCount(ulong peerId)
        {
            return _pendingByPeer.TryGetValue(peerId, out var pending) ? pending.Count : 0;
        }

        /// <summary>Per-peer RFC 6298 smoothed RTT in milliseconds, or -1 if no ACK sample exists yet.</summary>
        public float GetPeerSmoothedRttMs(ulong peerId)
        {
            return _peerRtt.TryGetValue(peerId, out var rtt) && rtt.Initialized ? rtt.Srtt * 1000f : -1f;
        }

        internal FragmentReassembly FragmentState => _fragments;

        public int GetTotalPendingCount()
        {
            int total = 0;
            foreach (var pending in _pendingByPeer.Values)
                total += pending.Count;
            return total;
        }

        public ReliabilityStats GetStats()
        {
            return new ReliabilityStats
            {
                PendingCount = GetTotalPendingCount(),
                ReliableSent = Interlocked.Read(ref _totalReliableSent),
                ReliableAcked = Interlocked.Read(ref _totalReliableAcked),
                ReliableRetransmitted = Interlocked.Read(ref _totalReliableRetransmitted),
                ReliableDropped = Interlocked.Read(ref _totalReliableDropped)
            };
        }

        // ═══════════════════════════════════════════════════════════════
        //  Internals
        // ═══════════════════════════════════════════════════════════════

        private void HandleReliableData(ulong peerId, byte[] data)
        {
            // Minimum: marker(1) + seq(4) + at least 1 byte payload
            if (data.Length < ReliableHeaderSize + 1)
            {
                Log.Warning(Tag, $"Truncated reliable packet from peer {peerId}: {data.Length} bytes");
                return;
            }

            uint seq = BitConverter.ToUInt32(data, 1);

            _receiveStates.TryGetValue(peerId, out var state);
            if (state != null && state.IsDuplicate(seq))
            {
                SendAck(peerId, seq);
                Log.Debug(Tag, $"Duplicate reliable seq={seq} from peer {peerId}, re-ACKed");
                return;
            }

            byte[] payload;
            if (data[ReliableHeaderSize] == RELIABLE_FRAGMENT)
            {
                // A capacity refusal must remain retryable: do not ACK or dedup it.
                // Inspect the received frame directly, before making any payload copy.
                if (!_fragments.TryAccept(peerId, data, ReliableHeaderSize, out payload))
                    return;
            }
            else
            {
                payload = new byte[data.Length - ReliableHeaderSize];
                Array.Copy(data, ReliableHeaderSize, payload, 0, payload.Length);
            }

            if (state == null)
            {
                state = new ReceiveState();
                _receiveStates[peerId] = state;
            }
            state.MarkReceived(seq);
            SendAck(peerId, seq);

            if (payload != null) OnDataReady?.Invoke(peerId, payload);
        }

        private void HandleAck(ulong peerId, byte[] data)
        {
            if (data.Length < AckPacketSize)
            {
                Log.Warning(Tag, $"Truncated ACK from peer {peerId}: {data.Length} bytes");
                return;
            }

            uint seq = BitConverter.ToUInt32(data, 1);

            if (_pendingByPeer.TryGetValue(peerId, out var pending))
            {
                if (pending.TryGetValue(seq, out var acked))
                {
                    pending.Remove(seq);
                    // Karn's algorithm: only update SRTT/RTTVAR from unambiguous first-attempt ACKs.
                    if (acked.RetryCount == 0 && acked.FirstSendAge > 0f && acked.FirstSendAge <= 5f)
                        ObserveRttSample(peerId, acked.FirstSendAge);
                    Interlocked.Increment(ref _totalReliableAcked);
                    Log.Debug(Tag, $"ACK received seq={seq} from peer {peerId}");
                }
            }
        }

        private void ObserveRttSample(ulong peerId, float sampleSeconds)
        {
            if (!_peerRtt.TryGetValue(peerId, out var state))
                state = default;
            if (!state.Initialized)
            {
                state.Srtt = sampleSeconds;
                state.RttVar = sampleSeconds * 0.5f;
                state.Initialized = true;
            }
            else
            {
                state.RttVar = 0.75f * state.RttVar + 0.25f * Math.Abs(state.Srtt - sampleSeconds);
                state.Srtt = 0.875f * state.Srtt + 0.125f * sampleSeconds;
            }
            _peerRtt[peerId] = state;
        }

        private void SendAck(ulong peerId, uint seq)
        {
            byte[] ack = new byte[AckPacketSize];
            ack[0] = ACK;
            WriteUInt32LE(ack, 1, seq);
            _transport.Send(peerId, ack, _reliableTransport != null);
        }

        private uint NextSendSequence(ulong peerId)
        {
            if (!_sendSequences.TryGetValue(peerId, out uint seq))
            {
                seq = 0;
            }

            _sendSequences[peerId] = seq + 1; // uint wraps naturally from uint.MaxValue → 0
            return seq;
        }

        private uint NextTransferId(ulong peerId)
        {
            if (!_sendTransferIds.TryGetValue(peerId, out uint id))
                id = 1;

            _sendTransferIds[peerId] = id == uint.MaxValue ? 1 : id + 1;
            return id;
        }

        private int GetMaxReliablePayloadBytes()
        {
            if (_transport is IReliableFrameTransport reliableTransport && reliableTransport.MaxReliableFrameBytes > 0)
                return Math.Max(MinFragmentChunkBytes, reliableTransport.MaxReliableFrameBytes - ReliableHeaderSize);
            int maxPacketSize = _config.MaxPacketSize > 0 ? _config.MaxPacketSize : 1400;
            if (_transport is ITransportFrameLimits limits && limits.MaxFrameBytes > 0)
                maxPacketSize = Math.Min(maxPacketSize, limits.MaxFrameBytes);
            return Math.Max(MinFragmentChunkBytes, maxPacketSize - TransportEnvelopeBytes - ReliableHeaderSize);
        }

        private static byte[] FrameReliable(uint seq, byte[] payload)
        {
            byte[] framed = new byte[ReliableHeaderSize + payload.Length];
            framed[0] = RELIABLE_DATA;
            WriteUInt32LE(framed, 1, seq);
            Array.Copy(payload, 0, framed, ReliableHeaderSize, payload.Length);
            return framed;
        }

        private static void WriteUInt32LE(byte[] buffer, int offset, uint value)
        {
            buffer[offset]     = (byte)(value);
            buffer[offset + 1] = (byte)(value >> 8);
            buffer[offset + 2] = (byte)(value >> 16);
            buffer[offset + 3] = (byte)(value >> 24);
        }

        private static void WriteInt32LE(byte[] buffer, int offset, int value)
        {
            WriteUInt32LE(buffer, offset, unchecked((uint)value));
        }

        // ═══════════════════════════════════════════════════════════════
        //  Internal types
        // ═══════════════════════════════════════════════════════════════

        private struct PeerRttState
        {
            public bool Initialized;
            public float Srtt;
            public float RttVar;
        }

        private class PendingPacket
        {
            public ulong PeerId;
            public uint SequenceNumber;
            public byte[] FramedData;   // Full wire packet (marker + seq + payload)
            public float TimeSinceSend;
            public float FirstSendAge;
            public int RetryCount;
            public ulong SentEpoch;
        }

        public struct ReliabilityStats
        {
            public int PendingCount;
            public long ReliableSent;
            public long ReliableAcked;
            public long ReliableRetransmitted;
            public long ReliableDropped;
        }

        /// <summary>
        /// Tracks received sequence numbers for a single peer.
        /// Uses a sliding window to bound memory usage.
        ///
        /// Window logic:
        ///   - Track highest received sequence
        ///   - Keep one bit per sequence within [highest - WindowSize + 1, highest],
        ///     stored at slot (sequence mod WindowSize)
        ///   - Sequences below the window are assumed already received (stale)
        ///   - Sequences above the window advance it, clearing only the slots they reuse
        ///
        /// Wraparound: uses signed distance (int cast of uint difference)
        /// to correctly handle uint overflow at the 32-bit boundary.
        /// </summary>
        private class ReceiveState
        {
            private uint _highestSeq;
            private bool _initialized;
            // A full-set prune ran on every new sequence once the window was full;
            // a ring bitmap keeps marking and window advance O(1) amortized.
            private readonly ulong[] _receivedBits = new ulong[DedupWindowSize / 64];

            /// <summary>
            /// Signed distance from <paramref name="a"/> to <paramref name="b"/>.
            /// Positive when b is "ahead" of a, negative when behind.
            /// Handles uint wraparound correctly (e.g. a=0xFFFFFFFF, b=0x00000000 → +1).
            /// </summary>
            private static int SequenceDistance(uint a, uint b)
            {
                return (int)(b - a);
            }

            /// <summary>
            /// Returns true if this sequence has already been processed
            /// or is too old (below the sliding window).
            /// </summary>
            public bool IsDuplicate(uint seq)
            {
                if (!_initialized)
                    return false;

                int dist = SequenceDistance(_highestSeq, seq);

                // seq is far behind the window — treat as already received
                if (dist < -(DedupWindowSize - 1))
                    return true;

                // Within window (or ahead of it, whose slots are clear) — check if we've seen it
                return dist <= 0 && IsMarked(seq);
            }

            /// <summary>
            /// Mark a sequence as received and advance the window if needed.
            /// </summary>
            public void MarkReceived(uint seq)
            {
                if (!_initialized)
                {
                    _highestSeq = seq;
                    _initialized = true;
                    Array.Clear(_receivedBits, 0, _receivedBits.Length);
                    SetMarked(seq);
                    return;
                }

                int dist = SequenceDistance(_highestSeq, seq);

                // Its slot now belongs to a newer in-window sequence.
                if (dist < -(DedupWindowSize - 1))
                    return;

                if (dist > 0)
                {
                    // New highest — advance window. Each reused slot held a
                    // sequence that has just fallen below the window floor.
                    if (dist >= DedupWindowSize)
                        Array.Clear(_receivedBits, 0, _receivedBits.Length);
                    else
                        for (int step = 1; step <= dist; step++)
                            ClearMarked(unchecked(_highestSeq + (uint)step));
                    _highestSeq = seq;
                }

                SetMarked(seq);
            }

            private bool IsMarked(uint seq) => (_receivedBits[Slot(seq) >> 6] & (1UL << (Slot(seq) & 63))) != 0;
            private void SetMarked(uint seq) => _receivedBits[Slot(seq) >> 6] |= 1UL << (Slot(seq) & 63);
            private void ClearMarked(uint seq) => _receivedBits[Slot(seq) >> 6] &= ~(1UL << (Slot(seq) & 63));
            private static int Slot(uint seq) => (int)(seq & (DedupWindowSize - 1));
        }
    }
}
