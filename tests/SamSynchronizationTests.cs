using System;
using NUnit.Framework;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class SamSynchronizationTests
    {
        [Test]
        public void CampaignLaunchPreservesAuthorityOwnerTargetAndLaunchSpeed()
        {
            var packet = new MissileLaunchPacket
            {
                ShooterId = 1, OwnerTargetId = NetworkTargetId.FromCampaignEntity(42), TargetId = 2,
                MissileType = "V750", MissileInstanceId = 17, IsTracking = true,
                HasFlightState = true, LaunchVelX = 3, LaunchVelY = 4, LaunchVelZ = 0,
                SecondsSinceLaunch = 0.02f
            };
            var result = PacketSerializer.DeserializeMissileLaunch(PacketSerializer.SerializeMissileLaunch(packet));
            Assert.That(result.ShooterId, Is.EqualTo(1));
            Assert.That(result.OwnerTargetId, Is.EqualTo(NetworkTargetId.FromCampaignEntity(42)));
            Assert.That(result.TargetId, Is.EqualTo(2));
            Assert.That(result.HasFlightState, Is.True);
            Assert.That(result.LaunchVelX, Is.EqualTo(3));
            Assert.That(result.LaunchVelY, Is.EqualTo(4));
            Assert.That(result.SecondsSinceLaunch, Is.EqualTo(0.02f));
        }

        [Test]
        public void ClientCannotClaimHostOrCampaignLauncherOwnership()
        {
            var packet = new MissileLaunchPacket { ShooterId = 2, OwnerTargetId = 2 };
            Assert.That(packet.IsOwnedBy(2), Is.True);
            packet.OwnerTargetId = NetworkTargetId.FromCampaignEntity(5);
            Assert.That(packet.IsOwnedBy(2), Is.False);
            packet.OwnerTargetId = 1;
            Assert.That(packet.IsOwnedBy(2), Is.False);
        }

        [Test]
        public void LostTargetUpdatePreservesZeroTargetAndFalseTracking()
        {
            var result = PacketSerializer.DeserializeMissileUpdate(PacketSerializer.SerializeMissileUpdate(
                new MissileUpdatePacket { ShooterId = 1, MissileInstanceId = 17, TargetId = 0, IsTracking = false }));
            Assert.That(result.MissileInstanceId, Is.EqualTo(17));
            Assert.That(result.TargetId, Is.Zero);
            Assert.That(result.IsTracking, Is.False);
        }

        [Test]
        public void TerminalSnapshotIncludesFinalPoseAndHostAge()
        {
            var packet = new MissilePositionSyncPacket
            {
                ShooterId = 1, MissileInstanceId = 17, IsActive = false, RemovalReason = 1,
                HasFlightState = true, SecondsSinceLaunch = 9.4f,
                PosX = 12345, PosY = 1200, PosZ = -34567, RotW = 1, VelZ = 750
            };
            var result = PacketSerializer.DeserializeMissilePositionSync(PacketSerializer.SerializeMissilePositionSync(packet));
            Assert.That(result.IsActive, Is.False);
            Assert.That(result.HasFlightState, Is.True);
            Assert.That(result.PosZ, Is.EqualTo(-34567));
            Assert.That(result.RotW, Is.EqualTo(1));
            Assert.That(result.SecondsSinceLaunch, Is.EqualTo(9.4f));
            Assert.That(result.RemovalReason, Is.EqualTo(1));
        }

        [Test]
        public void IdleRadarAndLauncherStillCarryReloadAndUnlockState()
        {
            var packet = new CampaignEntityStatePacket
            {
                AirDefenseFormation = "SA2",
                Turrets = new[]
                {
                    new TurretAimState { Flags = TurretAimState.FlagLauncherState, LauncherMissiles = 1 },
                    new TurretAimState { Flags = TurretAimState.FlagRadarState, RadarActive = true, RadarTargetId = 0 },
                    new TurretAimState { Flags = TurretAimState.FlagEngaged | TurretAimState.FlagRadarState,
                        RadarActive = true, RadarTargetId = 2, AimOffsetX = 123 }
                }
            };
            var result = PacketSerializer.DeserializeCampaignEntityState(PacketSerializer.SerializeCampaignEntityState(packet));
            Assert.That(result.Turrets.Length, Is.EqualTo(3));
            Assert.That(result.AirDefenseFormation, Is.EqualTo("SA2"));
            Assert.That(result.Turrets[0].IsEngaged, Is.False);
            Assert.That(result.Turrets[0].LauncherMissiles, Is.EqualTo(1));
            Assert.That(result.Turrets[1].RadarActive, Is.True);
            Assert.That(result.Turrets[1].RadarTargetId, Is.Zero);
            Assert.That(result.Turrets[2].RadarTargetId, Is.EqualTo(2));
            Assert.That(result.Turrets[2].AimOffsetX, Is.EqualTo(123));
        }
    }
}
