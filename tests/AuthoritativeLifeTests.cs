using System;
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
    [NonParallelizable]
    public class AuthoritativeLifeTests
    {
        [Test]
        public void CriticalBurnCannotRespawnBeforeCanonicalLossIsComplete()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("HostLifeTests"));
            using (var session = new GameSession(true) { SessionId = 51, MatchId = 3, LocalPeerId = 1 })
            using (var connection = new ConnectionManager(new FakeNetworkHarness().CreateHost(1)))
            using (var origin = new FloatingOriginService())
            using (var spawner = new AircraftSpawner(origin))
            using (var remote = new RemoteAircraftManager(session, spawner, origin))
            using (var respawn = new RespawnManager(session, connection, connection.Router, remote))
            {
                var player = session.AddPlayer(2, "Burning aircraft");
                session.BeginPlayerLife(2); session.EndPlayerLife(2);
                foreach (var state in new[] { GameState.HostingLobby, GameState.Loading, GameState.Spawning, GameState.InGame })
                    session.StateMachine.TryTransition(state);
                bool complete = false;
                respawn.IsLossConfirmed = (peer, life) => complete && peer == 2 && life == 1;
                var request = new LobbyRespawnRequestPacket { PeerId = 2, SessionId = 51, MatchId = 3, LifeId = 1 };
                var frame = PacketSerializer.Serialize(PacketType.RequestRespawn, PacketSerializer.SerializeLobbyRespawnRequest(request));
                connection.Router.Route(2, frame);
                Assert.AreEqual(1u, player.LifeId, "The native critical event must not bypass the eventual death/ejection result");
                Assert.IsFalse(player.IsAlive);
                complete = true;
                connection.Router.Route(2, frame);
                Assert.AreEqual(2u, player.LifeId);
                Assert.IsTrue(player.IsAlive);
            }
        }

        [Test]
        public void DelayedRespawnRequestCannotSpawnAnotherLife()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("HostLifeTests"));
            using (var session = new GameSession(true) { SessionId = 51, MatchId = 3, LocalPeerId = 1 })
            using (var connection = new ConnectionManager(new FakeNetworkHarness().CreateHost(1)))
            using (var origin = new FloatingOriginService())
            using (var spawner = new AircraftSpawner(origin))
            using (var remote = new RemoteAircraftManager(session, spawner, origin))
            using (var respawn = new RespawnManager(session, connection, connection.Router, remote))
            {
                var player = session.AddPlayer(2, "Owner");
                session.BeginPlayerLife(2);
                var request = new LobbyRespawnRequestPacket { PeerId = 2, SessionId = 51, MatchId = 3, LifeId = 1 };
                byte[] delayed = PacketSerializer.Serialize(PacketType.RequestRespawn, PacketSerializer.SerializeLobbyRespawnRequest(request));
                session.BeginPlayerLife(2);
                session.EndPlayerLife(2);
                foreach (var state in new[] { GameState.HostingLobby, GameState.Loading, GameState.Spawning, GameState.InGame })
                    session.StateMachine.TryTransition(state);
                connection.Router.Route(2, delayed);
                Assert.AreEqual(2u, player.LifeId, "The old request must not spawn life three");
                Assert.IsFalse(player.IsAlive);
                request.LifeId = 2;
                connection.Router.Route(2, PacketSerializer.Serialize(PacketType.RequestRespawn, PacketSerializer.SerializeLobbyRespawnRequest(request)));
                Assert.AreEqual(3u, player.LifeId, "A fresh request for the current dead life still works");
                Assert.IsTrue(player.IsAlive);
            }
        }

        [Test]
        public void ScoreBookkeeping_CannotCreateOrReviveAnAircraftLife()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("HostLifeTests"));
            using (var session = new GameSession(false))
            using (var scores = new ScoreTracker(session, new PacketRouter(), () => 0))
            {
                var player = session.AddPlayer(2, "Owner");
                session.ApplyHostLife(2, 6);
                session.EndPlayerLife(2);
                scores.MarkPlayerRespawned(2);
                Assert.AreEqual(6u, player.LifeId);
                Assert.IsFalse(player.IsAlive);
                Assert.IsTrue(player.IsAwaitingRespawn);
            }
        }

        [Test]
        public void FreshClientReceivesExactHostLivesRatherThanRestartingItsOwnCounters()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("HostLifeTests"));
            Func<float> previousClock = LobbyManager.TimeProvider;
            LobbyManager.TimeProvider = () => 0;
            var network = new FakeNetworkHarness();
            var connections = new[] { new ConnectionManager(network.CreateHost(1)),
                new ConnectionManager(network.CreateClient(2)), new ConnectionManager(network.CreateClient(3)) };
            LobbyManager[] lobbies = null;
            try
            {
                connections[0].HostSession("Host", 7998);
                connections[1].JoinSession("fake", 7998); connections[2].JoinSession("fake", 7998);
                lobbies = connections.Select(c => new LobbyManager(c.Session, c, c.Router)).ToArray();
                Action pump = () =>
                {
                    for (int i = 0; i < 5; i++)
                    {
                        network.AdvanceFrame(.02);
                        foreach (var c in connections) c.Update(.02f);
                    }
                };
                pump();
                var host = connections[0].Session;
                for (int i = 0; i < 3; i++) host.BeginPlayerLife(1);
                for (int i = 0; i < 7; i++) host.BeginPlayerLife(2);
                foreach (var player in host.Players.Values) { player.IsModsVerified = true; player.IsReady = true; }
                lobbies[0].StartGame();
                pump();
                foreach (var lobby in lobbies) lobby.SendLoadingComplete();
                pump();
                foreach (var connection in connections)
                {
                    Assert.AreEqual(host.SessionId, connection.Session.SessionId);
                    Assert.AreEqual(1u, connection.Session.MatchId);
                    Assert.AreEqual(GameState.Spawning, connection.Session.StateMachine.CurrentState);
                    Assert.AreEqual(4u, connection.Session.GetPlayer(1).LifeId);
                    Assert.AreEqual(8u, connection.Session.GetPlayer(2).LifeId);
                    Assert.AreEqual(1u, connection.Session.GetPlayer(3).LifeId);
                }
            }
            finally
            {
                if (lobbies != null) foreach (var lobby in lobbies) lobby.Dispose();
                foreach (var c in connections) c.Dispose();
                LobbyManager.TimeProvider = previousClock;
            }
        }

        [Test]
        public void RepeatedAndWrongMatchRespawns_CannotAdvanceOrReviveAnExistingLife()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("HostLifeTests"));
            using (var session = new GameSession(false) { SessionId = 51, MatchId = 3, LocalPeerId = 3 })
            using (var connection = new ConnectionManager(new FakeNetworkHarness().CreateClient(3)))
            using (var origin = new FloatingOriginService())
            using (var spawner = new AircraftSpawner(origin))
            using (var remote = new RemoteAircraftManager(session, spawner, origin))
            using (var respawn = new RespawnManager(session, connection, connection.Router, remote))
            {
                session.AddPlayer(2, "Owner");
                session.ApplyHostLife(2, 4);
                session.EndPlayerLife(2);
                foreach (var state in new[] { GameState.ClientLobby, GameState.Loading, GameState.Spawning, GameState.InGame })
                    Assert.IsTrue(session.StateMachine.TryTransition(state));
                int spawns = 0;
                respawn.OnPeerRespawned += (_, __) => spawns++;
                var grant = new AircraftChangedPacket
                { PlayerId = 2, SessionId = 51, MatchId = 3, LifeId = 9, AircraftType = "AV8B", IsAlive = true };
                byte[] frame = PacketSerializer.Serialize(PacketType.Respawned, PacketSerializer.SerializeAircraftChanged(grant));
                connection.Router.Route(2, frame);
                Assert.AreEqual(4u, session.GetPlayer(2).LifeId);
                connection.Router.Route(1, frame);
                connection.Router.Route(1, frame);
                Assert.AreEqual(9u, session.GetPlayer(2).LifeId);
                Assert.AreEqual(1, spawns);
                session.EndPlayerLife(2);
                connection.Router.Route(1, frame);
                Assert.IsFalse(session.GetPlayer(2).IsAlive);
                grant.MatchId = 2; grant.LifeId = 10;
                connection.Router.Route(1, PacketSerializer.Serialize(PacketType.Respawned,
                    PacketSerializer.SerializeAircraftChanged(grant)));
                Assert.AreEqual(9u, session.GetPlayer(2).LifeId);
                Assert.AreEqual(1, spawns);
            }
        }
    }
}
