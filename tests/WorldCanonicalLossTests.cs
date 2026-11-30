using System;
using System.Reflection;
using System.Runtime.Serialization;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class WorldCanonicalLossTests
    {
        private static GameSession Client()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("CanonicalLoss"));
            var session = new GameSession(false) { SessionId = 42, MatchId = 7, LocalPeerId = 2 };
            session.AddPlayer(1, "Host");
            var local = session.AddPlayer(2, "Su-25 pilot");
            local.LifeId = 9; local.IsAlive = true; local.LoadoutEpoch = 4;
            local.Kills = 3; local.Deaths = 5;
            foreach (var phase in new[] { GameState.ClientLobby, GameState.Loading, GameState.Spawning, GameState.InGame })
                Assert.IsTrue(session.StateMachine.TryTransition(phase));
            return session;
        }

        private static WorldRecord Aircraft(bool alive = false, uint life = 9, ulong owner = 2,
            ulong session = 42, uint match = 7)
        {
            return new WorldRecord(new WorldScope(session, match), 12, 800, WorldObjectKind.Aircraft,
                owner, life, "Su-25 VVS", new WorldActorState {
                    Motion = new AircraftStatePacket { PlayerId = owner, RotW = 1 }, Alive = alive,
                    LoadoutEpoch = 4, GunAmmo = 37, Flares = 11, Chaff = 6 }.Serialize());
        }

        private static bool ApplyThroughAdapter(GameSession session, WorldRecord record, Action<uint> callback)
        {
            // Exercise ApplyAircraft itself without creating Unity components or
            // installing the native patch delegates. Its terminal branch needs only
            // the session and the canonical view.
            var adapter = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
            typeof(NativeWorldReplication).GetField("_session", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(adapter, session);
            adapter.LocalAircraftLossConfirmed += callback;
            var viewType = typeof(NativeWorldReplication).GetNestedType("View", BindingFlags.NonPublic);
            var view = Activator.CreateInstance(viewType, true);
            viewType.GetField("Record", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(view, record);
            return (bool)typeof(NativeWorldReplication).GetMethod("ApplyAircraft", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(adapter, new[] { view });
        }

        [Test]
        public void DeadCanonicalActorAfterScoreNotification_NotifiesNormalLocalLossWithoutFinalDamage()
        {
            using (var session = Client())
            using (var scores = new ScoreTracker(session, new PacketRouter(), () => 1))
            {
                scores.HandleScoreEvent(new ScoreEventPacket { SessionId = 42, MatchId = 7,
                    VictimId = 2, KillerId = 1, LifeId = 9, WeaponName = "Kh-25ML" });
                Assert.IsFalse(session.GetLocalPlayer().IsAlive);
                Assert.AreEqual(GameState.InGame, session.StateMachine.CurrentState, "score receipt alone does not enter respawn");
                int callbacks = 0;
                Action<uint> localLoss = life => {
                    Assert.AreEqual(9u, life); callbacks++;
                    Assert.IsTrue(session.StateMachine.TryTransition(GameState.Respawning));
                };
                Assert.IsTrue(ApplyThroughAdapter(session, Aircraft(), localLoss));
                Assert.IsTrue(ApplyThroughAdapter(session, Aircraft(), localLoss));
                Assert.AreEqual(1, callbacks, "normal lifecycle transition makes retransmits idempotent");
                Assert.AreEqual(9u, session.GetLocalPlayer().LifeId);
                Assert.AreEqual(4u, session.GetLocalPlayer().LoadoutEpoch);
                Assert.AreEqual(3, session.GetLocalPlayer().Kills);
                Assert.AreEqual(5, session.GetLocalPlayer().Deaths, "canonical loss does not count another pilot death");
            }
        }

        [Test]
        public void DeadActorDuringCatchUp_EndsLifeWithoutOpeningInFlightDeathFlow()
        {
            using (var session = Client())
            {
                session.StateMachine.TryTransition(GameState.ReturningToLobby);
                session.StateMachine.TryTransition(GameState.ClientLobby);
                session.StateMachine.TryTransition(GameState.Loading);
                Assert.IsTrue(session.StateMachine.TryTransition(GameState.CatchingUp));
                int callbacks = 0;
                Assert.IsTrue(ApplyThroughAdapter(session, Aircraft(), _ => callbacks++));
                Assert.AreEqual(0, callbacks);
                Assert.IsFalse(session.GetLocalPlayer().IsAlive);
                Assert.AreEqual(GameState.CatchingUp, session.StateMachine.CurrentState);
            }
        }

        [TestCase(41UL, 7u, 9u), TestCase(42UL, 6u, 9u), TestCase(42UL, 7u, 8u)]
        public void OldCanonicalDeathCannotEndCurrentLifeOrOpenRespawn(ulong oldSession, uint oldMatch, uint oldLife)
        {
            using (var session = Client())
            {
                int callbacks = 0;
                Assert.IsFalse(NativeWorldReplication.ApplyCanonicalAircraftLoss(session,
                    Aircraft(session: oldSession, match: oldMatch, life: oldLife), _ => callbacks++));
                Assert.AreEqual(0, callbacks); Assert.IsTrue(session.GetLocalPlayer().IsAlive);
                Assert.AreEqual(GameState.InGame, session.StateMachine.CurrentState);
            }
        }

        [Test]
        public void LivingRecordCannotConfirmLoss_AndRemoteLossCannotOpenLocalRespawn()
        {
            using (var session = Client())
            {
                int callbacks = 0;
                Assert.IsFalse(NativeWorldReplication.ApplyCanonicalAircraftLoss(session, Aircraft(alive: true), _ => callbacks++));
                var host = session.GetPlayer(1); host.LifeId = 9; host.IsAlive = true;
                Assert.IsTrue(NativeWorldReplication.ApplyCanonicalAircraftLoss(session, Aircraft(owner: 1), _ => callbacks++));
                Assert.AreEqual(0, callbacks); Assert.IsTrue(session.GetLocalPlayer().IsAlive); Assert.IsFalse(host.IsAlive);
            }
        }
    }
}
