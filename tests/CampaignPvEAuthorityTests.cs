using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Tests.TestDoubles;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class CampaignPvEAuthorityTests
    {
        [OneTimeSetUp]
        public void SetUpLogging()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("Test"));
        }

        [Test]
        public void HostRejectsClientCampaignRuntimePackets()
        {
            var network = new FakeNetworkHarness();
            using (var session = new GameSession(isHost: true))
            using (var transport = network.CreateHost(1))
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 1;
                session.StateMachine.TryTransition(GameState.HostingLobby);
                session.StateMachine.TryTransition(GameState.Loading);
                var router = new PacketRouter();
                using (var manager = new CampaignPvEManager(session, connection, router))
                {
                    router.Route(2, Frame(PacketType.CampaignRuntimeSnapshot,
                        PacketSerializer.SerializeCampaignRuntimeSnapshot(new CampaignRuntimeSnapshotPacket
                        {
                            Sequence = 1,
                            TicketsBlue = 1
                        })));

                    router.Route(2, Frame(PacketType.CampaignMissionComplete,
                        PacketSerializer.SerializeCampaignMissionComplete(new CampaignMissionCompletePacket
                        {
                            Success = true,
                            Reason = 1
                        })));

                    Assert.AreEqual(2, manager.RejectedRuntimePacketCount);
                }
            }
        }

        [Test]
        public void ClientRejectsCampaignRuntimePacketsFromNonHost()
        {
            var network = new FakeNetworkHarness();
            using (var session = new GameSession(isHost: false))
            using (var transport = network.CreateClient(2))
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                session.StateMachine.TryTransition(GameState.Loading);
                var router = new PacketRouter();
                using (var manager = new CampaignPvEManager(session, connection, router))
                {
                    router.Route(3, Frame(PacketType.CampaignAttritionEvent,
                        PacketSerializer.SerializeCampaignAttritionEvent(new CampaignAttritionEventPacket
                        {
                            Coalition = 1,
                            Damage = 10,
                            CurrentTickets = 90,
                            MaxTickets = 100
                        })));

                    Assert.AreEqual(1, manager.RejectedRuntimePacketCount);
                }
            }
        }

        [Test]
        public void ClientAcceptsCampaignRuntimePacketsFromHost()
        {
            var network = new FakeNetworkHarness();
            using (var session = new GameSession(isHost: false))
            using (var transport = network.CreateClient(2))
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                session.StateMachine.TryTransition(GameState.Loading);
                var router = new PacketRouter();
                using (var manager = new CampaignPvEManager(session, connection, router))
                {
                    router.Route(1, Frame(PacketType.CampaignEntityState,
                        PacketSerializer.SerializeCampaignEntityState(new CampaignEntityStatePacket
                        {
                            EntityId = 42,
                            EntityType = 1,
                            DataName = "AI",
                            FactionName = "USA",
                            RotW = 1f,
                            IsAlive = true
                        })));

                    Assert.AreEqual(0, manager.RejectedRuntimePacketCount);
                }
            }
        }

        // Regression: clients must capture the host's authoritative clock from
        // CampaignMissionStart itself (the fallback source used before/while the
        // first runtime snapshot lands), not wait for snapshot cadence. The
        // actual environment apply is a Unity-side effect that can't run
        // headless, so this guards the plumbing that feeds it.
        [Test]
        public void ClientCapturesHostClockFromMissionStart()
        {
            var network = new FakeNetworkHarness();
            using (var session = new GameSession(isHost: false))
            using (var transport = network.CreateClient(2))
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                session.StateMachine.TryTransition(GameState.Loading);
                var router = new PacketRouter();
                using (var manager = new CampaignPvEManager(session, connection, router))
                {
                    router.Route(1, Frame(PacketType.CampaignMissionStart,
                        PacketSerializer.SerializeCampaignMissionStart(new CampaignMissionStartPacket
                        {
                            CampaignName = "TestCampaign",
                            CampaignMissionName = "TestMission",
                            ArenaMissionName = "TestArena",
                            StartTimeHours = 6f,
                            TimePasses = true,
                            CurrentTimeSeconds = 23456f
                        })));

                    Assert.AreEqual(23456f, ReadHostClock(manager));
                }
            }
        }

        // Same clock capture must reject non-host senders along with the packet.
        [Test]
        public void ClientIgnoresHostClockFromNonHostMissionStart()
        {
            var network = new FakeNetworkHarness();
            using (var session = new GameSession(isHost: false))
            using (var transport = network.CreateClient(2))
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                session.StateMachine.TryTransition(GameState.Loading);
                var router = new PacketRouter();
                using (var manager = new CampaignPvEManager(session, connection, router))
                {
                    router.Route(3, Frame(PacketType.CampaignMissionStart,
                        PacketSerializer.SerializeCampaignMissionStart(new CampaignMissionStartPacket
                        {
                            CampaignName = "TestCampaign",
                            CampaignMissionName = "TestMission",
                            ArenaMissionName = "TestArena",
                            TimePasses = true,
                            CurrentTimeSeconds = 23456f
                        })));

                    Assert.AreEqual(0f, ReadHostClock(manager));
                }
            }
        }

        private static float ReadHostClock(CampaignPvEManager manager)
        {
            var field = typeof(CampaignPvEManager).GetField("_hostCurrentTimeSeconds",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
            Assert.IsNotNull(field, "_hostCurrentTimeSeconds field missing (Plugin.ApplyCampaignTimeOfDay reads it by name via reflection)");
            return (float)field.GetValue(manager);
        }

        private static byte[] Frame(PacketType type, byte[] payload)
        {
            return PacketSerializer.Serialize(type, payload);
        }
    }
}
