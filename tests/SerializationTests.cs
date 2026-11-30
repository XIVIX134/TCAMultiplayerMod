using System;
using NUnit.Framework;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class SerializationTests
    {
        // ═══════════════════════════════════════════════════════════
        //  Framing: [PacketType byte][payload bytes…]
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void Frame_Roundtrip_WithPayload()
        {
            var payload = new byte[] { 0x01, 0x02, 0x03 };
            byte[] framed = PacketSerializer.Serialize(PacketType.AircraftState, payload);
            var (type, extracted) = PacketSerializer.Deserialize(framed);

            Assert.AreEqual(PacketType.AircraftState, type);
            CollectionAssert.AreEqual(payload, extracted);
        }

        [Test]
        public void Frame_Roundtrip_NullPayload()
        {
            byte[] framed = PacketSerializer.Serialize(PacketType.Ping, null);
            var (type, payload) = PacketSerializer.Deserialize(framed);

            Assert.AreEqual(PacketType.Ping, type);
            Assert.IsNull(payload);
        }

        [Test]
        public void Frame_Roundtrip_EmptyPayload()
        {
            byte[] framed = PacketSerializer.Serialize(PacketType.Pong, new byte[0]);
            var (type, payload) = PacketSerializer.Deserialize(framed);

            Assert.AreEqual(PacketType.Pong, type);
            Assert.IsNull(payload); // Length 1 (just type byte) → no payload extracted
        }

        [Test]
        public void Frame_Deserialize_EmptyData_ReturnsDefault()
        {
            var (type, payload) = PacketSerializer.Deserialize(new byte[0]);

            Assert.AreEqual((PacketType)0, type);
            Assert.IsNull(payload);
        }

        [Test]
        public void Frame_Deserialize_NullData_ReturnsDefault()
        {
            var (type, payload) = PacketSerializer.Deserialize(null);

            Assert.AreEqual((PacketType)0, type);
            Assert.IsNull(payload);
        }

        [Test]
        public void Frame_UnknownPacketType_StillDeserializes()
        {
            byte[] raw = new byte[] { 255, 0xAA, 0xBB };
            var (type, payload) = PacketSerializer.Deserialize(raw);

            Assert.AreEqual((PacketType)255, type);
            CollectionAssert.AreEqual(new byte[] { 0xAA, 0xBB }, payload);
        }

        [Test]
        public void Frame_SingleTypeByte_NoPayload()
        {
            byte[] raw = new byte[] { (byte)PacketType.Ping };
            var (type, payload) = PacketSerializer.Deserialize(raw);

            Assert.AreEqual(PacketType.Ping, type);
            Assert.IsNull(payload);
        }

        // ═══════════════════════════════════════════════════════════
        //  AircraftStatePacket — most complex packet
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void AircraftState_Roundtrip()
        {
            // Compact wire format quantizes rotation/velocity/controls, so the
            // round trip is tolerance-based. Sequence < 20 keeps the aircraft
            // type on the wire (ShouldSendAircraftType).
            var original = new AircraftStatePacket
            {
                PlayerId = 42,
                SequenceNumber = 5,
                AircraftType = "F-16C",
                PosX = 1000.5, PosY = 2000.5, PosZ = 3000.5,
                RotX = 0.1f, RotY = 0.2f, RotZ = 0.3f, RotW = 0.9f,
                VelX = 100f, VelY = 0f, VelZ = 200f,
                AngVelX = 0.01f, AngVelY = -0.02f, AngVelZ = 0.03f,
                Throttle = 0.8f,
                Pitch = -0.5f,
                Roll = 0.3f,
                Yaw = 0.1f,
                NozzleAngle = 45.5f,
                SpeedKIAS = 350.0f, // not on the wire — reconstructed from velocity
                BrakeState = 0.25f,
                Flags = 0b00000101, // Afterburner + FlapsDown
                Timestamp = 1.5f
            };

            byte[] data = PacketSerializer.SerializeAircraftState(original);
            var result = PacketSerializer.DeserializeAircraftState(data);

            Assert.AreEqual(original.PlayerId, result.PlayerId);
            Assert.AreEqual(original.SequenceNumber, result.SequenceNumber);
            Assert.AreEqual(original.AircraftType, result.AircraftType);
            Assert.AreEqual(original.PosX, result.PosX, 0.001);
            Assert.AreEqual(original.PosY, result.PosY, 0.001);
            Assert.AreEqual(original.PosZ, result.PosZ, 0.001);

            // Rotation is normalized then quantized (smallest-three, 10 bits per
            // component) — compare against the normalized input.
            float norm = (float)System.Math.Sqrt(
                0.1f * 0.1f + 0.2f * 0.2f + 0.3f * 0.3f + 0.9f * 0.9f);
            Assert.AreEqual(0.1f / norm, result.RotX, 0.002f);
            Assert.AreEqual(0.2f / norm, result.RotY, 0.002f);
            Assert.AreEqual(0.3f / norm, result.RotZ, 0.002f);
            Assert.AreEqual(0.9f / norm, result.RotW, 0.002f);

            Assert.AreEqual(original.VelX, result.VelX, 1f / 32f);
            Assert.AreEqual(original.VelY, result.VelY, 1f / 32f);
            Assert.AreEqual(original.VelZ, result.VelZ, 1f / 32f);
            Assert.AreEqual(original.AngVelX, result.AngVelX, 0.001f);
            Assert.AreEqual(original.AngVelY, result.AngVelY, 0.001f);
            Assert.AreEqual(original.AngVelZ, result.AngVelZ, 0.001f);
            Assert.AreEqual(original.Throttle, result.Throttle, 1f / 255f);
            Assert.AreEqual(original.Pitch, result.Pitch, 1f / 127f);
            Assert.AreEqual(original.Roll, result.Roll, 1f / 127f);
            Assert.AreEqual(original.Yaw, result.Yaw, 1f / 127f);
            Assert.AreEqual(original.NozzleAngle, result.NozzleAngle, 0.51f); // 1° steps

            // SpeedKIAS is reconstructed from velocity magnitude in knots.
            float expectedKnots = (float)System.Math.Sqrt(100f * 100f + 200f * 200f)
                * PacketSerializer.MetersPerSecondToKnots;
            Assert.AreEqual(expectedKnots, result.SpeedKIAS, 0.5f);

            Assert.AreEqual(original.BrakeState, result.BrakeState, 1f / 255f);
            Assert.AreEqual(original.Flags, result.Flags);
            Assert.AreEqual(original.Timestamp, result.Timestamp, 0.001f);
        }

        [Test]
        public void AircraftState_FlagHelpers_Roundtrip()
        {
            var original = new AircraftStatePacket
            {
                PlayerId = 1,
                SequenceNumber = 1,
                AircraftType = "AV-8B",
                Flags = 0
            };
            original.Afterburner = true;
            original.GearDown = true;
            original.FlapsDown = false;
            original.IsFiring = true;
            original.IsFlareFiring = false;
            original.IsChaffFiring = false;
            original.IsNavMode = false;
            original.IsWeightOnWheels = true;

            byte[] data = PacketSerializer.SerializeAircraftState(original);
            var result = PacketSerializer.DeserializeAircraftState(data);

            Assert.IsTrue(result.Afterburner);
            Assert.IsTrue(result.GearDown);
            Assert.IsFalse(result.FlapsDown);
            Assert.IsTrue(result.IsFiring);
            Assert.IsFalse(result.IsFlareFiring);
            Assert.IsFalse(result.IsChaffFiring);
            Assert.IsFalse(result.IsNavMode);
            Assert.IsTrue(result.IsWeightOnWheels);
        }

        [Test]
        public void AircraftState_CarriesNativeControlAndCountermeasureState()
        {
            var packet = new AircraftStatePacket
            {
                Pitch = -0.25f,
                Roll = 0.5f,
                Yaw = 0.75f,
                Throttle = 0.8f,
                NozzleAngle = 45f,
                IsFiring = true,
                IsFlareFiring = true,
                IsChaffFiring = true
            };

            byte[] data = PacketSerializer.SerializeAircraftState(packet);
            var result = PacketSerializer.DeserializeAircraftState(data);

            // Controls are quantized on the wire (sbyte/byte fixed point).
            Assert.AreEqual(packet.Pitch, result.Pitch, 1f / 127f);
            Assert.AreEqual(packet.Roll, result.Roll, 1f / 127f);
            Assert.AreEqual(packet.Yaw, result.Yaw, 1f / 127f);
            Assert.AreEqual(packet.Throttle, result.Throttle, 1f / 255f);
            Assert.AreEqual(packet.NozzleAngle, result.NozzleAngle, 0.51f);
            Assert.IsTrue(result.IsFiring);
            Assert.IsTrue(result.IsFlareFiring);
            Assert.IsTrue(result.IsChaffFiring);
        }

        [Test]
        public void DeprecatedMechanicPacketSlots_RemainReserved()
        {
#pragma warning disable CS0618
            Assert.AreEqual(20, (byte)PacketType.ControlInput);
            Assert.AreEqual(35, (byte)PacketType.CountermeasureDeploy);
            Assert.AreEqual(42, (byte)PacketType.ProjectileImpact);
#pragma warning restore CS0618
        }

        [Test]
        public void AircraftState_AllZeros_Roundtrip()
        {
            var original = new AircraftStatePacket
            {
                PlayerId = 0,
                SequenceNumber = 0,
                AircraftType = "",
                PosX = 0, PosY = 0, PosZ = 0,
                RotX = 0, RotY = 0, RotZ = 0, RotW = 0,
                VelX = 0, VelY = 0, VelZ = 0,
                AngVelX = 0, AngVelY = 0, AngVelZ = 0,
                Throttle = 0, Pitch = 0, Roll = 0, Yaw = 0,
                NozzleAngle = 0, SpeedKIAS = 0, BrakeState = 0,
                Flags = 0, Timestamp = 0
            };

            byte[] data = PacketSerializer.SerializeAircraftState(original);
            var result = PacketSerializer.DeserializeAircraftState(data);

            Assert.AreEqual(0UL, result.PlayerId);
            Assert.AreEqual(0u, result.SequenceNumber);
            // Empty aircraft type is never put on the wire → null after deserialize.
            Assert.IsNull(result.AircraftType);
            Assert.AreEqual(0.0, result.PosX, 0.001);
            Assert.AreEqual(0.0, result.PosY, 0.001);
            Assert.AreEqual(0.0, result.PosZ, 0.001);
            Assert.AreEqual(0, result.Flags);
            Assert.AreEqual(0f, result.Timestamp, 0.001f);
        }

        [Test]
        public void AircraftState_MaxValues_ClampInsteadOfCorrupting()
        {
            var original = new AircraftStatePacket
            {
                PlayerId = ulong.MaxValue,
                SequenceNumber = uint.MaxValue,
                AircraftType = "MaxTest",
                PosX = double.MaxValue,
                PosY = double.MaxValue,
                PosZ = double.MaxValue,
                RotX = float.MaxValue,
                RotY = float.MaxValue,
                RotZ = float.MaxValue,
                RotW = float.MaxValue,
                VelX = float.MaxValue,
                VelY = float.MaxValue,
                VelZ = float.MaxValue,
                Throttle = float.MaxValue,
                Flags = byte.MaxValue,
                Timestamp = float.MaxValue
            };

            byte[] data = PacketSerializer.SerializeAircraftState(original);
            var result = PacketSerializer.DeserializeAircraftState(data);

            Assert.AreEqual(ulong.MaxValue, result.PlayerId);
            Assert.AreEqual(uint.MaxValue, result.SequenceNumber);
            Assert.AreEqual(double.MaxValue, result.PosX); // doubles stay full precision

            // uint.MaxValue % 64 != 0 → type omitted on this packet.
            Assert.IsNull(result.AircraftType);

            // Rotation (MaxValue, MaxValue, MaxValue, MaxValue) normalizes to
            // (0.5, 0.5, 0.5, 0.5) before quantization.
            Assert.AreEqual(0.5f, result.RotX, 0.002f);
            Assert.AreEqual(0.5f, result.RotY, 0.002f);
            Assert.AreEqual(0.5f, result.RotZ, 0.002f);
            Assert.AreEqual(0.5f, result.RotW, 0.002f);

            // Velocity and throttle clamp to the wire range.
            Assert.AreEqual(short.MaxValue / 32f, result.VelX);
            Assert.AreEqual(short.MaxValue / 32f, result.VelY);
            Assert.AreEqual(short.MaxValue / 32f, result.VelZ);
            Assert.AreEqual(1f, result.Throttle);

            Assert.AreEqual(byte.MaxValue, result.Flags);
            Assert.AreEqual(float.MaxValue, result.Timestamp);
        }

        [Test]
        public void AircraftState_NullAircraftType_DeserializesAsNull()
        {
            var original = new AircraftStatePacket
            {
                PlayerId = 1,
                SequenceNumber = 1,
                AircraftType = null
            };

            byte[] data = PacketSerializer.SerializeAircraftState(original);
            var result = PacketSerializer.DeserializeAircraftState(data);

            Assert.IsNull(result.AircraftType);
        }

        [Test]
        public void AircraftState_Truncated_ReturnsDefault()
        {
            // minBytes = 64; giving 5 triggers length check
            var result = PacketSerializer.DeserializeAircraftState(new byte[5]);
            Assert.AreEqual(0UL, result.PlayerId);
            Assert.AreEqual(0u, result.SequenceNumber);
        }

        [Test]
        public void AircraftState_OneByteBelowMinimum_ReturnsDefault()
        {
            var result = PacketSerializer.DeserializeAircraftState(new byte[63]);
            Assert.AreEqual(0UL, result.PlayerId);
        }

        [Test]
        public void AircraftState_NullData_ReturnsDefault()
        {
            var result = PacketSerializer.DeserializeAircraftState(null);
            Assert.AreEqual(0UL, result.PlayerId);
        }

        [Test]
        public void AircraftState_MidStreamTruncation_ReturnsDefault()
        {
            // 64 bytes passes the minBytes floor, but the HasType wire flag is
            // set (payload offset 12) with a string length that exceeds the
            // remaining bytes → EndOfStreamException → default.
            var data = new byte[64];
            data[12] = 0x01; // WireFlags: HasAircraftType
            data[13] = 0x7F; // string length 127 > remaining bytes
            var result = PacketSerializer.DeserializeAircraftState(data);
            Assert.AreEqual(0UL, result.PlayerId);
        }

        // ═══════════════════════════════════════════════════════════
        //  LobbyStatePacket — nested array of LobbyPlayerInfo
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void LobbyState_Roundtrip_WithPlayers()
        {
            var original = new LobbyStatePacket
            {
                HostName = "TopGun",
                MapName = "Valley",
                SpawnType = LobbySpawnType.Runway,
                GameStarted = false,
                GameLoading = true,
                AircraftCollisionsEnabled = true,
                CampaignAllowCustomLoadouts = true,
                TimeOfDay = TimeOfDay.Evening,
                GameMode = MultiplayerGameMode.TeamDogfight,
                MaxPlayersTotal = 8,
                TeamCount = 4,
                Revision = 42,
                Players = new[]
                {
                    new LobbyPlayerInfo
                    {
                        PeerId = 1,
                        PlayerName = "Maverick",
                        SelectedAirfield = "Miramar",
                        SelectedAircraft = "F-14A",
                        SelectedLoadout = "CAP",
                        IsReady = true,
                        IsLoaded = false,
                        IsHost = true,
                        Team = MultiplayerTeam.Team1,
                        IsModsVerified = true,
                        IsModSyncing = false
                    },
                    new LobbyPlayerInfo
                    {
                        PeerId = 2,
                        PlayerName = "Goose",
                        SelectedAirfield = "Miramar",
                        SelectedAircraft = "F-14A",
                        SelectedLoadout = "Clean",
                        IsReady = true,
                        IsLoaded = true,
                        IsHost = false,
                        Team = MultiplayerTeam.Team4,
                        IsModsVerified = true,
                        IsModSyncing = true
                    }
                }
            };

            byte[] data = PacketSerializer.SerializeLobbyState(original);
            var result = PacketSerializer.DeserializeLobbyState(data);

            Assert.IsNotNull(result);
            Assert.AreEqual(original.HostName, result.HostName);
            Assert.AreEqual(original.MapName, result.MapName);
            Assert.AreEqual(original.SpawnType, result.SpawnType);
            Assert.AreEqual(original.GameStarted, result.GameStarted);
            Assert.AreEqual(original.GameLoading, result.GameLoading);
            Assert.AreEqual(original.AircraftCollisionsEnabled, result.AircraftCollisionsEnabled);
            Assert.AreEqual(original.CampaignAllowCustomLoadouts, result.CampaignAllowCustomLoadouts);
            Assert.AreEqual(original.TimeOfDay, result.TimeOfDay);
            Assert.AreEqual(original.GameMode, result.GameMode);
            Assert.AreEqual(original.MaxPlayersTotal, result.MaxPlayersTotal);
            Assert.AreEqual(original.TeamCount, result.TeamCount);
            Assert.AreEqual(original.Revision, result.Revision);

            Assert.IsNotNull(result.Players);
            Assert.AreEqual(2, result.Players.Length);

            // Player 0
            Assert.AreEqual(1UL, result.Players[0].PeerId);
            Assert.AreEqual("Maverick", result.Players[0].PlayerName);
            Assert.AreEqual("Miramar", result.Players[0].SelectedAirfield);
            Assert.AreEqual("F-14A", result.Players[0].SelectedAircraft);
            Assert.AreEqual("CAP", result.Players[0].SelectedLoadout);
            Assert.IsTrue(result.Players[0].IsReady);
            Assert.IsFalse(result.Players[0].IsLoaded);
            Assert.IsTrue(result.Players[0].IsHost);
            Assert.AreEqual(MultiplayerTeam.Team1, result.Players[0].Team);
            Assert.IsTrue(result.Players[0].HasModCompatibilityState);
            Assert.IsTrue(result.Players[0].IsModsVerified);
            Assert.IsFalse(result.Players[0].IsModSyncing);

            // Player 1
            Assert.AreEqual(2UL, result.Players[1].PeerId);
            Assert.AreEqual("Goose", result.Players[1].PlayerName);
            Assert.AreEqual("Miramar", result.Players[1].SelectedAirfield);
            Assert.AreEqual("F-14A", result.Players[1].SelectedAircraft);
            Assert.AreEqual("Clean", result.Players[1].SelectedLoadout);
            Assert.IsTrue(result.Players[1].IsReady);
            Assert.IsTrue(result.Players[1].IsLoaded);
            Assert.IsFalse(result.Players[1].IsHost);
            Assert.AreEqual(MultiplayerTeam.Team4, result.Players[1].Team);
            Assert.IsTrue(result.Players[1].HasModCompatibilityState);
            Assert.IsTrue(result.Players[1].IsModsVerified);
            Assert.IsTrue(result.Players[1].IsModSyncing);
        }

        [Test]
        public void LobbyState_EmptyPlayers_Roundtrip()
        {
            var original = new LobbyStatePacket
            {
                HostName = "Host",
                MapName = "TestMap",
                Players = new LobbyPlayerInfo[0]
            };

            byte[] data = PacketSerializer.SerializeLobbyState(original);
            var result = PacketSerializer.DeserializeLobbyState(data);

            Assert.IsNotNull(result);
            Assert.IsNotNull(result.Players);
            Assert.AreEqual(0, result.Players.Length);
        }

        [Test]
        public void LobbyState_NullPlayers_SerializesAsZeroCount()
        {
            var original = new LobbyStatePacket
            {
                HostName = "Host",
                MapName = "TestMap",
                Players = null
            };

            byte[] data = PacketSerializer.SerializeLobbyState(original);
            var result = PacketSerializer.DeserializeLobbyState(data);

            Assert.IsNotNull(result);
            Assert.IsNotNull(result.Players);
            Assert.AreEqual(0, result.Players.Length);
        }

        [Test]
        public void LobbyState_NullStringFields_SerializeDefaults()
        {
            var original = new LobbyStatePacket
            {
                HostName = null,
                MapName = null,
                Players = new[]
                {
                    new LobbyPlayerInfo
                    {
                        PeerId = 1,
                        PlayerName = null,
                        SelectedAirfield = null,
                        SelectedAircraft = null
                    }
                }
            };

            byte[] data = PacketSerializer.SerializeLobbyState(original);
            var result = PacketSerializer.DeserializeLobbyState(data);

            Assert.IsNotNull(result);
            Assert.AreEqual("Host", result.HostName);   // null → "Host"
            Assert.AreEqual("", result.MapName);          // null → ""
            Assert.AreEqual("Player", result.Players[0].PlayerName);    // null → "Player"
            Assert.AreEqual("", result.Players[0].SelectedAirfield);    // null → ""
            Assert.AreEqual("", result.Players[0].SelectedAircraft);     // null → ""
            Assert.IsNull(result.Players[0].SelectedLoadout);
        }

        [Test]
        public void LobbyState_Truncated_ReturnsNull()
        {
            // LobbyStatePacket is a class → default is null
            // minBytes = 11
            var result = PacketSerializer.DeserializeLobbyState(new byte[3]);
            Assert.IsNull(result);
        }

        [Test]
        public void LobbyState_NullData_ReturnsNull()
        {
            var result = PacketSerializer.DeserializeLobbyState(null);
            Assert.IsNull(result);
        }

        // ═══════════════════════════════════════════════════════════
        //  LobbyPlayerJoinedPacket — simple struct
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void LobbyPlayerJoined_Roundtrip()
        {
            var original = new LobbyPlayerJoinedPacket
            {
                PeerId = 999,
                PlayerName = "Viper"
            };

            byte[] data = PacketSerializer.SerializeLobbyPlayerJoined(original);
            var result = PacketSerializer.DeserializeLobbyPlayerJoined(data);

            Assert.AreEqual(original.PeerId, result.PeerId);
            Assert.AreEqual(original.PlayerName, result.PlayerName);
        }

        [Test]
        public void LobbyPlayerJoined_NullName_SerializesAsPlayer()
        {
            var original = new LobbyPlayerJoinedPacket
            {
                PeerId = 1,
                PlayerName = null
            };

            byte[] data = PacketSerializer.SerializeLobbyPlayerJoined(original);
            var result = PacketSerializer.DeserializeLobbyPlayerJoined(data);

            Assert.AreEqual("Player", result.PlayerName);
        }

        [Test]
        public void LobbyTeamSelect_Roundtrip()
        {
            var original = new LobbyTeamSelectPacket
            {
                PeerId = 77,
                Team = MultiplayerTeam.Team3
            };

            byte[] data = PacketSerializer.SerializeLobbyTeamSelect(original);
            var result = PacketSerializer.DeserializeLobbyTeamSelect(data);

            Assert.AreEqual(original.PeerId, result.PeerId);
            Assert.AreEqual(original.Team, result.Team);
        }

        [Test]
        public void LobbyPlayerJoined_Truncated_ReturnsDefault()
        {
            // minBytes = 9
            var result = PacketSerializer.DeserializeLobbyPlayerJoined(new byte[3]);
            Assert.AreEqual(0UL, result.PeerId);
        }

        [Test]
        public void LobbyPlayerJoined_NullData_ReturnsDefault()
        {
            var result = PacketSerializer.DeserializeLobbyPlayerJoined(null);
            Assert.AreEqual(0UL, result.PeerId);
        }

        // ═══════════════════════════════════════════════════════════
        //  Additional packet roundtrips (coverage)
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void RadarLock_Roundtrip()
        {
            var original = new RadarLockPacket
            {
                LockerId = 10,
                TargetId = 20,
                IsLocked = true,
                LockType = 0, // radar
                AircraftStream = 37
            };

            byte[] data = PacketSerializer.SerializeRadarLock(original);
            var result = PacketSerializer.DeserializeRadarLock(data);

            Assert.AreEqual(original.LockerId, result.LockerId);
            Assert.AreEqual(original.TargetId, result.TargetId);
            Assert.AreEqual(original.IsLocked, result.IsLocked);
            Assert.AreEqual(original.LockType, result.LockType);
            Assert.AreEqual(original.AircraftStream, result.AircraftStream);
        }

        [Test]
        public void DeathReport_Roundtrip()
        {
            var original = new DeathReportPacket
            {
                VictimId = 2,
                KillerId = 1,
                LifeId = 9,
                WeaponName = "AIM-120B",
                Reason = "killed"
            };

            byte[] data = PacketSerializer.SerializeDeathReport(original);
            var result = PacketSerializer.DeserializeDeathReport(data);

            Assert.AreEqual(original.VictimId, result.VictimId);
            Assert.AreEqual(original.KillerId, result.KillerId);
            Assert.AreEqual(original.LifeId, result.LifeId);
            Assert.AreEqual(original.WeaponName, result.WeaponName);
            Assert.AreEqual(original.Reason, result.Reason);
        }

        [Test]
        public void ScoreEvent_Roundtrip()
        {
            var original = new ScoreEventPacket
            {
                VictimId = 2,
                KillerId = 1,
                LifeId = 9,
                WeaponName = "Fire",
                Reason = "recent-remote-damage"
            };

            byte[] data = PacketSerializer.SerializeScoreEvent(original);
            var result = PacketSerializer.DeserializeScoreEvent(data);

            Assert.AreEqual(original.VictimId, result.VictimId);
            Assert.AreEqual(original.KillerId, result.KillerId);
            Assert.AreEqual(original.LifeId, result.LifeId);
            Assert.AreEqual(original.WeaponName, result.WeaponName);
            Assert.AreEqual(original.Reason, result.Reason);
        }

        [Test]
        public void ScoreEvent_CampaignSentinel_Roundtrip()
        {
            var original = new ScoreEventPacket
            {
                VictimId = ScoreEventPacket.CampaignVictimSentinelId,
                KillerId = 3,
                LifeId = 77,   // campaign entity id rides LifeId
                WeaponName = "AGM-65",
                Reason = ScoreEventPacket.EncodeCampaignReason(12, "SA-8 Gecko")
            };

            byte[] data = PacketSerializer.SerializeScoreEvent(original);
            var result = PacketSerializer.DeserializeScoreEvent(data);

            Assert.AreEqual(ScoreEventPacket.CampaignVictimSentinelId, result.VictimId);
            Assert.AreEqual(3UL, result.KillerId);
            Assert.AreEqual(77u, result.LifeId);
            Assert.AreEqual("AGM-65", result.WeaponName);

            Assert.IsTrue(ScoreEventPacket.TryDecodeCampaignReason(result.Reason, out byte typeCode, out string victimName));
            Assert.AreEqual((byte)12, typeCode);
            Assert.AreEqual("SA-8 Gecko", victimName);
        }

        [Test]
        public void CampaignReason_Roundtrip()
        {
            string encoded = ScoreEventPacket.EncodeCampaignReason(7, "T-55");
            Assert.AreEqual("7:T-55", encoded);

            Assert.IsTrue(ScoreEventPacket.TryDecodeCampaignReason(encoded, out byte typeCode, out string victimName));
            Assert.AreEqual((byte)7, typeCode);
            Assert.AreEqual("T-55", victimName);
        }

        [Test]
        public void CampaignReason_NameWithColons_Roundtrip()
        {
            string encoded = ScoreEventPacket.EncodeCampaignReason(5, "Convoy: Alpha: Bravo");

            Assert.IsTrue(ScoreEventPacket.TryDecodeCampaignReason(encoded, out byte typeCode, out string victimName));
            Assert.AreEqual((byte)5, typeCode);
            Assert.AreEqual("Convoy: Alpha: Bravo", victimName);
        }

        [Test]
        public void CampaignReason_NullOrEmptyName_Roundtrip()
        {
            Assert.AreEqual("7:", ScoreEventPacket.EncodeCampaignReason(7, null));

            Assert.IsTrue(ScoreEventPacket.TryDecodeCampaignReason("7:", out byte typeCode, out string victimName));
            Assert.AreEqual((byte)7, typeCode);
            Assert.AreEqual(string.Empty, victimName);

            // Type code zero is a legal encoded value (TargetType.None).
            Assert.IsTrue(ScoreEventPacket.TryDecodeCampaignReason("0:Ground target", out typeCode, out victimName));
            Assert.AreEqual((byte)0, typeCode);
            Assert.AreEqual("Ground target", victimName);
        }

        [Test]
        public void CampaignReason_MalformedInputs_DegradeGracefully()
        {
            // Null / empty: decode fails, name degrades to empty string.
            Assert.IsFalse(ScoreEventPacket.TryDecodeCampaignReason(null, out byte typeCode, out string victimName));
            Assert.AreEqual((byte)0, typeCode);
            Assert.AreEqual(string.Empty, victimName);

            Assert.IsFalse(ScoreEventPacket.TryDecodeCampaignReason("", out typeCode, out victimName));
            Assert.AreEqual((byte)0, typeCode);
            Assert.AreEqual(string.Empty, victimName);

            // No colon: whole string becomes the victim name with type code 0.
            Assert.IsFalse(ScoreEventPacket.TryDecodeCampaignReason("recent-remote-damage", out typeCode, out victimName));
            Assert.AreEqual((byte)0, typeCode);
            Assert.AreEqual("recent-remote-damage", victimName);

            // Leading colon: empty type segment is rejected, name preserved.
            Assert.IsFalse(ScoreEventPacket.TryDecodeCampaignReason(":Tank", out typeCode, out victimName));
            Assert.AreEqual((byte)0, typeCode);
            Assert.AreEqual(":Tank", victimName);

            // Non-numeric type code.
            Assert.IsFalse(ScoreEventPacket.TryDecodeCampaignReason("abc:def", out typeCode, out victimName));
            Assert.AreEqual((byte)0, typeCode);
            Assert.AreEqual("abc:def", victimName);

            // Out-of-range type codes (byte overflow / negative).
            Assert.IsFalse(ScoreEventPacket.TryDecodeCampaignReason("999:Tank", out typeCode, out victimName));
            Assert.AreEqual((byte)0, typeCode);
            Assert.AreEqual("999:Tank", victimName);

            Assert.IsFalse(ScoreEventPacket.TryDecodeCampaignReason("-1:Tank", out typeCode, out victimName));
            Assert.AreEqual((byte)0, typeCode);
            Assert.AreEqual("-1:Tank", victimName);
        }

        [Test]
        public void AircraftChanged_Roundtrip()
        {
            var original = new AircraftChangedPacket
            {
                PlayerId = 42, SessionId = 77, MatchId = 4, LifeId = 9,
                AircraftType = "F-16C",
                IsAlive = true,
                LoadoutName = "Air Superiority"
            };

            byte[] data = PacketSerializer.SerializeAircraftChanged(original);
            var result = PacketSerializer.DeserializeAircraftChanged(data);

            Assert.AreEqual(original.PlayerId, result.PlayerId);
            Assert.AreEqual(original.AircraftType, result.AircraftType);
            Assert.AreEqual(original.IsAlive, result.IsAlive);
            Assert.AreEqual(original.LoadoutName, result.LoadoutName);
            Assert.AreEqual(original.SessionId, result.SessionId);
            Assert.AreEqual(original.MatchId, result.MatchId);
            Assert.AreEqual(original.LifeId, result.LifeId);
        }

        [Test]
        public void AircraftChanged_PreviousWireRevision_IsRejected()
        {
            var original = new AircraftChangedPacket
            {
                PlayerId = 5, AircraftType = "AV8B", IsAlive = true, LoadoutName = "Clean",
                SessionId = 77, MatchId = 4, LifeId = 9
            };
            byte[] full = PacketSerializer.SerializeAircraftChanged(original);
            byte[] legacy = new byte[full.Length - 16]; // /3 had no session, match or life scope.
            System.Array.Copy(full, legacy, legacy.Length);
            var result = PacketSerializer.DeserializeAircraftChanged(legacy);
            Assert.AreEqual(0UL, result.PlayerId);
            Assert.IsFalse(result.IsAlive);
        }

        [Test]
        public void AircraftDestructionVfx_Roundtrip()
        {
            var original = new AircraftDestructionVfxPacket
            {
                VictimId = 99,
                PosX = 1000.0, PosY = 0.0, PosZ = 2000.0,
                RotX = 0f, RotY = 0.707f, RotZ = 0f, RotW = 0.707f,
                DestructionReason = 2, // GroundHard
                VelX = 150f, VelY = -12.5f, VelZ = 88f
            };

            byte[] data = PacketSerializer.SerializeAircraftDestructionVfx(original);
            var result = PacketSerializer.DeserializeAircraftDestructionVfx(data);

            Assert.AreEqual(original.VictimId, result.VictimId);
            Assert.AreEqual(original.PosX, result.PosX, 0.001);
            Assert.AreEqual(original.PosY, result.PosY, 0.001);
            Assert.AreEqual(original.PosZ, result.PosZ, 0.001);
            Assert.AreEqual(original.RotX, result.RotX, 0.0001f);
            Assert.AreEqual(original.RotY, result.RotY, 0.0001f);
            Assert.AreEqual(original.RotZ, result.RotZ, 0.0001f);
            Assert.AreEqual(original.RotW, result.RotW, 0.0001f);
            Assert.AreEqual(original.DestructionReason, result.DestructionReason);
            Assert.AreEqual(original.VelX, result.VelX, 0.0001f);
            Assert.AreEqual(original.VelY, result.VelY, 0.0001f);
            Assert.AreEqual(original.VelZ, result.VelZ, 0.0001f);
        }

        [Test]
        public void AircraftDestructionVfx_EjectedReason_Roundtrips()
        {
            var original = new AircraftDestructionVfxPacket
            {
                VictimId = 7,
                DestructionReason = AircraftDestructionVfxPacket.ReasonPilotsEjected
            };

            byte[] data = PacketSerializer.SerializeAircraftDestructionVfx(original);
            var result = PacketSerializer.DeserializeAircraftDestructionVfx(data);

            Assert.AreEqual(AircraftDestructionVfxPacket.ReasonPilotsEjected, result.DestructionReason);
        }

        [Test]
        public void AircraftDestructionVfx_LegacyPayloadWithoutVelocity_Deserializes()
        {
            // Pre-velocity payload: VictimId(8) + Pos(24) + Rot(16) + Reason(1) = 49 bytes
            var original = new AircraftDestructionVfxPacket
            {
                VictimId = 42,
                PosX = 10.0, PosY = 20.0, PosZ = 30.0,
                RotW = 1f,
                DestructionReason = 1
            };
            byte[] full = PacketSerializer.SerializeAircraftDestructionVfx(original);
            byte[] legacy = new byte[49];
            System.Array.Copy(full, legacy, 49);

            var result = PacketSerializer.DeserializeAircraftDestructionVfx(legacy);

            Assert.AreEqual(42UL, result.VictimId);
            Assert.AreEqual(1, result.DestructionReason);
            Assert.AreEqual(0f, result.VelX);
            Assert.AreEqual(0f, result.VelY);
            Assert.AreEqual(0f, result.VelZ);
        }

        // ═══════════════════════════════════════════════════════════
        //  Lobby sub-packets
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void LobbyPlayerLeft_Roundtrip()
        {
            var original = new LobbyPlayerLeftPacket { PeerId = 42 };

            byte[] data = PacketSerializer.SerializeLobbyPlayerLeft(original);
            var result = PacketSerializer.DeserializeLobbyPlayerLeft(data);

            Assert.AreEqual(original.PeerId, result.PeerId);
        }

        [Test]
        public void LobbyPlayerReady_Roundtrip()
        {
            var original = new LobbyPlayerReadyPacket { PeerId = 5, IsReady = true };

            byte[] data = PacketSerializer.SerializeLobbyPlayerReady(original);
            var result = PacketSerializer.DeserializeLobbyPlayerReady(data);

            Assert.AreEqual(original.PeerId, result.PeerId);
            Assert.AreEqual(original.IsReady, result.IsReady);
        }

        [Test]
        public void LobbyWelcome_Roundtrip()
        {
            var original = new LobbyWelcomePacket
            {
                AssignedPeerId = 999,
                HostName = "TopGunHost", SessionId = 123456
            };

            byte[] data = PacketSerializer.SerializeLobbyWelcome(original);
            var result = PacketSerializer.DeserializeLobbyWelcome(data);

            Assert.AreEqual(original.AssignedPeerId, result.AssignedPeerId);
            Assert.AreEqual(original.HostName, result.HostName);
            Assert.AreEqual(original.SessionId, result.SessionId);
        }

        [Test]
        public void LobbySpawnSettings_Roundtrip()
        {
            var original = new LobbySpawnSettingsPacket
            {
                SpawnType = LobbySpawnType.Ramp,
                MapName = "Desert"
            };

            byte[] data = PacketSerializer.SerializeLobbySpawnSettings(original);
            var result = PacketSerializer.DeserializeLobbySpawnSettings(data);

            Assert.AreEqual(original.SpawnType, result.SpawnType);
            Assert.AreEqual(original.MapName, result.MapName);
        }

        [Test]
        public void LobbyStartGame_Roundtrip()
        {
            var original = new LobbyStartGamePacket
            {
                MatchId = 17,
                MapName = "Valley",
                SpawnType = LobbySpawnType.Air,
                TimeOfDay = TimeOfDay.Night
            };

            byte[] data = PacketSerializer.SerializeLobbyStartGame(original);
            var result = PacketSerializer.DeserializeLobbyStartGame(data);
            Assert.AreEqual(original.MatchId, result.MatchId);

            Assert.AreEqual(original.MapName, result.MapName);
            Assert.AreEqual(original.SpawnType, result.SpawnType);
            Assert.AreEqual(original.TimeOfDay, result.TimeOfDay);
        }

        [Test]
        public void ModManifest_Roundtrip()
        {
            var manifestBytes = new byte[] { 0xDE, 0xAD, 0xBE, 0xEF, 0x01, 0x02 };
            var original = new ModManifestPacket
            {
                PeerId = 42,
                ManifestData = manifestBytes,
                ModVersion = "0.2.1"
            };

            byte[] data = PacketSerializer.SerializeModManifest(original);
            var result = PacketSerializer.DeserializeModManifest(data);

            Assert.AreEqual(original.PeerId, result.PeerId);
            CollectionAssert.AreEqual(manifestBytes, result.ManifestData);
            Assert.AreEqual(original.ModVersion, result.ModVersion);
        }

        [Test]
        public void ModManifest_NullData_RoundtripsAsNull()
        {
            var original = new ModManifestPacket
            {
                PeerId = 1,
                ManifestData = null
            };

            byte[] data = PacketSerializer.SerializeModManifest(original);
            var result = PacketSerializer.DeserializeModManifest(data);

            Assert.AreEqual(original.PeerId, result.PeerId);
            Assert.IsNull(result.ManifestData);
            Assert.AreEqual("", result.ModVersion);
        }

        [Test]
        public void ModCompatibilityResult_Roundtrip()
        {
            var hostManifest = new byte[] { 0x10, 0x20, 0x30 };
            var original = new ModCompatibilityResultPacket
            {
                PeerId = 42,
                IsCompatible = false,
                RejectionReason = "Missing mod: CoolPlanes v2.0",
                HostModVersion = "0.2.1",
                HostManifestData = hostManifest
            };

            byte[] data = PacketSerializer.SerializeModCompatibilityResult(original);
            var result = PacketSerializer.DeserializeModCompatibilityResult(data);

            Assert.AreEqual(original.PeerId, result.PeerId);
            Assert.AreEqual(original.IsCompatible, result.IsCompatible);
            Assert.AreEqual(original.RejectionReason, result.RejectionReason);
            Assert.AreEqual(original.HostModVersion, result.HostModVersion);
            CollectionAssert.AreEqual(hostManifest, result.HostManifestData);
        }

        [Test]
        public void ModSyncRequest_Roundtrip()
        {
            var original = new ModSyncRequestPacket
            {
                PeerId = 7,
                HostManifestHash = "abcdef0123456789"
            };

            byte[] data = PacketSerializer.SerializeModSyncRequest(original);
            var result = PacketSerializer.DeserializeModSyncRequest(data);

            Assert.AreEqual(original.PeerId, result.PeerId);
            Assert.AreEqual(original.HostManifestHash, result.HostManifestHash);
        }

        [Test]
        public void ModSyncChunk_Roundtrip()
        {
            var chunk = new byte[] { 1, 2, 3, 4, 5 };
            var original = new ModSyncChunkPacket
            {
                PeerId = 9,
                TransferId = 123,
                ChunkIndex = 2,
                ChunkCount = 4,
                TotalBytes = 42,
                ChunkData = chunk
            };

            byte[] data = PacketSerializer.SerializeModSyncChunk(original);
            var result = PacketSerializer.DeserializeModSyncChunk(data);

            Assert.AreEqual(original.PeerId, result.PeerId);
            Assert.AreEqual(original.TransferId, result.TransferId);
            Assert.AreEqual(original.ChunkIndex, result.ChunkIndex);
            Assert.AreEqual(original.ChunkCount, result.ChunkCount);
            Assert.AreEqual(original.TotalBytes, result.TotalBytes);
            CollectionAssert.AreEqual(chunk, result.ChunkData);
        }

        [Test]
        public void ModManifest_LegacyPayload_DefaultsVersionToEmpty()
        {
            var manifestBytes = new byte[] { 0xAA, 0xBB };
            byte[] data;
            using (var ms = new System.IO.MemoryStream())
            using (var w = new System.IO.BinaryWriter(ms))
            {
                w.Write(42UL);
                w.Write(manifestBytes.Length);
                w.Write(manifestBytes);
                data = ms.ToArray();
            }

            var result = PacketSerializer.DeserializeModManifest(data);

            Assert.AreEqual(42UL, result.PeerId);
            CollectionAssert.AreEqual(manifestBytes, result.ManifestData);
            Assert.AreEqual("", result.ModVersion);
        }

        [Test]
        public void ModCompatibilityResult_LegacyPayload_DefaultsHostVersionToEmpty()
        {
            byte[] data;
            using (var ms = new System.IO.MemoryStream())
            using (var w = new System.IO.BinaryWriter(ms))
            {
                w.Write(42UL);
                w.Write(true);
                w.Write("");
                data = ms.ToArray();
            }

            var result = PacketSerializer.DeserializeModCompatibilityResult(data);

            Assert.AreEqual(42UL, result.PeerId);
            Assert.IsTrue(result.IsCompatible);
            Assert.AreEqual("", result.RejectionReason);
            Assert.AreEqual("", result.HostModVersion);
        }

        // ═══════════════════════════════════════════════════════════
        //  SafeRead: truncated buffers across various types
        // ═══════════════════════════════════════════════════════════

        [Test]
        public void RadarLock_Truncated_ReturnsDefault()
        {
            var result = PacketSerializer.DeserializeRadarLock(new byte[5]);
            Assert.AreEqual(0UL, result.LockerId);
        }

        [Test]
        public void AircraftDestructionVfx_Truncated_ReturnsDefault()
        {
            var result = PacketSerializer.DeserializeAircraftDestructionVfx(new byte[10]);
            Assert.AreEqual(0UL, result.VictimId);
        }

        [Test]
        public void AircraftChanged_Truncated_ReturnsDefault()
        {
            var result = PacketSerializer.DeserializeAircraftChanged(new byte[3]);
            Assert.AreEqual(0UL, result.PlayerId);
        }

        [Test]
        public void CampaignMissionSelect_Roundtrip()
        {
            var original = new CampaignMissionSelectPacket
            {
                CampaignName = "DesertStorm",
                CampaignMissionName = "Opening Move",
                ArenaMissionName = "Arena_OpeningMove",
                MapName = "ActionIsland",
                DisplayName = "Opening Move",
                CampaignDisplayName = "Desert Storm",
                ArenaDisplayName = "Arena_OpeningMove"
            };

            var result = PacketSerializer.DeserializeCampaignMissionSelect(
                PacketSerializer.SerializeCampaignMissionSelect(original));

            Assert.AreEqual(original.CampaignName, result.CampaignName);
            Assert.AreEqual(original.CampaignMissionName, result.CampaignMissionName);
            Assert.AreEqual(original.ArenaMissionName, result.ArenaMissionName);
            Assert.AreEqual(original.MapName, result.MapName);
            Assert.AreEqual(original.DisplayName, result.DisplayName);
        }

        [Test]
        public void CampaignRuntimeSnapshot_Roundtrip()
        {
            var original = new CampaignRuntimeSnapshotPacket
            {
                Sequence = 12,
                TicketsBlue = 90,
                TicketsRed = 50,
                PilotsAvailable = 7,
                IsMissionComplete = true,
                CompletionReason = 1,
                Objectives = new[]
                {
                    new CampaignObjectiveState { ObjectiveName = "CAPTURE_ALPHA", Completed = true, Failed = false },
                    new CampaignObjectiveState { ObjectiveName = "DEFEND_HOME", Completed = false, Failed = true }
                },
                StrategicTargets = new[]
                {
                    new CampaignStrategicTargetState
                    {
                        TargetName = "Alpha",
                        FactionName = "USA",
                        Coalition = 1,
                        Strength = 25.5f,
                        StrengthMax = 100f,
                        Supply = 12,
                        IsDisabled = true,
                        IsBeingCaptured = false
                    }
                }
            };

            var result = PacketSerializer.DeserializeCampaignRuntimeSnapshot(
                PacketSerializer.SerializeCampaignRuntimeSnapshot(original));

            Assert.AreEqual(original.Sequence, result.Sequence);
            Assert.AreEqual(original.TicketsBlue, result.TicketsBlue);
            Assert.AreEqual(original.TicketsRed, result.TicketsRed);
            Assert.AreEqual(original.PilotsAvailable, result.PilotsAvailable);
            Assert.IsTrue(result.IsMissionComplete);
            Assert.AreEqual(2, result.Objectives.Length);
            Assert.AreEqual("CAPTURE_ALPHA", result.Objectives[0].ObjectiveName);
            Assert.IsTrue(result.Objectives[0].Completed);
            Assert.AreEqual(1, result.StrategicTargets.Length);
            Assert.AreEqual("Alpha", result.StrategicTargets[0].TargetName);
            Assert.AreEqual(25.5f, result.StrategicTargets[0].Strength, 0.001f);
        }

        [Test]
        public void CampaignEntityState_Roundtrip()
        {
            var original = new CampaignEntityStatePacket
            {
                EntityId = 42,
                EntityType = CampaignEntityStatePacket.EntityTypeAircraft,
                SequenceNumber = 99,
                DataName = "MiG-29",
                FactionName = "OPFOR",
                Coalition = 2,
                PosX = 12345.25,
                PosY = 678.5,
                PosZ = -9123.75,
                RotX = 0.1f,
                RotY = 0.2f,
                RotZ = 0.3f,
                RotW = 0.9f,
                VelX = 10f,
                VelY = -1f,
                VelZ = 20f,
                AngVelX = 0.01f,
                AngVelY = 0.02f,
                AngVelZ = 0.03f,
                Flags = 0x8A,
                Timestamp = 12.5f,
                IsAlive = true,
                Destroyed = true
            };

            var result = PacketSerializer.DeserializeCampaignEntityState(
                PacketSerializer.SerializeCampaignEntityState(original));

            Assert.AreEqual(original.EntityId, result.EntityId);
            Assert.AreEqual(original.EntityType, result.EntityType);
            Assert.AreEqual(original.SequenceNumber, result.SequenceNumber);
            Assert.AreEqual(original.DataName, result.DataName);
            Assert.AreEqual(original.FactionName, result.FactionName);
            Assert.AreEqual(original.Coalition, result.Coalition);
            Assert.AreEqual(original.PosX, result.PosX, 0.001);
            Assert.AreEqual(original.RotW, result.RotW, 0.001f);
            Assert.AreEqual(original.AngVelZ, result.AngVelZ, 0.001f);
            Assert.AreEqual(original.Flags, result.Flags);
            Assert.AreEqual(original.Timestamp, result.Timestamp, 0.001f);
            Assert.IsTrue(result.IsAlive);
            Assert.IsTrue(result.Destroyed);
            Assert.IsNull(result.Turrets);
        }

        [Test]
        public void CampaignEntityState_TurretAim_Roundtrip()
        {
            var original = new CampaignEntityStatePacket
            {
                EntityId = 7,
                EntityType = CampaignEntityStatePacket.EntityTypeVehicle,
                DataName = "ShilkaM1",
                RotW = 1f,
                IsAlive = true,
                Turrets = new[]
                {
                    new TurretAimState
                    {
                        Flags = TurretAimState.FlagEngaged | TurretAimState.FlagFiring | TurretAimState.FlagAirTarget,
                        AimOffsetX = 150.5f,
                        AimOffsetY = 820f,
                        AimOffsetZ = -44.25f,
                        AimVelX = -120f,
                        AimVelY = 3.5f,
                        AimVelZ = 88f
                    },
                    // Idle turret: one flag byte, no aim payload.
                    new TurretAimState()
                }
            };

            var result = PacketSerializer.DeserializeCampaignEntityState(
                PacketSerializer.SerializeCampaignEntityState(original));

            Assert.IsNotNull(result.Turrets);
            Assert.AreEqual(2, result.Turrets.Length);
            Assert.IsTrue(result.Turrets[0].IsEngaged);
            Assert.IsTrue(result.Turrets[0].IsFiring);
            Assert.IsTrue(result.Turrets[0].IsAirTarget);
            Assert.AreEqual(150.5f, result.Turrets[0].AimOffsetX, 0.001f);
            Assert.AreEqual(820f, result.Turrets[0].AimOffsetY, 0.001f);
            Assert.AreEqual(-44.25f, result.Turrets[0].AimOffsetZ, 0.001f);
            Assert.AreEqual(-120f, result.Turrets[0].AimVelX, 0.001f);
            Assert.AreEqual(88f, result.Turrets[0].AimVelZ, 0.001f);
            Assert.IsFalse(result.Turrets[1].IsEngaged);
            Assert.IsFalse(result.Turrets[1].IsFiring);
        }

        [Test]
        public void CampaignEntityState_WithoutTurretBlock_Tolerated()
        {
            // Packets from builds prior to the turret-aim block simply end
            // after Destroyed — the deserializer must not throw or truncate.
            var original = new CampaignEntityStatePacket
            {
                EntityId = 9,
                EntityType = CampaignEntityStatePacket.EntityTypeVehicle,
                DataName = "T72A",
                RotW = 1f,
                IsAlive = true
            };
            var full = PacketSerializer.SerializeCampaignEntityState(original);
            var legacy = new byte[full.Length - 1]; // strip the turret count byte
            Array.Copy(full, legacy, legacy.Length);

            var result = PacketSerializer.DeserializeCampaignEntityState(legacy);

            Assert.AreEqual(9u, result.EntityId);
            Assert.IsTrue(result.IsAlive);
            Assert.IsNull(result.Turrets);
        }

        [Test]
        public void CampaignPackets_Truncated_ReturnDefault()
        {
            Assert.AreEqual(null, PacketSerializer.DeserializeCampaignMissionSelect(new byte[1]).CampaignName);
            Assert.AreEqual(0, PacketSerializer.DeserializeCampaignRuntimeSnapshot(new byte[4]).TicketsBlue);
            Assert.AreEqual(null, PacketSerializer.DeserializeCampaignObjectiveEvent(new byte[1]).ObjectiveName);
            Assert.AreEqual(0, PacketSerializer.DeserializeCampaignAttritionEvent(new byte[2]).CurrentTickets);
            Assert.AreEqual(null, PacketSerializer.DeserializeCampaignStrategicTargetEvent(new byte[2]).TargetName);
            Assert.AreEqual(0, PacketSerializer.DeserializeCampaignMissionComplete(new byte[2]).TicketsBlue);
            Assert.AreEqual(0u, PacketSerializer.DeserializeCampaignEntityState(new byte[8]).EntityId);
        }
    }
}
