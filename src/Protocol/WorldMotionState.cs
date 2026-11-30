using System;
using System.IO;

namespace TCAMultiplayer.Protocol
{
    internal sealed class WorldMotionState
    {
        internal double X, Y, Z;
        internal float Vx, Vy, Vz, Qx, Qy, Qz, Qw = 1, Age, Lifetime;
        internal ulong Source, Target;
        internal uint Request, Epoch;
        internal bool Tracking;
        internal float Gravity = 1;
        internal byte Terminal;
        internal string Effect = "";
        internal uint Event;
        internal int GunIndex = -1, BarrelIndex = -1;

        // Compact bitmask wire format: omits default/zero fields, packs positions within
        // ±2,000 km into 12-byte millimeter fixed-point (<= 0.5 mm error, double fallback
        // outside), and packs unit quaternions into 5 bytes (<= 0.0432 deg error).
        // Cuts typical bullet/CM payloads from ~104 bytes down to ~34-40 bytes.
        private const ushort FlagHasRotation   = 1 << 0;
        private const ushort FlagHasAge        = 1 << 1;
        private const ushort FlagHasSource     = 1 << 2;
        private const ushort FlagHasTarget     = 1 << 3;
        private const ushort FlagHasRequest    = 1 << 4;
        private const ushort FlagTracking      = 1 << 5;
        private const ushort FlagCustomGravity = 1 << 6;
        private const ushort FlagHasTerminal   = 1 << 7;
        private const ushort FlagHasEffect     = 1 << 8;
        private const ushort FlagHasEvent      = 1 << 9;
        private const ushort FlagHasGunBarrel  = 1 << 10;
        private const ushort FlagInvalidRot    = 1 << 11;
        private const ushort FlagCompactPosMM  = 1 << 12;
        private const ushort KnownFlagsMask    = (1 << 13) - 1;

        internal byte[] Serialize()
        {
            double qSq = (double)Qx * Qx + (double)Qy * Qy + (double)Qz * Qz + (double)Qw * Qw;
            bool rotValid = !double.IsNaN(qSq) && !double.IsInfinity(qSq) && qSq > 0.5 && qSq < 1.5;
            bool isIdentity = rotValid && Qx == 0f && Qy == 0f && Qz == 0f && Qw == 1f;
            bool compactPos = PacketWriter.CanPackMillimeters(X, Y, Z);

            ushort flags = 0;
            if (!rotValid) flags |= FlagInvalidRot;
            else if (!isIdentity) flags |= FlagHasRotation;
            if (Age != 0f) flags |= FlagHasAge;
            if (Source != 0) flags |= FlagHasSource;
            if (Target != 0) flags |= FlagHasTarget;
            if (Request != 0 || Epoch != 0) flags |= FlagHasRequest;
            if (Tracking) flags |= FlagTracking;
            if (Gravity != 1f) flags |= FlagCustomGravity;
            if (Terminal != 0) flags |= FlagHasTerminal;
            if (!string.IsNullOrEmpty(Effect)) flags |= FlagHasEffect;
            if (Event != 0) flags |= FlagHasEvent;
            if (GunIndex != -1 || BarrelIndex != -1) flags |= FlagHasGunBarrel;
            if (compactPos) flags |= FlagCompactPosMM;

            var w = PacketWriter.Acquire();
            w.Write(flags);
            if (compactPos) { w.WriteMillimeters(X); w.WriteMillimeters(Y); w.WriteMillimeters(Z); }
            else { w.Write(X); w.Write(Y); w.Write(Z); }
            w.Write(Vx); w.Write(Vy); w.Write(Vz);
            w.Write(Lifetime);
            if ((flags & FlagHasRotation) != 0) w.WriteCompactQuaternion(Qx, Qy, Qz, Qw);
            if ((flags & FlagHasAge) != 0) w.Write(Age);
            if ((flags & FlagHasSource) != 0) w.WriteVarUInt64(Source);
            if ((flags & FlagHasTarget) != 0) w.WriteVarUInt64(Target);
            if ((flags & FlagHasRequest) != 0) { w.WriteVarUInt32(Request); w.WriteVarUInt32(Epoch); }
            if ((flags & FlagCustomGravity) != 0) w.Write(Gravity);
            if ((flags & FlagHasTerminal) != 0) w.Write(Terminal);
            if ((flags & FlagHasEffect) != 0) w.Write(Effect);
            if ((flags & FlagHasEvent) != 0) w.WriteVarUInt32(Event);
            if ((flags & FlagHasGunBarrel) != 0)
            {
                w.WriteVarUInt32(unchecked((uint)(GunIndex + 1)));
                w.WriteVarUInt32(unchecked((uint)(BarrelIndex + 1)));
            }
            return w.ToArray();
        }

        internal static WorldMotionState Deserialize(byte[] bytes)
        {
            if (bytes == null || bytes.Length < 30 || bytes.Length > 4096) return null;
            var r = PacketReader.Acquire(bytes);
            try
            {
                ushort flags = r.ReadUInt16();
                if ((flags & ~KnownFlagsMask) != 0 || (flags & FlagInvalidRot) != 0) return null;
                bool compactPos = (flags & FlagCompactPosMM) != 0;
                var p = new WorldMotionState
                {
                    X = compactPos ? r.ReadMillimeters() : r.ReadDouble(),
                    Y = compactPos ? r.ReadMillimeters() : r.ReadDouble(),
                    Z = compactPos ? r.ReadMillimeters() : r.ReadDouble(),
                    Vx = r.ReadSingle(), Vy = r.ReadSingle(), Vz = r.ReadSingle(),
                    Lifetime = r.ReadSingle(),
                    Tracking = (flags & FlagTracking) != 0
                };
                if ((flags & FlagHasRotation) != 0)
                    r.ReadCompactQuaternion(out p.Qx, out p.Qy, out p.Qz, out p.Qw);
                if ((flags & FlagHasAge) != 0) p.Age = r.ReadSingle();
                if ((flags & FlagHasSource) != 0) p.Source = r.ReadVarUInt64();
                if ((flags & FlagHasTarget) != 0) p.Target = r.ReadVarUInt64();
                if ((flags & FlagHasRequest) != 0) { p.Request = r.ReadVarUInt32(); p.Epoch = r.ReadVarUInt32(); }
                if ((flags & FlagCustomGravity) != 0) p.Gravity = r.ReadSingle();
                if ((flags & FlagHasTerminal) != 0) p.Terminal = r.ReadByte();
                if ((flags & FlagHasEffect) != 0) p.Effect = r.ReadString();
                if ((flags & FlagHasEvent) != 0) p.Event = r.ReadVarUInt32();
                if ((flags & FlagHasGunBarrel) != 0)
                {
                    uint rawGun = r.ReadVarUInt32();
                    uint rawBarrel = r.ReadVarUInt32();
                    if (rawGun > 65536u || rawBarrel > 65536u) return null;
                    p.GunIndex = (int)rawGun - 1;
                    p.BarrelIndex = (int)rawBarrel - 1;
                }
                double q = (double)p.Qx * p.Qx + (double)p.Qy * p.Qy + (double)p.Qz * p.Qz + (double)p.Qw * p.Qw;
                return r.Position == r.Length && Finite(p.X, 1e9) && Finite(p.Y, 1e9) && Finite(p.Z, 1e9)
                    && Finite(p.Vx, 1e5) && Finite(p.Vy, 1e5) && Finite(p.Vz, 1e5)
                    && Finite(q, 1.5) && q > .5 && Finite(p.Age, 3600) && p.Age >= 0
                    && Finite(p.Lifetime, 3600) && p.Lifetime > 0 && Finite(p.Gravity, 100)
                    && p.Terminal <= 3 && p.Effect.Length <= 128
                    && p.GunIndex >= -1 && p.GunIndex <= 65535 && p.BarrelIndex >= -1 && p.BarrelIndex <= 65535 ? p : null;
            }
            catch (IOException) { return null; }
            catch (FormatException) { return null; }
            catch (ArgumentException) { return null; }
            finally { r.Release(); }
        }

        private static bool Finite(double x, double bound) => !double.IsNaN(x) && !double.IsInfinity(x) && Math.Abs(x) <= bound;
    }
}
