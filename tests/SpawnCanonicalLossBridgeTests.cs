using System;
using System.Reflection;
using System.Runtime.Serialization;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class SpawnCanonicalLossBridgeTests
    {
        private static GameSession InFlight()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("SpawnCanonicalLossBridge"));
            var session = new GameSession(false) { LocalPeerId = 2, SessionId = 42, MatchId = 7 };
            session.AddPlayer(1, "Host");
            var local = session.AddPlayer(2, "Pilot");
            local.LifeId = 9; local.LoadoutEpoch = 4; local.IsAlive = true;
            local.Kills = 3; local.Deaths = 5; local.Assists = 2;
            foreach (var phase in new[] { GameState.ClientLobby, GameState.Loading, GameState.Spawning, GameState.InGame })
                Assert.IsTrue(session.StateMachine.TryTransition(phase));
            return session;
        }

        private static SpawnManager MissingNativeAircraft(GameSession session)
        {
            // Exercise the actual entrypoint without creating Unity objects or installing
            // a replacement spawn/death implementation. Native unsubscription/husk retention
            // still requires the parent's isolated game scenario.
            var spawn = (SpawnManager)FormatterServices.GetUninitializedObject(typeof(SpawnManager));
            typeof(SpawnManager).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(spawn, session);
            return spawn;
        }

        [Test]
        public void CanonicalLossAfterScoreNotification_WithMissingNativeAircraft_UsesExistingDeathRouteOnce()
        {
            using (var session = InFlight())
            {
                session.EndPlayerLife(2); // The host's score/life packet may arrive first.
                var spawn = MissingNativeAircraft(session);
                int notifications = 0;
                spawn.OnPlayerDied += () => notifications++;
                Assert.IsTrue(spawn.ConfirmLocalAircraftLoss(9));
                Assert.IsTrue(spawn.ConfirmLocalAircraftLoss(9));
                Assert.AreEqual(1, notifications);
                Assert.IsNull(spawn.LocalAircraft);
                var player = session.GetLocalPlayer();
                Assert.AreEqual(9u, player.LifeId);
                Assert.AreEqual(4u, player.LoadoutEpoch);
                Assert.AreEqual(3, player.Kills); Assert.AreEqual(5, player.Deaths); Assert.AreEqual(2, player.Assists);
                Assert.IsFalse(player.IsAlive); Assert.IsTrue(player.IsAwaitingRespawn);
            }
        }

        [Test]
        public void MissingNativeConfirmation_CanTransitionThroughExistingRespawnSubscriber()
        {
            using (var session = InFlight())
            {
                session.EndPlayerLife(2);
                var spawn = MissingNativeAircraft(session);
                int notifications = 0;
                spawn.OnPlayerDied += () => { notifications++; session.StateMachine.TryTransition(GameState.Respawning); };
                Assert.IsTrue(spawn.ConfirmLocalAircraftLoss(9));
                Assert.AreEqual(GameState.Respawning, session.StateMachine.CurrentState);
                Assert.IsFalse(spawn.ConfirmLocalAircraftLoss(9));
                Assert.AreEqual(1, notifications);
                Assert.AreEqual(9u, session.GetLocalPlayer().LifeId);
            }
        }

        [TestCase(0u), TestCase(8u), TestCase(10u)]
        public void WrongOrMissingHostLife_CannotTriggerCleanup(uint confirmation)
        {
            using (var session = InFlight())
            {
                session.EndPlayerLife(2);
                var spawn = MissingNativeAircraft(session);
                int notifications = 0; spawn.OnPlayerDied += () => notifications++;
                Assert.IsFalse(spawn.ConfirmLocalAircraftLoss(confirmation));
                Assert.AreEqual(0, notifications);
                Assert.AreEqual(GameState.InGame, session.StateMachine.CurrentState);
                Assert.AreEqual(9u, session.GetLocalPlayer().LifeId);
            }
        }

        [Test]
        public void AStillLivingLife_CannotBeEndedByTheCleanupEntrypoint()
        {
            using (var session = InFlight())
            {
                var spawn = MissingNativeAircraft(session);
                int notifications = 0; spawn.OnPlayerDied += () => notifications++;
                Assert.IsFalse(spawn.ConfirmLocalAircraftLoss(9));
                Assert.AreEqual(0, notifications);
                Assert.IsTrue(session.GetLocalPlayer().IsAlive);
                Assert.IsFalse(session.GetLocalPlayer().IsAwaitingRespawn);
            }
        }

        [TestCase(GameState.Respawning), TestCase(GameState.ReturningToLobby)]
        public void ConfirmationOutsideFlight_DoesNotReopenDeathFlow(GameState phase)
        {
            using (var session = InFlight())
            {
                session.EndPlayerLife(2);
                session.StateMachine.TryTransition(phase);
                var spawn = MissingNativeAircraft(session);
                int notifications = 0; spawn.OnPlayerDied += () => notifications++;
                Assert.IsFalse(spawn.ConfirmLocalAircraftLoss(9));
                Assert.AreEqual(0, notifications);
                Assert.AreEqual(phase, session.StateMachine.CurrentState);
            }
        }

        [Test]
        public void ANewerHostIssuedLife_CanCompleteItsOwnCleanup()
        {
            using (var session = InFlight())
            {
                var spawn = MissingNativeAircraft(session);
                int notifications = 0; spawn.OnPlayerDied += () => notifications++;
                session.EndPlayerLife(2); Assert.IsTrue(spawn.ConfirmLocalAircraftLoss(9));
                Assert.IsTrue(session.ApplyHostLife(2, 10));
                session.EndPlayerLife(2);
                Assert.IsFalse(spawn.ConfirmLocalAircraftLoss(9));
                Assert.IsTrue(spawn.ConfirmLocalAircraftLoss(10));
                Assert.AreEqual(2, notifications);
                Assert.AreEqual(10u, session.GetLocalPlayer().LifeId);
                Assert.AreEqual(5, session.GetLocalPlayer().Deaths);
            }
        }
    }
}
