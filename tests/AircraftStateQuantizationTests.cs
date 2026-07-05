using System;
using NUnit.Framework;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    /// <summary>
    /// Pins down the error bounds and clamp/sanitize behavior of the compact
    /// AircraftState quantization helpers (PERFORMANCE_PLAN Phase 4.1/4.2).
    /// Field order/width on the wire is covered by PacketSerializerByteCompatTests.
    /// </summary>
    [TestFixture]
    public class AircraftStateQuantizationTests
    {
        // ═══════════════════════════════════════════════════════════
        //  Smallest-three quaternion packing
        // ═══════════════════════════════════════════════════════════

        // 10-bit signed components scaled by 1/√2 → worst-case per-component
        // step ≈ 0.7071/511 ≈ 0.00138; allow half a step plus float noise.
        private const float QuatTolerance = 0.0008f;

        private static readonly float[][] QuaternionCases =
        {
            new[] { 0f, 0f, 0f, 1f },                       // identity
            new[] { 1f, 0f, 0f, 0f },                       // 180° about X
            new[] { 0.5f, 0.5f, 0.5f, 0.5f },               // all equal (tie on largest)
            new[] { 0.7071068f, 0.7071068f, 0f, 0f },       // two-component tie
            new[] { 0.1f, 0.2f, 0.3f, 0.9273618f },         // generic attitude
            new[] { -0.1f, 0.2f, -0.3f, -0.9273618f },      // negative largest → sign flip
            new[] { 0.7071068f, 0f, 0f, -0.7071068f },      // largest is negative w
            new[] { 0.0001f, 0.0001f, 0.0001f, 0.99999999f } // near identity
        };

        [Test]
        public void PackQuaternion_Roundtrip_WithinQuantizationError(
            [ValueSource(nameof(QuaternionCases))] float[] q)
        {
            uint packed = PacketSerializer.PackQuaternionSmallestThree(q[0], q[1], q[2], q[3]);
            PacketSerializer.UnpackQuaternionSmallestThree(
                packed, out float x, out float y, out float z, out float w);

            // q and -q represent the same rotation; compare via |dot| ≈ 1.
            double dot = (double)q[0] * x + (double)q[1] * y + (double)q[2] * z + (double)q[3] * w;
            double mag = Math.Sqrt(
                (double)q[0] * q[0] + (double)q[1] * q[1]
                + (double)q[2] * q[2] + (double)q[3] * q[3]);
            Assert.That(Math.Abs(dot / mag), Is.GreaterThan(0.999998),
                $"rotation drifted: packed={packed:X8} → ({x}, {y}, {z}, {w})");
        }

        [Test]
        public void PackQuaternion_RandomUnitQuaternions_StayWithinErrorBound()
        {
            var rng = new Random(12345);
            for (int i = 0; i < 1000; i++)
            {
                // Marsaglia-style uniform unit quaternion.
                double u1 = rng.NextDouble(), u2 = rng.NextDouble(), u3 = rng.NextDouble();
                float qx = (float)(Math.Sqrt(1 - u1) * Math.Sin(2 * Math.PI * u2));
                float qy = (float)(Math.Sqrt(1 - u1) * Math.Cos(2 * Math.PI * u2));
                float qz = (float)(Math.Sqrt(u1) * Math.Sin(2 * Math.PI * u3));
                float qw = (float)(Math.Sqrt(u1) * Math.Cos(2 * Math.PI * u3));

                uint packed = PacketSerializer.PackQuaternionSmallestThree(qx, qy, qz, qw);
                PacketSerializer.UnpackQuaternionSmallestThree(
                    packed, out float x, out float y, out float z, out float w);

                double dot = Math.Abs((double)qx * x + (double)qy * y + (double)qz * z + (double)qw * w);
                // |dot| = cos(θ/2 error); 0.999998 ≈ 0.23° worst-case error.
                Assert.That(dot, Is.GreaterThan(0.999998),
                    $"case {i}: ({qx}, {qy}, {qz}, {qw}) → ({x}, {y}, {z}, {w})");
            }
        }

        [Test]
        public void UnpackQuaternion_AlwaysYieldsUnitQuaternion()
        {
            var rng = new Random(54321);
            for (int i = 0; i < 200; i++)
            {
                // Arbitrary packed bits, including invalid component combos.
                uint packed = (uint)(rng.Next() ^ (rng.Next() << 16));
                PacketSerializer.UnpackQuaternionSmallestThree(
                    packed, out float x, out float y, out float z, out float w);
                double magSq = (double)x * x + (double)y * y + (double)z * z + (double)w * w;
                Assert.AreEqual(1.0, magSq, 0.005, $"packed=0x{packed:X8} not unit length");
            }
        }

        [Test]
        public void PackQuaternion_NonFiniteOrZero_FallsBackToIdentity()
        {
            float[][] degenerate =
            {
                new[] { float.NaN, 0f, 0f, 1f },
                new[] { 0f, float.PositiveInfinity, 0f, 1f },
                new[] { 0f, 0f, float.NegativeInfinity, 1f },
                new[] { 0f, 0f, 0f, float.NaN },
                new[] { 0f, 0f, 0f, 0f }
            };

            foreach (var q in degenerate)
            {
                uint packed = PacketSerializer.PackQuaternionSmallestThree(q[0], q[1], q[2], q[3]);
                PacketSerializer.UnpackQuaternionSmallestThree(
                    packed, out float x, out float y, out float z, out float w);
                Assert.AreEqual(0f, x, QuatTolerance);
                Assert.AreEqual(0f, y, QuatTolerance);
                Assert.AreEqual(0f, z, QuatTolerance);
                Assert.AreEqual(1f, w, QuatTolerance);
            }
        }

        [Test]
        public void PackQuaternion_UnnormalizedInput_IsNormalizedFirst()
        {
            // 2× identity and huge uniform values must both land on clean unit
            // quaternions rather than clamped garbage.
            uint packed = PacketSerializer.PackQuaternionSmallestThree(0f, 0f, 0f, 2f);
            PacketSerializer.UnpackQuaternionSmallestThree(
                packed, out float x, out float y, out float z, out float w);
            Assert.AreEqual(1f, w, QuatTolerance);

            packed = PacketSerializer.PackQuaternionSmallestThree(
                float.MaxValue, float.MaxValue, float.MaxValue, float.MaxValue);
            PacketSerializer.UnpackQuaternionSmallestThree(
                packed, out x, out y, out z, out w);
            Assert.AreEqual(0.5f, x, 0.002f);
            Assert.AreEqual(0.5f, y, 0.002f);
            Assert.AreEqual(0.5f, z, 0.002f);
            Assert.AreEqual(0.5f, w, 0.002f);
        }

        // ═══════════════════════════════════════════════════════════
        //  Fixed-point velocity / angular velocity
        // ═══════════════════════════════════════════════════════════

        [TestCase(0f)]
        [TestCase(1f)]
        [TestCase(-1f)]
        [TestCase(123.456f)]
        [TestCase(-321.5f)]
        [TestCase(340.29f)]   // ~Mach 1 at sea level
        [TestCase(1023.9f)]   // near wire max
        public void Velocity_Roundtrip_WithinHalfStep(float mps)
        {
            short q = PacketSerializer.QuantizeVelocity(mps);
            float back = PacketSerializer.DequantizeVelocity(q);
            Assert.AreEqual(mps, back, 0.5f / 32f + 0.0001f);
        }

        [Test]
        public void Velocity_OutOfRange_ClampsToWireLimits()
        {
            Assert.AreEqual(short.MaxValue, PacketSerializer.QuantizeVelocity(5000f));
            Assert.AreEqual(short.MaxValue, PacketSerializer.QuantizeVelocity(float.PositiveInfinity));
            Assert.AreEqual(short.MinValue, PacketSerializer.QuantizeVelocity(-5000f));
            Assert.AreEqual(short.MinValue, PacketSerializer.QuantizeVelocity(float.NegativeInfinity));
            Assert.AreEqual(0, PacketSerializer.QuantizeVelocity(float.NaN));
        }

        [TestCase(0f)]
        [TestCase(0.001f)]
        [TestCase(-0.001f)]
        [TestCase(3.14159f)]   // ~180°/s
        [TestCase(-6.2832f)]   // ~-360°/s
        [TestCase(30f)]        // extreme spin, still in range
        public void AngularVelocity_Roundtrip_WithinHalfStep(float radPerSec)
        {
            short q = PacketSerializer.QuantizeAngularVelocity(radPerSec);
            float back = PacketSerializer.DequantizeAngularVelocity(q);
            Assert.AreEqual(radPerSec, back, 0.5f / 1000f + 0.0001f);
        }

        [Test]
        public void AngularVelocity_OutOfRange_ClampsToWireLimits()
        {
            Assert.AreEqual(short.MaxValue, PacketSerializer.QuantizeAngularVelocity(100f));
            Assert.AreEqual(short.MinValue, PacketSerializer.QuantizeAngularVelocity(-100f));
            Assert.AreEqual(0, PacketSerializer.QuantizeAngularVelocity(float.NaN));
        }

        // ═══════════════════════════════════════════════════════════
        //  Unorm / snorm control axes
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void Unorm_EndpointsAreExact()
        {
            Assert.AreEqual(0, PacketSerializer.QuantizeUnorm(0f));
            Assert.AreEqual(255, PacketSerializer.QuantizeUnorm(1f));
            Assert.AreEqual(0f, PacketSerializer.DequantizeUnorm(0));
            Assert.AreEqual(1f, PacketSerializer.DequantizeUnorm(255));
        }

        [Test]
        public void Unorm_ClampsAndSanitizes()
        {
            Assert.AreEqual(0, PacketSerializer.QuantizeUnorm(-0.5f));
            Assert.AreEqual(255, PacketSerializer.QuantizeUnorm(2f));
            Assert.AreEqual(255, PacketSerializer.QuantizeUnorm(float.PositiveInfinity));
            Assert.AreEqual(0, PacketSerializer.QuantizeUnorm(float.NaN));
        }

        [TestCase(0.25f)]
        [TestCase(0.5f)]
        [TestCase(0.8f)]
        [TestCase(0.999f)]
        public void Unorm_Roundtrip_WithinHalfStep(float v)
        {
            float back = PacketSerializer.DequantizeUnorm(PacketSerializer.QuantizeUnorm(v));
            Assert.AreEqual(v, back, 0.5f / 255f + 0.0001f);
        }

        [Test]
        public void Snorm_EndpointsAndZeroAreExact()
        {
            Assert.AreEqual(0, PacketSerializer.QuantizeSnorm(0f));
            Assert.AreEqual(127, PacketSerializer.QuantizeSnorm(1f));
            Assert.AreEqual(-127, PacketSerializer.QuantizeSnorm(-1f));
            Assert.AreEqual(0f, PacketSerializer.DequantizeSnorm(0));
            Assert.AreEqual(1f, PacketSerializer.DequantizeSnorm(127));
            Assert.AreEqual(-1f, PacketSerializer.DequantizeSnorm(-127));
        }

        [Test]
        public void Snorm_ClampsAndSanitizes()
        {
            Assert.AreEqual(127, PacketSerializer.QuantizeSnorm(5f));
            Assert.AreEqual(-127, PacketSerializer.QuantizeSnorm(-5f));
            Assert.AreEqual(127, PacketSerializer.QuantizeSnorm(float.PositiveInfinity));
            Assert.AreEqual(-127, PacketSerializer.QuantizeSnorm(float.NegativeInfinity));
            Assert.AreEqual(0, PacketSerializer.QuantizeSnorm(float.NaN));
        }

        [TestCase(0.1f)]
        [TestCase(-0.5f)]
        [TestCase(0.75f)]
        [TestCase(-0.999f)]
        public void Snorm_Roundtrip_WithinHalfStep(float v)
        {
            float back = PacketSerializer.DequantizeSnorm(PacketSerializer.QuantizeSnorm(v));
            Assert.AreEqual(v, back, 0.5f / 127f + 0.0001f);
        }

        // ═══════════════════════════════════════════════════════════
        //  Nozzle angle
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void NozzleAngle_QuantizesToWholeDegreesAndClamps()
        {
            Assert.AreEqual(0, PacketSerializer.QuantizeNozzleAngle(0f));
            Assert.AreEqual(0, PacketSerializer.QuantizeNozzleAngle(-10f));
            Assert.AreEqual(45, PacketSerializer.QuantizeNozzleAngle(45.2f));
            Assert.AreEqual(98, PacketSerializer.QuantizeNozzleAngle(98.4f)); // AV-8B max
            Assert.AreEqual(255, PacketSerializer.QuantizeNozzleAngle(300f));
            Assert.AreEqual(0, PacketSerializer.QuantizeNozzleAngle(float.NaN));
        }

        // ═══════════════════════════════════════════════════════════
        //  Aircraft-type send cadence
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void ShouldSendAircraftType_FirstTwentyPackets_AlwaysSend()
        {
            for (uint seq = 0; seq < 20; seq++)
                Assert.IsTrue(PacketSerializer.ShouldSendAircraftType(seq), $"seq {seq}");
        }

        [Test]
        public void ShouldSendAircraftType_PeriodicRefresh_EveryStPacket64()
        {
            Assert.IsTrue(PacketSerializer.ShouldSendAircraftType(64));
            Assert.IsTrue(PacketSerializer.ShouldSendAircraftType(128));
            Assert.IsTrue(PacketSerializer.ShouldSendAircraftType(6400));
            Assert.IsFalse(PacketSerializer.ShouldSendAircraftType(20));
            Assert.IsFalse(PacketSerializer.ShouldSendAircraftType(63));
            Assert.IsFalse(PacketSerializer.ShouldSendAircraftType(65));
            Assert.IsFalse(PacketSerializer.ShouldSendAircraftType(987654321));
        }

        // ═══════════════════════════════════════════════════════════
        //  End-to-end size / SpeedKIAS reconstruction
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void SerializedSize_WithoutType_IsExactlyMinBytes()
        {
            var packet = new AircraftStatePacket
            {
                PlayerId = 7,
                SequenceNumber = 1000, // outside type-send cadence
                AircraftType = "F-16C"
            };
            byte[] data = PacketSerializer.SerializeAircraftState(packet);
            Assert.AreEqual(PacketSerializer.AircraftStateMinBytes, data.Length);
        }

        [Test]
        public void SerializedSize_WithType_AddsOnlyStringBytes()
        {
            var packet = new AircraftStatePacket
            {
                PlayerId = 7,
                SequenceNumber = 0, // type rides along
                AircraftType = "F-16C"
            };
            byte[] data = PacketSerializer.SerializeAircraftState(packet);
            // 1-byte 7-bit length prefix + 5 ASCII bytes.
            Assert.AreEqual(PacketSerializer.AircraftStateMinBytes + 6, data.Length);
        }

        [Test]
        public void SpeedKIAS_ReconstructedFromVelocityMagnitude()
        {
            var packet = new AircraftStatePacket
            {
                SequenceNumber = 1000,
                VelX = 3f, VelY = 0f, VelZ = 4f, // magnitude 5 m/s
                SpeedKIAS = 9999f                // wire must ignore this
            };

            var result = PacketSerializer.DeserializeAircraftState(
                PacketSerializer.SerializeAircraftState(packet));

            Assert.AreEqual(5f * PacketSerializer.MetersPerSecondToKnots, result.SpeedKIAS, 0.1f);
        }

        [Test]
        public void SpeedKIAS_ZeroVelocity_ReconstructsToZero()
        {
            var packet = new AircraftStatePacket { SequenceNumber = 1000 };
            var result = PacketSerializer.DeserializeAircraftState(
                PacketSerializer.SerializeAircraftState(packet));
            Assert.AreEqual(0f, result.SpeedKIAS);
        }
    }
}
