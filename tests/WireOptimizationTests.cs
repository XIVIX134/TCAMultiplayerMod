using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class WireOptimizationTests
    {
        private static readonly WorldScope Scope = new WorldScope(91, 4);

        private sealed class Scenario : IDisposable
        {
            internal readonly FakeNetworkHarness Network;
            internal readonly ConnectionManager[] Connections;
            internal readonly WorldSyncChannel[] Channels;
            internal long HostPayloadBytesSent;
            internal int HostDatagramsSent;

            internal Scenario(PacketChaosSettings chaos = null)
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("WireOptTests"));
                var inner = chaos?.DecidePacket;
                var settings = chaos ?? new PacketChaosSettings();
                settings.DecidePacket = p =>
                {
                    if (p.SourcePeerId == 1)
                    {
                        HostPayloadBytesSent += p.Data?.Length ?? 0;
                        HostDatagramsSent++;
                    }
                    return inner?.Invoke(p);
                };
                Network = new FakeNetworkHarness(settings);
                Connections = new[]
                {
                    new ConnectionManager(Network.CreateHost(1)),
                    new ConnectionManager(Network.CreateClient(2)),
                    new ConnectionManager(Network.CreateClient(3))
                };
                Connections[0].HostSession("WireOpt", 7999);
                Connections[1].JoinSession("fake", 7999);
                Connections[2].JoinSession("fake", 7999);
                Pump(5);
                Connections[1].TryCompleteLobbyWelcome(1, 2, Connections[0].Session.SessionId);
                Connections[2].TryCompleteLobbyWelcome(1, 3, Connections[0].Session.SessionId);
                Channels = Connections.Select(c => new WorldSyncChannel(c.Session, c, Scope, () => Network.Clock.TimeSeconds)).ToArray();
            }

            internal void Pump(int frames, float dt = 1f / 60f)
            {
                for (int i = 0; i < frames; i++)
                {
                    Network.AdvanceFrame(dt);
                    foreach (var c in Connections) c.Update(dt);
                    if (Channels != null) foreach (var ch in Channels) ch.Update(dt);
                }
            }

            public void Dispose()
            {
                foreach (var c in Channels) c.Dispose();
                foreach (var c in Connections) c.Dispose();
            }
        }

        private static WorldActorState MakeModdedF16(ulong owner, double x, float yawRad, int gunAmmo = 511, uint epoch = 1, bool alive = true, ulong radarTarget = 0)
        {
            float half = yawRad * 0.5f;
            return new WorldActorState
            {
                Alive = alive,
                LoadoutEpoch = epoch,
                Loadout = "Air Superiority",
                GunAmmo = gunAmmo,
                Flares = 60,
                Chaff = 60,
                AmmoBelt = "Standard",
                AmmoBeltCursor = 511 - gunAmmo,
                RadarActive = radarTarget != 0,
                RadarTarget = radarTarget,
                Stores = new[]
                {
                    new WorldStoreSlot { Station = 1, Type = "AIM-9M", Count = 1 },
                    new WorldStoreSlot { Station = 2, Type = "AIM-120B", Count = 1 },
                    new WorldStoreSlot { Station = 3, Type = "AIM-120B", Count = 1 },
                    new WorldStoreSlot { Station = 4, Type = "370gal Drop Tank", Count = 1 },
                    new WorldStoreSlot { Station = 5, Type = "370gal Drop Tank", Count = 1 },
                    new WorldStoreSlot { Station = 6, Type = "AIM-120B", Count = 1 },
                    new WorldStoreSlot { Station = 7, Type = "AIM-9M", Count = 1 }
                },
                Motion = new AircraftStatePacket
                {
                    PlayerId = owner,
                    SequenceNumber = 1,
                    AircraftType = "F-16C 50",
                    PosX = x, PosY = 3400.0, PosZ = -12345.67,
                    RotX = 0f, RotY = (float)Math.Sin(half), RotZ = 0f, RotW = (float)Math.Cos(half),
                    VelX = 180f, VelY = 2.5f, VelZ = -45f,
                    AngVelX = 0.05f, AngVelY = 0.35f, AngVelZ = -0.1f,
                    Throttle = 0.9f, Pitch = 0.15f, Roll = -0.2f, Yaw = 0.02f,
                    Timestamp = (float)(10.0 + x * 0.01)
                }
            };
        }

        private static CampaignEntityStatePacket MakeVehicle(uint entityId, uint seq, double x, float speed, bool engaged = false) =>
            new CampaignEntityStatePacket
            {
                EntityId = entityId,
                EntityType = CampaignEntityStatePacket.EntityTypeVehicle,
                SequenceNumber = seq,
                DataName = "ZSU-57-2",
                FactionName = "PACT - TSC (USSR)",
                Coalition = 2,
                PosX = x, PosY = 12.5, PosZ = -8000.0 + entityId * 25.0,
                RotX = 0f, RotY = 0.3826834f, RotZ = 0f, RotW = 0.9238795f,
                VelX = speed, VelY = 0f, VelZ = 0f,
                Flags = engaged ? (byte)0x08 : (byte)0,
                Timestamp = 10f + seq * 0.1f,
                IsAlive = true,
                Destroyed = false,
                AirDefenseFormation = "SHORAD_Battery",
                Turrets = engaged
                    ? new[]
                    {
                        new TurretAimState
                        {
                            Flags = TurretAimState.FlagEngaged | TurretAimState.FlagFiring | TurretAimState.FlagRadarState,
                            RadarActive = true,
                            RadarTargetId = 77,
                            AimOffsetX = 450f, AimOffsetY = 900f, AimOffsetZ = -320f,
                            AimVelX = 150f, AimVelY = 0f, AimVelZ = -20f
                        }
                    }
                    : null
            };

        private static double QuaternionAngleDiffDeg(float ax, float ay, float az, float aw, float bx, float by, float bz, float bw)
        {
            double dot = (double)ax * bx + (double)ay * by + (double)az * bz + (double)aw * bw;
            if (dot < 0.0) { bx = -bx; by = -by; bz = -bz; bw = -bw; }
            double dx = (double)ax - bx, dy = (double)ay - by, dz = (double)az - bz, dw = (double)aw - bw;
            double chord = Math.Sqrt(dx * dx + dy * dy + dz * dz + dw * dw);
            return 2.0 * Math.Asin(Math.Min(1.0, 0.5 * chord)) * (180.0 / Math.PI);
        }

        [Test]
        public void CompactQuaternion12Bit_HasUnder035DegWorstCaseError_AndRejectsCorruption()
        {
            var rng = new Random(4242);
            double maxErrDeg = 0.0, sumErrDeg = 0.0;
            double legacyMaxErrDeg = 0.0, legacySumErrDeg = 0.0;
            int samples = 0;
            for (int i = 0; i < 2000; i++)
            {
                double x = rng.NextDouble() * 2 - 1;
                double y = rng.NextDouble() * 2 - 1;
                double z = rng.NextDouble() * 2 - 1;
                double w = rng.NextDouble() * 2 - 1;
                double len = Math.Sqrt(x * x + y * y + z * z + w * w);
                if (len < 1e-6) continue;
                float fx = (float)(x / len), fy = (float)(y / len), fz = (float)(z / len), fw = (float)(w / len);

                var writer = PacketWriter.Acquire();
                writer.WriteCompactQuaternion(fx, fy, fz, fw);
                byte[] bytes = writer.ToArray();
                Assert.AreEqual(5, bytes.Length);

                var reader = PacketReader.Acquire(bytes);
                try
                {
                    reader.ReadCompactQuaternion(out float rx, out float ry, out float rz, out float rw);
                    double deg = QuaternionAngleDiffDeg(fx, fy, fz, fw, rx, ry, rz, rw);
                    if (deg > maxErrDeg) maxErrDeg = deg;
                    sumErrDeg += deg;
                }
                finally { reader.Release(); }

                uint legacyPacked = PacketSerializer.PackQuaternionSmallestThree(fx, fy, fz, fw);
                PacketSerializer.UnpackQuaternionSmallestThree(legacyPacked, out float lx, out float ly, out float lz, out float lw);
                double ldeg = QuaternionAngleDiffDeg(fx, fy, fz, fw, lx, ly, lz, lw);
                if (ldeg > legacyMaxErrDeg) legacyMaxErrDeg = ldeg;
                legacySumErrDeg += ldeg;
                samples++;
            }
            double meanErrDeg = sumErrDeg / samples;
            double legacyMeanErrDeg = legacySumErrDeg / samples;
            // Theoretical 40-bit mixed-radix (base 6501) worst-case is 0.0432 deg; mean is >6x sharper than legacy 10-bit.
            Assert.LessOrEqual(maxErrDeg, 0.044, $"Mixed-radix 40-bit worst-case must be <= 0.044 deg (got {maxErrDeg:F4} deg)");
            Assert.Less(meanErrDeg, legacyMeanErrDeg * 0.17, $"40-bit mean ({meanErrDeg:F4} deg) must be ~6x sharper than legacy 10-bit ({legacyMeanErrDeg:F4} deg)");

            // Out-of-range value (>= 4 * 6501^3) -> must throw InvalidDataException.
            byte[] bad = new byte[] { 0xFF, 0xFF, 0xFF, 0xFF, 0xFF };
            var badReader = PacketReader.Acquire(bad);
            try { Assert.Throws<System.IO.InvalidDataException>(() => badReader.ReadCompactQuaternion(out _, out _, out _, out _)); }
            finally { badReader.Release(); }
        }

        [Test]
        public void CompactWorldMotionState_SlashesBulletPayloadSize_AndRejectsTruncationAndInvalidFields()
        {
            var bullet = new WorldMotionState
            {
                X = -27000.5, Y = 3400.25, Z = -18000.75,
                Vx = 980f, Vy = -15f, Vz = 210f,
                Lifetime = 1.3f,
                Source = 14,
                GunIndex = 0,
                BarrelIndex = 2
            };
            byte[] bytes = bullet.Serialize();
            // Legacy uncompressed WorldMotionState was 104+ bytes; Round 2 compact mm bullet payload must be <= 40 bytes.
            Assert.LessOrEqual(bytes.Length, 40, $"Expected compact bullet payload <= 40 B, got {bytes.Length} B");

            var decoded = WorldMotionState.Deserialize(bytes);
            Assert.IsNotNull(decoded);
            Assert.AreEqual(bullet.X, decoded.X, 0.00051);
            Assert.AreEqual(bullet.Y, decoded.Y, 0.00051);
            Assert.AreEqual(bullet.Z, decoded.Z, 0.00051);
            Assert.AreEqual(bullet.Vx, decoded.Vx);
            Assert.AreEqual(bullet.Vy, decoded.Vy);
            Assert.AreEqual(bullet.Vz, decoded.Vz);
            Assert.AreEqual(bullet.Lifetime, decoded.Lifetime);
            Assert.AreEqual(bullet.Source, decoded.Source);
            Assert.AreEqual(0, decoded.GunIndex);
            Assert.AreEqual(2, decoded.BarrelIndex);

            for (int len = 0; len < bytes.Length; len++)
                Assert.IsNull(WorldMotionState.Deserialize(bytes.Take(len).ToArray()), "Truncated at " + len);
            Assert.IsNull(WorldMotionState.Deserialize(bytes.Concat(new byte[] { 0 }).ToArray()));

            // Non-unit quaternion must still be rejected.
            var badRot = new WorldMotionState { Lifetime = 2f, Qx = 0, Qy = 0, Qz = 0, Qw = 0 };
            Assert.IsNull(WorldMotionState.Deserialize(badRot.Serialize()));
        }

        [Test]
        public void WorldSyncChannel_AircraftAndCampaignDeltas_SlashBandwidthAndCoalesceBatchesWithExactParity()
        {
            using (var s = new Scenario())
            {
                var jet = s.Channels[0].World.Create(WorldObjectKind.Aircraft, 1, 1, "F-16C 50",
                    MakeModdedF16(1, 0, 0.2f).Serialize());
                var vehicles = new ulong[15];
                for (int i = 0; i < vehicles.Length; i++)
                    vehicles[i] = s.Channels[0].World.Create(WorldObjectKind.Vehicle, 1, 0, "ZSU-57-2",
                        PacketSerializer.SerializeCampaignEntityState(MakeVehicle((uint)(10 + i), 1, i * 100.0, 12f))).Id;

                s.Pump(10); // Complete reliable births for both clients.
                long bytesBefore = s.HostPayloadBytesSent;
                int datagramsBefore = s.HostDatagramsSent;
                long deltasBefore = s.Channels[0].DeltasSent;
                long batchesBefore = s.Channels[0].BatchesSent;

                // Stream 60 frames (1 second): 60 Hz aircraft + 10 Hz for all 15 vehicles (6 frames).
                for (int f = 1; f <= 60; f++)
                {
                    s.Channels[0].World.Update(jet.Id, MakeModdedF16(1, f * 3.0, 0.2f + f * 0.01f).Serialize());
                    if (f % 6 == 0)
                    {
                        uint seq = (uint)(1 + f / 6);
                        for (int i = 0; i < vehicles.Length; i++)
                        {
                            var pkt = MakeVehicle((uint)(10 + i), seq, i * 100.0 + seq * 1.2, 12f, engaged: i == 0);
                            s.Channels[0].World.Update(vehicles[i], PacketSerializer.SerializeCampaignEntityState(pkt));
                        }
                    }
                    s.Pump(1);
                }
                s.Pump(5);

                long bytesUsed = s.HostPayloadBytesSent - bytesBefore;
                int datagramsUsed = s.HostDatagramsSent - datagramsBefore;
                long deltasUsed = s.Channels[0].DeltasSent - deltasBefore;
                long batchesUsed = s.Channels[0].BatchesSent - batchesBefore;

                // 2 clients * (60 aircraft + 10 * 15 vehicles) = 420 record updates!
                // Legacy unbatched full records: ~420 * 250 B = ~105,000 B across 420 datagrams.
                // Round 1 deltas + batching: ~28,000 B. Round 2 mm-pos + shared batch baseTime + turret reuse: < 24,000 B!
                Assert.That(deltasUsed, Is.GreaterThanOrEqualTo(400), "Steady updates must use compact deltas");
                Assert.That(batchesUsed, Is.LessThan(200), "Same-frame vehicle + aircraft updates must coalesce");
                Assert.That(bytesUsed, Is.LessThan(24000), $"Expected Round 2 1s 2-client payload < 24 KB (got {bytesUsed} B)");
                Assert.That(datagramsUsed, Is.LessThan(220), $"Expected 1s 2-client datagrams < 220 (got {datagramsUsed})");

                // Exact canonical parity on both clients (including full stores/loadout/turret state).
                foreach (var client in s.Channels.Skip(1))
                {
                    var gotJet = WorldActorState.Deserialize(client.World.Objects[jet.Id].Payload);
                    Assert.IsNotNull(gotJet);
                    Assert.AreEqual(180.0, gotJet.Motion.PosX, 0.001);
                    Assert.AreEqual("Air Superiority", gotJet.Loadout);
                    Assert.AreEqual(511, gotJet.GunAmmo);
                    Assert.AreEqual(7, gotJet.Stores.Length);

                    var gotEngaged = PacketSerializer.DeserializeCampaignEntityState(client.World.Objects[vehicles[0]].Payload);
                    Assert.AreEqual(10u, gotEngaged.EntityId);
                    Assert.AreEqual("ZSU-57-2", gotEngaged.DataName);
                    Assert.AreEqual("PACT - TSC (USSR)", gotEngaged.FactionName);
                    Assert.AreEqual("SHORAD_Battery", gotEngaged.AirDefenseFormation);
                    Assert.IsNotNull(gotEngaged.Turrets);
                    Assert.AreEqual(1, gotEngaged.Turrets.Length);
                    Assert.AreEqual(77ul, gotEngaged.Turrets[0].RadarTargetId);
                }
            }
        }

        [Test]
        public void DeltasUnderHeavyChaos_PreserveAmmoRearmOrderAndRepairMissingClient()
        {
            using (var s = new Scenario(new PacketChaosSettings
            {
                Seed = 7731, LossRate = 0.15, DuplicateRate = 0.15,
                MinimumLatencySeconds = 0.01, MaximumLatencySeconds = 0.08, ReorderWindowSeconds = 0.10
            }))
            {
                var jet = s.Channels[0].World.Create(WorldObjectKind.Aircraft, 1, 1, "F-16C 50",
                    MakeModdedF16(1, 0, 0f, gunAmmo: 511, epoch: 1).Serialize());
                var veh = s.Channels[0].World.Create(WorldObjectKind.Vehicle, 1, 0, "ZSU-57-2",
                    PacketSerializer.SerializeCampaignEntityState(MakeVehicle(20, 1, 500.0, 10f))).Id;
                s.Pump(40);

                // Stream poses, fire shots (metadata change), rearm (epoch=2), and move/destroy vehicle under chaos.
                for (int i = 1; i <= 30; i++)
                {
                    int ammo = i < 10 ? 511 : i < 20 ? 480 : 511;
                    uint epoch = i < 20 ? 1u : 2u;
                    ulong lockTarget = i >= 15 ? veh : 0ul;
                    s.Channels[0].World.Update(jet.Id, MakeModdedF16(1, i * 5.0, i * 0.05f, gunAmmo: ammo, epoch: epoch, radarTarget: lockTarget).Serialize());
                    if (i <= 20)
                    {
                        var vpkt = MakeVehicle(20, (uint)(1 + i), 500.0 + i * 2.0, 10f);
                        if (i == 20) { vpkt.IsAlive = false; vpkt.Destroyed = true; }
                        s.Channels[0].World.Update(veh, PacketSerializer.SerializeCampaignEntityState(vpkt));
                    }
                    s.Pump(2);
                }
                s.Pump(200);

                foreach (var client in s.Channels.Skip(1))
                {
                    var actor = WorldActorState.Deserialize(client.World.Objects[jet.Id].Payload);
                    Assert.IsNotNull(actor);
                    Assert.AreEqual(2u, actor.LoadoutEpoch);
                    Assert.AreEqual(511, actor.GunAmmo);
                    Assert.AreEqual(veh, actor.RadarTarget);
                    Assert.AreEqual(150.0, actor.Motion.PosX, 1e-6);

                    var v = PacketSerializer.DeserializeCampaignEntityState(client.World.Objects[veh].Payload);
                    Assert.IsFalse(v.IsAlive);
                    Assert.IsTrue(v.Destroyed);
                }

                // Wipe Client 3 completely mid-stream -> must recover via WorldInventory repair & resume deltas!
                s.Channels[2].Dispose();
                s.Channels[2] = new WorldSyncChannel(s.Connections[2].Session, s.Connections[2], Scope, () => s.Network.Clock.TimeSeconds);
                s.Pump(160);
                var recovered = WorldActorState.Deserialize(s.Channels[2].World.Objects[jet.Id].Payload);
                Assert.IsNotNull(recovered);
                Assert.AreEqual(2u, recovered.LoadoutEpoch);
                Assert.AreEqual(150.0, recovered.Motion.PosX, 1e-6);

                // Next live pose update reaches recovered Client 3 cleanly.
                s.Channels[0].World.Update(jet.Id, MakeModdedF16(1, 222.0, 0.4f, gunAmmo: 511, epoch: 2, radarTarget: veh).Serialize());
                s.Pump(40);
                Assert.AreEqual(222.0, WorldActorState.Deserialize(s.Channels[2].World.Objects[jet.Id].Payload).Motion.PosX, 1e-6);
            }
        }

        [Test]
        public void CompactWorldPoseInput_ShrinksSteadyPoseUnder82Bytes_AndRejectsTruncation()
        {
            var motion = MakeModdedF16(2, 1234.5, 0.7f).Motion;
            byte[] steady = WorldCodec.PoseInput(Scope, life: 1, loadoutEpoch: 1, sequence: 42, hostTime: 100.5,
                motion: motion, belt: "Standard", includeIdentity: false);
            byte[] birth = WorldCodec.PoseInput(Scope, life: 1, loadoutEpoch: 1, sequence: 1, hostTime: 100.0,
                motion: motion, belt: "Standard", includeIdentity: true);

            Assert.LessOrEqual(steady.Length, 62, $"Round 2 steady WorldPoseInput must be <= 62 B (got {steady.Length} B)");
            Assert.That(birth.Length, Is.GreaterThan(steady.Length));

            var dSteady = WorldCodec.ReadPoseInput(steady, senderPeerId: 2);
            Assert.IsNotNull(dSteady);
            Assert.AreEqual(2ul, dSteady.Motion.PlayerId);
            Assert.AreEqual(42u, dSteady.Input.Sequence);
            Assert.AreEqual("", dSteady.Belt);
            Assert.IsNull(dSteady.Motion.AircraftType);
            Assert.AreEqual(1234.5, dSteady.Motion.PosX, 0.001);
            Assert.AreEqual(100.5, dSteady.Input.HostTime, 0.0002);

            var dBirth = WorldCodec.ReadPoseInput(birth, senderPeerId: 2);
            Assert.IsNotNull(dBirth);
            Assert.AreEqual("Standard", dBirth.Belt);
            Assert.AreEqual("F-16C 50", dBirth.Motion.AircraftType);

            for (int len = 0; len < steady.Length; len++)
                Assert.IsNull(WorldCodec.ReadPoseInput(steady.Take(len).ToArray(), 2), "Truncated at " + len);
            Assert.IsNull(WorldCodec.ReadPoseInput(steady.Concat(new byte[] { 0 }).ToArray(), 2));
        }

        [Test]
        public void CampaignAircraftAdaptiveCadence_ClassifiesManeuverCruiseAndSteadyTiers()
        {
            Assert.AreEqual(CampaignAircraftSendTier.HighManeuver,
                CampaignEntityBroadcastPolicy.ClassifyAircraftSendTier(angularSpeedSqr: 0.25f, deltaSpeedSqr: 0f, flagsChanged: false, radarChanged: false));
            Assert.AreEqual(CampaignAircraftSendTier.HighManeuver,
                CampaignEntityBroadcastPolicy.ClassifyAircraftSendTier(angularSpeedSqr: 0f, deltaSpeedSqr: 16f, flagsChanged: false, radarChanged: false));
            Assert.AreEqual(CampaignAircraftSendTier.HighManeuver,
                CampaignEntityBroadcastPolicy.ClassifyAircraftSendTier(angularSpeedSqr: 0f, deltaSpeedSqr: 0f, flagsChanged: false, radarChanged: true));
            Assert.AreEqual(CampaignAircraftSendTier.Cruise,
                CampaignEntityBroadcastPolicy.ClassifyAircraftSendTier(angularSpeedSqr: 0.01f, deltaSpeedSqr: 0f, flagsChanged: false, radarChanged: false));
            Assert.AreEqual(CampaignAircraftSendTier.Steady,
                CampaignEntityBroadcastPolicy.ClassifyAircraftSendTier(angularSpeedSqr: 0.0001f, deltaSpeedSqr: 0.2f, flagsChanged: false, radarChanged: false));

            // 20 Hz passes (0.05s): HighManeuver sends every pass (20), Cruise sends 10, Steady sends 5.
            int high = 0, cruise = 0, steady = 0;
            float lastH = -1f, lastC = -1f, lastS = -1f;
            for (int i = 0; i < 20; i++)
            {
                float t = i * 0.05f;
                if (CampaignEntityBroadcastPolicy.ShouldSendAircraftState(CampaignAircraftSendTier.HighManeuver, t - lastH)) { high++; lastH = t; }
                if (CampaignEntityBroadcastPolicy.ShouldSendAircraftState(CampaignAircraftSendTier.Cruise, t - lastC)) { cruise++; lastC = t; }
                if (CampaignEntityBroadcastPolicy.ShouldSendAircraftState(CampaignAircraftSendTier.Steady, t - lastS)) { steady++; lastS = t; }
            }
            Assert.AreEqual(20, high);
            Assert.AreEqual(10, cruise);
            Assert.AreEqual(5, steady);
        }

        [Test]
        public void InventoryVarRuns_CompressesActiveCampaignMapOver65Percent_AndRejectsCorruption()
        {
            // Simulate 450 static map structures (ver=1) + 150 active moving campaign units (distinct versions).
            var entries = new List<WorldVersion>(600);
            for (ulong id = 1; id <= 450; id++) entries.Add(new WorldVersion(id, 1));
            for (ulong id = 451; id <= 600; id++) entries.Add(new WorldVersion(id, (uint)(2 + (id - 450) * 17)));
            var inv = new WorldInventory { Scope = Scope, Sequence = 42, HighWater = 600, Objects = entries.ToArray() };

            byte[] bytes = WorldCodec.Inventory(inv);
            // Fixed runs would be ~25 + 151*14 = 2,139 B; varint delta runs must fit well under 700 B (1 UDP packet!).
            Assert.Less(bytes.Length, 700, $"Expected varint inventory < 700 B (got {bytes.Length} B)");

            var decoded = WorldCodec.ReadInventory(bytes);
            Assert.IsNotNull(decoded);
            Assert.AreEqual(42u, decoded.Sequence);
            Assert.AreEqual(600ul, decoded.HighWater);
            Assert.AreEqual(600, decoded.Objects.Length);
            for (int i = 0; i < 600; i++)
            {
                Assert.AreEqual(entries[i].Id, decoded.Objects[i].Id);
                Assert.AreEqual(entries[i].Version, decoded.Objects[i].Version);
            }

            for (int len = 0; len < bytes.Length; len++)
                Assert.IsNull(WorldCodec.ReadInventory(bytes.Take(len).ToArray()), "Truncated inventory at " + len);
            Assert.IsNull(WorldCodec.ReadInventory(bytes.Concat(new byte[] { 0 }).ToArray()));
        }

        [Test]
        public void MillimeterPositionPacking_PreservesHalfMillimeterPrecision_AndFallsBackToDoubleBeyond2000Km()
        {
            // Inside ±2,000 km: <= 0.5 mm error with compact 12 B position.
            var near = new WorldMotionState { X = -145678.9123, Y = 12345.6789, Z = 987654.3211, Vx = 250f, Lifetime = 5f };
            byte[] nearBytes = near.Serialize();
            var dNear = WorldMotionState.Deserialize(nearBytes);
            Assert.IsNotNull(dNear);
            Assert.LessOrEqual(Math.Abs(near.X - dNear.X), 0.00051);
            Assert.LessOrEqual(Math.Abs(near.Y - dNear.Y), 0.00051);
            Assert.LessOrEqual(Math.Abs(near.Z - dNear.Z), 0.00051);

            // Beyond ±2,000 km: exact double fallback without clamping or loss.
            var far = new WorldMotionState { X = 12345678.125, Y = -5000000.5, Z = 99999999.75, Vx = 10f, Lifetime = 5f };
            byte[] farBytes = far.Serialize();
            Assert.AreEqual(nearBytes.Length + 12, farBytes.Length);
            var dFar = WorldMotionState.Deserialize(farBytes);
            Assert.IsNotNull(dFar);
            Assert.AreEqual(far.X, dFar.X);
            Assert.AreEqual(far.Y, dFar.Y);
            Assert.AreEqual(far.Z, dFar.Z);
        }

        [Test]
        public void ParkedCampaignDelta_ReusesTurretsRotAndFlags_Under25BytesPerUnit()
        {
            // Parked SAM vehicle with unchanged rot/flags/turrets and zero movement relative to base.
            var entry = new WorldBatchEntry
            {
                Kind = WorldBatchEntryKind.CampaignDelta,
                CampaignDelta = new WorldCampaignDelta
                {
                    Id = 455, Version = 12, BaseMetaVersion = 1, CapturedAt = 123.45, SequenceNumber = 12,
                    PosX = 5000.0, PosY = 12.5, PosZ = -8000.0,
                    HasBasePos = true, BasePosX = 5000.0, BasePosY = 12.5, BasePosZ = -8000.0,
                    ReuseRot = true, ReuseFlags = true, ReuseTurrets = true, Timestamp = 123.45f
                }
            };
            var batch10 = Enumerable.Repeat(entry, 10).ToArray();
            byte[] frame = WorldCodec.Batch(Scope, batch10);
            // 10 parked vehicles in one batch: header (~19 B) + 10 * ~18 B = < 220 B total!
            Assert.Less(frame.Length, 220, $"Expected 10 parked campaign deltas < 220 B total (got {frame.Length} B)");

            var decoded = WorldCodec.ReadBatch(frame);
            Assert.IsNotNull(decoded);
            Assert.AreEqual(10, decoded.Entries.Length);
            for (int i = 0; i < 10; i++)
            {
                var d = decoded.Entries[i].CampaignDelta;
                Assert.IsTrue(d.IsRelativePos);
                Assert.IsTrue(d.ReuseRot);
                Assert.IsTrue(d.ReuseFlags);
                Assert.IsTrue(d.ReuseTurrets);
                Assert.AreEqual(0.0, d.PosX, 1e-6);
                Assert.AreEqual(123.45, d.CapturedAt, 0.0002);
            }
        }

        [Test]
        public void CampaignInterestBands_ScaleDistantBackgroundUnits_WhileKeepingUrgentTransitionsImmediate()
        {
            Assert.AreEqual(CampaignInterestBand.Near, CampaignEntityBroadcastPolicy.ClassifyInterestBand(5_000.0 * 5_000.0));
            Assert.AreEqual(CampaignInterestBand.Mid, CampaignEntityBroadcastPolicy.ClassifyInterestBand(15_000.0 * 15_000.0));
            Assert.AreEqual(CampaignInterestBand.Far, CampaignEntityBroadcastPolicy.ClassifyInterestBand(30_000.0 * 30_000.0));

            // Distant background fighter throttles steady flight, but urgent radar/flag transition sends immediately!
            Assert.IsFalse(CampaignEntityBroadcastPolicy.ShouldSendAircraftState(
                CampaignAircraftSendTier.Steady, 0.30f, CampaignInterestBand.Far, urgentTransition: false));
            Assert.IsTrue(CampaignEntityBroadcastPolicy.ShouldSendAircraftState(
                CampaignAircraftSendTier.Steady, 0.85f, CampaignInterestBand.Far, urgentTransition: false));
            Assert.IsTrue(CampaignEntityBroadcastPolicy.ShouldSendAircraftState(
                CampaignAircraftSendTier.Steady, 0.01f, CampaignInterestBand.Far, urgentTransition: true));

            // Distant idle vehicle throttles to 8 s, but gunfire/turret transition sends immediately!
            Assert.IsFalse(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.IdleKeepalive, 4.0f, CampaignInterestBand.Far, urgentTransition: false));
            Assert.IsTrue(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.IdleKeepalive, 8.1f, CampaignInterestBand.Far, urgentTransition: false));
            Assert.IsTrue(CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                CampaignVehicleSendTier.IdleKeepalive, 0.01f, CampaignInterestBand.Far, urgentTransition: true));
        }
    }
}
