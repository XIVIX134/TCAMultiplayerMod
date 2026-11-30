using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    [NonParallelizable]
    public class RemoteAircraftLobbyTests
    {
        [TestCase(true)]
        [TestCase(false)]
        public void DelayedStateAfterLobbyReturn_CannotRecreateFlightReplicas(bool isHost)
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("RemoteLobbyTests"));
            using (var session = new GameSession(isHost))
            using (var origin = new FloatingOriginService())
            using (var spawner = new AircraftSpawner(origin))
            using (var manager = new RemoteAircraftManager(session, spawner, origin))
            {
                var lobby = isHost ? GameState.HostingLobby : GameState.ClientLobby;
                Assert.IsTrue(session.StateMachine.TryTransition(lobby));
                Assert.IsTrue(session.StateMachine.TryTransition(GameState.Loading));
                Assert.IsTrue(session.StateMachine.TryTransition(GameState.Spawning));
                Assert.IsTrue(session.StateMachine.TryTransition(GameState.InGame));
                Assert.IsTrue(session.StateMachine.TryTransition(GameState.ReturningToLobby));
                manager.RemoveAllPeers();
                Assert.IsTrue(session.StateMachine.TryTransition(lobby));

                // A queued flight packet arrives after teardown, as reproduced in Unity.
                manager.HandleStatePacket(isHost ? 2UL : 1UL,
                    new AircraftStatePacket { SequenceNumber = 500, AircraftType = "AV8B" });
                Assert.AreEqual(0, manager.PeerCount);
            }
        }
    }
}
