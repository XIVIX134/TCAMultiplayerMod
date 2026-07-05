using System;
using System.IO;
using NUnit.Framework;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    /// <summary>
    /// Wire-format regression tests for the low-allocation PacketWriter /
    /// PacketReader rewrite (PERFORMANCE_PLAN Phase 1.1).
    ///
    /// Each test builds the expected bytes with the legacy
    /// MemoryStream + BinaryWriter implementation and asserts the current
    /// serializer produces byte-for-byte identical output. Any mismatch is a
    /// protocol break between old and new builds.
    /// </summary>
    [TestFixture]
    public class PacketSerializerByteCompatTests
    {
        // ═══════════════════════════════════════════════════════════
        //  AircraftState — highest-frequency packet
        //
        //  Uses the compact quantized wire format (PERFORMANCE_PLAN Phase
        //  4.1/4.2). Expected bytes are built with an independent
        //  BinaryWriter mirror of the layout so any accidental field
        //  reorder/width change in PacketSerializer fails these tests.
        // ═══════════════════════════════════════════════════════════

        /// <summary>Fixed payload bytes when the aircraft type string is omitted.</summary>
        private const int CompactAircraftStateSize = 64;

        private static AircraftStatePacket MakeAircraftState(
            string aircraftType, uint sequenceNumber = 5) => new AircraftStatePacket
        {
            PlayerId = 0xDEADBEEFCAFEF00D,
            SequenceNumber = sequenceNumber, // default 5 → type rides along (seq < 20)
            AircraftType = aircraftType,
            PosX = 12345.6789, PosY = -0.0, PosZ = double.MaxValue,
            RotX = 0.1f, RotY = -0.2f, RotZ = 0.3f, RotW = -0.9f,
            VelX = float.NaN, VelY = float.PositiveInfinity, VelZ = -0f,
            AngVelX = 0.01f, AngVelY = -0.02f, AngVelZ = 0.03f,
            Throttle = 0.8f, Pitch = -0.5f, Roll = 0.3f, Yaw = 0.1f,
            NozzleAngle = 45.5f, SpeedKIAS = 350.0f, BrakeState = 0.25f,
            Flags = 0b1010_0101,
            Timestamp = 1.5f
        };

        /// <summary>
        /// Independent reference implementation of the compact AircraftState
        /// wire layout. Quantization itself is covered by
        /// AircraftStateQuantizationTests; this pins field order and widths.
        /// </summary>
        private static byte[] ExpectedCompactAircraftState(AircraftStatePacket state)
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(state.PlayerId);
                w.Write(state.SequenceNumber);
                bool hasType = !string.IsNullOrEmpty(state.AircraftType)
                    && PacketSerializer.ShouldSendAircraftType(state.SequenceNumber);
                w.Write((byte)(hasType ? 1 : 0));
                if (hasType)
                    w.Write(state.AircraftType);
                w.Write(state.PosX);
                w.Write(state.PosY);
                w.Write(state.PosZ);
                w.Write(PacketSerializer.PackQuaternionSmallestThree(
                    state.RotX, state.RotY, state.RotZ, state.RotW));
                w.Write(PacketSerializer.QuantizeVelocity(state.VelX));
                w.Write(PacketSerializer.QuantizeVelocity(state.VelY));
                w.Write(PacketSerializer.QuantizeVelocity(state.VelZ));
                w.Write(PacketSerializer.QuantizeAngularVelocity(state.AngVelX));
                w.Write(PacketSerializer.QuantizeAngularVelocity(state.AngVelY));
                w.Write(PacketSerializer.QuantizeAngularVelocity(state.AngVelZ));
                w.Write(PacketSerializer.QuantizeUnorm(state.Throttle));
                w.Write(PacketSerializer.QuantizeSnorm(state.Pitch));
                w.Write(PacketSerializer.QuantizeSnorm(state.Roll));
                w.Write(PacketSerializer.QuantizeSnorm(state.Yaw));
                w.Write(PacketSerializer.QuantizeNozzleAngle(state.NozzleAngle));
                w.Write(PacketSerializer.QuantizeUnorm(state.BrakeState));
                w.Write(state.Flags);
                w.Write(state.Timestamp);
                return ms.ToArray();
            }
        }

        [Test]
        public void AircraftState_MatchesExpectedCompactBytes()
        {
            var state = MakeAircraftState("F-16C");
            byte[] actual = PacketSerializer.SerializeAircraftState(state);
            CollectionAssert.AreEqual(ExpectedCompactAircraftState(state), actual);
            // WireFlags(1)… + "F-16C" (1-byte length + 5 UTF-8 bytes)
            Assert.AreEqual(CompactAircraftStateSize + 1 + 5, actual.Length);
        }

        [Test]
        public void AircraftState_TypeOmittedOutsideSendWindow_Is64Bytes()
        {
            // seq 987654321: not < 20 and % 64 != 0 → type stays off the wire.
            var state = MakeAircraftState("F-16C", sequenceNumber: 987654321);
            Assert.IsFalse(PacketSerializer.ShouldSendAircraftType(state.SequenceNumber));

            byte[] actual = PacketSerializer.SerializeAircraftState(state);
            CollectionAssert.AreEqual(ExpectedCompactAircraftState(state), actual);
            Assert.AreEqual(CompactAircraftStateSize, actual.Length);
            Assert.AreEqual(0, actual[12], "WireFlags must be clear when type is omitted");
        }

        [Test]
        public void AircraftState_NonAsciiTypeName_MatchesExpectedCompactBytes()
        {
            var state = MakeAircraftState("МиГ-21бис ✈ 五号机");
            CollectionAssert.AreEqual(
                ExpectedCompactAircraftState(state),
                PacketSerializer.SerializeAircraftState(state));
        }

        [Test]
        public void AircraftState_LongTypeName_TwoByte7BitLength_MatchesExpectedCompactBytes()
        {
            // > 127 UTF-8 bytes forces a two-byte 7-bit-encoded length prefix.
            var state = MakeAircraftState(new string('X', 300));
            CollectionAssert.AreEqual(
                ExpectedCompactAircraftState(state),
                PacketSerializer.SerializeAircraftState(state));
        }

        [Test]
        public void AircraftState_EmptyTypeName_OmitsStringEntirely()
        {
            var state = MakeAircraftState(null); // null/empty is never sent
            byte[] actual = PacketSerializer.SerializeAircraftState(state);
            CollectionAssert.AreEqual(ExpectedCompactAircraftState(state), actual);
            Assert.AreEqual(CompactAircraftStateSize, actual.Length);
        }

        [Test]
        public void AircraftState_RepeatedSerialization_ReusedWriterStaysCorrect()
        {
            // The writer is cached per thread; back-to-back calls must not
            // leak state between packets and must return independent arrays.
            var a = MakeAircraftState("A-4");
            var b = MakeAircraftState("Longer aircraft type name than the first packet");

            byte[] first = PacketSerializer.SerializeAircraftState(a);
            byte[] second = PacketSerializer.SerializeAircraftState(b);
            byte[] firstAgain = PacketSerializer.SerializeAircraftState(a);

            Assert.AreNotSame(first, firstAgain);
            CollectionAssert.AreEqual(ExpectedCompactAircraftState(a), first);
            CollectionAssert.AreEqual(ExpectedCompactAircraftState(b), second);
            CollectionAssert.AreEqual(first, firstAgain);
        }

        [Test]
        public void AircraftStateFrame_MatchesTwoStepSerializePath()
        {
            // Single-buffer frame path (PERFORMANCE_PLAN Phase 1.2) must produce
            // frame bytes identical to Serialize(type, SerializeAircraftState(...)).
            var state = MakeAircraftState("МиГ-21бис ✈ F-16C");
            byte[] expected = PacketSerializer.Serialize(
                PacketType.AircraftState, PacketSerializer.SerializeAircraftState(state));

            var writer = PacketSerializer.SerializeAircraftStateFrame(state);
            try
            {
                Assert.AreEqual(PacketWriter.FrameHeadroom, writer.DataOffset,
                    "frame must leave header headroom for the transport");
                var actual = new byte[writer.DataLength];
                Array.Copy(writer.FrameBuffer, writer.DataOffset, actual, 0, writer.DataLength);
                CollectionAssert.AreEqual(expected, actual);
            }
            finally
            {
                writer.Release();
            }
        }

        [Test]
        public void AircraftStateFrame_ReleasedWriter_ReusableForNextSerialize()
        {
            var state = MakeAircraftState("A-4");

            var writer = PacketSerializer.SerializeAircraftStateFrame(state);
            writer.Release();

            // The pooled writer must come back clean for the classic path.
            CollectionAssert.AreEqual(
                ExpectedCompactAircraftState(state),
                PacketSerializer.SerializeAircraftState(state));
        }

        // ═══════════════════════════════════════════════════════════
        //  WeaponFire / RadarLock / MissileUpdate / MissilePositionSync
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void WeaponFire_MatchesLegacyBytes()
        {
            var packet = new WeaponFirePacket
            {
                PlayerId = 77,
                WeaponType = 3,
                WeaponIndex = 250,
                TargetId = ulong.MaxValue
            };

            byte[] expected;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(packet.PlayerId);
                w.Write(packet.WeaponType);
                w.Write(packet.WeaponIndex);
                w.Write(packet.TargetId);
                expected = ms.ToArray();
            }

            CollectionAssert.AreEqual(expected, PacketSerializer.SerializeWeaponFire(packet));
        }

        [Test]
        public void RadarLock_MatchesLegacyBytes()
        {
            var packet = new RadarLockPacket
            {
                LockerId = 1,
                TargetId = 2,
                IsLocked = true,
                LockType = 9
            };

            byte[] expected;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(packet.LockerId);
                w.Write(packet.TargetId);
                w.Write(packet.IsLocked);
                w.Write(packet.LockType);
                expected = ms.ToArray();
            }

            CollectionAssert.AreEqual(expected, PacketSerializer.SerializeRadarLock(packet));
        }

        [Test]
        public void MissileUpdate_MatchesLegacyBytes()
        {
            var packet = new MissileUpdatePacket
            {
                ShooterId = 42,
                MissileInstanceId = -12345,
                TargetId = 99,
                IsTracking = true
            };

            byte[] expected;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(packet.ShooterId);
                w.Write(packet.MissileInstanceId);
                w.Write(packet.TargetId);
                w.Write(packet.IsTracking);
                expected = ms.ToArray();
            }

            CollectionAssert.AreEqual(expected, PacketSerializer.SerializeMissileUpdate(packet));
        }

        [Test]
        public void MissilePositionSync_MatchesLegacyBytes()
        {
            var packet = new MissilePositionSyncPacket
            {
                MissileInstanceId = int.MinValue,
                PosX = -12345.5, PosY = 500.25, PosZ = 0.0,
                VelX = 300f, VelY = float.NegativeInfinity, VelZ = -1f,
                IsActive = false,
                RemovalReason = 4,
                MotorActive = true,
                ShooterId = 0x1122334455667788
            };

            byte[] expected;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(packet.MissileInstanceId);
                w.Write(packet.PosX);
                w.Write(packet.PosY);
                w.Write(packet.PosZ);
                w.Write(packet.VelX);
                w.Write(packet.VelY);
                w.Write(packet.VelZ);
                w.Write(packet.IsActive);
                w.Write(packet.RemovalReason);
                w.Write(packet.MotorActive);
                w.Write(packet.ShooterId);
                expected = ms.ToArray();
            }

            CollectionAssert.AreEqual(expected, PacketSerializer.SerializeMissilePositionSync(packet));
        }

        [Test]
        public void MissilePositionSyncFrame_MatchesTwoStepSerializePath()
        {
            // Single-buffer frame path (PERFORMANCE_PLAN Phase 1.2) must produce
            // frame bytes identical to Serialize(type, SerializeMissilePositionSync(...)).
            // ShooterId stays last so HostPacketRelay's offset-43 patch keeps working.
            var packet = new MissilePositionSyncPacket
            {
                MissileInstanceId = 31337,
                PosX = -12345.5, PosY = 500.25, PosZ = 0.0,
                VelX = 300f, VelY = float.NegativeInfinity, VelZ = -1f,
                IsActive = true,
                RemovalReason = 0,
                MotorActive = true,
                ShooterId = 0x1122334455667788
            };
            byte[] expected = PacketSerializer.Serialize(
                PacketType.MissilePositionSync, PacketSerializer.SerializeMissilePositionSync(packet));

            var writer = PacketSerializer.SerializeMissilePositionSyncFrame(packet);
            try
            {
                Assert.AreEqual(PacketWriter.FrameHeadroom, writer.DataOffset,
                    "frame must leave header headroom for the transport");
                var actual = new byte[writer.DataLength];
                Array.Copy(writer.FrameBuffer, writer.DataOffset, actual, 0, writer.DataLength);
                CollectionAssert.AreEqual(expected, actual);
            }
            finally
            {
                writer.Release();
            }
        }

        [Test]
        public void MissileLaunch_MatchesLegacyBytes()
        {
            var packet = new MissileLaunchPacket
            {
                ShooterId = 5,
                TargetId = 6,
                IsTracking = true,
                MissileType = "AIM-9L",
                SeekerType = 2,
                LaunchPosX = 1.5, LaunchPosY = 2.5, LaunchPosZ = 3.5,
                LaunchDirX = 0.0f, LaunchDirY = 0.7f, LaunchDirZ = -0.7f,
                MissileInstanceId = 31337
            };

            byte[] expected;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(packet.ShooterId);
                w.Write(packet.TargetId);
                w.Write(packet.IsTracking);
                w.Write(packet.MissileType ?? "Unknown");
                w.Write(packet.SeekerType);
                w.Write(packet.LaunchPosX);
                w.Write(packet.LaunchPosY);
                w.Write(packet.LaunchPosZ);
                w.Write(packet.LaunchDirX);
                w.Write(packet.LaunchDirY);
                w.Write(packet.LaunchDirZ);
                w.Write(packet.MissileInstanceId);
                expected = ms.ToArray();
            }

            CollectionAssert.AreEqual(expected, PacketSerializer.SerializeMissileLaunch(packet));
        }

        // ═══════════════════════════════════════════════════════════
        //  Damage / PartDestroyed / KillConfirm / ExplosionSync
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void Damage_AllFields_MatchesLegacyBytes()
        {
            var packet = new DamagePacket
            {
                VictimId = 10,
                AttackerId = 20,
                Damage = -50,
                Penetration = 120,
                DamageType = 2,
                HitPosX = 100.125, HitPosY = -200.25, HitPosZ = 300.5,
                WeaponName = "M61 Vulcan",
                AttackerLifeId = 7,
                DamageSequence = 4096,
                HitPartName = "LeftWing",
                CriticalHitChance = 15,
                MaxCriticalHits = 3,
                HitColliderPath = "Fuselage/Wing.L/Aileron",
                WeaponCategory = 1,
                VictimCampaignEntityId = 1001,
                AttackerCampaignEntityId = 2002
            };

            byte[] expected;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(packet.VictimId);
                w.Write(packet.AttackerId);
                w.Write(packet.Damage);
                w.Write(packet.Penetration);
                w.Write(packet.DamageType);
                w.Write(packet.HitPosX);
                w.Write(packet.HitPosY);
                w.Write(packet.HitPosZ);
                w.Write(packet.WeaponName ?? "Unknown");
                w.Write(packet.AttackerLifeId);
                w.Write(packet.DamageSequence);
                w.Write(packet.HitPartName ?? "");
                w.Write(packet.CriticalHitChance);
                w.Write(packet.MaxCriticalHits);
                w.Write(packet.HitColliderPath ?? "");
                w.Write(packet.WeaponCategory);
                w.Write(packet.VictimCampaignEntityId);
                w.Write(packet.AttackerCampaignEntityId);
                expected = ms.ToArray();
            }

            CollectionAssert.AreEqual(expected, PacketSerializer.SerializeDamage(packet));
        }

        [Test]
        public void PartDestroyed_MatchesLegacyBytes()
        {
            var packet = new PartDestroyedPacket { VictimId = 555, PartName = "Rudder" };

            byte[] expected;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(packet.VictimId);
                w.Write(packet.PartName ?? "");
                expected = ms.ToArray();
            }

            CollectionAssert.AreEqual(expected, PacketSerializer.SerializePartDestroyed(packet));
        }

        [Test]
        public void KillConfirm_MatchesLegacyBytes()
        {
            var packet = new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                WeaponName = "AIM-7",
                DeathSequence = 3
            };

            byte[] expected;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(packet.KillerId);
                w.Write(packet.VictimId);
                w.Write(packet.WeaponName ?? "Unknown");
                w.Write(packet.DeathSequence);
                expected = ms.ToArray();
            }

            CollectionAssert.AreEqual(expected, PacketSerializer.SerializeKillConfirm(packet));
        }

        [Test]
        public void ExplosionSync_MatchesLegacyBytes()
        {
            var packet = new ExplosionSyncPacket
            {
                ShooterId = 9,
                PosX = 1.0, PosY = 2.0, PosZ = 3.0,
                BlastRadius = 25f,
                ImpactDamage = 500,
                WeaponName = "Mk82",
                EffectPath = "Effects/ExplosionLarge",
                ExplosionType = 1,
                ImpactSurface = 2
            };

            byte[] expected;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(packet.ShooterId);
                w.Write(packet.PosX);
                w.Write(packet.PosY);
                w.Write(packet.PosZ);
                w.Write(packet.BlastRadius);
                w.Write(packet.ImpactDamage);
                w.Write(packet.WeaponName ?? "Unknown");
                w.Write(packet.EffectPath ?? "");
                w.Write(packet.ExplosionType);
                w.Write(packet.ImpactSurface);
                expected = ms.ToArray();
            }

            CollectionAssert.AreEqual(expected, PacketSerializer.SerializeExplosionSync(packet));
        }

        // ═══════════════════════════════════════════════════════════
        //  CampaignEntityState — variable turret block
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void CampaignEntityState_WithTurrets_MatchesLegacyBytes()
        {
            var packet = new CampaignEntityStatePacket
            {
                EntityId = 4242,
                EntityType = CampaignEntityStatePacket.EntityTypeVehicle,
                SequenceNumber = 17,
                DataName = "ZSU-23-4",
                FactionName = "OPFOR",
                Coalition = 1,
                PosX = 10.0, PosY = 20.0, PosZ = 30.0,
                RotX = 0f, RotY = 0.7f, RotZ = 0f, RotW = 0.7f,
                VelX = 5f, VelY = 0f, VelZ = -5f,
                AngVelX = 0f, AngVelY = 0.1f, AngVelZ = 0f,
                Flags = 3,
                Timestamp = 99.5f,
                IsAlive = true,
                Destroyed = false,
                Turrets = new[]
                {
                    new TurretAimState
                    {
                        Flags = TurretAimState.FlagEngaged | TurretAimState.FlagFiring,
                        AimOffsetX = 100f, AimOffsetY = 50f, AimOffsetZ = -100f,
                        AimVelX = 10f, AimVelY = 0f, AimVelZ = -10f
                    },
                    new TurretAimState { Flags = 0 }, // disengaged → aim omitted
                    new TurretAimState
                    {
                        Flags = TurretAimState.FlagEngaged | TurretAimState.FlagAirTarget,
                        AimOffsetX = -1f, AimOffsetY = 2f, AimOffsetZ = 3f,
                        AimVelX = 0f, AimVelY = 0f, AimVelZ = 0f
                    }
                }
            };

            byte[] expected;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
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
                    if (!turret.IsEngaged)
                        continue;
                    w.Write(turret.AimOffsetX);
                    w.Write(turret.AimOffsetY);
                    w.Write(turret.AimOffsetZ);
                    w.Write(turret.AimVelX);
                    w.Write(turret.AimVelY);
                    w.Write(turret.AimVelZ);
                }
                expected = ms.ToArray();
            }

            CollectionAssert.AreEqual(expected, PacketSerializer.SerializeCampaignEntityState(packet));
        }

        [Test]
        public void CampaignEntityStateFrame_MatchesTwoStepSerializePath()
        {
            // Single-buffer frame path (PERFORMANCE_PLAN Phase 1.2) must produce
            // frame bytes identical to Serialize(type, SerializeCampaignEntityState(...)),
            // including the variable-length turret block.
            var packet = new CampaignEntityStatePacket
            {
                EntityId = 4242,
                EntityType = CampaignEntityStatePacket.EntityTypeVehicle,
                SequenceNumber = 17,
                DataName = "ZSU-23-4",
                FactionName = "OPFOR",
                Coalition = 1,
                PosX = 10.0, PosY = 20.0, PosZ = 30.0,
                RotX = 0f, RotY = 0.7f, RotZ = 0f, RotW = 0.7f,
                VelX = 5f, VelY = 0f, VelZ = -5f,
                AngVelX = 0f, AngVelY = 0.1f, AngVelZ = 0f,
                Flags = 3,
                Timestamp = 99.5f,
                IsAlive = true,
                Destroyed = false,
                Turrets = new[]
                {
                    new TurretAimState
                    {
                        Flags = TurretAimState.FlagEngaged | TurretAimState.FlagFiring,
                        AimOffsetX = 100f, AimOffsetY = 50f, AimOffsetZ = -100f,
                        AimVelX = 10f, AimVelY = 0f, AimVelZ = -10f
                    },
                    new TurretAimState { Flags = 0 }, // disengaged → aim omitted
                }
            };
            byte[] expected = PacketSerializer.Serialize(
                PacketType.CampaignEntityState, PacketSerializer.SerializeCampaignEntityState(packet));

            var writer = PacketSerializer.SerializeCampaignEntityStateFrame(packet);
            try
            {
                Assert.AreEqual(PacketWriter.FrameHeadroom, writer.DataOffset,
                    "frame must leave header headroom for the transport");
                var actual = new byte[writer.DataLength];
                Array.Copy(writer.FrameBuffer, writer.DataOffset, actual, 0, writer.DataLength);
                CollectionAssert.AreEqual(expected, actual);
            }
            finally
            {
                writer.Release();
            }
        }

        // ═══════════════════════════════════════════════════════════
        //  LobbyState — most structurally complex packet
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void LobbyState_WithPlayers_MatchesLegacyBytes()
        {
            var packet = new LobbyStatePacket
            {
                HostName = "HostPlayer",
                MapName = "Khark Island",
                SpawnType = (LobbySpawnType)1,
                GameStarted = true,
                GameLoading = false,
                AircraftCollisionsEnabled = true,
                TimeOfDay = (TimeOfDay)2,
                GameMode = (MultiplayerGameMode)1,
                MaxPlayersTotal = 12,
                TeamCount = 2,
                Revision = 33,
                CampaignName = "Desert Storm",
                CampaignMissionName = "Mission 3",
                ArenaMissionName = "arena_m3",
                CampaignDisplayName = "Desert Storm Display",
                CampaignMissionDisplayName = "M3 Display",
                ArenaMissionDisplayName = "Arena M3 Display",
                CampaignAllowCustomLoadouts = true,
                CampaignRespawnEnabled = false,
                Players = new[]
                {
                    new LobbyPlayerInfo
                    {
                        PeerId = 1, PlayerName = "Alice", SelectedAirfield = "North",
                        SelectedAircraft = "F-14A", SelectedLoadout = "AA Heavy",
                        IsReady = true, IsLoaded = true, IsHost = true,
                        Team = (MultiplayerTeam)1,
                        IsModsVerified = true, IsModSyncing = false
                    },
                    new LobbyPlayerInfo
                    {
                        PeerId = 2, PlayerName = "Боб", SelectedAirfield = "",
                        SelectedAircraft = "MiG-21", SelectedLoadout = null,
                        IsReady = false, IsLoaded = false, IsHost = false,
                        Team = (MultiplayerTeam)2,
                        IsModsVerified = false, IsModSyncing = true
                    }
                }
            };

            byte[] expected;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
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

                w.Write(playerCount);
                if (packet.Players != null)
                {
                    foreach (var player in packet.Players)
                    {
                        w.Write(player.IsModsVerified);
                        w.Write(player.IsModSyncing);
                    }
                }

                w.Write(packet.CampaignName ?? "");
                w.Write(packet.CampaignMissionName ?? "");
                w.Write(packet.ArenaMissionName ?? "");
                w.Write(packet.CampaignDisplayName ?? "");
                w.Write(packet.CampaignMissionDisplayName ?? "");
                w.Write(packet.ArenaMissionDisplayName ?? "");
                w.Write(packet.CampaignAllowCustomLoadouts);
                w.Write(packet.CampaignRespawnEnabled);

                expected = ms.ToArray();
            }

            CollectionAssert.AreEqual(expected, PacketSerializer.SerializeLobbyState(packet));
        }

        // ═══════════════════════════════════════════════════════════
        //  ModManifest — raw byte[] payload path
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void ModManifest_WithBinaryData_MatchesLegacyBytes()
        {
            var manifest = new byte[513];
            for (int i = 0; i < manifest.Length; i++)
                manifest[i] = (byte)(i * 31);

            var packet = new ModManifestPacket
            {
                PeerId = 314159,
                ManifestData = manifest,
                ModVersion = "0.4.1"
            };

            byte[] expected;
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms))
            {
                w.Write(packet.PeerId);
                w.Write(packet.ManifestData?.Length ?? 0);
                if (packet.ManifestData != null && packet.ManifestData.Length > 0)
                    w.Write(packet.ManifestData);
                w.Write(packet.ModVersion ?? "");
                expected = ms.ToArray();
            }

            CollectionAssert.AreEqual(expected, PacketSerializer.SerializeModManifest(packet));
        }

        // ═══════════════════════════════════════════════════════════
        //  Reader parity — reference-built compact bytes must deserialize
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void Deserialize_ReferenceCompactAircraftStateBytes_Roundtrips()
        {
            var state = MakeAircraftState("F/A-18C №7");
            byte[] wire = ExpectedCompactAircraftState(state);

            var result = PacketSerializer.DeserializeAircraftState(wire);

            Assert.AreEqual(state.PlayerId, result.PlayerId);
            Assert.AreEqual(state.SequenceNumber, result.SequenceNumber);
            Assert.AreEqual(state.AircraftType, result.AircraftType);
            Assert.AreEqual(state.PosX, result.PosX);
            Assert.AreEqual(
                BitConverter.DoubleToInt64Bits(-0.0),
                BitConverter.DoubleToInt64Bits(result.PosY),
                "-0.0 must survive bit-exactly (positions stay full doubles)");
            Assert.AreEqual(state.PosZ, result.PosZ);
            // NaN / +Inf velocities are sanitized by quantization, never
            // propagated to remote sims.
            Assert.IsFalse(float.IsNaN(result.VelX), "NaN must be sanitized to 0");
            Assert.AreEqual(0f, result.VelX);
            Assert.IsFalse(float.IsInfinity(result.VelY), "+Inf must clamp to wire max");
            Assert.AreEqual(short.MaxValue / 32f, result.VelY);
            Assert.AreEqual(state.BrakeState, result.BrakeState, 1f / 255f);
            Assert.AreEqual(state.Flags, result.Flags);
            Assert.AreEqual(state.Timestamp, result.Timestamp);
        }

        [Test]
        public void Deserialize_TruncatedData_ReturnsDefault_AndReaderRecovers()
        {
            byte[] valid = PacketSerializer.SerializeWeaponFire(new WeaponFirePacket
            {
                PlayerId = 8, WeaponType = 1, WeaponIndex = 2, TargetId = 16
            });

            // Truncated mid-packet: SafeRead must return default, not throw,
            // and the pooled reader must still work for the next packet.
            byte[] aircraftBytes = ExpectedCompactAircraftState(MakeAircraftState("F-5E"));
            var brokenAircraft = new byte[20];
            Array.Copy(aircraftBytes, brokenAircraft, 20);
            var broken = PacketSerializer.DeserializeAircraftState(brokenAircraft);
            Assert.IsNull(broken.AircraftType); // default(AircraftStatePacket)

            var ok = PacketSerializer.DeserializeWeaponFire(valid);
            Assert.AreEqual(8UL, ok.PlayerId);
            Assert.AreEqual(16UL, ok.TargetId);
        }
    }
}
