using System;
using System.IO;

namespace TCAMultiplayer.Protocol
{
    internal sealed class AmmoBeltRearmRequest
    {
        internal bool BeltOnly;
        internal string Loadout = "", Belt = "";

        internal byte[] Serialize()
        {
            var w = PacketWriter.Acquire();
            w.Write(BeltOnly); w.Write(Loadout ?? ""); w.Write(Belt ?? "");
            return w.ToArray();
        }

        internal static AmmoBeltRearmRequest Deserialize(byte[] bytes)
        {
            if (bytes == null || bytes.Length > 2059) return null;
            var r = PacketReader.Acquire(bytes);
            try
            {
                byte kind = r.ReadByte();
                var request = new AmmoBeltRearmRequest { BeltOnly = kind == 1, Loadout = r.ReadString(), Belt = r.ReadString() };
                return kind <= 1 && request.Loadout.Length > 0 && request.Loadout.Length <= 256 && request.Belt.Length <= 256
                    && (!request.BeltOnly || request.Belt.Length > 0) && r.Position == r.Length ? request : null;
            }
            catch (IOException) { return null; }
            catch (FormatException) { return null; }
            catch (ArgumentException) { return null; }
            finally { r.Release(); }
        }
    }

    // The owner supplies identity only, never a cursor, ammunition, or projectile
    // properties. Only the first admitted pose in a host-granted life may use it.
    internal static class AmmoBeltAircraftRequest
    {
        internal static byte[] Serialize(AircraftStatePacket motion, string belt)
        {
            var bytes = PacketSerializer.SerializeAircraftState(motion);
            var w = PacketWriter.Acquire(); w.Write(belt ?? ""); w.Write(bytes.Length); w.Write(bytes);
            return w.ToArray();
        }

        internal static bool TryDeserialize(byte[] bytes, out AircraftStatePacket motion, out string belt)
        {
            motion = default; belt = null;
            if (bytes == null || bytes.Length > 16384) return false;
            var r = PacketReader.Acquire(bytes);
            try
            {
                string name = r.ReadString(); int length = r.ReadInt32();
                if (name.Length > 256 || length < PacketSerializer.AircraftStateMinBytes || length != r.Length - r.Position) return false;
                motion = PacketSerializer.DeserializeAircraftState(r.ReadBytes(length)); belt = name;
                return motion.PlayerId != 0;
            }
            catch (IOException) { return false; }
            catch (FormatException) { return false; }
            catch (ArgumentException) { return false; }
            finally { r.Release(); }
        }
    }
}
