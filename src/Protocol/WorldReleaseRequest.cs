using System;
using System.IO;

namespace TCAMultiplayer.Protocol
{
    internal sealed class WorldReleaseRequest
    {
        internal int Station;
        internal string Type;
        internal WorldMotionState Motion;

        internal byte[] Serialize()
        {
            var payload = Motion.Serialize();
            var w = PacketWriter.Acquire(); w.Write(Station); w.Write(Type); w.Write(payload.Length); w.Write(payload);
            return w.ToArray();
        }

        internal static WorldReleaseRequest Deserialize(byte[] bytes)
        {
            if (bytes == null || bytes.Length > 1024) return null;
            var r = PacketReader.Acquire(bytes);
            try
            {
                var request = new WorldReleaseRequest { Station = r.ReadInt32(), Type = r.ReadString() };
                int length = r.ReadInt32();
                if (request.Station < 0 || request.Station > 128 || string.IsNullOrEmpty(request.Type) || request.Type.Length > 128
                    || length != r.Length - r.Position || length <= 0) return null;
                request.Motion = WorldMotionState.Deserialize(r.ReadBytes(length));
                return request.Motion != null ? request : null;
            }
            catch (IOException) { return null; }
            catch (FormatException) { return null; }
            catch (ArgumentException) { return null; }
            finally { r.Release(); }
        }
    }
}
