using System.Collections.Generic;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using MultiplayerGameMode = TCAMultiplayer.Core.MultiplayerGameMode;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class PointsSystemTests
    {
        [OneTimeSetUp]
        public void InitLogging()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("PointsTests"));
        }

        [Test]
        public void FullAirKill_Awards100Points_AndCountsKD()
        {
            using (var session = new GameSession(true) { SessionId = 1, MatchId = 1, LocalPeerId = 1 })
            using (var tracker = new ScoreTracker(session, new PacketRouter(), () => 10f))
            {
                var host = session.AddPlayer(1, "Host");
                var client = session.AddPlayer(2, "Client");
                client.LifeId = 1; client.IsAlive = true;

                tracker.HandleLocalDeathReport(new DeathReportPacket
                {
                    VictimId = 2, KillerId = 1, LifeId = 1, WeaponName = "AIM-9M-8", Reason = "killed"
                });

                Assert.AreEqual(1, host.Kills);
                Assert.AreEqual(ScorePoints.FullAirKill, host.Points);
                Assert.AreEqual(1, client.Deaths);
                Assert.AreEqual(0, client.Points);
            }
        }

        [Test]
        public void ForcedCombatEjection_AwardsAttacker60AndKill_AwardsPilot25AndZeroDeaths()
        {
            using (var session = new GameSession(true) { SessionId = 1, MatchId = 1, LocalPeerId = 1 })
            using (var tracker = new ScoreTracker(session, new PacketRouter(), () => 10f))
            {
                var host = session.AddPlayer(1, "Host");
                var client = session.AddPlayer(2, "Client");
                client.LifeId = 1; client.IsAlive = true;

                tracker.HandleLocalDeathReport(new DeathReportPacket
                {
                    VictimId = 2, KillerId = 1, LifeId = 1,
                    WeaponName = "M61A1C", Reason = DeathReportPacket.ReasonEjected
                });

                Assert.AreEqual(1, host.Kills, "Forced combat ejection awards +1 Kill");
                Assert.AreEqual(ScorePoints.ForcedEjection, host.Points, "Forced ejection pays +60 pts");
                Assert.AreEqual(0, client.Deaths, "Pilot survived ejection: 0 Deaths");
                Assert.AreEqual(ScorePoints.PilotSurvivedEjection, client.Points, "Surviving pilot earns +25 pts");
                Assert.IsFalse(client.IsAlive, "Aircraft life ended for respawn");
                StringAssert.Contains("Ejected", tracker.KillFeed[0].WeaponName);
            }
        }

        [Test]
        public void HealthyJetBailout_PenalizesPilot25_ZeroDeaths_NoAttackerCredit()
        {
            using (var session = new GameSession(true) { SessionId = 1, MatchId = 1, LocalPeerId = 1 })
            using (var tracker = new ScoreTracker(session, new PacketRouter(), () => 10f))
            {
                var host = session.AddPlayer(1, "Host");
                var client = session.AddPlayer(2, "Client");
                client.LifeId = 1; client.IsAlive = true;

                tracker.HandleLocalDeathReport(new DeathReportPacket
                {
                    VictimId = 2, KillerId = 0, LifeId = 1,
                    WeaponName = "Ejection", Reason = DeathReportPacket.ReasonHealthyEjected
                });

                Assert.AreEqual(0, host.Kills);
                Assert.AreEqual(0, host.Points);
                Assert.AreEqual(0, client.Deaths);
                Assert.AreEqual(ScorePoints.HealthyJetBailout, client.Points);
            }
        }

        [Test]
        public void SelfCrash_PenalizesPilot50_AndCountsDeath()
        {
            using (var session = new GameSession(true) { SessionId = 1, MatchId = 1, LocalPeerId = 1 })
            using (var tracker = new ScoreTracker(session, new PacketRouter(), () => 10f))
            {
                session.AddPlayer(1, "Host");
                var client = session.AddPlayer(2, "Client");
                client.LifeId = 1; client.IsAlive = true;

                tracker.HandleLocalDeathReport(new DeathReportPacket
                {
                    VictimId = 2, KillerId = 0, LifeId = 1,
                    WeaponName = "Ground", Reason = "terrain/self"
                });

                Assert.AreEqual(1, client.Deaths);
                Assert.AreEqual(ScorePoints.SelfCrash, client.Points);
            }
        }

        [Test]
        public void FriendlyFireKill_Penalizes150_ZeroKillCredit_AndAllowsNegativeTotals()
        {
            using (var session = new GameSession(true)
            {
                SessionId = 1, MatchId = 1, LocalPeerId = 1,
                GameMode = MultiplayerGameMode.TeamDogfight
            })
            using (var tracker = new ScoreTracker(session, new PacketRouter(), () => 10f))
            {
                var p1 = session.AddPlayer(1, "Wing1"); p1.Team = Core.MultiplayerTeam.Team1;
                var p2 = session.AddPlayer(2, "Wing2"); p2.Team = Core.MultiplayerTeam.Team1;
                p2.LifeId = 1; p2.IsAlive = true;

                tracker.HandleLocalDeathReport(new DeathReportPacket
                {
                    VictimId = 2, KillerId = 1, LifeId = 1, WeaponName = "M61A1C", Reason = "killed"
                });

                Assert.AreEqual(0, p1.Kills);
                Assert.AreEqual(ScorePoints.FriendlyFireKill, p1.Points);
                Assert.AreEqual(ScorePoints.FriendlyFireKill, tracker.GetTeamPoints(Core.MultiplayerTeam.Team1));
                Assert.AreEqual(1, p2.Deaths);
                Assert.AreEqual("friendly-fire", tracker.KillFeed[0].KillerName);
            }
        }

        [Test]
        public void FriendlyFireHit_IsRateLimitedPerAttackerTargetPair()
        {
            float clock = 10f;
            using (var session = new GameSession(true) { SessionId = 1, MatchId = 1, LocalPeerId = 1 })
            using (var tracker = new ScoreTracker(session, new PacketRouter(), () => clock))
            {
                var p1 = session.AddPlayer(1, "Host");
                session.AddPlayer(2, "Wing2");

                // 20 rapid cannon hits within 1s must only penalize once (-25)!
                Assert.IsTrue(tracker.RecordFriendlyFireHit(1, 9001));
                for (int i = 0; i < 19; i++)
                {
                    clock += 0.05f;
                    Assert.IsFalse(tracker.RecordFriendlyFireHit(1, 9001));
                }
                Assert.AreEqual(ScorePoints.FriendlyFireHit, p1.Points);

                // After cooldown (3s), another hit penalizes again.
                clock += 3.1f;
                Assert.IsTrue(tracker.RecordFriendlyFireHit(1, 9001));
                Assert.AreEqual(ScorePoints.FriendlyFireHit * 2, p1.Points);
            }
        }

        [Test]
        public void TieredAiKills_FriendlyAiPenalty_AndAiAssists()
        {
            using (var session = new GameSession(true)
            {
                SessionId = 1, MatchId = 1, LocalPeerId = 1,
                GameMode = MultiplayerGameMode.CampaignPvE
            })
            using (var tracker = new ScoreTracker(session, new PacketRouter(), () => 10f))
            {
                var p1 = session.AddPlayer(1, "Host"); p1.Team = Core.MultiplayerTeam.Team1;
                var p2 = session.AddPlayer(2, "Wing"); p2.Team = Core.MultiplayerTeam.Team1;

                Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 101, "MiG-29S", "AIM-9L", 0));   // Fighter (+75)
                Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 102, "SA-8", "AGM-65", 4));      // SAM (+60)
                Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 103, "T-72", "Mk82", 7));        // Armor (+40)
                Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 104, "Truck", "GAU-12", 8));     // Soft (+20)
                // Duplicate entity id must not re-award.
                Assert.IsFalse(tracker.RecordCampaignEntityKill(1, 101, "MiG-29S", "AIM-9L", 0));

                Assert.AreEqual(4, p1.Kills);
                Assert.AreEqual(75 + 60 + 40 + 20, p1.Points);

                // Wingman assist on AI target (+20, +1 A).
                Assert.IsTrue(tracker.RecordAssist(2, 0, "MiG-29S", ScorePoints.AiKillAssist, "AI Kill Assist"));
                Assert.AreEqual(1, p2.Assists);
                Assert.AreEqual(ScorePoints.AiKillAssist, p2.Points);

                // Friendly AI kill (-150, 0 kills, deduplicated).
                Assert.IsTrue(tracker.RecordFriendlyAiKill(2, 500, "Friendly F-15C"));
                Assert.IsFalse(tracker.RecordFriendlyAiKill(2, 500, "Friendly F-15C"));
                Assert.AreEqual(0, p2.Kills);
                Assert.AreEqual(ScorePoints.AiKillAssist + ScorePoints.FriendlyFireKill, p2.Points);
            }
        }

        [Test]
        public void CampaignObjectivesAndMissionVictory_AwardConnectedPlayersOnceEach()
        {
            using (var session = new GameSession(true) { SessionId = 1, MatchId = 1, LocalPeerId = 1 })
            using (var tracker = new ScoreTracker(session, new PacketRouter(), () => 10f))
            {
                var p1 = session.AddPlayer(1, "Host");
                var p2 = session.AddPlayer(2, "Client");
                var offline = session.AddPlayer(3, "Offline"); offline.IsConnected = false;

                Assert.AreEqual(2, tracker.RecordObjectiveCompleted("OBJ_SEC_1", isPrimary: false, "Destroy Radar"));
                Assert.AreEqual(0, tracker.RecordObjectiveCompleted("OBJ_SEC_1", isPrimary: false, "Destroy Radar"));
                Assert.AreEqual(2, tracker.RecordObjectiveCompleted("OBJ_PRI_1", isPrimary: true, "Clear Airspace"));
                Assert.AreEqual(2, tracker.RecordMissionVictory());
                Assert.AreEqual(0, tracker.RecordMissionVictory());

                int expected = ScorePoints.SecondaryObjective + ScorePoints.PrimaryObjective + ScorePoints.MissionVictory;
                Assert.AreEqual(expected, p1.Points);
                Assert.AreEqual(expected, p2.Points);
                Assert.AreEqual(0, offline.Points);
            }
        }

        [Test]
        public void Airmanship_SafeLanding_DamagedReturn_AndAntiFarmGuards()
        {
            var tracker = new SortieAirmanshipTracker();
            var awards = new List<AirmanshipAward>();

            // 1. Short flight (<30s) with participation -> NO landing bonus, and a 2nd short hop cannot stack!
            tracker.RecordActivity(1, lifeId: 1);
            for (int i = 0; i < 20; i++)
                tracker.ObserveFlight(1, 1, 1.0, false, 150f, false, 1f, 0.9f, awards);
            tracker.ObserveFlight(1, 1, 1.0, true, 5f, true, 1f, 0.9f, awards);
            Assert.AreEqual(0, awards.Count, "Too short flight cannot earn Safe Landing");
            for (int i = 0; i < 18; i++)
                tracker.ObserveFlight(1, 1, 1.0, false, 150f, false, 1f, 0.9f, awards);
            tracker.ObserveFlight(1, 1, 1.0, true, 5f, true, 1f, 0.9f, awards);
            Assert.AreEqual(0, awards.Count, "Back-to-back short hops must not accumulate into 30s");

            // 2. Full 35s flight with NO participation -> NO landing bonus, even if pilot fires on runway after landing!
            tracker.ResetLife(2, lifeId: 1);
            for (int i = 0; i < 35; i++)
                tracker.ObserveFlight(2, 1, 1.0, false, 150f, false, 1f, 0.99f, awards);
            tracker.ObserveFlight(2, 1, 1.0, true, 5f, true, 1f, 0.985f, awards);
            Assert.AreEqual(0, awards.Count, "Zero-effort flight without participation cannot farm landing points");
            tracker.RecordActivity(2, lifeId: 1);
            tracker.ObserveFlight(2, 1, 1.0, true, 2f, true, 1f, 0.985f, awards);
            Assert.AreEqual(0, awards.Count, "Firing on the runway after an idle landing must not cash in banked airborne time");

            // 3a. Qualifying flight landing at an enemy airfield -> NO bonus.
            tracker.ResetLife(3, lifeId: 1);
            tracker.RecordActivity(3, lifeId: 1, combatDamage: true, hpRatio: 0.55f);
            for (int i = 0; i < 35; i++)
                tracker.ObserveFlight(3, 1, 1.0, false, 150f, false, 0.55f, 0.85f, awards);
            tracker.ObserveFlight(3, 1, 1.0, true, 8f, atFriendlyAirfield: false, 0.55f, 0.85f, awards);
            Assert.AreEqual(0, awards.Count, "Landing at enemy airfield must not award points");

            // 3b. Qualifying flight + friendly airfield -> +50 Safe Landing + +50 Damaged Return!
            tracker.ResetLife(1, lifeId: 2);
            tracker.RecordActivity(1, lifeId: 2, combatDamage: true, hpRatio: 0.55f);
            for (int i = 0; i < 35; i++)
                tracker.ObserveFlight(1, 2, 1.0, false, 150f, false, 0.55f, 0.85f, awards);
            tracker.ObserveFlight(1, 2, 1.0, true, 8f, atFriendlyAirfield: true, 0.55f, 0.85f, awards);
            Assert.AreEqual(2, awards.Count);
            Assert.AreEqual(ScorePoints.SafeLanding, awards[0].Points);
            Assert.AreEqual(ScorePoints.DamagedReturnBonus, awards[1].Points);

            // 4. Touch-and-go bounce (brief 2s hop) must NOT re-award Safe Landing!
            tracker.ObserveFlight(1, 2, 2.0, false, 80f, false, 0.55f, 0.84f, awards);
            tracker.ObserveFlight(1, 2, 1.0, true, 6f, true, 0.55f, 0.84f, awards);
            Assert.AreEqual(0, awards.Count, "Touch-and-go bounce cannot farm Safe Landing");

            // 5. Rearm anti-farm: full ammo/fuel/HP rejected; depleted accepted ONCE; second rearm rejected!
            Assert.IsFalse(tracker.TryAwardRearm(2, 1, ammoOrStoresDepleted: false, fuelRatio: 0.99f, hpRatio: 1.0f));
            Assert.IsTrue(tracker.TryAwardRearm(1, 2, ammoOrStoresDepleted: true, fuelRatio: 0.84f, hpRatio: 0.55f));
            Assert.IsFalse(tracker.TryAwardRearm(1, 2, ammoOrStoresDepleted: true, fuelRatio: 0.50f, hpRatio: 0.55f),
                "Duplicate rearm in same sortie must be rejected");

            // 6. Real second takeoff (>=5s airborne) + 30s qualifying sortie resets landing & rearm cleanly!
            for (int i = 0; i < 6; i++)
                tracker.ObserveFlight(1, 2, 1.0, false, 140f, false, 1f, 0.99f, awards);
            tracker.RecordActivity(1, 2);
            for (int i = 0; i < 32; i++)
                tracker.ObserveFlight(1, 2, 1.0, false, 140f, false, 1f, 0.90f, awards);
            tracker.ObserveFlight(1, 2, 1.0, true, 5f, true, 1f, 0.90f, awards);
            Assert.AreEqual(1, awards.Count, "Fresh qualifying sortie earns Safe Landing (healthy -> no damaged bonus)");
            Assert.AreEqual(ScorePoints.SafeLanding, awards[0].Points);
            Assert.IsTrue(tracker.TryAwardRearm(1, 2, ammoOrStoresDepleted: false, fuelRatio: 0.90f, hpRatio: 1.0f));
        }

        [Test]
        public void CanonicalWorldScores_RoundTripNegativeAndPositivePoints_AndClientsNeverMutateFromToasts()
        {
            using (var host = new GameSession(true) { SessionId = 9, MatchId = 3, LocalPeerId = 1, GameMode = MultiplayerGameMode.TeamDogfight })
            using (var hostScores = new ScoreTracker(host, new PacketRouter(), () => 5f))
            using (var client = new GameSession(false) { SessionId = 9, MatchId = 3, LocalPeerId = 2, GameMode = MultiplayerGameMode.TeamDogfight })
            using (var clientScores = new ScoreTracker(client, new PacketRouter(), () => 5f))
            {
                var h1 = host.AddPlayer(1, "Host"); h1.Team = Core.MultiplayerTeam.Team1;
                var h2 = host.AddPlayer(2, "Client"); h2.Team = Core.MultiplayerTeam.Team2;
                var c1 = client.AddPlayer(1, "Host"); c1.Team = Core.MultiplayerTeam.Team1;
                var c2 = client.AddPlayer(2, "Client"); c2.Team = Core.MultiplayerTeam.Team2;

                hostScores.AwardPoints(1, 130, "Safe Landing + Bonus");
                hostScores.AwardPoints(2, -150, "Friendly Fire");

                // Simulate client receiving point toast BEFORE canonical world snapshot:
                // feed updates, canonical totals stay untouched until ApplyWorldScores!
                var toast = new ScoreEventPacket
                {
                    SessionId = 9, MatchId = 3,
                    VictimId = ScoreEventPacket.PointEventSentinelId,
                    KillerId = 1, LifeId = 1, WeaponName = "feed",
                    Reason = ScoreEventPacket.EncodePointReason(130, "Safe Landing + Bonus")
                };
                clientScores.HandleScoreEvent(toast);
                clientScores.HandleScoreEvent(toast); // Duplicate sequence must be deduplicated
                Assert.AreEqual(1, clientScores.KillFeed.Count, "Duplicate point toast sequence must be deduplicated");
                Assert.AreEqual(0, c1.Points, "Client must not mutate totals from point notifications");

                // Apply canonical world snapshot -> exact parity including negative totals!
                byte[] wire = hostScores.CaptureWorldScores().Serialize();
                var parsed = WorldScoreState.Deserialize(wire);
                Assert.IsNotNull(parsed);
                Assert.IsTrue(clientScores.ApplyWorldScores(parsed));
                Assert.AreEqual(130, c1.Points);
                Assert.AreEqual(-150, c2.Points);
                Assert.AreEqual(130, clientScores.GetTeamPoints(Core.MultiplayerTeam.Team1));
                Assert.AreEqual(-150, clientScores.GetTeamPoints(Core.MultiplayerTeam.Team2));

                // Scoreboard sorts by Points descending (130 ahead of -150).
                var sorted = clientScores.GetSortedScoreboard();
                Assert.AreEqual(1UL, sorted[0].PeerId);
                Assert.AreEqual(2UL, sorted[1].PeerId);

                // ResetScores zeroes points & team points cleanly.
                hostScores.ResetScores();
                Assert.AreEqual(0, h1.Points);
                Assert.AreEqual(0, h2.Points);
                Assert.AreEqual(0, hostScores.GetTeamPoints(Core.MultiplayerTeam.Team1));
                Assert.AreEqual(0, hostScores.GetTeamPoints(Core.MultiplayerTeam.Team2));
            }
        }

        [Test]
        public void LobbyStatePacket_RoundTripsNegativeAndPositivePlayerPoints()
        {
            var pkt = new LobbyStatePacket
            {
                HostName = "Host", MapName = "ActionIsland2", SpawnType = (Protocol.LobbySpawnType)1,
                AllowMidSessionJoin = true, ActiveMatch = 2,
                Players = new[]
                {
                    new LobbyPlayerInfo { PeerId = 1, PlayerName = "A", HasSessionState = true, Kills = 3, Deaths = 1, Assists = 1, Points = 310 },
                    new LobbyPlayerInfo { PeerId = 2, PlayerName = "B", HasSessionState = true, Kills = 0, Deaths = 2, Assists = 0, Points = -175 },
                }
            };
            var round = PacketSerializer.DeserializeLobbyState(PacketSerializer.SerializeLobbyState(pkt));
            Assert.AreEqual(310, round.Players[0].Points);
            Assert.AreEqual(-175, round.Players[1].Points);
        }

        [Test]
        public void AiEnemyShootdown_CountsDeathWithoutSelfCrashPenalty_AndPreservesWeaponInFeed()
        {
            using (var session = new GameSession(true)
            {
                SessionId = 1, MatchId = 2, LocalPeerId = 1,
                GameMode = MultiplayerGameMode.CampaignPvE
            })
            using (var tracker = new ScoreTracker(session, new PacketRouter(), () => 25f))
            {
                var pilot = session.AddPlayer(1, "Player");
                pilot.LifeId = 2; pilot.IsAlive = true;

                // Earn 120 pts from two SA9 kills, then get shot down by enemy SA9 (9M31).
                Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 100, "SA9", "Mk20", 4));
                Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 101, "SA9", "Mk20", 4));
                Assert.AreEqual(120, pilot.Points);

                tracker.HandleLocalDeathReport(new DeathReportPacket
                {
                    VictimId = 1, KillerId = 0, LifeId = 2,
                    WeaponName = "9M31",
                    Reason = DeathReportPacket.EncodeAiKillReason("SA9")
                });

                Assert.AreEqual(1, pilot.Deaths, "AI shootdown still counts as a death");
                Assert.AreEqual(120, pilot.Points, "Enemy AI/SAM shootdown must NOT apply the -50 Self-Crash penalty");
                var feed = tracker.KillFeed[tracker.KillFeed.Count - 1];
                Assert.AreEqual("SA9", feed.KillerName);
                Assert.AreEqual("9M31", feed.WeaponName);
                Assert.AreEqual(0, feed.VictimPointsDelta);

                // Next life: genuine unhit terrain crash MUST still apply -50 Self-Crash.
                session.BeginPlayerLife(1);
                tracker.MarkPlayerRespawned(1);
                tracker.HandleLocalDeathReport(new DeathReportPacket
                {
                    VictimId = 1, KillerId = 0, LifeId = pilot.LifeId,
                    WeaponName = "World",
                    Reason = "terrain/self"
                });

                Assert.AreEqual(2, pilot.Deaths);
                Assert.AreEqual(120 + ScorePoints.SelfCrash, pilot.Points);
            }
        }
    }
}
