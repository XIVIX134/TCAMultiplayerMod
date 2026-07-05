using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class ScoreTrackerTests
    {
        [OneTimeSetUp]
        public void GlobalSetup()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("Test"));
        }

        [Test]
        public void HandleKillConfirm_DuplicateBeforeRespawn_CountsOnce()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);
            int confirmedEvents = 0;
            tracker.OnKillConfirmed += _ => confirmedEvents++;

            var packet = new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = 1,
                WeaponName = "Collision"
            };

            tracker.HandleKillConfirm(packet);
            tracker.HandleKillConfirm(packet);

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
            Assert.AreEqual(1, confirmedEvents);
        }

        [Test]
        public void HandleKillConfirm_AfterRespawn_CountsNextDeath()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);
            var packet = new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = 1,
                WeaponName = "Collision"
            };

            tracker.HandleKillConfirm(packet);
            victim.IsAlive = true;
            packet.DeathSequence = 2;
            tracker.HandleKillConfirm(packet);

            Assert.AreEqual(2, killer.Kills);
            Assert.AreEqual(2, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleKillConfirm_SameSequenceAfterRespawn_Ignored()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);
            var packet = new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = 7,
                WeaponName = "Fire"
            };

            tracker.HandleKillConfirm(packet);
            victim.IsAlive = true;
            tracker.MarkPlayerRespawned(2);
            tracker.HandleKillConfirm(packet);

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleDeathConfirm_CountsDeathWithoutKill()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var local = session.AddPlayer(1, "Pilot");
            var remote = session.AddPlayer(2, "Other");
            local.IsAlive = true;
            remote.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);
            int deathEvents = 0;
            tracker.OnDeathConfirmed += _ => deathEvents++;

            tracker.HandleDeathConfirm(new AircraftDestroyedPacket
            {
                VictimId = 1,
                DeathSequence = 3,
                Reason = "terrain/self"
            });

            Assert.AreEqual(0, local.Kills);
            Assert.AreEqual(1, local.Deaths);
            Assert.AreEqual(0, remote.Kills);
            Assert.AreEqual(1, tracker.KillFeed.Count);
            Assert.AreEqual(1, deathEvents);
        }

        [Test]
        public void HandleDeathConfirm_DuplicateSequence_CountsOnce()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var victim = session.AddPlayer(2, "Victim");
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);
            var packet = new AircraftDestroyedPacket
            {
                VictimId = 2,
                DeathSequence = 4,
                Reason = "terrain/self"
            };

            tracker.HandleDeathConfirm(packet);
            victim.IsAlive = true;
            tracker.MarkPlayerRespawned(2);
            tracker.HandleDeathConfirm(packet);

            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleDeathConfirm_DifferentSequenceWhileStillDead_CountsOnce()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var victim = session.AddPlayer(2, "Victim");
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleDeathConfirm(new AircraftDestroyedPacket
            {
                VictimId = 2,
                DeathSequence = 4,
                Reason = "terrain/self"
            });
            tracker.HandleDeathConfirm(new AircraftDestroyedPacket
            {
                VictimId = 2,
                DeathSequence = 5,
                Reason = "terrain/self"
            });

            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleKillConfirm_AfterUncreditedDeath_UpgradesWithoutExtraDeath()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleDeathConfirm(new AircraftDestroyedPacket
            {
                VictimId = 2,
                DeathSequence = 4,
                Reason = "terrain/self"
            });
            tracker.HandleKillConfirm(new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = 5,
                WeaponName = "AIM-120B"
            });

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
            Assert.AreEqual("Killer", tracker.KillFeed[0].KillerName);
            Assert.AreEqual("AIM-120B", tracker.KillFeed[0].WeaponName);
        }

        [Test]
        public void HandleKillConfirm_DifferentSequenceWhileStillDead_CountsOnce()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleKillConfirm(new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = 4,
                WeaponName = "Fire"
            });
            tracker.HandleKillConfirm(new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = 5,
                WeaponName = "Fire"
            });

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleLocalDeathReport_HostRecordsAuthoritativeKill()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = 12,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleLocalDeathReport_UnknownVictim_Ignored()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 404,
                LifeId = 12,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(0, killer.Kills);
            Assert.AreEqual(0, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleLocalDeathReport_StaleLifeId_Ignored()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            uint currentLife = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = currentLife + 1,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(0, killer.Kills);
            Assert.AreEqual(0, victim.Deaths);
            Assert.AreEqual(0, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleLocalDeathReport_DeadKillerStillGetsCredit()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = false;
            killer.IsAwaitingRespawn = true;
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = 12,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
            Assert.AreEqual("AIM-9L", tracker.KillFeed[0].WeaponName);
        }

        [Test]
        public void HandleLocalDeathReport_DuplicateLifeId_CountsOnce()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            uint lifeId = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);
            var packet = new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = lifeId,
                WeaponName = "AIM-9L",
                Reason = "killed"
            };

            tracker.HandleLocalDeathReport(packet);
            tracker.HandleLocalDeathReport(packet);

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleLocalDeathReport_FriendlyKill_CountsUncreditedDeath()
        {
            var session = new GameSession(isHost: true)
            {
                LocalPeerId = 1,
                GameMode = Core.MultiplayerGameMode.TeamDogfight
            };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.Team = Core.MultiplayerTeam.Team1;
            victim.Team = Core.MultiplayerTeam.Team1;
            killer.IsAlive = true;
            uint lifeId = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = lifeId,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(0, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
            Assert.IsFalse(tracker.KillFeed[0].HasKillCredit);
            Assert.AreEqual("friendly-fire", tracker.KillFeed[0].KillerName);
        }

        [Test]
        public void HandleLocalDeathReport_SameLifeKillAfterUncreditedDeath_UpgradesWithoutExtraDeath()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            uint lifeId = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 0,
                VictimId = 2,
                LifeId = lifeId,
                Reason = "terrain/self"
            });
            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = lifeId,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
            Assert.IsTrue(tracker.KillFeed[0].HasKillCredit);
            Assert.AreEqual("AIM-9L", tracker.KillFeed[0].WeaponName);
        }

        [Test]
        public void HandleScoreEvent_DuplicateLifeId_CountsOnce()
        {
            var session = new GameSession(isHost: false) { LocalPeerId = 2 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);
            var packet = new ScoreEventPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = 12,
                WeaponName = "AIM-9L",
                Reason = "killed"
            };

            tracker.HandleScoreEvent(packet);
            tracker.HandleScoreEvent(packet);

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleScoreEvent_UnknownKiller_Ignored()
        {
            var session = new GameSession(isHost: false) { LocalPeerId = 2 };
            var victim = session.AddPlayer(2, "Victim");
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleScoreEvent(new ScoreEventPacket
            {
                KillerId = 404,
                VictimId = 2,
                LifeId = 12,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(0, victim.Deaths);
            Assert.AreEqual(0, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleScoreEvent_FriendlyKill_CountsUncreditedDeath()
        {
            var session = new GameSession(isHost: false)
            {
                LocalPeerId = 2,
                GameMode = Core.MultiplayerGameMode.TeamDogfight
            };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.Team = Core.MultiplayerTeam.Team2;
            victim.Team = Core.MultiplayerTeam.Team2;
            killer.IsAlive = true;
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleScoreEvent(new ScoreEventPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = 12,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(0, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
            Assert.IsFalse(tracker.KillFeed[0].HasKillCredit);
            Assert.AreEqual("friendly-fire", tracker.KillFeed[0].KillerName);
        }

        [Test]
        public void HandleLocalDeathReport_AfterAliveRespawnWithoutMark_NewLifeAccepted()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            uint life1 = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = life1,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            // New life began outside the respawn path (no MarkPlayerRespawned).
            uint life2 = session.BeginPlayerLife(victim.PeerId);

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = life2,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(2, killer.Kills);
            Assert.AreEqual(2, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleLocalDeathReport_StaleActiveDeathAfterUntrackedRespawn_NewLifeAccepted()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            uint life1 = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = life1,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            // Life 2 began outside the respawn path, and the victim was already
            // flagged dead again before the DeathReport arrived — the ledger
            // still holds life 1 (repro for "DeathReport contradicts active
            // death ... activeLife=N incomingLife=N+1").
            uint life2 = session.BeginPlayerLife(victim.PeerId);
            session.EndPlayerLife(victim.PeerId);

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = life2,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(2, killer.Kills);
            Assert.AreEqual(2, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleLocalDeathReport_OlderLifeThanActiveDeath_Rejected()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            uint currentLife = 0;
            for (int i = 0; i < 4; i++)
                currentLife = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            // Active death recorded with a newer sequence than the incoming report.
            tracker.HandleDeathConfirm(new AircraftDestroyedPacket
            {
                VictimId = 2,
                DeathSequence = currentLife + 1,
                Reason = "terrain/self"
            });
            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = currentLife,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(0, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleKillConfirm_UnknownVictim_DoesNotSeedActiveDeath()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleKillConfirm(new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 404,
                DeathSequence = 1,
                WeaponName = "Fire"
            });

            // Victim registers afterwards while still dead; a real kill for the
            // next sequence must not be swallowed by a ghost active-death entry.
            var victim = session.AddPlayer(404, "Late");
            victim.IsAlive = false;

            tracker.HandleKillConfirm(new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 404,
                DeathSequence = 2,
                WeaponName = "Fire"
            });

            Assert.AreEqual(2, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleDeathConfirm_UnknownVictim_DoesNotSeedActiveDeath()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleDeathConfirm(new AircraftDestroyedPacket
            {
                VictimId = 404,
                DeathSequence = 1,
                Reason = "terrain/self"
            });

            var victim = session.AddPlayer(404, "Late");
            victim.IsAlive = false;

            tracker.HandleDeathConfirm(new AircraftDestroyedPacket
            {
                VictimId = 404,
                DeathSequence = 2,
                Reason = "terrain/self"
            });

            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleScoreEvent_NewerLifeBeforeRespawnVisible_Accepted()
        {
            var session = new GameSession(isHost: false) { LocalPeerId = 3 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            uint life1 = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleScoreEvent(new ScoreEventPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = life1,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            // Life 2 began outside the respawn path (no MarkPlayerRespawned)
            // and the victim already died again before the respawn became
            // visible — the ledger still holds life 1.
            uint life2 = session.BeginPlayerLife(victim.PeerId);
            session.EndPlayerLife(victim.PeerId);

            tracker.HandleScoreEvent(new ScoreEventPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = life2,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(2, killer.Kills);
            Assert.AreEqual(2, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleKillConfirm_NewerLifeBeforeRespawnVisible_Accepted()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            uint life1 = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleKillConfirm(new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = life1,
                WeaponName = "Fire"
            });

            // New life started but the respawn is not visible yet (victim is
            // dead again); the stale life-1 ledger entry must not swallow it.
            uint life2 = session.BeginPlayerLife(victim.PeerId);
            session.EndPlayerLife(victim.PeerId);

            tracker.HandleKillConfirm(new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = life2,
                WeaponName = "Fire"
            });

            Assert.AreEqual(2, killer.Kills);
            Assert.AreEqual(2, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleDeathConfirm_NewerLifeBeforeRespawnVisible_Accepted()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var victim = session.AddPlayer(2, "Victim");
            uint life1 = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleDeathConfirm(new AircraftDestroyedPacket
            {
                VictimId = 2,
                DeathSequence = life1,
                Reason = "terrain/self"
            });

            uint life2 = session.BeginPlayerLife(victim.PeerId);
            session.EndPlayerLife(victim.PeerId);

            tracker.HandleDeathConfirm(new AircraftDestroyedPacket
            {
                VictimId = 2,
                DeathSequence = life2,
                Reason = "terrain/self"
            });

            Assert.AreEqual(2, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleKillConfirm_SwallowedNewerSequence_DoesNotPoisonRetransmit()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            uint life1 = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleKillConfirm(new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = life1,
                WeaponName = "Fire"
            });

            // Early confirm for the next life arrives while the victim is
            // still dead and the session has not seen life 2 begin yet: it is
            // swallowed, but must not poison the retransmit below.
            var nextLifeConfirm = new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = life1 + 1,
                WeaponName = "Fire"
            };
            tracker.HandleKillConfirm(nextLifeConfirm);
            Assert.AreEqual(1, killer.Kills);

            uint life2 = session.BeginPlayerLife(victim.PeerId);
            session.EndPlayerLife(victim.PeerId);
            Assert.AreEqual(life1 + 1, life2);

            tracker.HandleKillConfirm(nextLifeConfirm);

            Assert.AreEqual(2, killer.Kills);
            Assert.AreEqual(2, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleDeathConfirm_SwallowedNewerSequence_DoesNotPoisonRetransmit()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var victim = session.AddPlayer(2, "Victim");
            uint life1 = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleDeathConfirm(new AircraftDestroyedPacket
            {
                VictimId = 2,
                DeathSequence = life1,
                Reason = "terrain/self"
            });

            var nextLifeConfirm = new AircraftDestroyedPacket
            {
                VictimId = 2,
                DeathSequence = life1 + 1,
                Reason = "terrain/self"
            };
            tracker.HandleDeathConfirm(nextLifeConfirm);
            Assert.AreEqual(1, victim.Deaths);

            uint life2 = session.BeginPlayerLife(victim.PeerId);
            session.EndPlayerLife(victim.PeerId);
            Assert.AreEqual(life1 + 1, life2);

            tracker.HandleDeathConfirm(nextLifeConfirm);

            Assert.AreEqual(2, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleKillConfirm_OlderLifeDuplicate_StillRejected()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            uint life1 = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            var life1Confirm = new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = life1,
                WeaponName = "Fire"
            };
            tracker.HandleKillConfirm(life1Confirm);

            uint life2 = session.BeginPlayerLife(victim.PeerId);
            tracker.HandleKillConfirm(new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = life2,
                WeaponName = "Fire"
            });
            Assert.AreEqual(2, killer.Kills);

            // Stale retransmit of the older life while still dead.
            tracker.HandleKillConfirm(life1Confirm);
            Assert.AreEqual(2, killer.Kills);

            // And again after the respawn is visible.
            session.BeginPlayerLife(victim.PeerId);
            tracker.HandleKillConfirm(life1Confirm);

            Assert.AreEqual(2, killer.Kills);
            Assert.AreEqual(2, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleScoreEvent_OlderLifeDuplicate_StillRejected()
        {
            var session = new GameSession(isHost: false) { LocalPeerId = 3 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            uint life1 = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            var life1Event = new ScoreEventPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = life1,
                WeaponName = "AIM-9L",
                Reason = "killed"
            };
            tracker.HandleScoreEvent(life1Event);

            uint life2 = session.BeginPlayerLife(victim.PeerId);
            tracker.HandleScoreEvent(new ScoreEventPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = life2,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });
            Assert.AreEqual(2, killer.Kills);

            // Stale retransmit of the older life while still dead.
            tracker.HandleScoreEvent(life1Event);
            Assert.AreEqual(2, killer.Kills);

            // And again after the respawn is visible.
            session.BeginPlayerLife(victim.PeerId);
            tracker.HandleScoreEvent(life1Event);

            Assert.AreEqual(2, killer.Kills);
            Assert.AreEqual(2, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleScoreEvent_ContradictoryKillAfterUncreditedDeath_Ignored()
        {
            var session = new GameSession(isHost: false) { LocalPeerId = 2 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleScoreEvent(new ScoreEventPacket
            {
                KillerId = 0,
                VictimId = 2,
                LifeId = 12,
                Reason = "terrain/self"
            });
            tracker.HandleScoreEvent(new ScoreEventPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = 13,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(0, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
            Assert.IsFalse(tracker.KillFeed[0].HasKillCredit);
        }
    }
}
