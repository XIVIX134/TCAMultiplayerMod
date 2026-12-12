using System;
using System.IO;
using System.IO.Compression;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Compatibility
{
    internal sealed class ModSyncMessage
    {
        public int Schema = 2;
        public string Kind, Client, Offer, Operation, Plan, Content, Wire, Error;
        public ulong Session;
        public int File = -1, Chunk = -1;
        public bool Loaded;
        public uint Transfer;
        public int Count = 1;

        internal ModSyncMessage ForChunk(int index)
        {
            var copy = (ModSyncMessage)MemberwiseClone();
            copy.Chunk = index;
            copy.Count = 1;
            return copy;
        }
        public ModProfileManifest Profile;
    }
    internal static class ModSyncProtocol
    {
        internal static byte[] Encode(PacketType type, ModSyncMessage message)
        {
            if (message.Profile == null) return PacketSerializer.Serialize(type, Encoding.UTF8.GetBytes(ModJson.Serialize(message)));
            var profile = message.Profile;
            try
            {
                message.Profile = null;
                return PacketSerializer.Serialize(type, Encoding.UTF8.GetBytes(ModJson.Serialize(message).Replace("\"Profile\":null", "\"Profile\":" + profile.Json)));
            }
            finally { message.Profile = profile; }
        }
        internal static ModSyncMessage Decode(byte[] frame)
        {
            if (frame == null || frame.Length < 3 || frame.Length > ModProfileManifest.MaxManifestBytes + 8192) throw new InvalidDataException("Invalid mod-sync frame size.");
            var json = ModJson.Parse(Encoding.UTF8.GetString(frame, 1, frame.Length - 1));
            var message = ModJson.Convert<ModSyncMessage>(json);
            if (message.Schema != 2 || message.Session == 0 || !Guid.TryParseExact(message.Client, "N", out _)) throw new InvalidDataException("Invalid mod-sync scope.");
            return message;
        }
        internal static byte[] Chunk(ModSyncMessage scope, byte[] bytes, bool allowCompress = true)
        {
            byte format = 1;
            byte[] payload = bytes;
            int uncompressedLength = bytes.Length;
            if (allowCompress && bytes.Length >= 512)
            {
                using (var ms = new MemoryStream(bytes.Length))
                {
                    using (var deflate = new DeflateStream(ms, CompressionLevel.Fastest, leaveOpen: true))
                        deflate.Write(bytes, 0, bytes.Length);
                    if (ms.Length > 0 && ms.Length + 4 < (bytes.Length * 9) / 10)
                    {
                        format = 2;
                        payload = ms.ToArray();
                    }
                }
            }
            using (var stream = new MemoryStream(payload.Length + 74))
            using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write((byte)PacketType.ModSyncChunk); writer.Write(format); writer.Write(scope.Session);
                writer.Write(Guid.ParseExact(scope.Client, "N").ToByteArray()); writer.Write(Guid.ParseExact(scope.Offer, "N").ToByteArray());
                writer.Write(Guid.ParseExact(scope.Operation, "N").ToByteArray()); writer.Write(scope.File); writer.Write(scope.Chunk);
                if (format == 2) writer.Write(uncompressedLength);
                writer.Write(payload.Length); writer.Write(payload); return stream.ToArray();
            }
        }
        internal static (ModSyncMessage Scope, byte[] Data) ReadChunk(byte[] frame)
        {
            var header = ReadChunkHeader(frame);
            return (header.Scope, DecodePayload(frame, header.Length, header.Compressed));
        }

        // Read the small envelope synchronously to reject stale and duplicate
        // transfers before scheduling any decompression or disk work.
        internal static (ModSyncMessage Scope, int Length, bool Compressed, int EncodedLength) ReadChunkHeader(byte[] frame)
        {
            if (frame == null || frame.Length < 70 || frame.Length > ModProfileManifest.ChunkBytes + 74) throw new InvalidDataException("Invalid mod chunk size.");
            using (var stream = new MemoryStream(frame)) using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadByte() != (byte)PacketType.ModSyncChunk) throw new InvalidDataException("Invalid mod chunk format.");
                byte format = reader.ReadByte();
                if (format != 1 && format != 2) throw new InvalidDataException("Invalid mod chunk format.");
                var scope = new ModSyncMessage { Session = reader.ReadUInt64(), Client = new Guid(reader.ReadBytes(16)).ToString("N"),
                    Offer = new Guid(reader.ReadBytes(16)).ToString("N"), Operation = new Guid(reader.ReadBytes(16)).ToString("N"),
                    File = reader.ReadInt32(), Chunk = reader.ReadInt32() };
                if (format == 1)
                {
                    int length = reader.ReadInt32();
                    if (length <= 0 || length > ModProfileManifest.ChunkBytes || stream.Length - stream.Position != length) throw new InvalidDataException("Invalid mod chunk length.");
                    return (scope, length, false, length);
                }
                if (frame.Length < 74) throw new InvalidDataException("Invalid compressed mod chunk size.");
                int uncompressedLength = reader.ReadInt32();
                int compressedLength = reader.ReadInt32();
                if (uncompressedLength <= 0 || uncompressedLength > ModProfileManifest.ChunkBytes
                    || compressedLength <= 0 || compressedLength > ModProfileManifest.ChunkBytes
                    || stream.Length - stream.Position != compressedLength)
                    throw new InvalidDataException("Invalid compressed mod chunk length.");
                return (scope, uncompressedLength, true, compressedLength);
            }
        }

        internal static byte[] DecodePayload(byte[] frame, int length, bool compressed)
        {
            var output = new byte[length];
            if (!compressed)
            {
                Buffer.BlockCopy(frame, 70, output, 0, length);
                return output;
            }
            using (var payload = new MemoryStream(frame, 74, frame.Length - 74, writable: false))
            using (var inflate = new DeflateStream(payload, CompressionMode.Decompress))
            {
                int total = 0, n;
                while (total < length && (n = inflate.Read(output, total, length - total)) > 0)
                    total += n;
                if (total != length || inflate.ReadByte() != -1)
                    throw new InvalidDataException("Corrupt compressed mod chunk.");
            }
            return output;
        }
    }
}
