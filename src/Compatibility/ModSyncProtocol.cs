using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Compatibility
{
    internal sealed class ModSyncMessage
    {
        public int Schema = 1;
        public string Kind, Client, Offer, Operation, Plan, Content, Wire, Error;
        public ulong Session;
        public int File = -1, Chunk = -1;
        public bool Loaded;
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
            if (message.Schema != 1 || message.Session == 0 || !Guid.TryParseExact(message.Client, "N", out _)) throw new InvalidDataException("Invalid mod-sync scope.");
            return message;
        }
        internal static byte[] Chunk(ModSyncMessage scope, byte[] bytes)
        {
            using (var stream = new MemoryStream()) using (var writer = new BinaryWriter(stream, Encoding.UTF8))
            {
                writer.Write((byte)PacketType.ModSyncChunk); writer.Write((byte)1); writer.Write(scope.Session);
                writer.Write(Guid.ParseExact(scope.Client, "N").ToByteArray()); writer.Write(Guid.ParseExact(scope.Offer, "N").ToByteArray());
                writer.Write(Guid.ParseExact(scope.Operation, "N").ToByteArray()); writer.Write(scope.File); writer.Write(scope.Chunk);
                writer.Write(bytes.Length); writer.Write(bytes); return stream.ToArray();
            }
        }
        internal static (ModSyncMessage Scope, byte[] Data) ReadChunk(byte[] frame)
        {
            if (frame == null || frame.Length < 70 || frame.Length > ModProfileManifest.ChunkBytes + 70) throw new InvalidDataException("Invalid mod chunk size.");
            using (var stream = new MemoryStream(frame)) using (var reader = new BinaryReader(stream))
            {
                if (reader.ReadByte() != (byte)PacketType.ModSyncChunk || reader.ReadByte() != 1) throw new InvalidDataException("Invalid mod chunk format.");
                var scope = new ModSyncMessage { Session = reader.ReadUInt64(), Client = new Guid(reader.ReadBytes(16)).ToString("N"),
                    Offer = new Guid(reader.ReadBytes(16)).ToString("N"), Operation = new Guid(reader.ReadBytes(16)).ToString("N"),
                    File = reader.ReadInt32(), Chunk = reader.ReadInt32() };
                int length = reader.ReadInt32();
                if (length <= 0 || length > ModProfileManifest.ChunkBytes || stream.Length - stream.Position != length) throw new InvalidDataException("Invalid mod chunk length.");
                return (scope, reader.ReadBytes(length));
            }
        }
    }
}
