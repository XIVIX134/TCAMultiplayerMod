using System;
using System.IO;
using System.Text;

namespace TCAMultiplayer.Protocol
{
    /// <summary>
    /// Low-allocation replacement for MemoryStream + BinaryReader used by
    /// PacketSerializer. Behaviour intentionally matches BinaryReader:
    /// little-endian primitives, bool from single byte, strings as
    /// 7-bit-encoded UTF-8 byte-count prefix, EndOfStreamException on
    /// truncated reads, and partial arrays from ReadBytes at end of data.
    ///
    /// A single instance is cached per thread and reused across deserialize
    /// calls.
    /// </summary>
    internal sealed class PacketReader
    {
        [ThreadStatic]
        private static PacketReader _cached;

        private byte[] _data;
        private int _length;
        private int _position;

        private PacketReader() { }

        public int Position => _position;
        public int Length => _length;

        /// <summary>
        /// Gets a reader positioned at the start of <paramref name="data"/>.
        /// Uses a take-and-null cache pattern so accidental re-entrancy
        /// allocates a fresh reader instead of corrupting the in-use one.
        /// </summary>
        public static PacketReader Acquire(byte[] data)
        {
            var reader = _cached;
            if (reader != null)
                _cached = null;
            else
                reader = new PacketReader();

            reader._data = data;
            reader._length = data?.Length ?? 0;
            reader._position = 0;
            return reader;
        }

        /// <summary>
        /// Drops the data reference and returns the reader to the cache.
        /// </summary>
        public void Release()
        {
            _data = null;
            _length = 0;
            _position = 0;
            _cached = this;
        }

        private void Require(int count)
        {
            if (_position > _length - count)
                throw new EndOfStreamException("Unable to read beyond the end of the packet.");
        }

        public byte ReadByte()
        {
            Require(1);
            return _data[_position++];
        }

        public bool ReadBoolean() => ReadByte() != 0;

        public sbyte ReadSByte() => (sbyte)ReadByte();

        public short ReadInt16() => (short)ReadUInt16();

        public ushort ReadUInt16()
        {
            Require(2);
            ushort value = (ushort)(_data[_position] | (_data[_position + 1] << 8));
            _position += 2;
            return value;
        }

        public int ReadInt32() => (int)ReadUInt32();

        public uint ReadUInt32()
        {
            Require(4);
            uint value = (uint)(_data[_position]
                | (_data[_position + 1] << 8)
                | (_data[_position + 2] << 16)
                | (_data[_position + 3] << 24));
            _position += 4;
            return value;
        }

        public ulong ReadUInt64()
        {
            Require(8);
            uint lo = (uint)(_data[_position]
                | (_data[_position + 1] << 8)
                | (_data[_position + 2] << 16)
                | (_data[_position + 3] << 24));
            uint hi = (uint)(_data[_position + 4]
                | (_data[_position + 5] << 8)
                | (_data[_position + 6] << 16)
                | (_data[_position + 7] << 24));
            _position += 8;
            return ((ulong)hi << 32) | lo;
        }

        public float ReadSingle()
        {
            var union = new PacketWriterFloatBits { Bits = ReadUInt32() };
            return union.Value;
        }

        public double ReadDouble()
        {
            return BitConverter.Int64BitsToDouble((long)ReadUInt64());
        }

        /// <summary>
        /// Matches BinaryReader.ReadBytes: returns a shorter array (possibly
        /// empty) when fewer than <paramref name="count"/> bytes remain.
        /// </summary>
        public byte[] ReadBytes(int count)
        {
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count));

            int available = _length - _position;
            if (count > available)
                count = available;
            if (count == 0)
                return Array.Empty<byte>();

            var result = new byte[count];
            Buffer.BlockCopy(_data, _position, result, 0, count);
            _position += count;
            return result;
        }

        public byte[] ReadBytesExact(int count)
        {
            if (count < 0)
                throw new ArgumentOutOfRangeException(nameof(count));
            Require(count);
            if (count == 0)
                return Array.Empty<byte>();
            var result = new byte[count];
            Buffer.BlockCopy(_data, _position, result, 0, count);
            _position += count;
            return result;
        }

        public uint ReadVarUInt32()
        {
            uint result = 0;
            int shift = 0;
            for (int i = 0; i < 5; i++)
            {
                byte b = ReadByte();
                if (i == 4 && (b & 0xF0) != 0)
                    throw new FormatException("VarUInt32 overflow.");
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                    return result;
                shift += 7;
            }
            throw new FormatException("Too many bytes in VarUInt32.");
        }

        public ulong ReadVarUInt64()
        {
            ulong result = 0;
            int shift = 0;
            for (int i = 0; i < 10; i++)
            {
                byte b = ReadByte();
                if (i == 9 && b > 1)
                    throw new FormatException("VarUInt64 overflow.");
                result |= (ulong)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                    return result;
                shift += 7;
            }
            throw new FormatException("Too many bytes in VarUInt64.");
        }

        public long ReadZigZagVarInt64()
        {
            ulong zz = ReadVarUInt64();
            return (long)(zz >> 1) ^ -(long)(zz & 1ul);
        }

        public double ReadMillimeters() => ReadInt32() * 0.001;

        public double ReadCompactTime() => ReadUInt32() * 0.0001;

        public void ReadCompactQuaternion(out float x, out float y, out float z, out float w)
        {
            Require(5);
            ulong packed = (ulong)_data[_position]
                | ((ulong)_data[_position + 1] << 8)
                | ((ulong)_data[_position + 2] << 16)
                | ((ulong)_data[_position + 3] << 24)
                | ((ulong)_data[_position + 4] << 32);
            _position += 5;

            if (packed >= 4ul * PacketWriter.CompactQuatRadix3)
                throw new InvalidDataException("Invalid compact quaternion value.");

            int largest = (int)(packed / PacketWriter.CompactQuatRadix3);
            ulong rem = packed - (ulong)largest * PacketWriter.CompactQuatRadix3;
            ulong qa = rem / PacketWriter.CompactQuatRadix2;
            rem -= qa * PacketWriter.CompactQuatRadix2;
            ulong qb = rem / PacketWriter.CompactQuatRadix;
            ulong qc = rem - qb * PacketWriter.CompactQuatRadix;

            const double scale = PacketWriter.CompactQuatRange / PacketWriter.CompactQuatMax;
            double a = ((long)qa - PacketWriter.CompactQuatMax) * scale;
            double b = ((long)qb - PacketWriter.CompactQuatMax) * scale;
            double c = ((long)qc - PacketWriter.CompactQuatMax) * scale;
            double dSq = 1.0 - (a * a + b * b + c * c);
            double d = dSq > 0.0 ? Math.Sqrt(dSq) : 0.0;

            double dx, dy, dz, dw;
            switch (largest)
            {
                case 0: dx = d; dy = a; dz = b; dw = c; break;
                case 1: dx = a; dy = d; dz = b; dw = c; break;
                case 2: dx = a; dy = b; dz = d; dw = c; break;
                default: dx = a; dy = b; dz = c; dw = d; break;
            }

            double inv = 1.0 / Math.Sqrt(dx * dx + dy * dy + dz * dz + dw * dw);
            x = (float)(dx * inv);
            y = (float)(dy * inv);
            z = (float)(dz * inv);
            w = (float)(dw * inv);
        }

        public string ReadString()
        {
            int byteCount = Read7BitEncodedInt();
            if (byteCount < 0)
                throw new IOException("Invalid string length prefix.");
            if (byteCount == 0)
                return string.Empty;

            Require(byteCount);
            // Lenient UTF-8 decode matches BinaryReader's default encoding.
            string value = Encoding.UTF8.GetString(_data, _position, byteCount);
            _position += byteCount;
            return value;
        }

        private int Read7BitEncodedInt()
        {
            // Matches BinaryReader.Read7BitEncodedInt (max 5 bytes).
            int result = 0;
            int shift = 0;
            byte b;
            do
            {
                if (shift == 5 * 7)
                    throw new FormatException("Too many bytes in 7-bit encoded int.");
                b = ReadByte();
                result |= (b & 0x7F) << shift;
                shift += 7;
            } while ((b & 0x80) != 0);
            return result;
        }

        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)]
        private struct PacketWriterFloatBits
        {
            [System.Runtime.InteropServices.FieldOffset(0)] public float Value;
            [System.Runtime.InteropServices.FieldOffset(0)] public uint Bits;
        }
    }
}
