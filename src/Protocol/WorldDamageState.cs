using System;
using System.IO;

namespace TCAMultiplayer.Protocol
{
    internal sealed class WorldDamageState
    {
        internal const byte NoAircraftDestructionReason = byte.MaxValue;
        // Native UniAircraft reasons are Air/GroundSoft/GroundHard/Water (0-3).
        // Presentation only: the exact primary part still decides destruction.
        internal byte AircraftDestructionReason = NoAircraftDestructionReason;
        internal static bool IsAircraftDestructionReason(byte reason) => reason <= 3;
        internal sealed class Part
        {
            internal string Key;
            internal int Hp;
            internal bool Destroyed, Detached;
        }
        internal ulong Actor, Attacker, AttackerPeer;
        internal string Weapon;
        internal Part[] Parts;

        internal byte[] Serialize()
        {
            var w = PacketWriter.Acquire();
            w.Write(Actor); w.Write(Attacker); w.Write(AttackerPeer); w.Write(Weapon ?? "");
            w.Write(AircraftDestructionReason); w.Write((ushort)Parts.Length);
            foreach (var part in Parts)
            { w.Write(part.Key); w.Write(part.Hp); w.Write(part.Destroyed); w.Write(part.Detached); }
            return w.ToArray();
        }

        internal static WorldDamageState Deserialize(byte[] data)
        {
            if (data == null || data.Length > 32768) return null;
            var r = PacketReader.Acquire(data);
            try
            {
                var state = new WorldDamageState { Actor = r.ReadUInt64(), Attacker = r.ReadUInt64(), AttackerPeer = r.ReadUInt64(), Weapon = r.ReadString(),
                    AircraftDestructionReason = r.ReadByte() };
                int count = r.ReadUInt16();
                if (state.Actor == 0 || state.Weapon.Length > 128 || count > 256 || count == 0) return null;
                if (state.AircraftDestructionReason != NoAircraftDestructionReason
                    && !IsAircraftDestructionReason(state.AircraftDestructionReason)) return null;
                state.Parts = new Part[count];
                var keys = new System.Collections.Generic.HashSet<string>();
                for (int i = 0; i < count; i++)
                {
                    var part = new Part { Key = r.ReadString(), Hp = r.ReadInt32(), Destroyed = r.ReadBoolean(), Detached = r.ReadBoolean() };
                    if (part.Key.Length > 256 || !keys.Add(part.Key) || Math.Abs((long)part.Hp) > 10000000) return null;
                    state.Parts[i] = part;
                }
                return r.Position == r.Length ? state : null;
            }
            catch (IOException) { return null; }
            catch (FormatException) { return null; }
            catch (ArgumentException) { return null; }
            finally { r.Release(); }
        }
    }
}
