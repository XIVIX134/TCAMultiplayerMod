using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    public class WorldConsistencyScoreTests
    {
        [OneTimeSetUp] public void Logging() { if (!Log.IsInitialized) Log.Init(new ManualLogSource("WorldConsistencyScores")); }

        [Test]
        public void UnchangedSnapshotRepairsDriftOnceWithoutFeedOrRedundantDirtyEvents()
        {
            using (var session = new GameSession(false))
            using (var scores = new ScoreTracker(session, new PacketRouter(), () => 1))
            {
                var player = session.AddPlayer(2, "Pilot"); 
                var state = new WorldScoreState { Players = new[] { new WorldScoreState.Player { Id = 2, Kills = 4, Deaths = 3, Assists = 2 } },
                    TeamKills = new[] { 9, 8, 7, 6 } };
                int dirty = 0; scores.OnScoresChanged += () => dirty++;
                Assert.IsTrue(scores.ApplyWorldScores(state)); Assert.AreEqual(1, dirty);
                Assert.IsTrue(scores.ApplyWorldScores(state)); Assert.AreEqual(1, dirty);
                player.Kills = 99; player.Deaths = 98; player.Assists = 97;
                Assert.IsFalse(scores.WorldScoresMatch(state));
                Assert.IsTrue(scores.ApplyWorldScores(state)); Assert.AreEqual(2, dirty);
                Assert.AreEqual(4, player.Kills); Assert.AreEqual(3, player.Deaths); Assert.AreEqual(2, player.Assists);
                scores.ResetScores(); int afterReset = dirty;
                Assert.IsFalse(scores.WorldScoresMatch(state));
                Assert.IsTrue(scores.ApplyWorldScores(state)); Assert.AreEqual(afterReset + 1, dirty);
                for (int i = 0; i < 4; i++) Assert.AreEqual(state.TeamKills[i], scores.GetTeamKills((Core.MultiplayerTeam)(i + 1)));
                Assert.IsTrue(scores.ApplyWorldScores(state)); Assert.AreEqual(afterReset + 1, dirty);
                Assert.IsEmpty(scores.KillFeed);
            }
        }

        [Test]
        public void RosterAbsenceStaysPendingAndNewerMembersRemainUntouched()
        {
            using (var session = new GameSession(false))
            using (var scores = new ScoreTracker(session, new PacketRouter(), () => 1))
            {
                var state = new WorldScoreState { Players = new[] { new WorldScoreState.Player { Id = 2, Kills = 4 } } };
                int dirty = 0; scores.OnScoresChanged += () => dirty++;
                Assert.IsFalse(scores.WorldScoresMatch(state)); Assert.IsFalse(scores.ApplyWorldScores(state));
                Assert.AreEqual(0, dirty); Assert.IsNull(session.GetPlayer(2));
                session.AddPlayer(2, "Pilot"); var newer = session.AddPlayer(3, "Newer roster member"); newer.Kills = 11;
                Assert.IsTrue(scores.ApplyWorldScores(state)); Assert.AreEqual(11, newer.Kills);
                session.RemovePlayer(2);
                Assert.IsFalse(scores.WorldScoresMatch(state)); Assert.IsFalse(scores.ApplyWorldScores(state));
                Assert.IsNull(session.GetPlayer(2)); Assert.AreEqual(11, newer.Kills);
            }
        }

        [Test]
        public void FailedReadbackAfterSubscriberMutationCannotReportSuccess()
        {
            using (var session = new GameSession(false))
            using (var scores = new ScoreTracker(session, new PacketRouter(), () => 1))
            {
                var player = session.AddPlayer(2, "Pilot");
                var state = new WorldScoreState { Players = new[] { new WorldScoreState.Player { Id = 2, Kills = 4 } } };
                System.Action interfere = () => player.Kills = 88;
                scores.OnScoresChanged += interfere;
                Assert.IsFalse(scores.ApplyWorldScores(state)); Assert.AreEqual(88, player.Kills);
                scores.OnScoresChanged -= interfere;
                Assert.IsTrue(scores.ApplyWorldScores(state)); Assert.AreEqual(4, player.Kills);
            }
        }
    }
}
