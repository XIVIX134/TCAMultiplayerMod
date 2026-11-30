using System;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class LobbyReturnSelectionTests
    {
        private sealed class Host : IDisposable
        {
            internal readonly GameSession Session = new GameSession(true) { SessionId = 42, MatchId = 1, LocalPeerId = 1 };
            internal readonly ConnectionManager Connection;
            internal readonly LobbyManager Lobby;
            internal PlayerInfo Pilot => Session.GetPlayer(2);

            internal Host(GameState phase = GameState.InGame)
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("LobbyReturnSelection"));
                Session.AddPlayer(1, "Host").IsModsVerified = true;
                var pilot = Session.AddPlayer(2, "Client");
                // The retained native run's living, already-spawned peer after
                // its next life used the accepted Ranged Anti-Tank default.
                pilot.IsModsVerified = true; pilot.IsAlive = true; pilot.LifeId = 2; pilot.LoadoutEpoch = 1;
                pilot.ParticipatedMatch = 1; pilot.IsLoaded = true; pilot.AwaitingFirstAircraft = false;
                pilot.SelectedAircraft = "AV8B"; pilot.SelectedLoadout = "Ranged Anti-Tank";
                foreach (var state in new[] { GameState.HostingLobby, GameState.Loading, GameState.Spawning })
                    Assert.IsTrue(Session.StateMachine.TryTransition(state));
                if (phase != GameState.Spawning) Assert.IsTrue(Session.StateMachine.TryTransition(GameState.InGame));
                if (phase == GameState.Respawning) Assert.IsTrue(Session.StateMachine.TryTransition(GameState.Respawning));
                Connection = new ConnectionManager(new FakeNetworkHarness().CreateHost());
                Lobby = new LobbyManager(Session, Connection, Connection.Router);
            }

            internal void Aircraft(string name = "F4E") => Connection.Router.Route(2,
                PacketSerializer.Serialize(PacketType.AircraftSelect, PacketSerializer.SerializeLobbyAircraftSelect(
                    new LobbyAircraftSelectPacket { PeerId = 2, AircraftName = name })));

            internal void Loadout(string name = "Air Superiority") => Connection.Router.Route(2,
                PacketSerializer.Serialize(PacketType.LoadoutSelect, PacketSerializer.SerializeLobbyLoadoutSelect(
                    new LobbyLoadoutSelectPacket { PeerId = 2, LoadoutName = name })));

            internal void AssertLifeUnchanged()
            {
                Assert.AreEqual(2u, Pilot.LifeId); Assert.AreEqual(1u, Pilot.LoadoutEpoch);
                Assert.IsTrue(Pilot.IsAlive); Assert.IsFalse(Pilot.AwaitingFirstAircraft);
                Assert.AreEqual(1u, Pilot.ParticipatedMatch);
            }

            public void Dispose() { Lobby.Dispose(); Connection.Dispose(); Session.Dispose(); }
        }

        [TestCase("loadout"), TestCase("aircraft")]
        public void ActualReturnToLobby_AllowsClientSelectionDespiteLivingCurrentMatchUnloadedFlags(string operation)
        {
            using (var host = new Host())
            {
                host.Lobby.ReturnToLobby();
                Assert.AreEqual(GameState.HostingLobby, host.Session.StateMachine.CurrentState);
                Assert.IsFalse(host.Pilot.IsLoaded); Assert.IsFalse(host.Pilot.IsJoiningMission);
                host.AssertLifeUnchanged();
                if (operation == "loadout")
                {
                    host.Loadout();
                    Assert.AreEqual("Air Superiority", host.Pilot.SelectedLoadout,
                        "the actual host LoadoutSelect handler must accept a new lobby choice after normal return");
                }
                else
                {
                    host.Aircraft();
                    Assert.AreEqual("F4E", host.Pilot.SelectedAircraft,
                        "the actual host AircraftSelect handler must accept a new lobby choice after normal return");
                }
                host.AssertLifeUnchanged();
            }
        }

        [TestCase(GameState.InGame, false), TestCase(GameState.InGame, true)]
        [TestCase(GameState.Respawning, false), TestCase(GameState.Respawning, true)]
        [TestCase(GameState.Spawning, false), TestCase(GameState.Spawning, true)]
        public void ActiveHostMission_StillProtectsLivingReservedAircraftFromClientSelection(GameState hostPhase, bool joining)
        {
            using (var host = new Host(hostPhase))
            {
                host.Pilot.IsJoiningMission = joining;
                host.Pilot.IsLoaded = joining; // Protect both waiting-unloaded and loaded-but-entering cases.
                host.Aircraft(); host.Loadout("Strike");
                Assert.AreEqual("AV8B", host.Pilot.SelectedAircraft);
                Assert.AreEqual("Ranged Anti-Tank", host.Pilot.SelectedLoadout);
                host.AssertLifeUnchanged();
            }
        }

        [TestCase("flying"), TestCase("first-entry"), TestCase("prior-match"), TestCase("dead")]
        public void ActiveHostDoesNotTreatOrdinaryNextFlightOrUnreservedEntryAsLivingReturn(string pilotState)
        {
            using (var host = new Host())
            {
                if (pilotState != "flying") host.Pilot.IsLoaded = false;
                if (pilotState == "first-entry") host.Pilot.AwaitingFirstAircraft = true;
                if (pilotState == "prior-match") host.Pilot.ParticipatedMatch = 0;
                if (pilotState == "dead") { host.Pilot.IsAlive = false; host.Pilot.IsAwaitingRespawn = true; }
                host.Aircraft(); host.Loadout("Strike");
                Assert.AreEqual("F4E", host.Pilot.SelectedAircraft); Assert.AreEqual("Strike", host.Pilot.SelectedLoadout);
                Assert.AreEqual(2u, host.Pilot.LifeId); Assert.AreEqual(1u, host.Pilot.LoadoutEpoch);
            }
        }
    }
}
