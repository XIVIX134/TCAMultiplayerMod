using System;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using MultiplayerTeam = TCAMultiplayer.Core.MultiplayerTeam;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class ScoreEventLifeBoundaryTests
    {
        private static GameSession Client()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("ScoreEventLife"));
            var session = new GameSession(false) { SessionId = 42, MatchId = 7, LocalPeerId = 2 };
            var killer = session.AddPlayer(1, "Host"); killer.Kills = 10; killer.Team = MultiplayerTeam.Team1;
            var pilot = session.AddPlayer(2, "Returning pilot");
            Assert.IsTrue(session.ApplyHostLife(2, 9));
            pilot.LoadoutEpoch = 4; pilot.Deaths = 5;
            return session;
        }

        private static ScoreEventPacket Death(uint life, ulong killer = 1, ulong session = 42, uint match = 7)
            => new ScoreEventPacket { SessionId = session, MatchId = match, LifeId = life,
                VictimId = 2, KillerId = killer, WeaponName = "Gun", Reason = "terrain/self" };

        private static void Receive(PacketRouter router, ScoreEventPacket death, ulong sender = 1)
            => router.Route(sender, PacketSerializer.Serialize(PacketType.ScoreEvent, PacketSerializer.SerializeScoreEvent(death)));

        [TestCase(8u), TestCase(10u)]
        public void UnseenOldOrFutureDeathCannotMutateCurrentLifeOrTotals(uint life)
        {
            using (var session = Client())
            {
                var router = new PacketRouter();
                using (var tracker = new ScoreTracker(session, router, () => 1))
                {
                    int events = 0;
                    tracker.OnKillConfirmed += _ => events++; tracker.OnDeathConfirmed += _ => events++;
                    // The fresh tracker has never seen life 8, so dedup cannot
                    // protect the current host-issued life from this notification.
                    Receive(router, Death(life)); Receive(router, Death(life, killer: 0));
                    Assert.IsTrue(session.IsCurrentLiveLife(2, 9));
                    Assert.AreEqual(4u, session.GetLocalPlayer().LoadoutEpoch);
                    Assert.AreEqual(10, session.GetPlayer(1).Kills); Assert.AreEqual(5, session.GetLocalPlayer().Deaths);
                    Assert.AreEqual(0, events); Assert.IsEmpty(tracker.KillFeed);
                }
            }
        }

        [TestCase(41UL, 7u, 1UL), TestCase(42UL, 6u, 1UL), TestCase(42UL, 7u, 3UL)]
        public void WrongScopeOrSenderCannotConfirmLocalLoss(ulong scopeSession, uint match, ulong sender)
        {
            using (var session = Client())
            {
                var router = new PacketRouter();
                using (var tracker = new ScoreTracker(session, router, () => 1))
                {
                    Receive(router, Death(9, session: scopeSession, match: match), sender);
                    Assert.IsTrue(session.IsCurrentLiveLife(2, 9)); Assert.IsEmpty(tracker.KillFeed);
                }
            }
        }

        [TestCase(0UL), TestCase(1UL)]
        public void DuplicateCurrentDeathEndsLifeOnceAndPreservesCanonicalTotals(ulong killer)
        {
            using (var session = Client())
            {
                var router = new PacketRouter();
                using (var tracker = new ScoreTracker(session, router, () => 1))
                {
                    Assert.IsTrue(tracker.ApplyWorldScores(new WorldScoreState {
                        Players = new[] { new WorldScoreState.Player { Id = 1, Kills = 10 },
                            new WorldScoreState.Player { Id = 2, Deaths = 5 } }, TeamKills = new[] { 12, 0, 0, 0 } }));
                    int events = 0;
                    tracker.OnKillConfirmed += _ => events++; tracker.OnDeathConfirmed += _ => events++;
                    Receive(router, Death(9, killer)); Receive(router, Death(9, killer));
                    Assert.IsFalse(session.GetLocalPlayer().IsAlive); Assert.IsTrue(session.GetLocalPlayer().IsAwaitingRespawn);
                    Assert.AreEqual(9u, session.GetLocalPlayer().LifeId); Assert.AreEqual(4u, session.GetLocalPlayer().LoadoutEpoch);
                    Assert.AreEqual(10, session.GetPlayer(1).Kills); Assert.AreEqual(5, session.GetLocalPlayer().Deaths);
                    Assert.AreEqual(12, tracker.GetTeamKills(MultiplayerTeam.Team1));
                    Assert.AreEqual(1, events); Assert.AreEqual(1, tracker.KillFeed.Count);
                }
            }
        }

        [Test]
        public void NewHostLifeGrantRejectsOldDeathAndAcceptsItsOwnDeathWithoutPriorDedupHistory()
        {
            using (var session = Client())
            {
                var router = new PacketRouter();
                using (var tracker = new ScoreTracker(session, router, () => 1))
                {
                    Assert.IsTrue(session.ApplyHostLife(2, 10));
                    Receive(router, Death(9));
                    Assert.IsTrue(session.IsCurrentLiveLife(2, 10)); Assert.IsEmpty(tracker.KillFeed);
                    Receive(router, Death(10)); Receive(router, Death(10));
                    Assert.IsFalse(session.GetLocalPlayer().IsAlive);
                    Assert.AreEqual(10u, session.GetLocalPlayer().LifeId); Assert.AreEqual(1, tracker.KillFeed.Count);
                    Assert.AreEqual(10, session.GetPlayer(1).Kills); Assert.AreEqual(5, session.GetLocalPlayer().Deaths);
                }
            }
        }

        [Test]
        public void ScoreCannotInventALifeBeforeTheHostGrantsIt()
        {
            using (var session = Client())
            {
                session.GetLocalPlayer().LifeId = 0;
                var router = new PacketRouter();
                using (var tracker = new ScoreTracker(session, router, () => 1))
                {
                    Receive(router, Death(9));
                    Assert.AreEqual(0u, session.GetLocalPlayer().LifeId); Assert.IsEmpty(tracker.KillFeed);
                }
            }
        }
    }
}
