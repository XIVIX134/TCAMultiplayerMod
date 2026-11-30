using System;
using System.IO;

namespace TCAMultiplayer.Protocol
{
    internal sealed class WorldMapState
    {
        internal byte Kind; // 1: exact map damageable, 2: native crater pool slot.
        internal string Key = "";
        internal int Hp, MaxHp, Slot;
        internal bool Destroyed;
        internal double X, Y, Z;
        internal float[] Matrix;

        internal byte[] Serialize()
        {
            var w = PacketWriter.Acquire(); w.Write(Kind);
            if (Kind == 1) { w.Write(Key); w.Write(Hp); w.Write(MaxHp); w.Write(Destroyed); }
            else
            { w.Write(Slot); w.Write(X); w.Write(Y); w.Write(Z); foreach (float value in Matrix) w.Write(value); }
            return w.ToArray();
        }

        internal static WorldMapState Deserialize(byte[] data)
        {
            if (data == null || data.Length > 1024) return null;
            var r = PacketReader.Acquire(data);
            try
            {
                var p = new WorldMapState { Kind = r.ReadByte() };
                if (p.Kind == 1)
                {
                    p.Key = r.ReadString(); p.Hp = r.ReadInt32(); p.MaxHp = r.ReadInt32(); p.Destroyed = r.ReadBoolean();
                    if (p.Key.Length != 64 || p.MaxHp < 0 || p.MaxHp > 10000000 || Math.Abs((long)p.Hp) > 10000000) return null;
                }
                else if (p.Kind == 2)
                {
                    p.Slot = r.ReadInt32(); p.X = r.ReadDouble(); p.Y = r.ReadDouble(); p.Z = r.ReadDouble();
                    if (p.Slot < 0 || p.Slot >= 1023 || !Finite(p.X) || !Finite(p.Y) || !Finite(p.Z)) return null;
                    p.Matrix = new float[16];
                    for (int i = 0; i < 16; i++) { p.Matrix[i] = r.ReadSingle(); if (!Finite(p.Matrix[i])) return null; }
                }
                else return null;
                return r.Position == r.Length ? p : null;
            }
            catch (IOException) { return null; }
            catch (FormatException) { return null; }
            catch (ArgumentException) { return null; }
            finally { r.Release(); }
        }
        private static bool Finite(double value) => !double.IsNaN(value) && !double.IsInfinity(value) && Math.Abs(value) < 1e9;
    }
}
