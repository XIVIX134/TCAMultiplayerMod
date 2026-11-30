using System;
using System.Collections.Generic;

namespace TCAMultiplayer.Protocol
{
    /// <summary>
    /// Bounded storage for the reliability layer's existing 0xFD fragment format.
    /// Main-thread receive/update/cleanup only, like ReliabilityLayer receive state.
    /// </summary>
    internal sealed class FragmentReassembly
    {
        // ModSyncProtocol accepts a 4 MiB manifest plus 8 KiB of scope/JSON framing.
        // Content is already streamed in 64 KiB ranges, not multi-GiB messages.
        internal const int MaxPayloadBytes = 4 * 1024 * 1024 + 8192;
        internal const int MinChunkBytes = 128;
        internal const int MaxChunkBytes = 65507; // Absolute UDP datagram ceiling; Steam is smaller.
        internal const int MaxFragmentCount = (MaxPayloadBytes + MinChunkBytes - 1) / MinChunkBytes;
        internal const int MaxTransfersPerPeer = 32;
        internal const int MaxTransfersGlobal = 256;
        internal const long MaxBytesPerPeer = 12L * 1024 * 1024;
        internal const long MaxBytesGlobal = 96L * 1024 * 1024;
        private const int HeaderBytes = 17;

        private readonly Dictionary<ulong, Peer> _peers = new Dictionary<ulong, Peer>();
        private double _clock;
        internal double TimeoutSeconds { get; }
        internal int Count { get; private set; }
        internal long ReservedBytes { get; private set; }
        internal int PeerCount => _peers.Count;
        internal int CountFor(ulong peer) => _peers.TryGetValue(peer, out var state) ? state.Transfers.Count : 0;
        internal long BytesFor(ulong peer) => _peers.TryGetValue(peer, out var state) ? state.Bytes : 0;

        internal FragmentReassembly(double timeoutSeconds) { TimeoutSeconds = timeoutSeconds; }

        // Reserve future chunks up front so an admitted transfer can always complete.
        // Include the reference table, conservatively 32 bytes per chunk array and
        // 128 bytes for transfer/table bookkeeping. No declared-size data allocation.
        internal static long Reservation(int totalBytes, int count) => totalBytes + (long)count * (IntPtr.Size + 32) + 128;

        /// <returns>
        /// False only for temporary capacity pressure (the reliable sequence must
        /// remain unacknowledged/unseen). True consumes valid or malformed input.
        /// </returns>
        internal bool TryAccept(ulong peerId, byte[] source, int offset, out byte[] completed)
        {
            completed = null;
            int length = source.Length - offset;
            if (length < HeaderBytes) return true;
            uint id = ReadUInt32(source, offset + 1);
            int index = unchecked((int)ReadUInt32(source, offset + 5));
            int count = unchecked((int)ReadUInt32(source, offset + 9));
            int total = unchecked((int)ReadUInt32(source, offset + 13));
            int bytes = length - HeaderBytes;
            _peers.TryGetValue(peerId, out var peer);
            Transfer transfer = null;
            peer?.Transfers.TryGetValue(id, out transfer);

            // All arithmetic uses bounded/64-bit values, before chunk-table or data
            // allocation. Derive the sender's fixed stride even when the tail arrives first.
            int stride = 0;
            bool valid = id != 0 && count > 0 && count <= MaxFragmentCount && index >= 0 && index < count
                && total > 0 && total <= MaxPayloadBytes && bytes > 0 && bytes <= MaxChunkBytes;
            if (valid && count == 1) valid = bytes == total;
            else if (valid)
            {
                long nonTailBytes = (long)total - bytes;
                if (index == count - 1)
                {
                    valid = nonTailBytes > 0 && nonTailBytes % (count - 1) == 0;
                    if (valid) stride = (int)(nonTailBytes / (count - 1));
                }
                else stride = bytes;
                valid = valid && stride >= MinChunkBytes && stride <= MaxChunkBytes
                    && (long)(count - 1) * stride < total && (long)count * stride >= total
                    && bytes == (index == count - 1 ? total - (long)(count - 1) * stride : stride);
            }
            if (!valid || (transfer != null && (transfer.Count != count || transfer.Total != total || transfer.Stride != stride)))
            {
                if (transfer != null) Remove(peerId, peer, id, transfer);
                return true;
            }

            if (transfer == null)
            {
                long reservation = Reservation(total, count);
                if (Count >= MaxTransfersGlobal || (peer?.Transfers.Count ?? 0) >= MaxTransfersPerPeer
                    || ReservedBytes + reservation > MaxBytesGlobal || (peer?.Bytes ?? 0) + reservation > MaxBytesPerPeer)
                    return false;
                if (peer == null) { peer = new Peer(); _peers.Add(peerId, peer); }
                transfer = new Transfer(count, total, stride, reservation, _clock);
                peer.Transfers.Add(id, transfer);
                peer.Bytes += reservation; ReservedBytes += reservation; Count++;
            }

            byte[] previous = transfer.Chunks[index];
            if (previous != null)
            {
                // Exact duplicates consume no memory and do not prolong the lifetime.
                for (int i = 0; i < bytes; i++)
                    if (previous[i] != source[offset + HeaderBytes + i])
                    { Remove(peerId, peer, id, transfer); break; }
                return true;
            }
            var chunk = new byte[bytes];
            Buffer.BlockCopy(source, offset + HeaderBytes, chunk, 0, bytes);
            transfer.Chunks[index] = chunk;
            transfer.Received++; transfer.Bytes += bytes; transfer.LastProgress = _clock;
            if (transfer.Received != count) return true;

            // Actual retained bytes must match before allocating the output. Malformed
            // wire input never throws a completion exception through the receive loop.
            Remove(peerId, peer, id, transfer);
            if (transfer.Bytes != total) return true;
            completed = new byte[transfer.Bytes];
            int position = 0;
            foreach (var part in transfer.Chunks)
            { Buffer.BlockCopy(part, 0, completed, position, part.Length); position += part.Length; }
            return true;
        }

        internal void Update(float deltaTime)
        {
            if (float.IsNaN(deltaTime) || float.IsInfinity(deltaTime) || deltaTime <= 0) return;
            _clock += deltaTime;
            List<(ulong Peer, uint Id)> expired = null;
            foreach (var peer in _peers)
                foreach (var transfer in peer.Value.Transfers)
                    if (_clock - transfer.Value.LastProgress >= TimeoutSeconds)
                    {
                        if (expired == null) expired = new List<(ulong, uint)>();
                        expired.Add((peer.Key, transfer.Key));
                    }
            if (expired == null) return;
            foreach (var entry in expired)
            {
                var peer = _peers[entry.Peer];
                Remove(entry.Peer, peer, entry.Id, peer.Transfers[entry.Id]);
            }
        }

        internal void RemovePeer(ulong peerId)
        {
            if (!_peers.TryGetValue(peerId, out var peer)) return;
            Count -= peer.Transfers.Count; ReservedBytes -= peer.Bytes; _peers.Remove(peerId);
        }

        internal void Clear() { _peers.Clear(); Count = 0; ReservedBytes = 0; _clock = 0; }

        private void Remove(ulong peerId, Peer peer, uint id, Transfer transfer)
        {
            peer.Transfers.Remove(id); peer.Bytes -= transfer.Reservation;
            Count--; ReservedBytes -= transfer.Reservation;
            if (peer.Transfers.Count == 0) _peers.Remove(peerId);
        }

        private static uint ReadUInt32(byte[] bytes, int offset) => (uint)(bytes[offset]
            | bytes[offset + 1] << 8 | bytes[offset + 2] << 16 | bytes[offset + 3] << 24);

        private sealed class Peer
        {
            internal readonly Dictionary<uint, Transfer> Transfers = new Dictionary<uint, Transfer>();
            internal long Bytes;
        }
        private sealed class Transfer
        {
            internal readonly int Count, Total, Stride;
            internal readonly long Reservation;
            internal readonly byte[][] Chunks;
            internal int Received, Bytes;
            internal double LastProgress;
            internal Transfer(int count, int total, int stride, long reservation, double now)
            {
                Count = count; Total = total; Stride = stride; Reservation = reservation;
                Chunks = new byte[count][]; LastProgress = now;
            }
        }
    }
}
