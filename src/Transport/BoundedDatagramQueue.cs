using System;
using System.Net;

namespace TCAMultiplayer.Transport
{
    /// <summary>
    /// Owns raw receive buffers until dequeue or discard. Admission, accounting and
    /// release share one lock; rejected buffers are never stored or copied.
    /// Each socket run gets a fresh queue. Closing permanently revokes its writer.
    /// </summary>
    internal sealed class BoundedDatagramQueue
    {
        internal const int MaxPackets = 1024;
        internal const int MaxBytes = 2 * 1024 * 1024;
        internal const long MaxAgeMilliseconds = 2000;

        private struct Entry
        {
            internal IPEndPoint Sender;
            internal byte[] Data;
            internal long ReceivedAt;
        }

        private readonly object _gate = new object();
        private readonly Entry[] _entries;
        private readonly int _maxBytes;
        private readonly long _maxAgeMilliseconds;
        private readonly Func<long> _nowMilliseconds;
        private int _head, _count, _bytes;
        private volatile bool _closed;

        internal BoundedDatagramQueue(Func<long> nowMilliseconds, int maxPackets = MaxPackets,
            int maxBytes = MaxBytes, long maxAgeMilliseconds = MaxAgeMilliseconds)
        {
            if (maxPackets <= 0) throw new ArgumentOutOfRangeException(nameof(maxPackets));
            if (maxBytes <= 0) throw new ArgumentOutOfRangeException(nameof(maxBytes));
            if (maxAgeMilliseconds <= 0) throw new ArgumentOutOfRangeException(nameof(maxAgeMilliseconds));
            _nowMilliseconds = nowMilliseconds ?? throw new ArgumentNullException(nameof(nowMilliseconds));
            _entries = new Entry[maxPackets];
            _maxBytes = maxBytes;
            _maxAgeMilliseconds = maxAgeMilliseconds;
        }

        internal bool IsClosed => _closed;
        internal (int Count, int Bytes) Retained
        {
            get { lock (_gate) return (_count, _bytes); }
        }

        // Receive supplies a fresh endpoint and exact-length buffer. A successful
        // enqueue transfers ownership; neither object may be mutated by the caller.
        internal bool TryEnqueue(IPEndPoint sender, byte[] data)
        {
            if (sender == null || data == null || data.Length == 0 || data.Length > _maxBytes)
                return false;

            lock (_gate)
            {
                if (_closed) return false;
                long now = _nowMilliseconds();
                DiscardExpired(now);
                if (_count == _entries.Length || data.Length > _maxBytes - _bytes)
                    return false;

                _entries[(_head + _count) % _entries.Length] = new Entry {
                    Sender = sender, Data = data, ReceivedAt = now };
                _count++;
                _bytes += data.Length;
                return true;
            }
        }

        internal bool TryDequeue(out (IPEndPoint Sender, byte[] Data) datagram)
        {
            lock (_gate)
            {
                DiscardExpired(_nowMilliseconds());
                if (_count == 0)
                {
                    datagram = default;
                    return false;
                }
                var entry = _entries[_head];
                RemoveHead();
                datagram = (entry.Sender, entry.Data);
                return true;
            }
        }

        internal void Close()
        {
            lock (_gate)
            {
                _closed = true;
                Array.Clear(_entries, 0, _entries.Length);
                _head = _count = _bytes = 0;
            }
        }

        private void DiscardExpired(long now)
        {
            // Expire on ingress too: a loading stall must not leave a full queue
            // rejecting fresh traffic until the main thread resumes. At most the
            // fixed packet capacity can be discarded in either operation.
            while (_count > 0 && now - _entries[_head].ReceivedAt >= _maxAgeMilliseconds)
                RemoveHead();
        }

        private void RemoveHead()
        {
            _bytes -= _entries[_head].Data.Length;
            _entries[_head] = default; // Release both references immediately.
            _head = (_head + 1) % _entries.Length;
            _count--;
        }
    }
}
