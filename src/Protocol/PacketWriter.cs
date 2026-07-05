using System;
using System.Runtime.InteropServices;
using System.Text;

namespace TCAMultiplayer.Protocol
{
    /// <summary>
    /// Low-allocation replacement for MemoryStream + BinaryWriter used by
    /// PacketSerializer. Produces byte-for-byte identical output to
    /// BinaryWriter (little-endian primitives, bool as single byte, strings
    /// as 7-bit-encoded UTF-8 byte-count prefix followed by UTF-8 bytes).
    ///
    /// A single instance is cached per thread and reused across serialize
    /// calls; only the final exact-size ToArray() copy allocates.
    /// </summary>
    internal sealed class PacketWriter
    {
        private const int InitialCapacity = 256;

        /// <summary>
        /// Bytes reserved at the front of the buffer before written data.
        /// Lets downstream layers (reliability marker+seq = 5 bytes, UDP
        /// DATA_V2 header = 10 bytes) stamp their headers in place instead
        /// of allocating a new array and copying the payload after them.
        /// Must be >= the largest single header stamped before DataOffset.
        /// </summary>
        public const int FrameHeadroom = 16;

        /// <summary>
        /// Buffers larger than this are not returned to the thread-static
        /// cache (avoids pinning huge buffers after e.g. mod manifest sends).
        /// </summary>
        private const int MaxRetainedCapacity = 64 * 1024;

        /// <summary>
        /// Matches BinaryWriter's default encoding: UTF-8, no BOM,
        /// throws on invalid surrogate pairs.
        /// </summary>
        private static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);

        [ThreadStatic]
        private static PacketWriter _cached;

        private byte[] _buffer;
        private int _position;

        [StructLayout(LayoutKind.Explicit)]
        private struct FloatUIntUnion
        {
            [FieldOffset(0)] public float Value;
            [FieldOffset(0)] public uint Bits;
        }

        private PacketWriter()
        {
            _buffer = new byte[InitialCapacity];
            _position = FrameHeadroom;
        }

        /// <summary>
        /// Backing buffer for zero-copy sends. Written data occupies
        /// [<see cref="DataOffset"/>, <see cref="DataOffset"/> + <see cref="DataLength"/>),
        /// with <see cref="FrameHeadroom"/> writable bytes before DataOffset.
        /// Only valid until <see cref="ToArray"/> or <see cref="Release"/> is called.
        /// </summary>
        public byte[] FrameBuffer => _buffer;

        /// <summary>Offset of the first written data byte in <see cref="Buffer"/>.</summary>
        public int DataOffset => FrameHeadroom;

        /// <summary>Number of data bytes written.</summary>
        public int DataLength => _position - FrameHeadroom;

        /// <summary>
        /// Gets a reset writer. Uses a take-and-null cache pattern so that
        /// accidental re-entrancy allocates a fresh writer instead of
        /// corrupting the in-use one.
        /// </summary>
        public static PacketWriter Acquire()
        {
            var writer = _cached;
            if (writer != null)
            {
                _cached = null;
                writer._position = FrameHeadroom;
                return writer;
            }
            return new PacketWriter();
        }

        /// <summary>
        /// Copies the written bytes into an exact-size array and returns the
        /// writer to the thread-static cache.
        /// </summary>
        public byte[] ToArray()
        {
            int length = _position - FrameHeadroom;
            var result = new byte[length];
            System.Buffer.BlockCopy(_buffer, FrameHeadroom, result, 0, length);
            Release();
            return result;
        }

        /// <summary>
        /// Returns the writer to the thread-static cache without copying.
        /// Use after sending directly from <see cref="Buffer"/>. The buffer
        /// must not be touched after this call.
        /// </summary>
        public void Release()
        {
            if (_buffer.Length <= MaxRetainedCapacity)
                _cached = this;
        }

        private void EnsureCapacity(int additional)
        {
            int required = _position + additional;
            if (required <= _buffer.Length)
                return;

            int newSize = _buffer.Length * 2;
            if (newSize < required)
                newSize = required;

            var grown = new byte[newSize];
            Buffer.BlockCopy(_buffer, 0, grown, 0, _position);
            _buffer = grown;
        }

        public void Write(byte value)
        {
            EnsureCapacity(1);
            _buffer[_position++] = value;
        }

        public void Write(bool value)
        {
            EnsureCapacity(1);
            _buffer[_position++] = value ? (byte)1 : (byte)0;
        }

        public void Write(sbyte value)
        {
            EnsureCapacity(1);
            _buffer[_position++] = (byte)value;
        }

        public void Write(short value) => Write((ushort)value);

        public void Write(ushort value)
        {
            EnsureCapacity(2);
            _buffer[_position] = (byte)value;
            _buffer[_position + 1] = (byte)(value >> 8);
            _position += 2;
        }

        public void Write(int value) => Write((uint)value);

        public void Write(uint value)
        {
            EnsureCapacity(4);
            _buffer[_position] = (byte)value;
            _buffer[_position + 1] = (byte)(value >> 8);
            _buffer[_position + 2] = (byte)(value >> 16);
            _buffer[_position + 3] = (byte)(value >> 24);
            _position += 4;
        }

        public void Write(ulong value)
        {
            EnsureCapacity(8);
            _buffer[_position] = (byte)value;
            _buffer[_position + 1] = (byte)(value >> 8);
            _buffer[_position + 2] = (byte)(value >> 16);
            _buffer[_position + 3] = (byte)(value >> 24);
            _buffer[_position + 4] = (byte)(value >> 32);
            _buffer[_position + 5] = (byte)(value >> 40);
            _buffer[_position + 6] = (byte)(value >> 48);
            _buffer[_position + 7] = (byte)(value >> 56);
            _position += 8;
        }

        public void Write(float value)
        {
            var union = new FloatUIntUnion { Value = value };
            Write(union.Bits);
        }

        public void Write(double value)
        {
            Write((ulong)BitConverter.DoubleToInt64Bits(value));
        }

        public void Write(byte[] buffer)
        {
            if (buffer == null)
                throw new ArgumentNullException(nameof(buffer));
            EnsureCapacity(buffer.Length);
            Buffer.BlockCopy(buffer, 0, _buffer, _position, buffer.Length);
            _position += buffer.Length;
        }

        public void Write(string value)
        {
            if (value == null)
                throw new ArgumentNullException(nameof(value));

            int byteCount = StrictUtf8.GetByteCount(value);
            Write7BitEncodedInt(byteCount);
            EnsureCapacity(byteCount);
            _position += StrictUtf8.GetBytes(value, 0, value.Length, _buffer, _position);
        }

        private void Write7BitEncodedInt(int value)
        {
            uint v = (uint)value;
            while (v >= 0x80)
            {
                Write((byte)(v | 0x80));
                v >>= 7;
            }
            Write((byte)v);
        }
    }
}
