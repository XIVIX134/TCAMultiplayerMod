using System.Collections.Generic;
using System.Reflection;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Combat;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;
using TCAMultiplayer.Transport;
using MultiplayerGameMode = TCAMultiplayer.Core.MultiplayerGameMode;
using MultiplayerTeam = TCAMultiplayer.Core.MultiplayerTeam;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class FfaCombatAndRadarCleanupTests
    {
        [OneTimeSetUp]
        public void SetupLogging()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("Test"));
        }

        [Test]
        public void GameSession_PlayerCombatRules_Allow3PlayerFfaClientVsClient_SuppressSameTeamAndCoop()
        {
            // Peer 1 = Host, Peer 2 = Client, Peer 3 = Observer (both clients share Red coalition on host in FFA).
            using (var session = new GameSession(isHost: true))
            {
                session.LocalPeerId = 1;
                session.AddPlayer(1, "Host").Team = MultiplayerTeam.Team1;
                session.AddPlayer(2, "Client").Team = MultiplayerTeam.Team1;
                session.AddPlayer(3, "Observer").Team = MultiplayerTeam.Team1;

                // FreeForAllDogfight: all player pairs (including Client 2 vs Observer 3) are hostile!
                session.GameMode = MultiplayerGameMode.FreeForAllDogfight;
                Assert.IsFalse(session.ShouldSuppressFriendlyPlayerDamage(2, 3));
                Assert.IsFalse(session.ShouldTreatPlayerKillAsFriendly(2, 3));
                Assert.IsFalse(session.ShouldSuppressFriendlyPlayerDamage(1, 2));
                Assert.IsFalse(session.ShouldTreatPlayerKillAsFriendly(1, 3));

                // TeamDogfight: same-team suppressed, opposite-team hostile!
                session.GameMode = MultiplayerGameMode.TeamDogfight;
                Assert.IsTrue(session.ShouldSuppressFriendlyPlayerDamage(2, 3));
                Assert.IsTrue(session.ShouldTreatPlayerKillAsFriendly(2, 3));
                session.GetPlayer(3).Team = MultiplayerTeam.Team2;
                Assert.IsFalse(session.ShouldSuppressFriendlyPlayerDamage(2, 3));
                Assert.IsFalse(session.ShouldTreatPlayerKillAsFriendly(2, 3));

                // CampaignPvE: co-op teammates must never trigger FFA hostile override against each other.
                session.GameMode = MultiplayerGameMode.CampaignPvE;
                session.GetPlayer(3).Team = MultiplayerTeam.Team1;
                Assert.IsTrue(session.ShouldTreatPlayerKillAsFriendly(2, 3));
                Assert.IsTrue(session.ShouldTreatPlayerKillAsFriendly(1, 2));
            }
        }

        [Test]
        public void RadarSyncSystem_ResetForLobbyReturn_ClearsTrackedStateWithoutDetachingRouter()
        {
            var harness = new FakeNetworkHarness();
            var fakeRemotes = (TCAMultiplayer.Sync.RemoteAircraftManager)
                System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(TCAMultiplayer.Sync.RemoteAircraftManager));
            using (var hostTransport = harness.CreateHost(1))
            using (var session = new GameSession(isHost: true))
            using (var conn = new ConnectionManager(hostTransport, new TransportConfig()))
            using (var radar = new RadarSyncSystem(session, conn, conn.Router, fakeRemotes))
            {
                session.LocalPeerId = 1;
                var pendingField = typeof(RadarSyncSystem).GetField("_pendingLocks", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsNotNull(pendingField);
                var pending = (Dictionary<ulong, RadarLockPacket>)pendingField.GetValue(radar);
                pending[2] = new RadarLockPacket { LockerId = 2, TargetId = 1, IsLocked = true };
                Assert.AreEqual(1, pending.Count);

                Assert.DoesNotThrow(() => radar.ResetForLobbyReturn());
                Assert.AreEqual(0, pending.Count, "ResetForLobbyReturn must clear pending locks between matches");

                // Router handler stays registered after lobby return (unlike Dispose).
                var disposedField = typeof(RadarSyncSystem).GetField("_disposed", BindingFlags.Instance | BindingFlags.NonPublic);
                Assert.IsFalse((bool)disposedField.GetValue(radar));
            }
        }

        [Test]
        public void VehicleWeaponPresentation_DeactivateAllRadars_HandlesNullAndBindsNativeRadarList()
        {
            Assert.DoesNotThrow(() => VehicleWeaponPresentation.DeactivateAllRadars(null));
            var field = typeof(VehicleWeaponPresentation).GetField("NativeVehicleRadars",
                BindingFlags.Static | BindingFlags.NonPublic);
            Assert.IsNotNull(field, "VehicleWeaponPresentation must bind JVehicle2.Radars directly");
            Assert.IsNotNull(field.GetValue(null));
        }

        [Test]
        public void CampaignEntityState_AircraftRadarLock_RoundTripsAndStaysZeroOverheadWhenUnlocked()
        {
            var unlocked = new CampaignEntityStatePacket
            {
                EntityId = 7,
                EntityType = CampaignEntityStatePacket.EntityTypeAircraft,
                SequenceNumber = 12,
                DataName = "MiG-29S",
                FactionName = "PACT - TSC",
                Coalition = 2,
                RotW = 1f,
                Flags = CampaignEntityStatePacket.AircraftFlagRadarState | CampaignEntityStatePacket.AircraftFlagRadarActive,
                IsAlive = true,
                RadarTargetId = 0
            };
            byte[] unlockedBytes = PacketSerializer.SerializeCampaignEntityState(unlocked);
            var unlockedOut = PacketSerializer.DeserializeCampaignEntityState(unlockedBytes);
            Assert.AreEqual(unlocked.Flags, unlockedOut.Flags);
            Assert.AreEqual(0UL, unlockedOut.RadarTargetId);

            var locked = unlocked;
            locked.RadarTargetId = 0x1122334455667788UL;
            byte[] lockedBytes = PacketSerializer.SerializeCampaignEntityState(locked);
            Assert.AreEqual(unlockedBytes.Length + 8, lockedBytes.Length, "Locked AI aircraft adds exactly 8 bytes");
            var lockedOut = PacketSerializer.DeserializeCampaignEntityState(lockedBytes);
            Assert.AreEqual(locked.Flags, lockedOut.Flags);
            Assert.AreEqual(0x1122334455667788UL, lockedOut.RadarTargetId);

            // Radar off clears active bit and omits RadarTargetId.
            var radarOff = unlocked;
            radarOff.Flags = CampaignEntityStatePacket.AircraftFlagRadarState;
            var radarOffOut = PacketSerializer.DeserializeCampaignEntityState(
                PacketSerializer.SerializeCampaignEntityState(radarOff));
            Assert.AreEqual(CampaignEntityStatePacket.AircraftFlagRadarState, radarOffOut.Flags);
            Assert.AreEqual(0UL, radarOffOut.RadarTargetId);
        }

        [Test]
        public void VehicleWeaponPresentation_ApplyRadar_IsIdempotentAndNeverLeaksActiveRadars()
        {
            var activeBefore = new List<Falcon.Targeting.Radar>(Falcon.Targeting.Radar.ActiveRadars);
            var radar = (Falcon.Targeting.Radar)System.Runtime.Serialization.FormatterServices.GetUninitializedObject(typeof(Falcon.Targeting.Radar));
            typeof(Falcon.Targeting.Radar).GetField("DetectedTargets")?.SetValue(radar, new HashSet<Falcon.Targeting.Target>());
            try
            {
                Falcon.Targeting.Radar.ActiveRadars.Clear();

                // Repeated active updates must not duplicate entries in static Radar.ActiveRadars.
                VehicleWeaponPresentation.ApplyRadar(radar, true, 0, _ => null);
                VehicleWeaponPresentation.ApplyRadar(radar, true, 0, _ => null);
                VehicleWeaponPresentation.ApplyRadar(radar, true, 0, _ => null);
                Assert.IsTrue(radar.IsActive);
                Assert.AreEqual(1, Falcon.Targeting.Radar.ActiveRadars.Count);

                // Even if native code added duplicates, DeactivateRadar scrubs them all cleanly.
                Falcon.Targeting.Radar.ActiveRadars.Add(radar);
                Assert.AreEqual(2, Falcon.Targeting.Radar.ActiveRadars.Count);

                // Clear IsActive before invoking DeactivateRadar in managed-only NUnit host
                // (native Radar.DeactivateRadar calls UnityEngine.Object.op_Equality on LockedTarget).
                typeof(Falcon.Targeting.Radar).GetProperty("IsActive")?.SetValue(radar, false);
                VehicleWeaponPresentation.DeactivateRadar(radar);
                Assert.IsFalse(radar.IsActive);
                Assert.AreEqual(0, Falcon.Targeting.Radar.ActiveRadars.Count);
            }
            finally
            {
                Falcon.Targeting.Radar.ActiveRadars.Clear();
                Falcon.Targeting.Radar.ActiveRadars.AddRange(activeBefore);
            }
        }
    }
}
