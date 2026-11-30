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
                session.SessionId = 42; session.MatchId = 7;
                session.LocalPeerId = 1;
                session.StateMachine.TryTransition(GameState.HostingLobby);
                session.StateMachine.TryTransition(GameState.Loading);
                var router = new PacketRouter();
                using (var manager = new CampaignPvEManager(session, connection, router))
                {
                    router.Route(2, Frame(PacketType.CampaignAttritionEvent,
                        PacketSerializer.SerializeCampaignAttritionEvent(new CampaignAttritionEventPacket
                        {
                            Coalition = 1,
                            Damage = 1,
                            CurrentTickets = 1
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
                session.SessionId = 42; session.MatchId = 7;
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
                session.SessionId = 42; session.MatchId = 7;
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
                session.SessionId = 42; session.MatchId = 7;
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
                session.SessionId = 42; session.MatchId = 7;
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

        [Test]
        public void DelayedMissionStartCannotChangeTheNextMatchClock()
        {
            var network = new FakeNetworkHarness();
            using (var session = new GameSession(false) { SessionId = 42, MatchId = 7, LocalPeerId = 2 })
            using (var transport = network.CreateClient(2))
            using (var connection = new ConnectionManager(transport))
            {
                session.StateMachine.TryTransition(GameState.ClientLobby);
                session.StateMachine.TryTransition(GameState.Loading);
                var router = new PacketRouter();
                using (var manager = new CampaignPvEManager(session, connection, router))
                {
                    var delayed = Frame(PacketType.CampaignMissionStart,
                        PacketSerializer.SerializeCampaignMissionStart(new CampaignMissionStartPacket
                        { CampaignName = "TestCampaign", CampaignMissionName = "TestMission", ArenaMissionName = "TestArena", CurrentTimeSeconds = 12345 }));
                    session.MatchId = 8;
                    router.Route(1, delayed);
                    Assert.AreEqual(0, ReadHostClock(manager), "A packet from the prior match must not set this match's clock");
                }
            }
        }

        [Test]
        public void ApplyTicketDamageTranspiler_ReplacesNativeIsPlayerTargetCallInGameIL()
        {
            var harmonyAssembly = System.Reflection.Assembly.Load("0Harmony");
            var patchProcessor = harmonyAssembly.GetType("HarmonyLib.PatchProcessor");
            var targetMethod = typeof(Falcon.Game2.ArenaMissionRuntime).GetMethod(
                "ApplyTicketDamageFromDestruction",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.IsNotNull(targetMethod, "Native ArenaMissionRuntime.ApplyTicketDamageFromDestruction not found");

            var getInstructions = patchProcessor.GetMethod("GetCurrentInstructions",
                new[] { typeof(System.Reflection.MethodBase), typeof(int), typeof(System.Reflection.Emit.ILGenerator) });
            var instructions = getInstructions.Invoke(null, new object[] { targetMethod, 4, null });

            var patchType = typeof(TCAMultiplayer.Patches.ArenaMissionRuntimePatch).Assembly
                .GetType("TCAMultiplayer.Patches.ArenaMissionRuntimePlayerTicketPatch");
            Assert.IsNotNull(patchType);
            var transpiler = patchType.GetMethod("Transpiler",
                System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
            var rewritten = (System.Collections.IEnumerable)transpiler.Invoke(null, new[] { instructions });

            int replacedCalls = 0;
            foreach (object instr in rewritten)
            {
                var operand = instr.GetType().GetField("operand").GetValue(instr) as System.Reflection.MethodInfo;
                if (operand != null && operand.Name == "IsPlayerOrRemote")
                    replacedCalls++;
            }
            Assert.AreEqual(1, replacedCalls,
                "Transpiler must rewrite the IsPlayer(Target) call directly inside ApplyTicketDamageFromDestruction");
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
            var writer = PacketWriter.Acquire();
            writer.Write((ulong)42); writer.Write((uint)7); writer.Write(payload);
            return PacketSerializer.Serialize(type, writer.ToArray());
        }
    }
}
