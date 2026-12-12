using System;
using System.Collections.Generic;
using System.IO;

namespace TCAMultiplayer.Protocol
{
    internal sealed class WorldActorState
    {
        internal AircraftStatePacket Motion;
        internal bool Alive;
        internal uint LoadoutEpoch;
        internal string Loadout;
        internal int GunAmmo = -1, Flares = -1, Chaff = -1;
        internal string AmmoBelt = "";
        // Native AmmoBelt.Index is independent of Gun2.Ammo (reload does not reset it).
        internal int AmmoBeltCursor = -1;
        internal bool BeltOnlyEpoch;
        // Contiguous terminal request prefixes for this life. Every request up
        // to each prefix has finished or is permanently refused by the gate;
        // later arrivals can no longer consume this budget. Continue across
        // rearm and living reconnect; zero means no completed prefix yet.
        internal uint GunInputSequence, CountermeasureInputSequence, ReleaseInputSequence;
        internal WorldStoreSlot[] Stores = Array.Empty<WorldStoreSlot>();
        // Optional shared reserve per store type. Published dictionaries are immutable.
        internal Dictionary<string, int> StoreReserves;
        internal bool RadarActive;
        internal ulong RadarTarget;

        private const byte MotionPosMillimeters = 0x01;
        private const byte MotionHasVel         = 0x02;
        private const byte MotionHasAngVel      = 0x04;
        private const byte MotionHasControls    = 0x08;
        private const byte MotionHasNozzle      = 0x10;
        private const byte MotionHasBrake       = 0x20;
        private const byte MotionHasFlags       = 0x40;
        private const byte MotionKnownMask      = 0x7F;

        internal WorldActorState ShallowClone() => new WorldActorState
        {
            Motion = Motion,
            Alive = Alive,
            LoadoutEpoch = LoadoutEpoch,
            Loadout = Loadout,
            GunAmmo = GunAmmo,
            Flares = Flares,
            Chaff = Chaff,
            AmmoBelt = AmmoBelt,
            AmmoBeltCursor = AmmoBeltCursor,
            BeltOnlyEpoch = BeltOnlyEpoch,
            GunInputSequence = GunInputSequence,
            CountermeasureInputSequence = CountermeasureInputSequence,
            ReleaseInputSequence = ReleaseInputSequence,
            Stores = Stores,
            StoreReserves = StoreReserves,
            RadarActive = RadarActive,
            RadarTarget = RadarTarget
        };

        internal static void WriteCompactMotion(PacketWriter writer, AircraftStatePacket motion)
        {
            bool posMM = PacketWriter.CanPackMillimeters(motion.PosX, motion.PosY, motion.PosZ);
            short vx = PacketSerializer.QuantizeVelocity(motion.VelX);
            short vy = PacketSerializer.QuantizeVelocity(motion.VelY);
            short vz = PacketSerializer.QuantizeVelocity(motion.VelZ);
            short avx = PacketSerializer.QuantizeAngularVelocity(motion.AngVelX);
            short avy = PacketSerializer.QuantizeAngularVelocity(motion.AngVelY);
            short avz = PacketSerializer.QuantizeAngularVelocity(motion.AngVelZ);
            sbyte pitch = PacketSerializer.QuantizeSnorm(motion.Pitch);
            sbyte roll = PacketSerializer.QuantizeSnorm(motion.Roll);
            sbyte yaw = PacketSerializer.QuantizeSnorm(motion.Yaw);
            byte nozzle = PacketSerializer.QuantizeNozzleAngle(motion.NozzleAngle);
            byte brake = PacketSerializer.QuantizeUnorm(motion.BrakeState);

            byte mask = 0;
            if (posMM) mask |= MotionPosMillimeters;
            if (vx != 0 || vy != 0 || vz != 0) mask |= MotionHasVel;
            if (avx != 0 || avy != 0 || avz != 0) mask |= MotionHasAngVel;
            if (pitch != 0 || roll != 0 || yaw != 0) mask |= MotionHasControls;
            if (nozzle != 0) mask |= MotionHasNozzle;
            if (brake != 0) mask |= MotionHasBrake;
            if (motion.Flags != 0) mask |= MotionHasFlags;

            writer.Write(mask);
            if (posMM)
            {
                writer.WriteMillimeters(motion.PosX);
                writer.WriteMillimeters(motion.PosY);
                writer.WriteMillimeters(motion.PosZ);
            }
            else
            {
                writer.Write(motion.PosX);
                writer.Write(motion.PosY);
                writer.Write(motion.PosZ);
            }
            writer.WriteCompactQuaternion(motion.RotX, motion.RotY, motion.RotZ, motion.RotW);
            if ((mask & MotionHasVel) != 0) { writer.Write(vx); writer.Write(vy); writer.Write(vz); }
            if ((mask & MotionHasAngVel) != 0) { writer.Write(avx); writer.Write(avy); writer.Write(avz); }
            writer.Write(PacketSerializer.QuantizeUnorm(motion.Throttle));
            if ((mask & MotionHasControls) != 0) { writer.Write(pitch); writer.Write(roll); writer.Write(yaw); }
            if ((mask & MotionHasNozzle) != 0) writer.Write(nozzle);
            if ((mask & MotionHasBrake) != 0) writer.Write(brake);
            if ((mask & MotionHasFlags) != 0) writer.Write(motion.Flags);
            writer.Write(motion.Timestamp);
        }

        internal static AircraftStatePacket ReadCompactMotion(PacketReader reader, ulong playerId, uint sequenceNumber, string aircraftType = null)
        {
            byte mask = reader.ReadByte();
            if ((mask & ~MotionKnownMask) != 0)
                throw new InvalidDataException("Unknown compact motion mask bits");
            bool posMM = (mask & MotionPosMillimeters) != 0;
            var p = new AircraftStatePacket
            {
                PlayerId = playerId,
                SequenceNumber = sequenceNumber,
                AircraftType = aircraftType,
                PosX = posMM ? reader.ReadMillimeters() : reader.ReadDouble(),
                PosY = posMM ? reader.ReadMillimeters() : reader.ReadDouble(),
                PosZ = posMM ? reader.ReadMillimeters() : reader.ReadDouble()
            };
            reader.ReadCompactQuaternion(out p.RotX, out p.RotY, out p.RotZ, out p.RotW);
            if ((mask & MotionHasVel) != 0)
            {
                p.VelX = PacketSerializer.DequantizeVelocity(reader.ReadInt16());
                p.VelY = PacketSerializer.DequantizeVelocity(reader.ReadInt16());
                p.VelZ = PacketSerializer.DequantizeVelocity(reader.ReadInt16());
            }
            if ((mask & MotionHasAngVel) != 0)
            {
                p.AngVelX = PacketSerializer.DequantizeAngularVelocity(reader.ReadInt16());
                p.AngVelY = PacketSerializer.DequantizeAngularVelocity(reader.ReadInt16());
                p.AngVelZ = PacketSerializer.DequantizeAngularVelocity(reader.ReadInt16());
            }
            p.Throttle = PacketSerializer.DequantizeUnorm(reader.ReadByte());
            if ((mask & MotionHasControls) != 0)
            {
                p.Pitch = PacketSerializer.DequantizeSnorm(reader.ReadSByte());
                p.Roll = PacketSerializer.DequantizeSnorm(reader.ReadSByte());
                p.Yaw = PacketSerializer.DequantizeSnorm(reader.ReadSByte());
            }
            if ((mask & MotionHasNozzle) != 0) p.NozzleAngle = reader.ReadByte();
            if ((mask & MotionHasBrake) != 0) p.BrakeState = PacketSerializer.DequantizeUnorm(reader.ReadByte());
            if ((mask & MotionHasFlags) != 0) p.Flags = reader.ReadByte();
            p.Timestamp = reader.ReadSingle();
            if ((mask & MotionHasVel) != 0)
            {
                p.SpeedKIAS = (float)Math.Sqrt(
                    (double)p.VelX * p.VelX + (double)p.VelY * p.VelY + (double)p.VelZ * p.VelZ)
                    * PacketSerializer.MetersPerSecondToKnots;
            }
            return p;
        }

        internal byte[] Serialize()
        {
            var writer = PacketWriter.Acquire();
            byte flags = 0;
            if (Alive) flags |= 0x01;
            if (BeltOnlyEpoch) flags |= 0x02;
            if (RadarActive) flags |= 0x04;
            if (RadarTarget != 0) flags |= 0x08;
            if (!string.IsNullOrEmpty(Motion.AircraftType)) flags |= 0x10;
            if (StoreReserves != null) flags |= 0x20;
            writer.Write(flags);
            writer.WriteVarUInt32(LoadoutEpoch);
            writer.Write(Loadout ?? "");
            writer.WriteVarUInt32(unchecked((uint)(GunAmmo + 1)));
            writer.WriteVarUInt32(unchecked((uint)(Flares + 1)));
            writer.WriteVarUInt32(unchecked((uint)(Chaff + 1)));
            writer.Write(AmmoBelt ?? "");
            writer.WriteVarUInt32(unchecked((uint)(AmmoBeltCursor + 1)));
            writer.WriteVarUInt32(GunInputSequence);
            writer.WriteVarUInt32(CountermeasureInputSequence);
            writer.WriteVarUInt32(ReleaseInputSequence);
            int storeCount = Stores?.Length ?? 0;
            writer.Write((byte)storeCount);
            if (storeCount > 0)
            {
                // Deduplicate repeated store type strings (e.g., 4x AIM82B pylons)
                // within each self-contained actor record.
                var typeTable = new System.Collections.Generic.List<string>(storeCount);
                var typeIndices = new byte[storeCount];
                for (int i = 0; i < storeCount; i++)
                {
                    string t = Stores[i].Type ?? "";
                    int idx = typeTable.IndexOf(t);
                    if (idx < 0) { idx = typeTable.Count; typeTable.Add(t); }
                    typeIndices[i] = (byte)idx;
                }
                writer.Write((byte)typeTable.Count);
                for (int i = 0; i < typeTable.Count; i++) writer.Write(typeTable[i]);
                for (int i = 0; i < storeCount; i++)
                {
                    writer.Write((short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Stores[i].Station)));
                    writer.Write(typeIndices[i]);
                    writer.Write((short)Math.Max(short.MinValue, Math.Min(short.MaxValue, Stores[i].Count)));
                }
            }
            if (StoreReserves != null)
            {
                writer.Write((byte)StoreReserves.Count);
                foreach (var entry in StoreReserves)
                {
                    writer.Write(entry.Key);
                    writer.WriteVarUInt32((uint)entry.Value);
                }
            }
            if ((flags & 0x08) != 0) writer.WriteVarUInt64(RadarTarget);
            writer.WriteVarUInt64(Motion.PlayerId);
            writer.WriteVarUInt32(Motion.SequenceNumber);
            if ((flags & 0x10) != 0) writer.Write(Motion.AircraftType);
            WriteCompactMotion(writer, Motion);
            return writer.ToArray();
        }

        internal bool HasSameAuthoritativeMetadata(WorldActorState other)
        {
            if (other == null) return false;
            if (Alive != other.Alive || LoadoutEpoch != other.LoadoutEpoch
                || !string.Equals(Loadout ?? "", other.Loadout ?? "", StringComparison.Ordinal)
                || GunAmmo != other.GunAmmo || Flares != other.Flares || Chaff != other.Chaff
                || !string.Equals(AmmoBelt ?? "", other.AmmoBelt ?? "", StringComparison.Ordinal)
                || AmmoBeltCursor != other.AmmoBeltCursor || BeltOnlyEpoch != other.BeltOnlyEpoch
                || GunInputSequence != other.GunInputSequence
                || CountermeasureInputSequence != other.CountermeasureInputSequence
                || ReleaseInputSequence != other.ReleaseInputSequence
                || RadarActive != other.RadarActive || RadarTarget != other.RadarTarget)
                return false;
            if (!ReferenceEquals(StoreReserves, other.StoreReserves))
            {
                if (StoreReserves == null || other.StoreReserves == null || StoreReserves.Count != other.StoreReserves.Count)
                    return false;
                foreach (var entry in StoreReserves)
                    if (!other.StoreReserves.TryGetValue(entry.Key, out int reserve) || reserve != entry.Value) return false;
            }
            int len = Stores?.Length ?? 0;
            if (len != (other.Stores?.Length ?? 0)) return false;
            for (int i = 0; i < len; i++)
            {
                var a = Stores[i]; var b = other.Stores[i];
                if (a.Station != b.Station || a.Count != b.Count
                    || !string.Equals(a.Type ?? "", b.Type ?? "", StringComparison.Ordinal))
                    return false;
            }
            return true;
        }

        internal static WorldActorState Deserialize(byte[] data)
        {
            if (data == null || data.Length < 32 || data.Length > 16384) return null;
            var reader = PacketReader.Acquire(data);
            try
            {
                byte flags = reader.ReadByte();
                if ((flags & ~0x3F) != 0) return null;
                var state = new WorldActorState
                {
                    Alive = (flags & 0x01) != 0,
                    BeltOnlyEpoch = (flags & 0x02) != 0,
                    RadarActive = (flags & 0x04) != 0,
                    LoadoutEpoch = reader.ReadVarUInt32(),
                    Loadout = reader.ReadString()
                };
                state.GunAmmo = unchecked((int)reader.ReadVarUInt32()) - 1;
                state.Flares = unchecked((int)reader.ReadVarUInt32()) - 1;
                state.Chaff = unchecked((int)reader.ReadVarUInt32()) - 1;
                state.AmmoBelt = reader.ReadString();
                uint rawCursor = reader.ReadVarUInt32();
                if (rawCursor > 65536u) return null;
                state.AmmoBeltCursor = (int)rawCursor - 1;
                state.GunInputSequence = reader.ReadVarUInt32();
                state.CountermeasureInputSequence = reader.ReadVarUInt32();
                state.ReleaseInputSequence = reader.ReadVarUInt32();
                if (state.AmmoBelt.Length > 256 || state.AmmoBeltCursor < -1 || state.AmmoBeltCursor > 65535
                    || (state.AmmoBeltCursor == -1 && state.AmmoBelt.Length != 0)) return null;
                int count = reader.ReadByte();
                if (count > 64) return null;
                state.Stores = new WorldStoreSlot[count];
                if (count > 0)
                {
                    int typeCount = reader.ReadByte();
                    if (typeCount == 0 || typeCount > count) return null;
                    var typeTable = new string[typeCount];
                    for (int i = 0; i < typeCount; i++)
                    {
                        string t = reader.ReadString();
                        if (t.Length > 128) return null;
                        typeTable[i] = t;
                    }
                    var stations = new System.Collections.Generic.HashSet<int>();
                    for (int i = 0; i < count; i++)
                    {
                        int station = reader.ReadInt16();
                        int typeIdx = reader.ReadByte();
                        int slotCount = reader.ReadInt16();
                        if (typeIdx >= typeCount) return null;
                        var slot = new WorldStoreSlot { Station = station, Type = typeTable[typeIdx], Count = slotCount };
                        if (slot.Station < 0 || slot.Station > 128 || slot.Count < 0 || slot.Count > 256 || !stations.Add(slot.Station)) return null;
                        state.Stores[i] = slot;
                    }
                }
                if ((flags & 0x20) != 0)
                {
                    int types = reader.ReadByte();
                    if (types > 64) return null;
                    state.StoreReserves = new Dictionary<string, int>(types, StringComparer.Ordinal);
                    for (int i = 0; i < types; i++)
                    {
                        string type = reader.ReadString();
                        uint reserve = reader.ReadVarUInt32();
                        if (type.Length == 0 || type.Length > 128 || reserve > 100000 || state.StoreReserves.ContainsKey(type))
                            return null;
                        state.StoreReserves.Add(type, (int)reserve);
                    }
                }
                if ((flags & 0x08) != 0) state.RadarTarget = reader.ReadVarUInt64();
                ulong playerId = reader.ReadVarUInt64();
                uint seq = reader.ReadVarUInt32();
                string aircraftType = (flags & 0x10) != 0 ? reader.ReadString() : null;
                if (aircraftType != null && aircraftType.Length > 256) return null;
                if (state.Loadout.Length > 256 || state.LoadoutEpoch == 0 || playerId == 0) return null;
                state.Motion = ReadCompactMotion(reader, playerId, seq, aircraftType);
                return reader.Position == reader.Length ? state : null;
            }
            catch (IOException) { return null; }
            catch (FormatException) { return null; }
            catch (ArgumentException) { return null; }
            finally { reader.Release(); }
        }
    }

    internal sealed class WorldStoreSlot
    {
        internal int Station, Count;
        internal string Type;
    }
}
