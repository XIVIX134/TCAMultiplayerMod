using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Tests.TestDoubles;
using TCAMultiplayer.Transport;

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

        // ── Ejection: aircraft loss without pilot death ──────────────

        [Test]
        public void HandleLocalDeathReport_Ejection_EndsLifeWithoutCountingDeath()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var host = session.AddPlayer(1, "Host");
            var victim = session.AddPlayer(2, "Ejector");
            host.IsAlive = true;
            uint lifeId = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);
            int deathEvents = 0;
            int killEvents = 0;
            AircraftDestroyedPacket lastDeathPacket = default;
            tracker.OnDeathConfirmed += p => { deathEvents++; lastDeathPacket = p; };
            tracker.OnKillConfirmed += _ => killEvents++;

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 0,
                VictimId = 2,
                LifeId = lifeId,
                WeaponName = "Ejection",
                Reason = DeathReportPacket.ReasonEjected
            });

            // No death counted, no kill credited — but the life ended so the
            // host will accept the pilot's re-sortie/respawn request.
            Assert.AreEqual(0, victim.Deaths);
            Assert.AreEqual(0, host.Kills);
            Assert.IsFalse(victim.IsAlive);
            Assert.IsTrue(victim.IsAwaitingRespawn);
            Assert.AreEqual(0, killEvents);

            // The confirmation still fires (peer cleanup, campaign filtering by
            // reason) and carries the ejected reason.
            Assert.AreEqual(1, deathEvents);
            Assert.IsTrue(DeathReportPacket.IsEjectionReason(lastDeathPacket.Reason));

            // Feed shows the ejection without kill credit.
            Assert.AreEqual(1, tracker.KillFeed.Count);
            Assert.IsFalse(tracker.KillFeed[0].HasKillCredit);
            Assert.AreEqual("Ejected", tracker.KillFeed[0].KillerName);
        }

        [Test]
        public void HandleLocalDeathReport_Ejection_DuplicateLifeIgnored()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            session.AddPlayer(1, "Host").IsAlive = true;
            var victim = session.AddPlayer(2, "Ejector");
            uint lifeId = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);
            var packet = new DeathReportPacket
            {
                KillerId = 0,
                VictimId = 2,
                LifeId = lifeId,
                WeaponName = "Ejection",
                Reason = DeathReportPacket.ReasonEjected
            };

            // The pilotless husk crashing later must not produce a second entry.
            tracker.HandleLocalDeathReport(packet);
            tracker.HandleLocalDeathReport(packet);

            Assert.AreEqual(0, victim.Deaths);
            Assert.AreEqual(1, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleScoreEvent_Ejection_ClientEndsLifeWithoutCountingDeath()
        {
            var session = new GameSession(isHost: false) { LocalPeerId = 3 };
            var victim = session.AddPlayer(2, "Ejector");
            session.AddPlayer(3, "Watcher").IsAlive = true;
            uint lifeId = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleScoreEvent(new ScoreEventPacket
            {
                KillerId = 0,
                VictimId = 2,
                LifeId = lifeId,
                WeaponName = "Ejection",
                Reason = DeathReportPacket.ReasonEjected
            });

            Assert.AreEqual(0, victim.Deaths);
            Assert.IsFalse(victim.IsAlive);
            Assert.IsTrue(victim.IsAwaitingRespawn);
            Assert.AreEqual(1, tracker.KillFeed.Count);
            Assert.AreEqual("Ejected", tracker.KillFeed[0].KillerName);
        }

        [Test]
        public void HandleLocalDeathReport_EjectionThenNextLifeDeath_CountsOnlyRealDeath()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            uint life1 = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 0,
                VictimId = 2,
                LifeId = life1,
                WeaponName = "Ejection",
                Reason = DeathReportPacket.ReasonEjected
            });

            tracker.MarkPlayerRespawned(victim.PeerId);
            uint life2 = victim.LifeId;
            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 1,
                VictimId = 2,
                LifeId = life2,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        // ── Campaign PvE entity kill scoring ─────────────────────────

        [Test]
        public void RecordCampaignEntityKill_Host_CreditsKillerAndAddsFeedEntry()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);
            int scoresChanged = 0;
            CampaignKillEvent recorded = default;
            int campaignEvents = 0;
            tracker.OnScoresChanged += () => scoresChanged++;
            tracker.OnCampaignKillRecorded += evt => { recorded = evt; campaignEvents++; };

            bool credited = tracker.RecordCampaignEntityKill(1, 42, "SA-8 Gecko", "AGM-65", 12);

            Assert.IsTrue(credited);
            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(0, killer.Deaths, "Campaign kills must never record a player death");
            Assert.AreEqual(1, scoresChanged);

            Assert.AreEqual(1, tracker.KillFeed.Count);
            var entry = tracker.KillFeed[0];
            Assert.AreEqual(ScoreEventPacket.CampaignVictimSentinelId, entry.VictimId);
            Assert.AreEqual(42u, entry.DeathSequence);
            Assert.IsTrue(entry.HasKillCredit);
            Assert.AreEqual("Killer", entry.KillerName);
            Assert.AreEqual("SA-8 Gecko", entry.VictimName);
            Assert.AreEqual("AGM-65", entry.WeaponName);

            Assert.AreEqual(1, campaignEvents);
            Assert.AreEqual(1UL, recorded.KillerId);
            Assert.AreEqual(42u, recorded.EntityId);
            Assert.AreEqual("SA-8 Gecko", recorded.VictimName);
            Assert.AreEqual("AGM-65", recorded.WeaponName);
            Assert.AreEqual((byte)12, recorded.TargetTypeCode);
        }

        [Test]
        public void RecordCampaignEntityKill_Host_BroadcastsSentinelScoreEvent()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var clientTransport = network.CreateClient(2);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var clientConnection = new ConnectionManager(clientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                clientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, clientConnection, frames: 5);

                var session = new GameSession(isHost: true) { LocalPeerId = 1 };
                var killer = session.AddPlayer(1, "Killer");
                killer.IsAlive = true;

                int received = 0;
                ScoreEventPacket broadcast = default;
                clientConnection.Router.Register(PacketType.ScoreEvent, (_, raw) =>
                {
                    var (_, payload) = PacketSerializer.Deserialize(raw);
                    broadcast = PacketSerializer.DeserializeScoreEvent(payload);
                    received++;
                });

                var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f, hostConnection);
                bool credited = tracker.RecordCampaignEntityKill(1, 42, "SA-8 Gecko", "AGM-65", 12);
                Pump(network, hostConnection, clientConnection, frames: 5);

                Assert.IsTrue(credited);
                Assert.AreEqual(1, received, "Host must broadcast exactly one sentinel ScoreEvent");
                Assert.AreEqual(ScoreEventPacket.CampaignVictimSentinelId, broadcast.VictimId);
                Assert.AreEqual(1UL, broadcast.KillerId);
                Assert.AreEqual(42u, broadcast.LifeId, "LifeId must carry the campaign entity id");
                Assert.AreEqual("AGM-65", broadcast.WeaponName);

                Assert.IsTrue(ScoreEventPacket.TryDecodeCampaignReason(broadcast.Reason, out byte typeCode, out string victimName));
                Assert.AreEqual((byte)12, typeCode);
                Assert.AreEqual("SA-8 Gecko", victimName);
            }
        }

        [Test]
        public void RecordCampaignEntityKill_DuplicateEntityId_NotDoubleCredited()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3));
            Assert.IsFalse(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3));

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, tracker.KillFeed.Count);
        }

        [Test]
        public void RecordCampaignEntityKill_ZeroKillerOrEntity_Rejected()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            Assert.IsFalse(tracker.RecordCampaignEntityKill(0, 42, "Tank", "Guns", 3));
            Assert.IsFalse(tracker.RecordCampaignEntityKill(1, 0, "Tank", "Guns", 3));
            Assert.AreEqual(0, killer.Kills);
            Assert.AreEqual(0, tracker.KillFeed.Count);

            // A zero-killer rejection happens before dedupe, so the entity id
            // stays open for a later, correctly attributed report.
            Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3));
            Assert.AreEqual(1, killer.Kills);
        }

        [Test]
        public void RecordCampaignEntityKill_UnknownKiller_ConsumesEntityWithoutCredit()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var known = session.AddPlayer(1, "Known");
            known.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            // Documented behavior: an unknown killer (e.g. already left the
            // session) is not credited, but the entity is consumed so a later
            // retransmit can never be wrongly re-attributed.
            Assert.IsFalse(tracker.RecordCampaignEntityKill(99, 42, "Tank", "Guns", 3));
            Assert.AreEqual(0, tracker.KillFeed.Count);

            Assert.IsFalse(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3),
                "Entity consumed by unknown-killer report must stay closed");
            Assert.AreEqual(0, known.Kills);
            Assert.AreEqual(0, tracker.KillFeed.Count);
        }

        [Test]
        public void HandleScoreEvent_CampaignSentinel_OnClient_CreditsKillWithoutRebroadcast()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var clientTransport = network.CreateClient(2);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var clientConnection = new ConnectionManager(clientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                clientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, clientConnection, frames: 5);

                int hostReceivedScoreEvents = 0;
                hostConnection.Router.Register(PacketType.ScoreEvent, (_, __) => hostReceivedScoreEvents++);

                var clientSession = new GameSession(isHost: false) { LocalPeerId = 2 };
                var killer = clientSession.AddPlayer(1, "HostPilot");
                killer.IsAlive = true;

                var tracker = new ScoreTracker(clientSession, new PacketRouter(), () => 123f, clientConnection);
                tracker.HandleScoreEvent(new ScoreEventPacket
                {
                    VictimId = ScoreEventPacket.CampaignVictimSentinelId,
                    KillerId = 1,
                    LifeId = 42,
                    WeaponName = "AGM-65",
                    Reason = ScoreEventPacket.EncodeCampaignReason(12, "SA-8 Gecko")
                });
                Pump(network, hostConnection, clientConnection, frames: 5);

                Assert.AreEqual(1, killer.Kills);
                Assert.AreEqual(0, killer.Deaths);
                Assert.AreEqual(1, tracker.KillFeed.Count);
                Assert.AreEqual("SA-8 Gecko", tracker.KillFeed[0].VictimName);
                Assert.AreEqual(0, hostReceivedScoreEvents, "Client must not rebroadcast campaign score events");
            }
        }

        [Test]
        public void HandleScoreEventRaw_CampaignSentinel_OnHost_IgnoredFromClient()
        {
            var router = new PacketRouter();
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "HostPilot");
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, router, () => 123f);
            int campaignEvents = 0;
            tracker.OnCampaignKillRecorded += _ => campaignEvents++;

            var packet = new ScoreEventPacket
            {
                VictimId = ScoreEventPacket.CampaignVictimSentinelId,
                KillerId = 1,
                LifeId = 42,
                WeaponName = "AGM-65",
                Reason = ScoreEventPacket.EncodeCampaignReason(12, "SA-8 Gecko")
            };
            router.Route(2, PacketSerializer.Serialize(PacketType.ScoreEvent,
                PacketSerializer.SerializeScoreEvent(packet)));

            Assert.AreEqual(0, killer.Kills);
            Assert.AreEqual(0, tracker.KillFeed.Count);
            Assert.AreEqual(0, campaignEvents);
        }

        [Test]
        public void HandleScoreEvent_DuplicateCampaignSentinel_Ignored()
        {
            var session = new GameSession(isHost: false) { LocalPeerId = 2 };
            var killer = session.AddPlayer(1, "HostPilot");
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);
            var packet = new ScoreEventPacket
            {
                VictimId = ScoreEventPacket.CampaignVictimSentinelId,
                KillerId = 1,
                LifeId = 42,
                WeaponName = "Guns",
                Reason = ScoreEventPacket.EncodeCampaignReason(3, "Tank")
            };

            tracker.HandleScoreEvent(packet);
            tracker.HandleScoreEvent(packet);

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, tracker.KillFeed.Count);
        }

        [Test]
        public void CampaignKill_EntityIdDoesNotCollideWithPlayerLifeId()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.IsAlive = true;
            victim.IsAlive = true;
            victim.LifeId = 42;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 42, "Tank", "AGM-65", 3));
            tracker.HandleScoreEvent(new ScoreEventPacket
            {
                VictimId = 2,
                KillerId = 1,
                LifeId = 42,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });

            Assert.AreEqual(2, killer.Kills);
            Assert.AreEqual(1, victim.Deaths);
            Assert.AreEqual(2, tracker.KillFeed.Count);
            Assert.AreEqual(ScoreEventPacket.CampaignVictimSentinelId, tracker.KillFeed[0].VictimId);
            Assert.AreEqual(2UL, tracker.KillFeed[1].VictimId);
        }

        [Test]
        public void ResetScores_ClearsCampaignKillDedupe()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3));
            tracker.ResetScores();
            Assert.AreEqual(0, killer.Kills);
            Assert.AreEqual(0, tracker.KillFeed.Count);

            // A new round reuses campaign entity ids; reset must reopen them.
            Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3));
            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, tracker.KillFeed.Count);
        }

        [Test]
        public void ResetCampaignKillDedupe_ReopensEntityWithoutClearingScores()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3));
            tracker.ResetCampaignKillDedupe();
            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, tracker.KillFeed.Count);

            Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3));
            Assert.AreEqual(2, killer.Kills);
            Assert.AreEqual(2, tracker.KillFeed.Count);
        }

        [Test]
        public void CampaignKill_HostBroadcast_ReachesClientTracker_EndToEnd()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var clientTransport = network.CreateClient(2);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var clientConnection = new ConnectionManager(clientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                clientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, clientConnection, frames: 5);

                var hostSession = new GameSession(isHost: true) { LocalPeerId = 1 };
                var hostKiller = hostSession.AddPlayer(1, "Killer");
                hostKiller.IsAlive = true;
                var hostTracker = new ScoreTracker(hostSession, new PacketRouter(), () => 123f, hostConnection);

                var clientSession = new GameSession(isHost: false) { LocalPeerId = 2 };
                var clientKillerView = clientSession.AddPlayer(1, "Killer");
                clientKillerView.IsAlive = true;
                // Client tracker listens on the client connection's live router,
                // exercising the raw ScoreEvent -> sentinel branch end-to-end.
                var clientTracker = new ScoreTracker(clientSession, clientConnection.Router, () => 123f, clientConnection);

                CampaignKillEvent clientEvent = default;
                int clientEvents = 0;
                clientTracker.OnCampaignKillRecorded += evt => { clientEvent = evt; clientEvents++; };

                Assert.IsTrue(hostTracker.RecordCampaignEntityKill(1, 42, "SA-8 Gecko", "AGM-65", 12));
                Pump(network, hostConnection, clientConnection, frames: 5);

                Assert.AreEqual(1, clientKillerView.Kills);
                Assert.AreEqual(0, clientKillerView.Deaths);
                Assert.AreEqual(1, clientEvents);
                Assert.AreEqual(1UL, clientEvent.KillerId);
                Assert.AreEqual(42u, clientEvent.EntityId);
                Assert.AreEqual("SA-8 Gecko", clientEvent.VictimName);
                Assert.AreEqual((byte)12, clientEvent.TargetTypeCode);
                Assert.AreEqual(1, clientTracker.KillFeed.Count);
                Assert.AreEqual(ScoreEventPacket.CampaignVictimSentinelId, clientTracker.KillFeed[0].VictimId);
            }
        }

        [Test]
        public void HandleLocalDeathReport_CampaignPvEFriendlyKill_CountsUncreditedDeath()
        {
            var session = new GameSession(isHost: true)
            {
                LocalPeerId = 1,
                GameMode = Core.MultiplayerGameMode.CampaignPvE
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
            Assert.AreEqual(0, tracker.GetTeamKills(Core.MultiplayerTeam.Team1));
        }

        [Test]
        public void GetTeamKills_CreditedPlayerKill_IncrementsKillerTeamOnly()
        {
            var session = new GameSession(isHost: true)
            {
                LocalPeerId = 1,
                GameMode = Core.MultiplayerGameMode.TeamDogfight
            };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.Team = Core.MultiplayerTeam.Team1;
            victim.Team = Core.MultiplayerTeam.Team2;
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

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, tracker.GetTeamKills(Core.MultiplayerTeam.Team1));
            Assert.AreEqual(0, tracker.GetTeamKills(Core.MultiplayerTeam.Team2));
        }

        [Test]
        public void GetTeamKills_DuplicateKillConfirm_CountsOnce()
        {
            var session = new GameSession(isHost: true)
            {
                LocalPeerId = 1,
                GameMode = Core.MultiplayerGameMode.TeamDogfight
            };
            var killer = session.AddPlayer(1, "Killer");
            var victim = session.AddPlayer(2, "Victim");
            killer.Team = Core.MultiplayerTeam.Team1;
            victim.Team = Core.MultiplayerTeam.Team2;
            killer.IsAlive = true;
            victim.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);
            var packet = new KillConfirmPacket
            {
                KillerId = 1,
                VictimId = 2,
                DeathSequence = 1,
                WeaponName = "Guns"
            };

            tracker.HandleKillConfirm(packet);
            tracker.HandleKillConfirm(packet);

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, tracker.GetTeamKills(Core.MultiplayerTeam.Team1));
        }

        [Test]
        public void GetTeamKills_CampaignEntityKill_IncrementsAndDedupes()
        {
            var session = new GameSession(isHost: true)
            {
                LocalPeerId = 1,
                GameMode = Core.MultiplayerGameMode.CampaignPvE
            };
            var killer = session.AddPlayer(1, "Killer");
            killer.Team = Core.MultiplayerTeam.Team1;
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3));
            Assert.IsFalse(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3));

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(1, tracker.GetTeamKills(Core.MultiplayerTeam.Team1));
        }

        [Test]
        public void GetTeamKills_NoTeam_NotIncremented()
        {
            var session = new GameSession(isHost: true) { LocalPeerId = 1 };
            var killer = session.AddPlayer(1, "Killer");
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3));

            Assert.AreEqual(1, killer.Kills);
            Assert.AreEqual(0, tracker.GetTeamKills(Core.MultiplayerTeam.None));
            Assert.AreEqual(0, tracker.GetTeamKills(Core.MultiplayerTeam.Team1));
        }

        [Test]
        public void GetTeamKills_PersistsAfterKillerLeaves()
        {
            var session = new GameSession(isHost: true)
            {
                LocalPeerId = 1,
                GameMode = Core.MultiplayerGameMode.TeamDogfight
            };
            var host = session.AddPlayer(1, "Host");
            var killer = session.AddPlayer(2, "Killer");
            var victim = session.AddPlayer(3, "Victim");
            host.Team = Core.MultiplayerTeam.Team1;
            killer.Team = Core.MultiplayerTeam.Team1;
            victim.Team = Core.MultiplayerTeam.Team2;
            killer.IsAlive = true;
            uint lifeId = session.BeginPlayerLife(victim.PeerId);

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            tracker.HandleLocalDeathReport(new DeathReportPacket
            {
                KillerId = 2,
                VictimId = 3,
                LifeId = lifeId,
                WeaponName = "AIM-9L",
                Reason = "killed"
            });
            Assert.AreEqual(1, tracker.GetTeamKills(Core.MultiplayerTeam.Team1));

            session.RemovePlayer(2);

            Assert.AreEqual(1, tracker.GetTeamKills(Core.MultiplayerTeam.Team1));
        }

        [Test]
        public void ResetScores_ClearsTeamKills()
        {
            var session = new GameSession(isHost: true)
            {
                LocalPeerId = 1,
                GameMode = Core.MultiplayerGameMode.CampaignPvE
            };
            var killer = session.AddPlayer(1, "Killer");
            killer.Team = Core.MultiplayerTeam.Team1;
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3));
            Assert.AreEqual(1, tracker.GetTeamKills(Core.MultiplayerTeam.Team1));

            tracker.ResetScores();

            Assert.AreEqual(0, tracker.GetTeamKills(Core.MultiplayerTeam.Team1));
        }

        [Test]
        public void ResetCampaignKillDedupe_KeepsTeamKills()
        {
            var session = new GameSession(isHost: true)
            {
                LocalPeerId = 1,
                GameMode = Core.MultiplayerGameMode.CampaignPvE
            };
            var killer = session.AddPlayer(1, "Killer");
            killer.Team = Core.MultiplayerTeam.Team1;
            killer.IsAlive = true;

            var tracker = new ScoreTracker(session, new PacketRouter(), () => 123f);

            Assert.IsTrue(tracker.RecordCampaignEntityKill(1, 42, "Tank", "Guns", 3));
            tracker.ResetCampaignKillDedupe();

            Assert.AreEqual(1, tracker.GetTeamKills(Core.MultiplayerTeam.Team1));
        }

        [Test]
        public void GetKillFeedWindowStart_ReturnsNewestWindow()
        {
            // Fewer entries than slots: show all from index 0.
            Assert.AreEqual(0, ScoreTracker.GetKillFeedWindowStart(0, 6));
            Assert.AreEqual(0, ScoreTracker.GetKillFeedWindowStart(4, 6));
            Assert.AreEqual(0, ScoreTracker.GetKillFeedWindowStart(6, 6));
            // More entries than slots: window slides to the newest tail.
            Assert.AreEqual(4, ScoreTracker.GetKillFeedWindowStart(10, 6));
            // Degenerate inputs never yield a negative or in-range bogus start.
            Assert.AreEqual(0, ScoreTracker.GetKillFeedWindowStart(-1, 6));
            Assert.AreEqual(5, ScoreTracker.GetKillFeedWindowStart(5, 0));
        }

        [Test]
        public void TeamKills_PlayerKill_HostBroadcast_ConvergesOnClient_EndToEnd()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var clientTransport = network.CreateClient(2);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var clientConnection = new ConnectionManager(clientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                clientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, clientConnection, frames: 5);

                var hostSession = new GameSession(isHost: true)
                {
                    LocalPeerId = 1,
                    GameMode = Core.MultiplayerGameMode.TeamDogfight
                };
                var hostKiller = hostSession.AddPlayer(1, "Killer");
                var hostVictim = hostSession.AddPlayer(2, "Victim");
                hostKiller.Team = Core.MultiplayerTeam.Team1;
                hostVictim.Team = Core.MultiplayerTeam.Team2;
                hostKiller.IsAlive = true;
                uint lifeId = hostSession.BeginPlayerLife(2);
                var hostTracker = new ScoreTracker(hostSession, new PacketRouter(), () => 123f, hostConnection);

                var clientSession = new GameSession(isHost: false)
                {
                    LocalPeerId = 2,
                    GameMode = Core.MultiplayerGameMode.TeamDogfight
                };
                var clientKillerView = clientSession.AddPlayer(1, "Killer");
                var clientVictimView = clientSession.AddPlayer(2, "Victim");
                clientKillerView.Team = Core.MultiplayerTeam.Team1;
                clientVictimView.Team = Core.MultiplayerTeam.Team2;
                clientKillerView.IsAlive = true;
                var clientTracker = new ScoreTracker(clientSession, clientConnection.Router, () => 123f, clientConnection);

                hostTracker.HandleLocalDeathReport(new DeathReportPacket
                {
                    KillerId = 1,
                    VictimId = 2,
                    LifeId = lifeId,
                    WeaponName = "AIM-9L",
                    Reason = "killed"
                });
                Pump(network, hostConnection, clientConnection, frames: 5);

                Assert.AreEqual(1, hostTracker.GetTeamKills(Core.MultiplayerTeam.Team1));
                Assert.AreEqual(1, clientTracker.GetTeamKills(Core.MultiplayerTeam.Team1));
                Assert.AreEqual(0, hostTracker.GetTeamKills(Core.MultiplayerTeam.Team2));
                Assert.AreEqual(0, clientTracker.GetTeamKills(Core.MultiplayerTeam.Team2));
                Assert.AreEqual(1, clientKillerView.Kills);
            }
        }

        [Test]
        public void TeamKills_CampaignSentinel_HostBroadcast_ConvergesOnClient_EndToEnd()
        {
            var network = new FakeNetworkHarness();
            var hostTransport = network.CreateHost(1);
            var clientTransport = network.CreateClient(2);

            using (var hostConnection = new ConnectionManager(hostTransport, new TransportConfig { MaxConnections = 7 }))
            using (var clientConnection = new ConnectionManager(clientTransport))
            {
                hostConnection.HostSession("Host", 7777);
                clientConnection.JoinSession("127.0.0.1", 7777);
                Pump(network, hostConnection, clientConnection, frames: 5);

                var hostSession = new GameSession(isHost: true)
                {
                    LocalPeerId = 1,
                    GameMode = Core.MultiplayerGameMode.CampaignPvE
                };
                var hostKiller = hostSession.AddPlayer(1, "Killer");
                hostKiller.Team = Core.MultiplayerTeam.Team1;
                hostKiller.IsAlive = true;
                var hostTracker = new ScoreTracker(hostSession, new PacketRouter(), () => 123f, hostConnection);

                var clientSession = new GameSession(isHost: false)
                {
                    LocalPeerId = 2,
                    GameMode = Core.MultiplayerGameMode.CampaignPvE
                };
                var clientKillerView = clientSession.AddPlayer(1, "Killer");
                clientKillerView.Team = Core.MultiplayerTeam.Team1;
                clientKillerView.IsAlive = true;
                var clientTracker = new ScoreTracker(clientSession, clientConnection.Router, () => 123f, clientConnection);

                Assert.IsTrue(hostTracker.RecordCampaignEntityKill(1, 42, "SA-8 Gecko", "AGM-65", 12));
                Pump(network, hostConnection, clientConnection, frames: 5);

                Assert.AreEqual(1, hostTracker.GetTeamKills(Core.MultiplayerTeam.Team1));
                Assert.AreEqual(1, clientTracker.GetTeamKills(Core.MultiplayerTeam.Team1));
            }
        }

        private static void Pump(
            FakeNetworkHarness network,
            ConnectionManager hostConnection,
            ConnectionManager clientConnection,
            int frames = 1)
        {
            for (int i = 0; i < frames; i++)
            {
                network.AdvanceFrame();
                hostConnection.Update(1f / 60f);
                clientConnection.Update(1f / 60f);
            }
        }
    }
}
