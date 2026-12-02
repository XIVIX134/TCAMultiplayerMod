using System;
using System.IO;
using System.Text;

namespace TCAMultiplayer.Core
{
    internal sealed class SessionRecoveryTicket
    {
        internal string Address, Transport, Token;
        internal int Port;
        internal ulong Session;
        internal ulong SteamLobbyId;
        internal DateTime ExpiresUtc;
    }

    // Private admission proof, separate from game settings, mods, saves and the wire roster.
    // The host is always the authority on whether a reservation still exists.
    internal sealed class SessionRecoveryStore
    {
        private const int MagicV1 = 0x53455331;
        private const int MagicV2 = 0x53455332;
        private readonly string _path, _wire;
        private readonly Func<DateTime> _now;
        internal SessionRecoveryStore(string root, string wire, Func<DateTime> now = null)
        { _path = Path.Combine(Path.GetFullPath(root), "last-session.bin"); _wire = wire ?? ""; _now = now ?? (() => DateTime.UtcNow); }

        internal SessionRecoveryTicket Read()
        {
            try
            {
                if (!File.Exists(_path) || new FileInfo(_path).Length > 4096) return null;
                using (var stream = File.OpenRead(_path))
                using (var r = new BinaryReader(stream, Encoding.UTF8))
                {
                    int magic = r.ReadInt32();
                    if ((magic != MagicV1 && magic != MagicV2) || r.ReadString() != _wire) return null;
                    var ticket = new SessionRecoveryTicket { Address = r.ReadString(), Port = r.ReadInt32(),
                        Transport = r.ReadString(), Session = r.ReadUInt64(), Token = r.ReadString(),
                        ExpiresUtc = new DateTime(r.ReadInt64(), DateTimeKind.Utc) };
                    if (magic == MagicV2) ticket.SteamLobbyId = r.ReadUInt64();
                    return Valid(ticket) && stream.Position == stream.Length ? ticket : null;
                }
            }
            // A damaged length prefix throws FormatException; an unreadable ticket is simply absent.
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException
                || e is FormatException) { return null; }
        }

        internal bool Write(SessionRecoveryTicket ticket)
        {
            if (!Valid(ticket)) return false;
            string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(_path));
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var w = new BinaryWriter(stream, Encoding.UTF8))
                {
                    w.Write(MagicV2); w.Write(_wire); w.Write(ticket.Address); w.Write(ticket.Port);
                    w.Write(ticket.Transport); w.Write(ticket.Session); w.Write(ticket.Token); w.Write(ticket.ExpiresUtc.Ticks);
                    w.Write(ticket.SteamLobbyId);
                    w.Flush(); stream.Flush(true);
                }
                if (File.Exists(_path)) File.Replace(temporary, _path, null);
                else File.Move(temporary, _path);
                return true;
            }
            catch (Exception e) when (e is IOException || e is UnauthorizedAccessException || e is ArgumentException) { return false; }
            finally { try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { } catch (UnauthorizedAccessException) { } }
        }

        private bool Valid(SessionRecoveryTicket ticket)
        {
            if (ticket == null || ticket.Session == 0 || ticket.ExpiresUtc <= _now()
                || ticket.ExpiresUtc > _now().AddMinutes(10) || ticket.Token?.Length != 64
                || string.IsNullOrWhiteSpace(ticket.Address) || ticket.Address.Length > 1024
                || string.IsNullOrWhiteSpace(ticket.Transport) || ticket.Transport.Length > 128
                || ticket.Port < 0 || ticket.Port > 65535) return false;
            foreach (char c in ticket.Token) if (!Uri.IsHexDigit(c)) return false;
            return true;
        }
    }
}
