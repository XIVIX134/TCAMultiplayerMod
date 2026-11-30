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
        /// Must be >= the largest single header stamped before the data.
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

        public void Write(byte[] buffer, int offset, int count)
        {
            if (buffer == null)
                throw new ArgumentNullException(nameof(buffer));
            if (count <= 0)
                return;
            EnsureCapacity(count);
            Buffer.BlockCopy(buffer, offset, _buffer, _position, count);
            _position += count;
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

        public void WriteVarUInt32(uint value)
        {
            EnsureCapacity(5);
            while (value >= 0x80u)
            {
                _buffer[_position++] = (byte)(value | 0x80u);
                value >>= 7;
            }
            _buffer[_position++] = (byte)value;
        }

        public void WriteVarUInt64(ulong value)
        {
            EnsureCapacity(10);
            while (value >= 0x80ul)
            {
                _buffer[_position++] = (byte)(value | 0x80ul);
                value >>= 7;
            }
            _buffer[_position++] = (byte)value;
        }

        public void WriteZigZagVarInt64(long value)
        {
            ulong zz = (ulong)((value << 1) ^ (value >> 63));
            WriteVarUInt64(zz);
        }

        // Millimeter fixed-point position (±2,000 km range, <= 0.5 mm worst-case error, 12 B instead of 24 B).
        internal const double CompactPosLimitMeters = 2_000_000.0;
        // 0.1 ms fixed-point timestamp (0..111 hours, <= 0.05 ms error, 4 B instead of 8 B).
        internal const double CompactTimeLimitSeconds = 400_000.0;

        internal static bool CanPackMillimeters(double x, double y, double z)
            => !double.IsNaN(x) && !double.IsInfinity(x) && Math.Abs(x) <= CompactPosLimitMeters
                && !double.IsNaN(y) && !double.IsInfinity(y) && Math.Abs(y) <= CompactPosLimitMeters
                && !double.IsNaN(z) && !double.IsInfinity(z) && Math.Abs(z) <= CompactPosLimitMeters;

        internal static bool CanPackCompactTime(double seconds)
            => !double.IsNaN(seconds) && !double.IsInfinity(seconds)
                && seconds >= 0.0 && seconds <= CompactTimeLimitSeconds;

        public void WriteMillimeters(double meters)
            => Write((int)Math.Round(meters * 1000.0));

        public void WriteCompactTime(double seconds)
            => Write((uint)Math.Round(seconds * 10000.0));

        // 5-byte (40-bit) smallest-three mixed-radix quaternion: 4 * 6501^3 < 2^40.
        // Uses all 40 bits (3250 levels per half-axis vs 2047 in 12-bit packing):
        // worst-case angular error <= 0.0432 deg (6.36x sharper than legacy 10-bit, 11 bytes smaller than raw floats).
        internal const double CompactQuatRange = 0.7071067811865475244;
        internal const int CompactQuatMax = 3250;
        internal const ulong CompactQuatRadix = 6501ul;
        internal const ulong CompactQuatRadix2 = CompactQuatRadix * CompactQuatRadix;
        internal const ulong CompactQuatRadix3 = CompactQuatRadix2 * CompactQuatRadix;

        public void WriteCompactQuaternion(float x, float y, float z, float w)
        {
            double dx = x, dy = y, dz = z, dw = w;
            if (double.IsNaN(dx) || double.IsInfinity(dx) || double.IsNaN(dy) || double.IsInfinity(dy)
                || double.IsNaN(dz) || double.IsInfinity(dz) || double.IsNaN(dw) || double.IsInfinity(dw))
            {
                dx = 0; dy = 0; dz = 0; dw = 1;
            }
            else
            {
                double magSq = dx * dx + dy * dy + dz * dz + dw * dw;
                if (magSq < 1e-12)
                {
                    dx = 0; dy = 0; dz = 0; dw = 1;
                }
                else
                {
                    double inv = 1.0 / Math.Sqrt(magSq);
                    dx *= inv; dy *= inv; dz *= inv; dw *= inv;
                }
            }

            int largest = 0;
            double largestAbs = Math.Abs(dx);
            double abs = Math.Abs(dy);
            if (abs > largestAbs) { largest = 1; largestAbs = abs; }
            abs = Math.Abs(dz);
            if (abs > largestAbs) { largest = 2; largestAbs = abs; }
            if (Math.Abs(dw) > largestAbs) { largest = 3; }

            double largestVal = largest == 0 ? dx : largest == 1 ? dy : largest == 2 ? dz : dw;
            if (largestVal < 0.0)
            {
                dx = -dx; dy = -dy; dz = -dz; dw = -dw;
            }

            double a, b, c;
            switch (largest)
            {
                case 0: a = dy; b = dz; c = dw; break;
                case 1: a = dx; b = dz; c = dw; break;
                case 2: a = dx; b = dy; c = dw; break;
                default: a = dx; b = dy; c = dz; break;
            }

            ulong qa = QuantizeCompactQuat(a);
            ulong qb = QuantizeCompactQuat(b);
            ulong qc = QuantizeCompactQuat(c);
            ulong packed = (ulong)largest * CompactQuatRadix3
                + qa * CompactQuatRadix2
                + qb * CompactQuatRadix
                + qc;
            EnsureCapacity(5);
            _buffer[_position] = (byte)packed;
            _buffer[_position + 1] = (byte)(packed >> 8);
            _buffer[_position + 2] = (byte)(packed >> 16);
            _buffer[_position + 3] = (byte)(packed >> 24);
            _buffer[_position + 4] = (byte)(packed >> 32);
            _position += 5;
        }

        private static ulong QuantizeCompactQuat(double v)
        {
            double scaled = v * (CompactQuatMax / CompactQuatRange);
            int q = (int)Math.Round(scaled);
            if (q < -CompactQuatMax) q = -CompactQuatMax;
            else if (q > CompactQuatMax) q = CompactQuatMax;
            return (ulong)(q + CompactQuatMax);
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
