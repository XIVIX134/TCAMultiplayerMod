using System;
using System.IO;
using System.Text;

namespace TCAMultiplayer.Protocol
{
    // Admission and scene lifecycle only. Battlefield data is always encoded and
    // applied by WorldCodec/WorldSyncChannel and the existing native adapters.
    internal enum SessionStep : byte { Request = 1, Begin, Loaded, Baseline, Ready, Enter, Cancel, Denied }

    internal sealed class SessionControl
    {
        internal SessionStep Step;
        internal ulong Session, Operation;
        internal uint Match, Life;
        internal bool RestoreAircraft;
        internal string Message = "";
        internal byte[] Data = Array.Empty<byte>();

        internal byte[] Encode()
        {
            using (var stream = new MemoryStream())
            using (var w = new BinaryWriter(stream, Encoding.UTF8))
            {
                w.Write((byte)PacketType.SessionControl); w.Write((byte)Step);
                w.Write(Session); w.Write(Match); w.Write(Operation); w.Write(Life);
                w.Write(RestoreAircraft); w.Write(Message ?? "");
                w.Write(Data.Length); w.Write(Data); return stream.ToArray();
            }
        }

        internal static SessionControl Decode(byte[] frame)
        {
            if (frame == null || frame.Length < 32 || frame.Length > 1024 * 1024) return null;
            try
            {
                using (var s = new MemoryStream(frame, false))
                using (var r = new BinaryReader(s, Encoding.UTF8))
                {
                    if (r.ReadByte() != (byte)PacketType.SessionControl) return null;
                    var p = new SessionControl { Step = (SessionStep)r.ReadByte(), Session = r.ReadUInt64(),
                        Match = r.ReadUInt32(), Operation = r.ReadUInt64(), Life = r.ReadUInt32(),
                        RestoreAircraft = r.ReadBoolean(), Message = r.ReadString() };
                    int length = r.ReadInt32();
                    if (p.Step < SessionStep.Request || p.Step > SessionStep.Denied || p.Session == 0
                        || p.Match == 0 || p.Operation == 0 || p.Message.Length > 512
                        || length < 0 || length != s.Length - s.Position) return null;
                    p.Data = r.ReadBytes(length); return p;
                }
            }
            // ReadString throws FormatException for a malformed length prefix.
            catch (Exception e) when (e is IOException || e is ArgumentException || e is FormatException) { return null; }
        }
    }

    internal sealed class SessionHello
    {
        internal string Attempt, ResumeToken;
        internal ulong Session;
        internal byte[] Encode()
        {
            using (var s = new MemoryStream())
            using (var w = new BinaryWriter(s, Encoding.UTF8))
            {
                w.Write((byte)PacketType.SessionHello); w.Write(Attempt ?? "");
                w.Write(Session); w.Write(ResumeToken ?? ""); return s.ToArray();
            }
        }
        internal static SessionHello Decode(byte[] frame)
        {
            if (frame == null || frame.Length > 160) return null;
            try
            {
                using (var s = new MemoryStream(frame, false))
                using (var r = new BinaryReader(s, Encoding.UTF8))
                {
                    if (r.ReadByte() != (byte)PacketType.SessionHello) return null;
                    var p = new SessionHello { Attempt = r.ReadString(), Session = r.ReadUInt64(), ResumeToken = r.ReadString() };
                    return p.Attempt.Length == 32 && (p.ResumeToken.Length == 0 || p.ResumeToken.Length == 64)
                        && s.Position == s.Length ? p : null;
                }
            }
            // ReadString throws FormatException for a malformed length prefix.
            catch (Exception e) when (e is IOException || e is ArgumentException || e is FormatException) { return null; }
        }
    }
}
