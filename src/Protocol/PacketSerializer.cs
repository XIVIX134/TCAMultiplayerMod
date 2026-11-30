using System;
using System.IO;
using UnityEngine;

namespace TCAMultiplayer.Protocol
{
    /// <summary>
    /// Serialization utilities for network packets.
    /// Every Deserialize method validates input length, catches truncation,
    /// and returns default (never throws) for malformed data.
    /// </summary>
    public static class PacketSerializer
    {
        private const int MaxPlayerCount = 8;
        private const int MaxCampaignObjectiveCount = 64;
        private const int MaxCampaignStrategicTargetCount = 128;
        private const int MaxManifestBytes = 1024 * 1024; // 1 MB
        private const int MaxModSyncChunkBytes = 64 * 1024;
        private const string Tag = "[PacketSerializer]";

        /// <summary>
        /// Safe wrapper around Debug.LogWarning that gracefully degrades
        /// when Unity runtime is not available (e.g. unit test environment).
        /// </summary>
        private static void LogWarning(string message)
        {
            try
            {
                Debug.LogWarning(message);
            }
            catch (TypeLoadException) { /* Unity runtime unavailable (test env) */ }
            catch (MissingMethodException) { /* Unity runtime unavailable (test env) */ }
        }

        // ═══════════════════════════════════════════════════════════
        //  Framing: [PacketType byte][payload bytes…]
        // ═══════════════════════════════════════════════════════════

        public static byte[] Serialize(PacketType type, byte[] payload = null)
        {
            int length = 1 + (payload?.Length ?? 0);
            byte[] result = new byte[length];
            result[0] = (byte)type;

            if (payload != null && payload.Length > 0)
            {
                Array.Copy(payload, 0, result, 1, payload.Length);
            }

            return result;
        }

        public static (PacketType type, byte[] payload) Deserialize(byte[] data)
        {
            if (data == null || data.Length == 0)
            {
                LogWarning($"{Tag} Empty packet data");
                return ((PacketType)0, null);
            }

            PacketType type = (PacketType)data[0];
            byte[] payload = null;

            if (data.Length > 1)
            {
                payload = new byte[data.Length - 1];
                Array.Copy(data, 1, payload, 0, payload.Length);
            }

            return (type, payload);
        }

        // ═══════════════════════════════════════════════════════════
        //  Safe deserialization helper
        // ═══════════════════════════════════════════════════════════

        /// <summary>
        /// Wraps deserialization in length check + try/catch.
        /// Returns default(T) on failure (null for classes, zero-init for structs).
        /// </summary>
        private static T SafeRead<T>(byte[] data, int minBytes, string name, Func<PacketReader, T> read)
        {
            if (data == null || data.Length < minBytes)
            {
                LogWarning($"{Tag} Truncated {name}: expected >= {minBytes} bytes, got {data?.Length ?? 0}");
                return default;
            }
            var reader = PacketReader.Acquire(data);
            try
            {
                return read(reader);
            }
            catch (EndOfStreamException)
            {
                LogWarning($"{Tag} Malformed {name}: unexpected end of stream ({data.Length} bytes)");
                return default;
            }
            catch (Exception ex)
            {
                LogWarning($"{Tag} Failed to deserialize {name}: {ex.Message}");
                return default;
            }
            finally
            {
                reader.Release();
            }
        }

        // ═══════════════════════════════════════════════════════════
        //  AircraftState (10) — high-frequency, most critical
        //
        //  Compact wire format (PERFORMANCE_PLAN Phase 4.1/4.2):
        //    PlayerId        ulong    8   ← MUST stay first (HostPacketRelay
        //    SequenceNumber  uint     4     reads identity at payload offset 0)
        //    WireFlags       byte     1   bit 0 = AircraftType string follows
        //    [AircraftType]  string  var  only when WireFlags bit 0 is set
        //    PosX/Y/Z        double  24   full precision (FloatingOrigin)
        //    Rotation        uint     4   smallest-three quaternion, 3×10 bits
        //    VelX/Y/Z        short    6   1/32 m/s steps, ±1023.97 m/s
        //    AngVelX/Y/Z     short    6   1/1000 rad/s steps, ±32.767 rad/s
        //    Throttle        byte     1   0..1 × 255
        //    Pitch/Roll/Yaw  sbyte    3   -1..1 × 127
        //    NozzleAngle     byte     1   degrees, 0..255
        //    BrakeState      byte     1   0..1 × 255
        //    Flags           byte     1
        //    Timestamp       float    4
        //  Fixed payload = 64 bytes (down from ~115 with the legacy format).
        //  SpeedKIAS is NOT sent; it is reconstructed from velocity magnitude
        //  on deserialize (drives remote flap/wing-sweep animation only).
        //  AircraftType is sent on early packets and periodically thereafter
        //  (see ShouldSendAircraftType) — spawn/type-change flows carry the
        //  authoritative type in their own reliable packets.
        // ═══════════════════════════════════════════════════════════

        private const byte AircraftStateWireFlagHasType = 0x01;

        /// <summary>Minimum payload bytes for the compact AircraftState format.</summary>
        internal const int AircraftStateMinBytes = 64;

        /// <summary>Conversion for reconstructing SpeedKIAS from velocity (m/s → knots).</summary>
        internal const float MetersPerSecondToKnots = 1.9438445f;

        public static byte[] SerializeAircraftState(AircraftStatePacket state)
        {
            var w = PacketWriter.Acquire();
            WriteAircraftStateFields(w, state);
            return w.ToArray();
        }

        private static void WriteAircraftStateFields(PacketWriter w, AircraftStatePacket state)
        {
            w.Write(state.PlayerId);
            w.Write(state.SequenceNumber);

            bool hasType = !string.IsNullOrEmpty(state.AircraftType)
                && ShouldSendAircraftType(state.SequenceNumber);
            w.Write((byte)(hasType ? AircraftStateWireFlagHasType : 0));
            if (hasType)
                w.Write(state.AircraftType);

            w.Write(state.PosX);
            w.Write(state.PosY);
            w.Write(state.PosZ);
            w.Write(PackQuaternionSmallestThree(state.RotX, state.RotY, state.RotZ, state.RotW));
            w.Write(QuantizeVelocity(state.VelX));
            w.Write(QuantizeVelocity(state.VelY));
            w.Write(QuantizeVelocity(state.VelZ));
            w.Write(QuantizeAngularVelocity(state.AngVelX));
            w.Write(QuantizeAngularVelocity(state.AngVelY));
            w.Write(QuantizeAngularVelocity(state.AngVelZ));
            w.Write(QuantizeUnorm(state.Throttle));
            w.Write(QuantizeSnorm(state.Pitch));
            w.Write(QuantizeSnorm(state.Roll));
            w.Write(QuantizeSnorm(state.Yaw));
            w.Write(QuantizeNozzleAngle(state.NozzleAngle));
            w.Write(QuantizeUnorm(state.BrakeState));
            w.Write(state.Flags);
            w.Write(state.Timestamp);
        }

        /// <summary>
        /// Bandwidth optimization: the aircraft type string rides along only on
        /// the first packets after (re)connect and periodically afterwards so a
        /// late joiner that missed the reliable spawn/lobby packets still learns
        /// the type within ~1-3 s at normal send rates. Stateless by design —
        /// derived from the sequence number so serializer needs no per-peer state.
        /// </summary>
        internal static bool ShouldSendAircraftType(uint sequenceNumber)
        {
            return sequenceNumber < 20u || sequenceNumber % 64u == 0u;
        }

        public static AircraftStatePacket DeserializeAircraftState(byte[] data)
        {
            // Min: PlayerId(8) + Seq(4) + WireFlags(1) + fixed fields(51) = 64.
            // A set HasType flag adds string bytes; mid-stream truncation is
            // caught by the reader and returns default via SafeRead.
            return SafeRead(data, AircraftStateMinBytes, nameof(AircraftStatePacket), r =>
            {
                var p = new AircraftStatePacket
                {
                    PlayerId = r.ReadUInt64(),
                    SequenceNumber = r.ReadUInt32(),
                };

                byte wireFlags = r.ReadByte();
                p.AircraftType = (wireFlags & AircraftStateWireFlagHasType) != 0
                    ? r.ReadString()
                    : null;

                p.PosX = r.ReadDouble();
                p.PosY = r.ReadDouble();
                p.PosZ = r.ReadDouble();

                UnpackQuaternionSmallestThree(r.ReadUInt32(),
                    out float rotX, out float rotY, out float rotZ, out float rotW);
                p.RotX = rotX;
                p.RotY = rotY;
                p.RotZ = rotZ;
                p.RotW = rotW;

                p.VelX = DequantizeVelocity(r.ReadInt16());
                p.VelY = DequantizeVelocity(r.ReadInt16());
                p.VelZ = DequantizeVelocity(r.ReadInt16());
                p.AngVelX = DequantizeAngularVelocity(r.ReadInt16());
                p.AngVelY = DequantizeAngularVelocity(r.ReadInt16());
                p.AngVelZ = DequantizeAngularVelocity(r.ReadInt16());
                p.Throttle = DequantizeUnorm(r.ReadByte());
                p.Pitch = DequantizeSnorm(r.ReadSByte());
                p.Roll = DequantizeSnorm(r.ReadSByte());
                p.Yaw = DequantizeSnorm(r.ReadSByte());
                p.NozzleAngle = r.ReadByte();
                p.BrakeState = DequantizeUnorm(r.ReadByte());
                p.Flags = r.ReadByte();
                p.Timestamp = r.ReadSingle();

                // SpeedKIAS is no longer on the wire. Approximate with true
                // airspeed at sea level (velocity magnitude in knots) — it only
                // drives remote flap/wing-sweep/nozzle animation heuristics.
                p.SpeedKIAS = (float)Math.Sqrt(
                    (double)p.VelX * p.VelX
                    + (double)p.VelY * p.VelY
                    + (double)p.VelZ * p.VelZ) * MetersPerSecondToKnots;

                return p;
            });
        }

        // ── AircraftState quantization helpers ─────────────────────
        // Internal (not private) so unit tests can pin down round-trip
        // error bounds and clamp behavior directly.

        /// <summary>Largest possible magnitude of the 2nd-largest quaternion component (1/√2).</summary>
        internal const float QuatComponentRange = 0.70710678f;

        private const int QuatComponentMax = 511; // 10-bit signed: -511..511

        /// <summary>
        /// Smallest-three quaternion compression: normalize, drop the largest
        /// component (recoverable as √(1-a²-b²-c²) because q is unit length),
        /// canonicalize sign so the dropped component is non-negative (q ≡ -q),
        /// and store the other three as 10-bit signed values scaled by 1/√2.
        /// Layout: bits 30-31 = index of dropped component (0=x,1=y,2=z,3=w),
        /// bits 0-9/10-19/20-29 = remaining components in x,y,z,w order.
        /// Worst-case angular error ≈ 0.2°. Non-finite/zero input → identity.
        /// </summary>
        internal static uint PackQuaternionSmallestThree(float x, float y, float z, float w)
        {
            if (!IsFinite(x) || !IsFinite(y) || !IsFinite(z) || !IsFinite(w))
            {
                x = 0f; y = 0f; z = 0f; w = 1f;
            }

            double magSq = (double)x * x + (double)y * y + (double)z * z + (double)w * w;
            if (magSq < 1e-12)
            {
                x = 0f; y = 0f; z = 0f; w = 1f;
            }
            else
            {
                // Normalize in double: for very large inputs the float
                // reciprocal would be subnormal and lose precision.
                double mag = Math.Sqrt(magSq);
                x = (float)(x / mag);
                y = (float)(y / mag);
                z = (float)(z / mag);
                w = (float)(w / mag);
            }

            int largest = 0;
            float largestAbs = Math.Abs(x);
            float abs = Math.Abs(y);
            if (abs > largestAbs) { largest = 1; largestAbs = abs; }
            abs = Math.Abs(z);
            if (abs > largestAbs) { largest = 2; largestAbs = abs; }
            abs = Math.Abs(w);
            if (abs > largestAbs) { largest = 3; }

            float largestValue = largest == 0 ? x : largest == 1 ? y : largest == 2 ? z : w;
            if (largestValue < 0f)
            {
                x = -x; y = -y; z = -z; w = -w;
            }

            float a, b, c;
            switch (largest)
            {
                case 0: a = y; b = z; c = w; break;
                case 1: a = x; b = z; c = w; break;
                case 2: a = x; b = y; c = w; break;
                default: a = x; b = y; c = z; break;
            }

            return ((uint)largest << 30)
                | (QuantizeQuatComponent(c) << 20)
                | (QuantizeQuatComponent(b) << 10)
                | QuantizeQuatComponent(a);
        }

        /// <summary>Inverse of <see cref="PackQuaternionSmallestThree"/>. Always yields a unit quaternion.</summary>
        internal static void UnpackQuaternionSmallestThree(
            uint packed, out float x, out float y, out float z, out float w)
        {
            int largest = (int)(packed >> 30);
            float a = DequantizeQuatComponent(packed);
            float b = DequantizeQuatComponent(packed >> 10);
            float c = DequantizeQuatComponent(packed >> 20);

            // Adversarial/corrupt bits can make a²+b²+c² exceed 1 (each
            // component decodes to up to ~1/√2). Rescale so the result is
            // always a unit quaternion, as callers feed it straight into
            // Quaternion.Slerp/rotation assignment.
            double sumSq = (double)a * a + (double)b * b + (double)c * c;
            float d;
            if (sumSq > 1.0)
            {
                float inv = (float)(1.0 / Math.Sqrt(sumSq));
                a *= inv;
                b *= inv;
                c *= inv;
                d = 0f;
            }
            else
            {
                d = (float)Math.Sqrt(1.0 - sumSq);
            }

            switch (largest)
            {
                case 0: x = d; y = a; z = b; w = c; break;
                case 1: x = a; y = d; z = b; w = c; break;
                case 2: x = a; y = b; z = d; w = c; break;
                default: x = a; y = b; z = c; w = d; break;
            }
        }

        private static uint QuantizeQuatComponent(float v)
        {
            int q = (int)Math.Round(v / QuatComponentRange * QuatComponentMax);
            if (q < -QuatComponentMax) q = -QuatComponentMax;
            else if (q > QuatComponentMax) q = QuatComponentMax;
            return (uint)(q + QuatComponentMax); // 0..1022 in 10 bits
        }

        private static float DequantizeQuatComponent(uint bits)
        {
            return ((int)(bits & 0x3FF) - QuatComponentMax) / (float)QuatComponentMax * QuatComponentRange;
        }

        /// <summary>Velocity in m/s → 1/32 m/s fixed point (±1023.97 m/s, well past Mach 2 at sea level).</summary>
        internal static short QuantizeVelocity(float metersPerSecond)
            => QuantizeFixedPoint(metersPerSecond, 32f);

        internal static float DequantizeVelocity(short quantized) => quantized / 32f;

        /// <summary>Angular velocity in rad/s → 1/1000 rad/s fixed point (±32.767 rad/s).</summary>
        internal static short QuantizeAngularVelocity(float radiansPerSecond)
            => QuantizeFixedPoint(radiansPerSecond, 1000f);

        internal static float DequantizeAngularVelocity(short quantized) => quantized / 1000f;

        /// <summary>0..1 value → byte. NaN → 0; out-of-range values clamp.</summary>
        internal static byte QuantizeUnorm(float value)
        {
            if (float.IsNaN(value) || value <= 0f) return 0;
            if (value >= 1f) return 255;
            return (byte)Math.Round(value * 255f);
        }

        internal static float DequantizeUnorm(byte quantized) => quantized / 255f;

        /// <summary>-1..1 value → sbyte. NaN → 0; out-of-range values clamp.</summary>
        internal static sbyte QuantizeSnorm(float value)
        {
            if (float.IsNaN(value)) return 0;
            if (value <= -1f) return -127;
            if (value >= 1f) return 127;
            return (sbyte)Math.Round(value * 127f);
        }

        internal static float DequantizeSnorm(sbyte quantized) => quantized / 127f;

        /// <summary>Nozzle angle in degrees → byte (0..255°, 1° steps). NaN → 0.</summary>
        internal static byte QuantizeNozzleAngle(float degrees)
        {
            if (float.IsNaN(degrees) || degrees <= 0f) return 0;
            if (degrees >= 255f) return 255;
            return (byte)Math.Round(degrees);
        }

        private static short QuantizeFixedPoint(float value, float scale)
        {
            if (float.IsNaN(value)) return 0;
            double scaled = Math.Round((double)value * scale);
            if (scaled >= short.MaxValue) return short.MaxValue;
            if (scaled <= short.MinValue) return short.MinValue;
            return (short)scaled;
        }

        private static bool IsFinite(float value)
            => !float.IsNaN(value) && !float.IsInfinity(value);

        // ═══════════════════════════════════════════════════════════
        //  RadarLock (33)
        // ═══════════════════════════════════════════════════════════

        public static byte[] SerializeRadarLock(RadarLockPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.LockerId);
            w.Write(packet.TargetId);
            w.Write(packet.IsLocked);
            w.Write(packet.LockType);
            w.Write(packet.SessionId); w.Write(packet.MatchId); w.Write(packet.LifeId);
            w.Write(packet.TargetLifeId); w.Write(packet.Sequence); w.Write(packet.RadarActive);
            w.Write(packet.AircraftStream);
            return w.ToArray();
        }

        public static RadarLockPacket DeserializeRadarLock(byte[] data)
        {
            // The scoped packet includes its host-issued aircraft stream marker.
            return SafeRead(data, 47, nameof(RadarLockPacket), r => new RadarLockPacket
            {
                LockerId = r.ReadUInt64(),
                TargetId = r.ReadUInt64(),
                IsLocked = r.ReadBoolean(),
                LockType = r.ReadByte(),
                SessionId = r.ReadUInt64(), MatchId = r.ReadUInt32(), LifeId = r.ReadUInt32(),
                TargetLifeId = r.ReadUInt32(), Sequence = r.ReadUInt32(), RadarActive = r.ReadBoolean(),
                AircraftStream = r.ReadUInt32()
            });
        }

        // ═══════════════════════════════════════════════════════════
        //  AircraftChanged (52)
        // ═══════════════════════════════════════════════════════════

        public static byte[] SerializeAircraftChanged(AircraftChangedPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PlayerId);
            w.Write(packet.AircraftType ?? "Unknown");
            w.Write(packet.IsAlive);
            w.Write(packet.LoadoutName ?? "");
            w.Write(packet.SessionId);
            w.Write(packet.MatchId);
            w.Write(packet.LifeId);
            return w.ToArray();
        }

        public static AircraftChangedPacket DeserializeAircraftChanged(byte[] data)
        {
            // PlayerId(8) + AircraftType(1+) + IsAlive(1) + Loadout(1+) + scope/life(16)
            return SafeRead(data, 27, nameof(AircraftChangedPacket), r =>
            {
                var packet = new AircraftChangedPacket
                {
                    PlayerId = r.ReadUInt64(),
                    AircraftType = r.ReadString(),
                    IsAlive = r.ReadBoolean()
                };

                packet.LoadoutName = r.ReadString();
                packet.SessionId = r.ReadUInt64();
                packet.MatchId = r.ReadUInt32();
                packet.LifeId = r.ReadUInt32();

                return packet;
            });
        }

        // ═══════════════════════════════════════════════════════════
        //  DeathReport (57) / ScoreEvent (58)
        // ═══════════════════════════════════════════════════════════

        public static byte[] SerializeDeathReport(DeathReportPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.VictimId);
            w.Write(packet.KillerId);
            w.Write(packet.LifeId);
            w.Write(packet.WeaponName ?? "Unknown");
            w.Write(packet.Reason ?? "");
            w.Write(packet.SessionId); w.Write(packet.MatchId);
            return w.ToArray();
        }

        public static DeathReportPacket DeserializeDeathReport(byte[] data)
        {
            // VictimId(8) + KillerId(8) + LifeId(4) + string(1+) + string(1+) = 22
            return SafeRead(data, 34, nameof(DeathReportPacket), r => new DeathReportPacket
            {
                VictimId = r.ReadUInt64(),
                KillerId = r.ReadUInt64(),
                LifeId = r.ReadUInt32(),
                WeaponName = r.ReadString(),
                Reason = r.ReadString(), SessionId = r.ReadUInt64(), MatchId = r.ReadUInt32()
            });
        }

        public static byte[] SerializeScoreEvent(ScoreEventPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.VictimId);
            w.Write(packet.KillerId);
            w.Write(packet.LifeId);
            w.Write(packet.WeaponName ?? "Unknown");
            w.Write(packet.Reason ?? "");
            w.Write(packet.SessionId); w.Write(packet.MatchId);
            return w.ToArray();
        }

        public static ScoreEventPacket DeserializeScoreEvent(byte[] data)
        {
            // VictimId(8) + KillerId(8) + LifeId(4) + string(1+) + string(1+) = 22
            return SafeRead(data, 34, nameof(ScoreEventPacket), r => new ScoreEventPacket
            {
                VictimId = r.ReadUInt64(),
                KillerId = r.ReadUInt64(),
                LifeId = r.ReadUInt32(),
                WeaponName = r.ReadString(),
                Reason = r.ReadString(), SessionId = r.ReadUInt64(), MatchId = r.ReadUInt32()
            });
        }

        // ═══════════════════════════════════════════════════════════
        //  AircraftDestructionVfx (79)
        // ═══════════════════════════════════════════════════════════

        public static byte[] SerializeAircraftDestructionVfx(AircraftDestructionVfxPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.VictimId);
            w.Write(packet.PosX);
            w.Write(packet.PosY);
            w.Write(packet.PosZ);
            w.Write(packet.RotX);
            w.Write(packet.RotY);
            w.Write(packet.RotZ);
            w.Write(packet.RotW);
            w.Write(packet.DestructionReason);
            w.Write(packet.VelX);
            w.Write(packet.VelY);
            w.Write(packet.VelZ);
            w.Write(packet.SessionId); w.Write(packet.MatchId); w.Write(packet.LifeId);
            return w.ToArray();
        }

        public static AircraftDestructionVfxPacket DeserializeAircraftDestructionVfx(byte[] data)
        {
            // VictimId(8) + Pos(24) + Rot(16) + Reason(1) = 49
            return SafeRead(data, 49, nameof(AircraftDestructionVfxPacket), r =>
            {
                var packet = new AircraftDestructionVfxPacket
                {
                    VictimId = r.ReadUInt64(),
                    PosX = r.ReadDouble(),
                    PosY = r.ReadDouble(),
                    PosZ = r.ReadDouble(),
                    RotX = r.ReadSingle(),
                    RotY = r.ReadSingle(),
                    RotZ = r.ReadSingle(),
                    RotW = r.ReadSingle(),
                    DestructionReason = r.ReadByte()
                };

                if (r.Length - r.Position >= 12)
                { packet.VelX = r.ReadSingle(); packet.VelY = r.ReadSingle(); packet.VelZ = r.ReadSingle(); }
                // Legacy decodes remain useful for diagnostics; production ingress requires a nonzero scope/life.
                if (r.Length - r.Position >= 16)
                { packet.SessionId = r.ReadUInt64(); packet.MatchId = r.ReadUInt32(); packet.LifeId = r.ReadUInt32(); }

                return packet;
            });
        }

        // ═══════════════════════════════════════════════════════════
        //  Campaign PvE packets (84-91)
        // ═══════════════════════════════════════════════════════════

        public static byte[] SerializeCampaignMissionSelect(CampaignMissionSelectPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.CampaignName ?? "");
            w.Write(packet.CampaignMissionName ?? "");
            w.Write(packet.ArenaMissionName ?? "");
            w.Write(packet.MapName ?? "");
            w.Write(packet.DisplayName ?? "");
            w.Write(packet.CampaignDisplayName ?? "");
            w.Write(packet.ArenaDisplayName ?? "");
            return w.ToArray();
        }

        public static CampaignMissionSelectPacket DeserializeCampaignMissionSelect(byte[] data)
        {
            return SafeRead(data, 7, nameof(CampaignMissionSelectPacket), r => new CampaignMissionSelectPacket
            {
                CampaignName = r.ReadString(),
                CampaignMissionName = r.ReadString(),
                ArenaMissionName = r.ReadString(),
                MapName = r.ReadString(),
                DisplayName = r.ReadString(),
                CampaignDisplayName = r.ReadString(),
                ArenaDisplayName = r.ReadString()
            });
        }

        public static byte[] SerializeCampaignMissionStart(CampaignMissionStartPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.CampaignName ?? "");
            w.Write(packet.CampaignMissionName ?? "");
            w.Write(packet.ArenaMissionName ?? "");
            w.Write(packet.MapName ?? "");
            w.Write(packet.PlayerFaction ?? "");
            w.Write(packet.HomeBase ?? "");
            w.Write(packet.RecommendedAircraft ?? "");
            w.Write(packet.RecommendedLoadout ?? "");
            w.Write(packet.RecommendedAmmoBelt ?? "");
            w.Write(packet.StartTimeHours);
            w.Write(packet.TimePasses);
            w.Write(packet.CurrentTimeSeconds);
            return w.ToArray();
        }

        public static CampaignMissionStartPacket DeserializeCampaignMissionStart(byte[] data)
        {
            return SafeRead(data, 15, nameof(CampaignMissionStartPacket), r => new CampaignMissionStartPacket
            {
                CampaignName = r.ReadString(),
                CampaignMissionName = r.ReadString(),
                ArenaMissionName = r.ReadString(),
                MapName = r.ReadString(),
                PlayerFaction = r.ReadString(),
                HomeBase = r.ReadString(),
                RecommendedAircraft = r.ReadString(),
                RecommendedLoadout = r.ReadString(),
                RecommendedAmmoBelt = r.ReadString(),
                StartTimeHours = r.ReadSingle(),
                TimePasses = r.ReadBoolean(),
                CurrentTimeSeconds = r.ReadSingle()
            });
        }

        public static byte[] SerializeCampaignRuntimeSnapshot(CampaignRuntimeSnapshotPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.Sequence);
            w.Write(packet.TicketsBlue);
            w.Write(packet.TicketsRed);
            w.Write(packet.PilotsAvailable);
            w.Write(packet.IsMissionComplete);
            w.Write(packet.CompletionReason);
            w.Write(packet.CurrentTimeSeconds);

            var objectives = packet.Objectives ?? Array.Empty<CampaignObjectiveState>();
            int objectiveCount = Math.Min(objectives.Length, MaxCampaignObjectiveCount);
            w.Write(objectiveCount);
            for (int i = 0; i < objectiveCount; i++)
            {
                w.Write(objectives[i].ObjectiveName ?? "");
                w.Write(objectives[i].Completed);
                w.Write(objectives[i].Failed);
            }

            var targets = packet.StrategicTargets ?? Array.Empty<CampaignStrategicTargetState>();
            int targetCount = Math.Min(targets.Length, MaxCampaignStrategicTargetCount);
            w.Write(targetCount);
            for (int i = 0; i < targetCount; i++)
            {
                w.Write(targets[i].TargetName ?? "");
                w.Write(targets[i].FactionName ?? "");
                w.Write(targets[i].Coalition);
                w.Write(targets[i].Strength);
                w.Write(targets[i].StrengthMax);
                w.Write(targets[i].Supply);
                w.Write(targets[i].IsDisabled);
                w.Write(targets[i].IsBeingCaptured);
            }

            return w.ToArray();
        }

        public static CampaignRuntimeSnapshotPacket DeserializeCampaignRuntimeSnapshot(byte[] data)
        {
            return SafeRead(data, 26, nameof(CampaignRuntimeSnapshotPacket), r =>
            {
                var packet = new CampaignRuntimeSnapshotPacket
                {
                    Sequence = r.ReadUInt32(),
                    TicketsBlue = r.ReadInt32(),
                    TicketsRed = r.ReadInt32(),
                    PilotsAvailable = r.ReadInt32(),
                    IsMissionComplete = r.ReadBoolean(),
                    CompletionReason = r.ReadByte(),
                    CurrentTimeSeconds = r.ReadSingle()
                };

                int objectiveCount = r.ReadInt32();
                if (objectiveCount < 0 || objectiveCount > MaxCampaignObjectiveCount)
                {
                    LogWarning($"{Tag} Invalid objective count in CampaignRuntimeSnapshot: {objectiveCount}");
                    packet.Objectives = Array.Empty<CampaignObjectiveState>();
                    packet.StrategicTargets = Array.Empty<CampaignStrategicTargetState>();
                    return packet;
                }

                packet.Objectives = new CampaignObjectiveState[objectiveCount];
                for (int i = 0; i < objectiveCount; i++)
                {
                    packet.Objectives[i] = new CampaignObjectiveState
                    {
                        ObjectiveName = r.ReadString(),
                        Completed = r.ReadBoolean(),
                        Failed = r.ReadBoolean()
                    };
                }

                int targetCount = r.ReadInt32();
                if (targetCount < 0 || targetCount > MaxCampaignStrategicTargetCount)
                {
                    LogWarning($"{Tag} Invalid target count in CampaignRuntimeSnapshot: {targetCount}");
                    packet.StrategicTargets = Array.Empty<CampaignStrategicTargetState>();
                    return packet;
                }

                packet.StrategicTargets = new CampaignStrategicTargetState[targetCount];
                for (int i = 0; i < targetCount; i++)
                {
                    packet.StrategicTargets[i] = new CampaignStrategicTargetState
                    {
                        TargetName = r.ReadString(),
                        FactionName = r.ReadString(),
                        Coalition = r.ReadByte(),
                        Strength = r.ReadSingle(),
                        StrengthMax = r.ReadSingle(),
                        Supply = r.ReadInt32(),
                        IsDisabled = r.ReadBoolean(),
                        IsBeingCaptured = r.ReadBoolean()
                    };
                }

                return packet;
            });
        }

        public static byte[] SerializeCampaignObjectiveEvent(CampaignObjectiveEventPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.ObjectiveName ?? "");
            w.Write(packet.DisplayName ?? "");
            w.Write(packet.Completed);
            w.Write(packet.Failed);
            w.Write(packet.IsPrimary);
            return w.ToArray();
        }

        public static CampaignObjectiveEventPacket DeserializeCampaignObjectiveEvent(byte[] data)
        {
            return SafeRead(data, 5, nameof(CampaignObjectiveEventPacket), r => new CampaignObjectiveEventPacket
            {
                ObjectiveName = r.ReadString(),
                DisplayName = r.ReadString(),
                Completed = r.ReadBoolean(),
                Failed = r.ReadBoolean(),
                IsPrimary = r.ReadBoolean()
            });
        }

        public static byte[] SerializeCampaignAttritionEvent(CampaignAttritionEventPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.Coalition);
            w.Write(packet.Damage);
            w.Write(packet.CurrentTickets);
            w.Write(packet.MaxTickets);
            return w.ToArray();
        }

        public static CampaignAttritionEventPacket DeserializeCampaignAttritionEvent(byte[] data)
        {
            return SafeRead(data, 13, nameof(CampaignAttritionEventPacket), r => new CampaignAttritionEventPacket
            {
                Coalition = r.ReadByte(),
                Damage = r.ReadInt32(),
                CurrentTickets = r.ReadInt32(),
                MaxTickets = r.ReadInt32()
            });
        }

        public static byte[] SerializeCampaignStrategicTargetEvent(CampaignStrategicTargetEventPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.TargetName ?? "");
            w.Write(packet.DisplayName ?? "");
            w.Write(packet.FactionName ?? "");
            w.Write(packet.Coalition);
            w.Write(packet.EventType);
            w.Write(packet.Strength);
            w.Write(packet.StrengthMax);
            w.Write(packet.Supply);
            w.Write(packet.IsDisabled);
            w.Write(packet.IsBeingCaptured);
            return w.ToArray();
        }

        public static CampaignStrategicTargetEventPacket DeserializeCampaignStrategicTargetEvent(byte[] data)
        {
            return SafeRead(data, 19, nameof(CampaignStrategicTargetEventPacket), r => new CampaignStrategicTargetEventPacket
            {
                TargetName = r.ReadString(),
                DisplayName = r.ReadString(),
                FactionName = r.ReadString(),
                Coalition = r.ReadByte(),
                EventType = r.ReadByte(),
                Strength = r.ReadSingle(),
                StrengthMax = r.ReadSingle(),
                Supply = r.ReadInt32(),
                IsDisabled = r.ReadBoolean(),
                IsBeingCaptured = r.ReadBoolean()
            });
        }

        public static byte[] SerializeCampaignMissionComplete(CampaignMissionCompletePacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.Success);
            w.Write(packet.Reason);
            w.Write(packet.TicketsBlue);
            w.Write(packet.TicketsRed);
            w.Write(packet.PilotsAvailable);
            return w.ToArray();
        }

        public static CampaignMissionCompletePacket DeserializeCampaignMissionComplete(byte[] data)
        {
            return SafeRead(data, 14, nameof(CampaignMissionCompletePacket), r => new CampaignMissionCompletePacket
            {
                Success = r.ReadBoolean(),
                Reason = r.ReadByte(),
                TicketsBlue = r.ReadInt32(),
                TicketsRed = r.ReadInt32(),
                PilotsAvailable = r.ReadInt32()
            });
        }

        public static byte[] SerializeCampaignEntityState(CampaignEntityStatePacket packet)
        {
            var w = PacketWriter.Acquire();
            WriteCampaignEntityStateFields(w, packet);
            return w.ToArray();
        }

        private static void WriteCampaignEntityStateFields(PacketWriter w, CampaignEntityStatePacket packet)
        {
            w.Write(packet.EntityId);
            w.Write(packet.EntityType);
            w.Write(packet.SequenceNumber);
            w.Write(packet.DataName ?? "");
            w.Write(packet.FactionName ?? "");
            w.Write(packet.Coalition);
            w.Write(packet.PosX);
            w.Write(packet.PosY);
            w.Write(packet.PosZ);
            w.Write(packet.RotX);
            w.Write(packet.RotY);
            w.Write(packet.RotZ);
            w.Write(packet.RotW);
            w.Write(packet.VelX);
            w.Write(packet.VelY);
            w.Write(packet.VelZ);
            w.Write(packet.AngVelX);
            w.Write(packet.AngVelY);
            w.Write(packet.AngVelZ);
            w.Write(packet.Flags);
            w.Write(packet.Timestamp);
            w.Write(packet.IsAlive);
            w.Write(packet.Destroyed);

            int turretCount = packet.Turrets?.Length ?? 0;
            if (turretCount > byte.MaxValue) turretCount = byte.MaxValue;
            w.Write((byte)turretCount);
            for (int i = 0; i < turretCount; i++)
            {
                var turret = packet.Turrets[i];
                w.Write(turret.Flags);
                if ((turret.Flags & TurretAimState.FlagLauncherState) != 0)
                    w.Write(turret.LauncherMissiles);
                if ((turret.Flags & TurretAimState.FlagRadarState) != 0)
                {
                    w.Write(turret.RadarActive);
                    w.Write(turret.RadarTargetId);
                }
                if (!turret.IsEngaged)
                    continue;
                w.Write(turret.AimOffsetX);
                w.Write(turret.AimOffsetY);
                w.Write(turret.AimOffsetZ);
                w.Write(turret.AimVelX);
                w.Write(turret.AimVelY);
                w.Write(turret.AimVelZ);
            }
            if (packet.EntityType == CampaignEntityStatePacket.EntityTypeAircraft)
            {
                if ((packet.Flags & CampaignEntityStatePacket.AircraftFlagRadarState) != 0 && packet.RadarTargetId != 0)
                    w.Write(packet.RadarTargetId);
            }
            else if (!string.IsNullOrEmpty(packet.AirDefenseFormation))
            {
                w.Write(packet.AirDefenseFormation);
            }
        }

        public static CampaignEntityStatePacket DeserializeCampaignEntityState(byte[] data)
        {
            return SafeRead(data, 75, nameof(CampaignEntityStatePacket), r =>
            {
                uint entityId = r.ReadUInt32();
                byte entityType = r.ReadByte();
                uint seq = r.ReadUInt32();
                string dataName = r.ReadString();
                string factionName = r.ReadString();
                byte coalition = r.ReadByte();
                double posX = r.ReadDouble();
                double posY = r.ReadDouble();
                double posZ = r.ReadDouble();
                float rotX = r.ReadSingle();
                float rotY = r.ReadSingle();
                float rotZ = r.ReadSingle();
                float rotW = r.ReadSingle();
                float velX = r.ReadSingle();
                float velY = r.ReadSingle();
                float velZ = r.ReadSingle();
                float angVelX = r.ReadSingle();
                float angVelY = r.ReadSingle();
                float angVelZ = r.ReadSingle();
                byte flags = r.ReadByte();
                float timestamp = r.ReadSingle();
                bool isAlive = r.ReadBoolean();
                bool destroyed = r.ReadBoolean();
                var turrets = ReadTurretAimStates(r);
                string airDefenseFormation = entityType == CampaignEntityStatePacket.EntityTypeVehicle
                    ? ReadOptionalString(r) : "";
                ulong radarTargetId = entityType == CampaignEntityStatePacket.EntityTypeAircraft
                    && (flags & CampaignEntityStatePacket.AircraftFlagRadarState) != 0
                    && r.Position + 8 <= r.Length
                    ? r.ReadUInt64() : 0;

                return new CampaignEntityStatePacket
                {
                    EntityId = entityId,
                    EntityType = entityType,
                    SequenceNumber = seq,
                    DataName = dataName,
                    FactionName = factionName,
                    Coalition = coalition,
                    PosX = posX,
                    PosY = posY,
                    PosZ = posZ,
                    RotX = rotX,
                    RotY = rotY,
                    RotZ = rotZ,
                    RotW = rotW,
                    VelX = velX,
                    VelY = velY,
                    VelZ = velZ,
                    AngVelX = angVelX,
                    AngVelY = angVelY,
                    AngVelZ = angVelZ,
                    Flags = flags,
                    Timestamp = timestamp,
                    IsAlive = isAlive,
                    Destroyed = destroyed,
                    Turrets = turrets,
                    AirDefenseFormation = airDefenseFormation,
                    RadarTargetId = radarTargetId
                };
            });
        }

        private static TurretAimState[] ReadTurretAimStates(PacketReader r)
        {
            // Trailing block added in 0.4.0; tolerate older packets without it.
            if (r.Position >= r.Length)
                return null;

            int count = r.ReadByte();
            if (count == 0)
                return null;

            var turrets = new TurretAimState[count];
            for (int i = 0; i < count; i++)
            {
                var turret = new TurretAimState { Flags = r.ReadByte() };
                if ((turret.Flags & TurretAimState.FlagLauncherState) != 0)
                    turret.LauncherMissiles = r.ReadUInt16();
                if ((turret.Flags & TurretAimState.FlagRadarState) != 0)
                {
                    turret.RadarActive = r.ReadBoolean();
                    turret.RadarTargetId = r.ReadUInt64();
                }
                if (turret.IsEngaged)
                {
                    turret.AimOffsetX = r.ReadSingle();
                    turret.AimOffsetY = r.ReadSingle();
                    turret.AimOffsetZ = r.ReadSingle();
                    turret.AimVelX = r.ReadSingle();
                    turret.AimVelY = r.ReadSingle();
                    turret.AimVelZ = r.ReadSingle();
                }
                turrets[i] = turret;
            }
            return turrets;
        }

        // ═══════════════════════════════════════════════════════════
        //  Lobby Packets
        // ═══════════════════════════════════════════════════════════

        public static byte[] SerializeLobbyState(LobbyStatePacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.HostName ?? "Host");
            w.Write(packet.MapName ?? "");
            w.Write((byte)packet.SpawnType);
            w.Write(packet.GameStarted);
            w.Write(packet.GameLoading);
            w.Write(packet.AircraftCollisionsEnabled);
            w.Write((byte)packet.TimeOfDay);

            int playerCount = packet.Players?.Length ?? 0;
            w.Write(playerCount);

            if (packet.Players != null)
            {
                foreach (var player in packet.Players)
                {
                    w.Write(player.PeerId);
                    w.Write(player.PlayerName ?? "Player");
                    w.Write(player.SelectedAirfield ?? "");
                    w.Write(player.SelectedAircraft ?? "");
                    w.Write(player.IsReady);
                    w.Write(player.IsLoaded);
                    w.Write(player.IsHost);
                }

                // Appended after the legacy roster fields so older builds can ignore it.
                foreach (var player in packet.Players)
                {
                    w.Write(player.SelectedLoadout ?? "");
                }

                foreach (var player in packet.Players)
                {
                    w.Write((byte)player.Team);
                }
            }

            w.Write((byte)packet.GameMode);
            w.Write(packet.MaxPlayersTotal);
            w.Write(packet.TeamCount);
            w.Write(packet.Revision);

            // Player mod verification state (appended after Revision for backward compat).
            w.Write(playerCount);
            if (packet.Players != null)
            {
                foreach (var player in packet.Players)
                {
                    w.Write(player.IsModsVerified);
                    w.Write(player.IsModSyncing);
                }
            }

            // Campaign PvE selection metadata. Appended last so older lobby
            // state sections keep their offsets.
            w.Write(packet.CampaignName ?? "");
            w.Write(packet.CampaignMissionName ?? "");
            w.Write(packet.ArenaMissionName ?? "");
            w.Write(packet.CampaignDisplayName ?? "");
            w.Write(packet.CampaignMissionDisplayName ?? "");
            w.Write(packet.ArenaMissionDisplayName ?? "");
            w.Write(packet.CampaignAllowCustomLoadouts);
            w.Write(packet.CampaignRespawnEnabled);
            w.Write(packet.AllowMidSessionJoin); w.Write(packet.ActiveMatch);
            if (packet.Players != null) foreach (var player in packet.Players)
            {
                w.Write(player.IsConnected); w.Write(player.IsJoiningMission);
                w.Write(player.LifeId); w.Write(player.LoadoutEpoch); w.Write(player.ParticipatedMatch);
                w.Write(player.IsAlive); w.Write(player.IsAwaitingRespawn);
                w.Write(player.Kills); w.Write(player.Deaths); w.Write(player.Assists);
            }
            if (packet.Players != null)
            {
                foreach (var player in packet.Players)
                    w.Write(player.Points);
            }

            return w.ToArray();
        }

        public static LobbyStatePacket DeserializeLobbyState(byte[] data)
        {
            // Minimum: str(1) + str(1) + SpawnType(1) + bools(3) + TimeOfDay(1) + count(4) = 11
            return SafeRead(data, 11, nameof(LobbyStatePacket), r =>
            {
                var packet = new LobbyStatePacket
                {
                    HostName = r.ReadString(),
                    MapName = r.ReadString(),
                    SpawnType = (LobbySpawnType)r.ReadByte(),
                    GameStarted = r.ReadBoolean(),
                    GameLoading = r.ReadBoolean(),
                    AircraftCollisionsEnabled = r.ReadBoolean(),
                    TimeOfDay = (TimeOfDay)r.ReadByte()
                };

                int playerCount = r.ReadInt32();
                if (playerCount < 0 || playerCount > MaxPlayerCount)
                {
                    LogWarning($"{Tag} Invalid player count in LobbyState: {playerCount}");
                    packet.Players = Array.Empty<LobbyPlayerInfo>();
                    return packet;
                }

                packet.Players = new LobbyPlayerInfo[playerCount];
                for (int i = 0; i < playerCount; i++)
                {
                    packet.Players[i] = new LobbyPlayerInfo
                    {
                        PeerId = r.ReadUInt64(),
                        PlayerName = r.ReadString(),
                        SelectedAirfield = r.ReadString(),
                        SelectedAircraft = r.ReadString(),
                        IsReady = r.ReadBoolean(),
                        IsLoaded = r.ReadBoolean(),
                        IsHost = r.ReadBoolean()
                    };
                }

                // Loadouts were added after the legacy player array. If absent, keep defaults.
                for (int i = 0; i < playerCount && r.Position < r.Length; i++)
                {
                    string loadout = r.ReadString();
                    packet.Players[i].SelectedLoadout = string.IsNullOrEmpty(loadout) ? null : loadout;
                }

                for (int i = 0; i < playerCount && r.Position < r.Length; i++)
                {
                    packet.Players[i].Team = (MultiplayerTeam)r.ReadByte();
                }

                if (r.Position < r.Length)
                    packet.GameMode = (MultiplayerGameMode)r.ReadByte();
                if (r.Position + sizeof(int) <= r.Length)
                    packet.MaxPlayersTotal = r.ReadInt32();
                if (r.Position + sizeof(int) <= r.Length)
                    packet.TeamCount = r.ReadInt32();
                if (r.Position + sizeof(uint) <= r.Length)
                    packet.Revision = r.ReadUInt32();

                // Mod verification state (appended after Revision). Builds before 0.3.0
                // wrote raw bool pairs; 0.3.0 writes a count before those pairs.
                long remaining = r.Length - r.Position;
                if (remaining == playerCount * 2L)
                {
                    for (int i = 0; i < playerCount; i++)
                    {
                        packet.Players[i].IsModsVerified = r.ReadBoolean();
                        packet.Players[i].IsModSyncing = r.ReadBoolean();
                        packet.Players[i].HasModCompatibilityState = true;
                    }
                }
                else if (remaining >= sizeof(int))
                {
                    // Consume ALL vPlayerCount pairs even if it disagrees with
                    // playerCount — surplus pairs left unread would misalign the
                    // campaign fields that follow.
                    int vPlayerCount = r.ReadInt32();
                    for (int i = 0; i < vPlayerCount; i++)
                    {
                        if (r.Position + 2 > r.Length)
                            break;
                        bool isVerified = r.ReadBoolean();
                        bool isSyncing = r.ReadBoolean();
                        if (i < playerCount)
                        {
                            packet.Players[i].IsModsVerified = isVerified;
                            packet.Players[i].IsModSyncing = isSyncing;
                            packet.Players[i].HasModCompatibilityState = true;
                        }
                    }
                }

                if (r.Position < r.Length)
                    packet.CampaignName = r.ReadString();
                if (r.Position < r.Length)
                    packet.CampaignMissionName = r.ReadString();
                if (r.Position < r.Length)
                    packet.ArenaMissionName = r.ReadString();
                if (r.Position < r.Length)
                    packet.CampaignDisplayName = r.ReadString();
                if (r.Position < r.Length)
                    packet.CampaignMissionDisplayName = r.ReadString();
                if (r.Position < r.Length)
                    packet.ArenaMissionDisplayName = r.ReadString();
                if (r.Position < r.Length)
                    packet.CampaignAllowCustomLoadouts = r.ReadBoolean();
                if (r.Position < r.Length)
                    packet.CampaignRespawnEnabled = r.ReadBoolean();
                if (r.Position < r.Length)
                {
                    packet.AllowMidSessionJoin = r.ReadBoolean(); packet.ActiveMatch = r.ReadUInt32();
                    foreach (var player in packet.Players)
                    {
                        player.IsConnected = r.ReadBoolean(); player.IsJoiningMission = r.ReadBoolean();
                        player.LifeId = r.ReadUInt32(); player.LoadoutEpoch = r.ReadUInt32(); player.ParticipatedMatch = r.ReadUInt32();
                        player.IsAlive = r.ReadBoolean(); player.IsAwaitingRespawn = r.ReadBoolean();
                        player.Kills = r.ReadInt32(); player.Deaths = r.ReadInt32(); player.Assists = r.ReadInt32();
                        player.HasSessionState = true;
                    }
                    if (r.Position < r.Length)
                    {
                        foreach (var player in packet.Players)
                        {
                            if (r.Position + 4 <= r.Length)
                                player.Points = r.ReadInt32();
                        }
                    }
                }

                return packet;
            });
        }

        public static byte[] SerializeLobbyPlayerJoined(LobbyPlayerJoinedPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write(packet.PlayerName ?? "Player");
            return w.ToArray();
        }

        public static LobbyPlayerJoinedPacket DeserializeLobbyPlayerJoined(byte[] data)
        {
            // PeerId(8) + str(1+) = 9
            return SafeRead(data, 9, nameof(LobbyPlayerJoinedPacket), r => new LobbyPlayerJoinedPacket
            {
                PeerId = r.ReadUInt64(),
                PlayerName = r.ReadString()
            });
        }

        public static byte[] SerializeLobbyPlayerLeft(LobbyPlayerLeftPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            return w.ToArray();
        }

        public static LobbyPlayerLeftPacket DeserializeLobbyPlayerLeft(byte[] data)
        {
            // PeerId(8) = 8
            return SafeRead(data, 8, nameof(LobbyPlayerLeftPacket), r => new LobbyPlayerLeftPacket
            {
                PeerId = r.ReadUInt64()
            });
        }

        public static byte[] SerializeLobbyPlayerReady(LobbyPlayerReadyPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write(packet.IsReady);
            return w.ToArray();
        }

        public static LobbyPlayerReadyPacket DeserializeLobbyPlayerReady(byte[] data)
        {
            // PeerId(8) + IsReady(1) = 9
            return SafeRead(data, 9, nameof(LobbyPlayerReadyPacket), r => new LobbyPlayerReadyPacket
            {
                PeerId = r.ReadUInt64(),
                IsReady = r.ReadBoolean()
            });
        }

        public static byte[] SerializeLobbyTeamSelect(LobbyTeamSelectPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write((byte)packet.Team);
            return w.ToArray();
        }

        public static LobbyTeamSelectPacket DeserializeLobbyTeamSelect(byte[] data)
        {
            // PeerId(8) + Team(1) = 9
            return SafeRead(data, 9, nameof(LobbyTeamSelectPacket), r => new LobbyTeamSelectPacket
            {
                PeerId = r.ReadUInt64(),
                Team = (MultiplayerTeam)r.ReadByte()
            });
        }

        public static byte[] SerializeLobbyAirfieldSelect(LobbyAirfieldSelectPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write(packet.AirfieldName ?? "");
            return w.ToArray();
        }

        public static LobbyAirfieldSelectPacket DeserializeLobbyAirfieldSelect(byte[] data)
        {
            // PeerId(8) + str(1+) = 9
            return SafeRead(data, 9, nameof(LobbyAirfieldSelectPacket), r => new LobbyAirfieldSelectPacket
            {
                PeerId = r.ReadUInt64(),
                AirfieldName = r.ReadString()
            });
        }

        public static byte[] SerializeLobbyAircraftSelect(LobbyAircraftSelectPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write(packet.AircraftName ?? "");
            return w.ToArray();
        }

        public static LobbyAircraftSelectPacket DeserializeLobbyAircraftSelect(byte[] data)
        {
            // PeerId(8) + str(1+) = 9
            return SafeRead(data, 9, nameof(LobbyAircraftSelectPacket), r => new LobbyAircraftSelectPacket
            {
                PeerId = r.ReadUInt64(),
                AircraftName = r.ReadString()
            });
        }

        public static byte[] SerializeLobbyLoadoutSelect(LobbyLoadoutSelectPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write(packet.LoadoutName ?? "");
            return w.ToArray();
        }

        public static LobbyLoadoutSelectPacket DeserializeLobbyLoadoutSelect(byte[] data)
        {
            // PeerId(8) + str(1+) = 9
            return SafeRead(data, 9, nameof(LobbyLoadoutSelectPacket), r => new LobbyLoadoutSelectPacket
            {
                PeerId = r.ReadUInt64(),
                LoadoutName = r.ReadString()
            });
        }

        public static byte[] SerializeLobbySpawnSettings(LobbySpawnSettingsPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write((byte)packet.SpawnType);
            w.Write(packet.MapName ?? "");
            return w.ToArray();
        }

        public static LobbySpawnSettingsPacket DeserializeLobbySpawnSettings(byte[] data)
        {
            // SpawnType(1) + str(1+) = 2
            return SafeRead(data, 2, nameof(LobbySpawnSettingsPacket), r => new LobbySpawnSettingsPacket
            {
                SpawnType = (LobbySpawnType)r.ReadByte(),
                MapName = r.ReadString()
            });
        }

        public static byte[] SerializeLobbyStartGame(LobbyStartGamePacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.MapName ?? "");
            w.Write((byte)packet.SpawnType);
            w.Write((byte)packet.TimeOfDay);
            w.Write((byte)packet.GameMode);
            w.Write(packet.CampaignName ?? "");
            w.Write(packet.CampaignMissionName ?? "");
            w.Write(packet.ArenaMissionName ?? "");
            w.Write(packet.MatchId);
            return w.ToArray();
        }

        public static LobbyStartGamePacket DeserializeLobbyStartGame(byte[] data)
        {
            // Revision /3 requires the match ID and all selection fields.
            return SafeRead(data, 11, nameof(LobbyStartGamePacket), r =>
            {
                var packet = new LobbyStartGamePacket
                {
                    MapName = r.ReadString(),
                    SpawnType = (LobbySpawnType)r.ReadByte(),
                    TimeOfDay = (TimeOfDay)r.ReadByte()
                };
                packet.GameMode = (MultiplayerGameMode)r.ReadByte();
                packet.CampaignName = r.ReadString();
                packet.CampaignMissionName = r.ReadString();
                packet.ArenaMissionName = r.ReadString();
                packet.MatchId = r.ReadUInt32();
                return packet;
            });
        }

        public static byte[] SerializeLobbyLoadingComplete(LobbyLoadingCompletePacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write(packet.MatchId);
            return w.ToArray();
        }

        public static LobbyLoadingCompletePacket DeserializeLobbyLoadingComplete(byte[] data)
        {
            // PeerId(8) + MatchId(4)
            return SafeRead(data, 12, nameof(LobbyLoadingCompletePacket), r => new LobbyLoadingCompletePacket
            {
                PeerId = r.ReadUInt64(), MatchId = r.ReadUInt32()
            });
        }

        public static byte[] SerializeLobbySpawnPlayers(LobbySpawnPlayersPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.Timestamp);
            w.Write(packet.MatchId);
            var lives = packet.Lives ?? Array.Empty<PlayerLifeAssignment>();
            if (lives.Length > MaxPlayerCount) throw new ArgumentException("Too many player lives");
            w.Write((byte)lives.Length);
            foreach (var life in lives) { w.Write(life.PeerId); w.Write(life.LifeId); }
            return w.ToArray();
        }

        public static LobbySpawnPlayersPacket DeserializeLobbySpawnPlayers(byte[] data)
        {
            return SafeRead(data, 9, nameof(LobbySpawnPlayersPacket), r =>
            {
                var packet = new LobbySpawnPlayersPacket { Timestamp = r.ReadSingle(), MatchId = r.ReadUInt32() };
                int count = r.ReadByte();
                if (count > MaxPlayerCount) throw new InvalidDataException("Too many player lives");
                packet.Lives = new PlayerLifeAssignment[count];
                for (int i = 0; i < count; i++)
                    packet.Lives[i] = new PlayerLifeAssignment { PeerId = r.ReadUInt64(), LifeId = r.ReadUInt32() };
                return packet;
            });
        }

        public static byte[] SerializeLobbyReturnToLobby(uint matchId)
        {
            var writer = PacketWriter.Acquire();
            writer.Write(matchId);
            return writer.ToArray();
        }

        public static uint DeserializeLobbyReturnToLobby(byte[] data)
            => SafeRead(data, 4, nameof(PacketType.LobbyReturnToLobby), reader => reader.ReadUInt32());

        public static byte[] SerializeLobbyRespawnRequest(LobbyRespawnRequestPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write(packet.SessionId); w.Write(packet.MatchId); w.Write(packet.LifeId);
            return w.ToArray();
        }

        public static LobbyRespawnRequestPacket DeserializeLobbyRespawnRequest(byte[] data)
        {
            // PeerId(8) = 8
            return SafeRead(data, 24, nameof(LobbyRespawnRequestPacket), r => new LobbyRespawnRequestPacket
            {
                PeerId = r.ReadUInt64(), SessionId = r.ReadUInt64(), MatchId = r.ReadUInt32(), LifeId = r.ReadUInt32()
            });
        }

        public static byte[] SerializeRespawnDenied(RespawnDeniedPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write(packet.Reason ?? "");
            w.Write(packet.SessionId); w.Write(packet.MatchId); w.Write(packet.LifeId);
            return w.ToArray();
        }

        public static RespawnDeniedPacket DeserializeRespawnDenied(byte[] data)
        {
            // PeerId(8) + str(1+) = 9
            return SafeRead(data, 25, nameof(RespawnDeniedPacket), r => new RespawnDeniedPacket
            {
                PeerId = r.ReadUInt64(),
                Reason = r.ReadString(), SessionId = r.ReadUInt64(), MatchId = r.ReadUInt32(), LifeId = r.ReadUInt32()
            });
        }

        public static byte[] SerializeLobbyWelcome(LobbyWelcomePacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.AssignedPeerId);
            w.Write(packet.HostName ?? "Host");
            w.Write(packet.SessionId);
            w.Write(packet.Attempt ?? ""); w.Write(packet.ResumeToken ?? ""); w.Write(packet.Returning);
            return w.ToArray();
        }

        public static LobbyWelcomePacket DeserializeLobbyWelcome(byte[] data)
        {
            // AssignedPeerId(8) + HostName(1+) + SessionId(8)
            return SafeRead(data, 17, nameof(LobbyWelcomePacket), r => new LobbyWelcomePacket
            {
                AssignedPeerId = r.ReadUInt64(),
                HostName = r.ReadString(),
                SessionId = r.ReadUInt64(),
                Attempt = r.ReadString(), ResumeToken = r.ReadString(), Returning = r.ReadBoolean()
            });
        }

        // ═══════════════════════════════════════════════════════════
        //  Mod Compatibility Packets
        // ═══════════════════════════════════════════════════════════

        public static byte[] SerializeModManifest(ModManifestPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write(packet.ManifestData?.Length ?? 0);
            if (packet.ManifestData != null && packet.ManifestData.Length > 0)
            {
                w.Write(packet.ManifestData);
            }
            w.Write(packet.ModVersion ?? "");
            return w.ToArray();
        }

        public static ModManifestPacket DeserializeModManifest(byte[] data)
        {
            // PeerId(8) + length(4) = 12
            return SafeRead(data, 12, nameof(ModManifestPacket), r =>
            {
                var packet = new ModManifestPacket
                {
                    PeerId = r.ReadUInt64()
                };

                int length = r.ReadInt32();
                if (length < 0 || length > MaxManifestBytes)
                {
                    LogWarning($"{Tag} Invalid manifest length: {length}");
                    return packet;
                }

                if (length > 0)
                {
                    packet.ManifestData = r.ReadBytes(length);
                }

                packet.ModVersion = ReadOptionalString(r);

                return packet;
            });
        }

        public static byte[] SerializeModCompatibilityResult(ModCompatibilityResultPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write(packet.IsCompatible);
            w.Write(packet.RejectionReason ?? "");
            w.Write(packet.HostModVersion ?? "");
            w.Write(packet.HostManifestData?.Length ?? 0);
            if (packet.HostManifestData != null && packet.HostManifestData.Length > 0)
                w.Write(packet.HostManifestData);
            return w.ToArray();
        }

        public static ModCompatibilityResultPacket DeserializeModCompatibilityResult(byte[] data)
        {
            // PeerId(8) + IsCompatible(1) + str(1+) = 10
            return SafeRead(data, 10, nameof(ModCompatibilityResultPacket), r =>
            {
                var packet = new ModCompatibilityResultPacket
                {
                    PeerId = r.ReadUInt64(),
                    IsCompatible = r.ReadBoolean(),
                    RejectionReason = r.ReadString()
                };

                packet.HostModVersion = ReadOptionalString(r);
                if (r.Position + sizeof(int) <= r.Length)
                {
                    int length = r.ReadInt32();
                    if (length < 0 || length > MaxManifestBytes)
                    {
                        LogWarning($"{Tag} Invalid host manifest length: {length}");
                        return packet;
                    }

                    if (length > 0)
                        packet.HostManifestData = r.ReadBytes(length);
                }
                return packet;
            });
        }

        public static byte[] SerializeModSyncRequest(ModSyncRequestPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write(packet.HostManifestHash ?? "");
            return w.ToArray();
        }

        public static ModSyncRequestPacket DeserializeModSyncRequest(byte[] data)
        {
            // PeerId(8) + string(1+) = 9
            return SafeRead(data, 9, nameof(ModSyncRequestPacket), r => new ModSyncRequestPacket
            {
                PeerId = r.ReadUInt64(),
                HostManifestHash = r.ReadString()
            });
        }

        public static byte[] SerializeModSyncChunk(ModSyncChunkPacket packet)
        {
            var w = PacketWriter.Acquire();
            w.Write(packet.PeerId);
            w.Write(packet.TransferId);
            w.Write(packet.ChunkIndex);
            w.Write(packet.ChunkCount);
            w.Write(packet.TotalBytes);
            w.Write(packet.ChunkData?.Length ?? 0);
            if (packet.ChunkData != null && packet.ChunkData.Length > 0)
                w.Write(packet.ChunkData);
            return w.ToArray();
        }

        public static ModSyncChunkPacket DeserializeModSyncChunk(byte[] data)
        {
            // PeerId(8) + transfer(4) + index(4) + count(4) + total(4) + len(4) = 28
            return SafeRead(data, 28, nameof(ModSyncChunkPacket), r =>
            {
                var packet = new ModSyncChunkPacket
                {
                    PeerId = r.ReadUInt64(),
                    TransferId = r.ReadUInt32(),
                    ChunkIndex = r.ReadInt32(),
                    ChunkCount = r.ReadInt32(),
                    TotalBytes = r.ReadInt32()
                };

                int length = r.ReadInt32();
                if (length < 0 || length > MaxModSyncChunkBytes)
                {
                    LogWarning($"{Tag} Invalid mod sync chunk length: {length}");
                    return packet;
                }

                if (length > 0)
                    packet.ChunkData = r.ReadBytes(length);

                return packet;
            });
        }

        private static string ReadOptionalString(PacketReader r)
        {
            if (r == null || r.Position >= r.Length)
                return "";

            try
            {
                return r.ReadString() ?? "";
            }
            catch (EndOfStreamException)
            {
                return "";
            }
            catch (IOException)
            {
                return "";
            }
        }
    }
}
