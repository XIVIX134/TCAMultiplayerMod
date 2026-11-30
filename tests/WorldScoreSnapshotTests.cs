using System;
using System.Linq;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    public class WorldScoreSnapshotTests
    {
        [OneTimeSetUp] public void Logging() { if (!Log.IsInitialized) Log.Init(new ManualLogSource("WorldScores")); }

        [Test]
        public void LateScoreNotification_UpdatesFeedWithoutDoubleCountingRestoredTotals()
        {
            using (var session = new GameSession(false) { SessionId = 42, MatchId = 7, LocalPeerId = 2 })
            using (var tracker = new ScoreTracker(session, new PacketRouter(), () => 1))
            {
                var killer = session.AddPlayer(1, "Host"); killer.Team = Core.MultiplayerTeam.Team1;
                var victim = session.AddPlayer(2, "Pilot"); victim.LifeId = 1; victim.IsAlive = true;
                var snapshot = new WorldScoreState { Players = new[] {
                    new WorldScoreState.Player { Id = 1, Kills = 10 }, new WorldScoreState.Player { Id = 2, Deaths = 4 } },
                    TeamKills = new[] { 12, 2, 0, 0 } };
                Assert.IsTrue(tracker.ApplyWorldScores(snapshot));
                var delayed = new ScoreEventPacket { SessionId = 42, MatchId = 7, LifeId = 1, KillerId = 1, VictimId = 2, WeaponName = "Gun" };
                tracker.HandleScoreEvent(delayed); tracker.HandleScoreEvent(delayed);
                Assert.AreEqual(10, killer.Kills); Assert.AreEqual(4, victim.Deaths);
                Assert.AreEqual(12, tracker.GetTeamKills(Core.MultiplayerTeam.Team1));
                Assert.AreEqual(1, tracker.KillFeed.Count);
                snapshot.Players[0].Kills = 11; snapshot.TeamKills[0] = 13;
                Assert.IsTrue(tracker.ApplyWorldScores(snapshot));
                Assert.AreEqual(11, killer.Kills); Assert.AreEqual(13, tracker.GetTeamKills(Core.MultiplayerTeam.Team1));
            }
        }

        [Test]
        public void TeamSnapshotPreservesCreditFromDepartedPlayers()
        {
            using (var host = new GameSession(true) { LocalPeerId = 1 })
            using (var tracker = new ScoreTracker(host, new PacketRouter(), () => 1))
            using (var client = new GameSession(false) { LocalPeerId = 3 })
            using (var observer = new ScoreTracker(client, new PacketRouter(), () => 1))
            {
                host.AddPlayer(1, "Host");
                var killer = host.AddPlayer(2, "Departing pilot"); killer.Team = Core.MultiplayerTeam.Team1;
                var victim = host.AddPlayer(3, "Victim"); victim.IsAlive = true;
                tracker.RecordKill(2, 3, "Gun"); host.RemovePlayer(2);
                var snapshot = WorldScoreState.Deserialize(tracker.CaptureWorldScores().Serialize());
                Assert.IsFalse(observer.ApplyWorldScores(snapshot));
                client.AddPlayer(1, "Host"); client.AddPlayer(3, "Victim");
                Assert.IsTrue(observer.ApplyWorldScores(snapshot));
                Assert.IsNull(client.GetPlayer(2));
                Assert.AreEqual(1, observer.GetTeamKills(Core.MultiplayerTeam.Team1));
            }
        }

        [Test]
        public void ScoreSnapshotRejectsTruncationTrailingDataDuplicatePlayersAndNegativeTotals()
        {
            var snapshot = new WorldScoreState { Players = new[] { new WorldScoreState.Player { Id = 1, Kills = 2 } } };
            byte[] bytes = snapshot.Serialize();
            Assert.AreEqual(2, WorldScoreState.Deserialize(bytes).Players[0].Kills);
            for (int i = 0; i < bytes.Length; i++) Assert.IsNull(WorldScoreState.Deserialize(bytes.Take(i).ToArray()));
            Assert.IsNull(WorldScoreState.Deserialize(bytes.Concat(new byte[] { 0 }).ToArray()));
            snapshot.Players = new[] { snapshot.Players[0], snapshot.Players[0] };
            Assert.IsNull(WorldScoreState.Deserialize(snapshot.Serialize()));
            snapshot.Players = new[] { new WorldScoreState.Player { Id = 1, Kills = -1 } };
            Assert.IsNull(WorldScoreState.Deserialize(snapshot.Serialize()));
        }
    }
}
