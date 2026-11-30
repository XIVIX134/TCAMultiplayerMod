using System;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [NonParallelizable]
    public class WorldInputTests
    {
        private static readonly WorldScope Scope = new WorldScope(42, 7);

        private static GameSession Host()
        {
            var session = new GameSession(true) { SessionId = Scope.Session, MatchId = Scope.Match, LocalPeerId = 1 };
            session.AddPlayer(2, "Owner"); session.BeginPlayerLife(2);
            session.StateMachine.TryTransition(GameState.HostingLobby);
            session.StateMachine.TryTransition(GameState.Loading);
            session.StateMachine.TryTransition(GameState.Spawning);
            session.StateMachine.TryTransition(GameState.InGame);
            return session;
        }

        private static WorldInput Input(WorldInputKind kind, uint sequence) => new WorldInput
        { Scope = Scope, Kind = kind, Life = 1, LoadoutEpoch = 1, Sequence = sequence, HostTime = 10, Payload = new byte[] { 1 } };

        [Test]
        public void MovementUsesLatestState_DiscreteShotsCanArriveOutOfOrderWithoutDuplicating()
        {
            using (var host = Host())
            {
                var gate = new WorldInputGate(host, Scope);
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, Input(WorldInputKind.AircraftPose, 900), 10));
                Assert.AreEqual(WorldInputRejection.Duplicate, gate.Accept(2, Input(WorldInputKind.AircraftPose, 899), 10));
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, Input(WorldInputKind.GunShot, 2), 10));
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, Input(WorldInputKind.GunShot, 1), 10));
                Assert.AreEqual(WorldInputRejection.Duplicate, gate.Accept(2, Input(WorldInputKind.GunShot, 1), 10));
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, Input(WorldInputKind.MunitionRelease, 1), 10));
            }
        }

        [Test]
        public void PreRearmShots_CannotUseTheNewLoadoutOrConsumeItsSequence()
        {
            using (var host = Host())
            {
                var gate = new WorldInputGate(host, Scope);
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, Input(WorldInputKind.GunShot, 1), 10));
                host.GetPlayer(2).LoadoutEpoch = 2;
                var next = Input(WorldInputKind.GunShot, 2);
                Assert.AreEqual(WorldInputRejection.Loadout, gate.Accept(2, next, 10));
                next.LoadoutEpoch = 2;
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, next, 10));
                Assert.AreEqual(WorldInputRejection.Duplicate, gate.Accept(2, next, 10));
            }
        }

        [Test]
        public void OldLifeAndExpiredCommands_CannotChangeTheNewLife()
        {
            using (var host = Host())
            {
                var gate = new WorldInputGate(host, Scope);
                var shot = Input(WorldInputKind.GunShot, 1);
                Assert.AreEqual(WorldInputRejection.Time, gate.Accept(2, shot, 12));
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, shot, 10));
                host.BeginPlayerLife(2);
                Assert.AreEqual(WorldInputRejection.Life, gate.Accept(2, shot, 10));
                shot.Life = 2;
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, shot, 10));
                host.EndPlayerLife(2);
                shot.Sequence = 2;
                Assert.AreEqual(WorldInputRejection.Life, gate.Accept(2, shot, 10));
            }
        }

        [Test]
        public void EndSortieSurvivesAnOutage_ButCannotEndTheNextLife()
        {
            using (var host = Host())
            {
                var gate = new WorldInputGate(host, Scope);
                var end = Input(WorldInputKind.EndSortie, 1);
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, end, 20));
                Assert.AreEqual(WorldInputRejection.Time, gate.Accept(2, Input(WorldInputKind.GunShot, 1), 20));
                host.BeginPlayerLife(2);
                Assert.AreEqual(WorldInputRejection.Life, gate.Accept(2, end, 20));
            }
        }

        [Test]
        public void InvalidTimeUnknownOwnerAndWrongWorld_AreRejectedBeforeSequencing()
        {
            using (var host = Host())
            {
                var gate = new WorldInputGate(host, Scope);
                var input = Input(WorldInputKind.Countermeasure, 1);
                input.HostTime = double.NaN;
                Assert.AreEqual(WorldInputRejection.Time, gate.Accept(2, input, 10));
                input.HostTime = 20;
                Assert.AreEqual(WorldInputRejection.Time, gate.Accept(2, input, 10));
                input.HostTime = 10;
                Assert.AreEqual(WorldInputRejection.Life, gate.Accept(99, input, 10));
                input.Scope = new WorldScope(42, 6);
                Assert.AreEqual(WorldInputRejection.Scope, gate.Accept(2, input, 10));
                input.Scope = Scope;
                Assert.AreEqual(WorldInputRejection.None, gate.Accept(2, input, 10));
            }
        }

        [Test]
        public void FirstClockExchangeDuringHostStall_IsReplacedByFasterExchange()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("WorldInputTests"));
            var network = new FakeNetworkHarness(new PacketChaosSettings { MinimumLatencySeconds = .03, MaximumLatencySeconds = .03 });
            using (var host = new ConnectionManager(network.CreateHost(1)))
            using (var client = new ConnectionManager(network.CreateClient(2)))
            {
                host.HostSession("Host", 7996); client.JoinSession("fake", 7996);
                bool hostStalled = false;
                Action tick = () => { network.AdvanceFrame(.02); if (!hostStalled) host.Update(.02f); client.Update(.02f); };
                for (int i = 0; i < 20; i++) tick();
                client.TryCompleteLobbyWelcome(1, 2, host.Session.SessionId);
                client.Session.LocalPeerId = 2;
                client.Session.AddPlayer(2, "Owner");
                foreach (var session in new[] { host.Session, client.Session })
                {
                    session.MatchId = 1;
                    foreach (var state in new[] { GameState.Loading, GameState.Spawning, GameState.InGame })
                        session.StateMachine.TryTransition(state);
                }
                var scope = new WorldScope(host.Session.SessionId, 1);
                using (var server = new WorldInputChannel(host.Session, host, scope, () => network.Clock.TimeSeconds + 500))
                using (var owner = new WorldInputChannel(client.Session, client, scope, () => network.Clock.TimeSeconds + 10))
                {
                    Action<int> pump = count => { for (int i = 0; i < count; i++) { tick(); if (!hostStalled) server.Update(); owner.Update(); } };
                    // The client's first requests wait behind a 1.5 s host loading hitch.
                    hostStalled = true; pump(75); hostStalled = false; pump(5);
                    Assert.IsTrue(owner.HasClock);
                    Assert.Greater(owner.HostTime - server.HostTime, .5, "fixture must reproduce the stalled first exchange");
                    pump(60); // ~1.2 s: just enough for one post-stall 1 Hz clock exchange (RTT=0.06s)
                    Assert.AreEqual(server.HostTime, owner.HostTime, .1,
                        "a faster exchange must immediately pull HostTime back out of the stalled seed's future bias");
                }
            }
        }

        [Test]
        public void ClockOffsetAndOutage_KeepInputTimesInTheHostDomain()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("WorldInputTests"));
            bool drop = false;
            var network = new FakeNetworkHarness(new PacketChaosSettings
            {
                MinimumLatencySeconds = .03, MaximumLatencySeconds = .03,
                DecidePacket = p => new PacketChaosDecision { Drop = drop && p.SourcePeerId == 1 }
            });
            using (var host = new ConnectionManager(network.CreateHost(1)))
            using (var client = new ConnectionManager(network.CreateClient(2)))
            {
                host.HostSession("Host", 7997); client.JoinSession("fake", 7997);
                Action tick = () => { network.AdvanceFrame(.02); host.Update(.02f); client.Update(.02f); };
                for (int i = 0; i < 20; i++) tick();
                client.TryCompleteLobbyWelcome(1, 2, host.Session.SessionId);
                client.Session.LocalPeerId = 2;
                client.Session.AddPlayer(2, "Owner");
                foreach (var session in new[] { host.Session, client.Session })
                {
                    session.MatchId = 1;
                    foreach (var state in new[] { GameState.Loading, GameState.Spawning, GameState.InGame })
                        session.StateMachine.TryTransition(state);
                    Assert.IsTrue(session.ApplyHostLife(2, 1));
                }
                var scope = new WorldScope(host.Session.SessionId, 1);
                using (var server = new WorldInputChannel(host.Session, host, scope, () => network.Clock.TimeSeconds + 500))
                using (var owner = new WorldInputChannel(client.Session, client, scope, () => network.Clock.TimeSeconds + 10))
                {
                    Action<int> pump = count => { for (int i = 0; i < count; i++) { tick(); server.Update(); owner.Update(); } };
                    pump(50);
                    Assert.IsTrue(owner.HasClock);
                    Assert.AreEqual(server.HostTime, owner.HostTime, .025);
                    int accepted = 0;
                    server.Command += (peer, input) => { Assert.AreEqual(2, peer); accepted++; };
                    Assert.AreEqual(1u, owner.Submit(WorldInputKind.GunShot, new byte[] { 1 }));
                    pump(10);
                    Assert.AreEqual(1, accepted);

                    // A forged clock reply cannot move the player's estimate into the future.
                    client.Router.Route(2, WorldCodec.Clock(new WorldClockExchange
                    { Scope = scope, Id = 1, ClientTime = 10, HostTime = 1e10 }, true));
                    Assert.AreEqual(server.HostTime, owner.HostTime, .025);

                    drop = true;
                    pump(300);
                    Assert.IsFalse(owner.HasClock);
                    Assert.AreEqual(0u, owner.Submit(WorldInputKind.GunShot, new byte[] { 2 }));
                    drop = false;
                    pump(75);
                    Assert.IsTrue(owner.HasClock);
                    Assert.AreEqual(2u, owner.Submit(WorldInputKind.GunShot, new byte[] { 3 }));
                    pump(10);
                    Assert.AreEqual(2, accepted);
                }
            }
        }
    }
}
