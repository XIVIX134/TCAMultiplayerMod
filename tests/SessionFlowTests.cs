using System;
using System.IO;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class SessionFlowTests
    {
        private sealed class Match : IDisposable
        {
            internal readonly FakeNetworkHarness Network;
            internal readonly ConnectionManager Host, Client;
            internal LobbyManager HostLobby, ClientLobby;
            internal bool Applied, PermitApply = true, HoldBriefing;
            internal int SpawnCount, DeadReturns;
            internal Match(bool chaos = false)
            {
                if (!Log.IsInitialized) Log.Init(new ManualLogSource("SessionFlow"));
                Network = new FakeNetworkHarness(chaos ? new PacketChaosSettings {
                    Seed = 53, LossRate = .08, DuplicateRate = .2, MinimumLatencySeconds = .01,
                    MaximumLatencySeconds = .06, ReorderWindowSeconds = .08 } : null);
                LobbyManager.TimeProvider = () => (float)Network.Clock.TimeSeconds;
                Host = new ConnectionManager(Network.CreateHost()); Client = new ConnectionManager(Network.CreateClient(2));
                Host.OnSessionCreated += s => {
                    HostLobby = new LobbyManager(s, Host, Host.Router);
                    HostLobby.CaptureJoinBaseline = _ => WorldCodec.Inventory(new WorldInventory {
                        Scope = new WorldScope(s.SessionId, s.MatchId), Sequence = 1, Objects = Array.Empty<WorldVersion>() });
                };
                Client.OnSessionCreated += s => {
                    Applied = false;
                    ClientLobby = new LobbyManager(s, Client, Client.Router);
                    ClientLobby.AcceptJoinBaseline = _ => Applied = true;
                    ClientLobby.JoinBaselineApplied = () => Applied && PermitApply;
                    ClientLobby.OnAllPlayersLoaded += () => {
                        SpawnCount++;
                        if (HoldBriefing) return; // Campaign briefing: no aircraft until START SORTIE.
                        Host.Session.GetPlayer(s.LocalPeerId).AwaitingFirstAircraft = false; s.StateMachine.TryTransition(GameState.InGame);
                    };
                    ClientLobby.OnRejoinedDead += () => DeadReturns++;
                };
                Client.OnSessionEnded += () => ClientLobby?.Dispose();
                Host.HostSession("Host", 7998); Client.JoinSession("fake", 7998); Pump(200);
                Assert.AreEqual(2UL, Client.Session.LocalPeerId);
                Host.Session.MatchId = 1;
                foreach (var state in new[] { GameState.Loading, GameState.Spawning, GameState.InGame }) Host.Session.StateMachine.TryTransition(state);
                Host.Session.BeginPlayerLife(1); Host.Session.GetPlayer(1).ParticipatedMatch = 1;
                Verify();
            }
            internal void Verify()
            {
                var p = Host.Session.GetPlayer(2); p.IsModsVerified = true; p.SelectedAircraft = "AV8B";
                p.SelectedLoadout = "Clean"; p.SelectedAirfield = "Base";
                Client.Session.GetLocalPlayer().IsModsVerified = true;
                HostLobby.PublishLobbyState(); Pump(120);
            }
            internal void Pump(int frames = 100)
            {
                for (int i = 0; i < frames; i++) {
                    Network.AdvanceFrame(.02); Host.Update(.02f); Client.Update(.02f);
                    HostLobby.Update(); if (Client.HasSession) ClientLobby.Update();
                }
            }
            internal void Join()
            {
                ClientLobby.JoinRunningMission(); Pump(150);
                Assert.AreEqual(GameState.Loading, Client.Session.StateMachine.CurrentState);
                ClientLobby.SendLoadingComplete(1); Pump(250);
            }
            internal void Reconnect()
            {
                Client.Disconnect(); Host.Transport.DisconnectPeer(2); Pump(10);
                Client.SetTransport(Network.CreateClient(3));
                Assert.IsTrue(Client.CanReconnect); Client.Reconnect(); Pump(150); Verify();
            }
            public void Dispose() { ClientLobby?.Dispose(); HostLobby?.Dispose(); Client.Dispose(); Host.Dispose(); LobbyManager.TimeProvider = () => 0; }
        }

        [TestCase(false), TestCase(true)]
        public void LateJoin_LoadsIndependently_AndGrantsExactlyOneLife(bool chaos)
        {
            using (var m = new Match(chaos))
            {
                m.Join();
                Assert.AreEqual(GameState.InGame, m.Host.Session.StateMachine.CurrentState);
                Assert.AreEqual(GameState.InGame, m.Client.Session.StateMachine.CurrentState);
                Assert.AreEqual(1, m.SpawnCount);
                Assert.AreEqual(1u, m.Host.Session.GetPlayer(1).LifeId);
                Assert.AreEqual(1u, m.Host.Session.GetPlayer(2).LifeId);
                Assert.AreEqual(m.Host.Session.SessionId, m.Client.Session.SessionId);
            }
        }

        [Test]
        public void BriefingWaitPastJoinTimeout_KeepsGrantedLife_AndAllowsSortie()
        {
            using (var m = new Match())
            {
                m.HoldBriefing = true; m.Join();
                var pilot = m.Host.Session.GetPlayer(2);
                Assert.AreEqual(1, m.SpawnCount);
                Assert.IsTrue(pilot.AwaitingFirstAircraft);
                m.Pump((int)(LobbyManager.JoinTimeoutSeconds / .02f) + 200);
                Assert.IsTrue(pilot.IsAlive);
                Assert.IsFalse(pilot.IsJoiningMission);
                Assert.AreEqual(1u, pilot.LifeId);
                Assert.IsTrue(m.Client.Session.GetLocalPlayer().IsAlive);
                Assert.AreEqual(GameState.Spawning, m.Client.Session.StateMachine.CurrentState);
            }
        }

        [Test]
        public void ToggleOff_BlocksNewArrivals_AndHostRejectsForgedRequest()
        {
            using (var m = new Match())
            {
                m.HostLobby.SetAllowMidSessionJoin(false); m.Pump();
                Assert.IsFalse(m.ClientLobby.CanJoinRunningMission);
                m.ClientLobby.JoinRunningMission();
                m.Host.Router.Route(2, new SessionControl { Step = SessionStep.Request,
                    Session = m.Host.Session.SessionId, Match = 1, Operation = 77 }.Encode());
                m.Pump();
                Assert.AreEqual(GameState.ClientLobby, m.Client.Session.StateMachine.CurrentState);
                Assert.AreEqual(0u, m.Host.Session.GetPlayer(2).LifeId);
            }
        }

        [Test]
        public void ReceivedBaseline_DoesNotPermitSpawnUntilNativeApplicationSucceeds()
        {
            using (var m = new Match())
            {
                m.PermitApply = false; m.Join();
                Assert.IsTrue(m.Applied);
                Assert.AreEqual(GameState.CatchingUp, m.Client.Session.StateMachine.CurrentState);
                Assert.AreEqual(0u, m.Host.Session.GetPlayer(2).LifeId);
                m.PermitApply = true; m.Pump();
                Assert.AreEqual(1, m.SpawnCount);
            }
        }

        [Test]
        public void MissionFinishingDuringCatchup_DeniesEntryWithoutAllocatingALife()
        {
            using (var m = new Match())
            {
                m.PermitApply = false; m.Join();
                m.HostLobby.ValidateMissionEntry = _ => "The mission has finished.";
                m.PermitApply = true; m.Pump();
                Assert.AreEqual(GameState.ClientLobby, m.Client.Session.StateMachine.CurrentState);
                Assert.AreEqual(0u, m.Host.Session.GetPlayer(2).LifeId);
                StringAssert.Contains("finished", m.Client.Session.JoinProgress);
            }
        }

        [Test]
        public void DeathOvertakingReturningEnterGrant_CannotReviveTheSameAircraftLife()
        {
            using (var m = new Match())
            {
                m.Join(); m.Reconnect(); m.PermitApply = false; m.Join();
                ulong op = m.ClientLobby.CurrentJoinOperation;
                m.PermitApply = true; m.ClientLobby.Update();
                m.Host.Router.Route(2, new SessionControl { Step = SessionStep.Ready,
                    Session = m.Host.Session.SessionId, Match = 1, Operation = op }.Encode());
                m.Host.Session.EndPlayerLife(2); m.Client.Session.EndPlayerLife(2);
                m.Pump();
                Assert.AreEqual(GameState.Respawning, m.Client.Session.StateMachine.CurrentState);
                Assert.AreEqual(1, m.SpawnCount); Assert.AreEqual(1, m.DeadReturns);
                Assert.IsFalse(m.Client.Session.RestoreAircraftOnJoin);
            }
        }

        [Test]
        public void DisconnectedLogicalPeer_IsNeverSentToAnUnrelatedTransportPeerWithThatNumber()
        {
            using (var m = new Match())
            {
                m.Join(); m.Reconnect(); // wire 3 now belongs to logical player 2
                using (var guest = new ConnectionManager(m.Network.CreateClient(4)))
                {
                    LobbyManager lobby = null;
                    guest.OnSessionCreated += s => lobby = new LobbyManager(s, guest, guest.Router);
                    guest.JoinSession("fake", 7998);
                    for (int i = 0; i < 50; i++) { m.Pump(1); guest.Update(.02f); lobby?.Update(); }
                    Assert.AreEqual(3UL, guest.Session.LocalPeerId);
                    guest.Disconnect(); m.Host.Transport.DisconnectPeer(4); m.Pump();
                    int received = 0;
                    m.Client.Router.Register(PacketType.Chat, (_, __) => received++);
                    m.Host.SendReliable(3, new[] { (byte)PacketType.Chat, (byte)1 }); m.Pump();
                    Assert.AreEqual(0, received);
                    m.Host.SendReliable(2, new[] { (byte)PacketType.Chat, (byte)1 }); m.Pump();
                    Assert.AreEqual(1, received);
                    lobby?.Dispose();
                }
            }
        }

        [Test]
        public void Reconnect_UsesPrivateProof_PreservesIdentityScoresAndLiveAircraft_WhenToggleOff()
        {
            using (var m = new Match())
            {
                m.Join(); var pilot = m.Host.Session.GetPlayer(2);
                pilot.Kills = 3; pilot.Deaths = 2; pilot.Assists = 1;
                m.HostLobby.SetAllowMidSessionJoin(false);
                m.Reconnect();
                Assert.AreEqual(2UL, m.Client.Session.LocalPeerId, "wire peer changed to 3; player identity must stay 2");
                Assert.AreSame(pilot, m.Host.Session.GetPlayer(2));
                Assert.AreEqual(3, m.Client.Session.GetLocalPlayer().Kills);
                Assert.IsTrue(m.ClientLobby.CanJoinRunningMission);
                m.Join();
                Assert.AreEqual(1u, pilot.LifeId, "a reconnect cannot grant a fresh life");
                Assert.IsTrue(m.Client.Session.RestoreAircraftOnJoin);
                Assert.AreEqual(2, m.SpawnCount);
            }
        }

        [Test]
        public void DeadPlayerReconnect_DoesNotResurrectOrSpendAnotherPilot()
        {
            using (var m = new Match())
            {
                m.Join(); m.Host.Session.EndPlayerLife(2);
                m.Reconnect(); m.Join();
                Assert.AreEqual(GameState.Respawning, m.Client.Session.StateMachine.CurrentState);
                Assert.AreEqual(1, m.DeadReturns); Assert.AreEqual(1, m.SpawnCount);
                Assert.AreEqual(1u, m.Host.Session.GetPlayer(2).LifeId);
            }
        }

        [Test]
        public void CancelAndRetry_RejectsDelayedGrantFromCancelledOperation()
        {
            using (var m = new Match())
            {
                m.PermitApply = false; m.Join();
                m.ClientLobby.CancelMissionJoin(); m.Pump();
                Assert.AreEqual(GameState.ClientLobby, m.Client.Session.StateMachine.CurrentState);
                Assert.AreEqual(0u, m.Host.Session.GetPlayer(2).LifeId);
                m.PermitApply = true; m.Join();
                Assert.AreEqual(1, m.SpawnCount); Assert.AreEqual(1u, m.Host.Session.GetPlayer(2).LifeId);
            }
        }

        [Test]
        public void HostEndsMissionDuringCatchup_CancelsOnlyThatMatch()
        {
            using (var m = new Match())
            {
                m.PermitApply = false; m.Join(); m.HostLobby.ReturnToLobby(); m.Pump();
                Assert.AreEqual(GameState.ClientLobby, m.Client.Session.StateMachine.CurrentState);
                m.PermitApply = true; m.Pump();
                Assert.AreEqual(0, m.SpawnCount);
            }
        }

        [Test]
        public void JoinTimeout_LeavesHostAndOtherPlayersFlying()
        {
            using (var m = new Match())
            {
                m.ClientLobby.JoinRunningMission(); m.Pump();
                m.Network.Advance(181); m.HostLobby.Update(); m.ClientLobby.Update(); m.Pump();
                Assert.AreEqual(GameState.InGame, m.Host.Session.StateMachine.CurrentState);
                Assert.AreEqual(GameState.ClientLobby, m.Client.Session.StateMachine.CurrentState);
                Assert.AreEqual(0u, m.Host.Session.GetPlayer(2).LifeId);
            }
        }

        [Test]
        public void CancellationRacingSpawnGrant_RetiresUnusedLifeAndRejectsThatOldGrant()
        {
            using (var m = new Match())
            {
                m.PermitApply = false; m.Join();
                ulong oldOperation = m.ClientLobby.CurrentJoinOperation;
                m.Host.Router.Route(2, new SessionControl { Step = SessionStep.Ready,
                    Session = m.Host.Session.SessionId, Match = 1, Operation = oldOperation }.Encode());
                Assert.AreEqual(1u, m.Host.Session.GetPlayer(2).LifeId);
                m.ClientLobby.CancelMissionJoin(); m.Pump();
                Assert.IsFalse(m.Host.Session.GetPlayer(2).IsAlive);
                m.PermitApply = true; m.Join();
                Assert.AreEqual(2u, m.Host.Session.GetPlayer(2).LifeId);
                m.Client.Router.Route(1, new SessionControl { Step = SessionStep.Enter,
                    Session = m.Host.Session.SessionId, Match = 1, Life = 1, Operation = oldOperation }.Encode());
                Assert.AreEqual(2u, m.Client.Session.GetLocalPlayer().LifeId);
                Assert.AreEqual(1, m.SpawnCount);
            }
        }

        [Test]
        public void Replay_KeepsGroupAndSelections_ButRequiresFreshReadiness()
        {
            using (var m = new Match())
            {
                m.Join(); var p = m.Host.Session.GetPlayer(2); p.Kills = 4; p.SelectedLoadout = "Strike";
                m.HostLobby.PrepareReplay(); m.Pump();
                Assert.AreEqual(GameState.HostingLobby, m.Host.Session.StateMachine.CurrentState);
                Assert.AreEqual(GameState.ClientLobby, m.Client.Session.StateMachine.CurrentState);
                Assert.AreEqual("Strike", p.SelectedLoadout); Assert.AreEqual(4, p.Kills);
                m.HostLobby.StartGame();
                Assert.AreEqual(GameState.HostingLobby, m.Host.Session.StateMachine.CurrentState);
                Assert.AreEqual(1u, m.Host.Session.MatchId);
                m.ClientLobby.ToggleReady(); m.Pump(); m.HostLobby.StartGame(); m.Pump();
                Assert.AreEqual(GameState.Loading, m.Client.Session.StateMachine.CurrentState);
                Assert.AreEqual(2u, m.Host.Session.MatchId);
            }
        }

        [Test]
        public void ExpiredReservation_DoesNotLetOldProofReclaimTheFormerIdentity()
        {
            using (var m = new Match())
            {
                m.Join(); m.Client.Disconnect(); m.Host.Transport.DisconnectPeer(2); m.Pump(10);
                m.Host.Update(181);
                Assert.IsNull(m.Host.Session.GetPlayer(2));
                m.Client.SetTransport(m.Network.CreateClient(3)); m.Client.Reconnect(); m.Pump();
                Assert.AreNotEqual(2UL, m.Client.Session.LocalPeerId);
                Assert.IsFalse(m.Client.Session.IsReturningPlayer);
            }
        }

        [TestCase(false, false), TestCase(true, false), TestCase(false, true), TestCase(true, true)]
        public void ActiveConnectionReplacement_WithDeferredDisconnect_PreservesLifeAndDeathRules(bool chaos, bool dead)
        {
            using (var m = new Match(chaos))
            {
                m.Join(); var pilot = m.Host.Session.GetPlayer(2);
                if (dead) m.Host.Session.EndPlayerLife(2);
                m.HostLobby.SetAllowMidSessionJoin(false);
                int departed = 0;
                m.Host.OnPeerLeft += peer => { if (peer == 2) departed++; };
                // The fake transport defers host disconnect callbacks. The host
                // still considers wire 2 active while wire 3 presents its proof.
                m.Client.Disconnect();
                Assert.IsTrue(pilot.IsConnected);
                m.Client.SetTransport(m.Network.CreateClient(3)); m.Client.Reconnect();
                m.Pump(200); m.Verify();
                Assert.AreEqual(2UL, m.Client.Session.LocalPeerId);
                Assert.AreEqual(1, departed, "deferred old disconnect must be idempotent");
                Assert.IsTrue(pilot.IsConnected); Assert.AreSame(pilot, m.Host.Session.GetPlayer(2));
                m.Join();
                Assert.AreEqual(1u, pilot.LifeId);
                Assert.AreEqual(dead ? GameState.Respawning : GameState.InGame, m.Client.Session.StateMachine.CurrentState);
                Assert.AreEqual(dead ? 1 : 2, m.SpawnCount);
                Assert.AreEqual(dead ? 1 : 0, m.DeadReturns);
            }
        }

        [Test]
        public void NewGameProcess_LoadsSavedProof_AndReclaimsTheSameReservedPlayer()
        {
            string root = Path.Combine(Path.GetTempPath(), "tcamp-session-tests-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var m = new Match())
                {
                    m.Join(); m.Client.ConfigureRecoveryStore(root);
                    m.Client.Disconnect(); m.Host.Transport.DisconnectPeer(2); m.Pump(10);
                    using (var restarted = new ConnectionManager(m.Network.CreateClient(3)))
                    {
                        LobbyManager lobby = null;
                        restarted.OnSessionCreated += s => lobby = new LobbyManager(s, restarted, restarted.Router);
                        restarted.ConfigureRecoveryStore(root); Assert.IsTrue(restarted.CanReconnect);
                        restarted.Reconnect();
                        for (int i = 0; i < 100; i++) {
                            m.Network.AdvanceFrame(.02); m.Host.Update(.02f); restarted.Update(.02f);
                            m.HostLobby.Update(); lobby?.Update();
                        }
                        Assert.AreEqual(2UL, restarted.Session.LocalPeerId);
                        Assert.IsTrue(restarted.Session.IsReturningPlayer);
                        Assert.AreEqual(2, m.Host.Session.PlayerCount);
                        lobby?.Dispose();
                    }
                }
            }
            finally { if (Directory.Exists(root)) Directory.Delete(root, true); }
        }

        [Test]
        public void TruncatedControlAndWrongScope_CannotStartLoadingOrAllocateLife()
        {
            using (var m = new Match())
            {
                var frame = new SessionControl { Step = SessionStep.Request, Session = m.Host.Session.SessionId,
                    Match = 1, Operation = 4 }.Encode();
                for (int i = 0; i < frame.Length; i++) {
                    var truncated = new byte[i]; Array.Copy(frame, truncated, i);
                    Assert.IsNull(SessionControl.Decode(truncated)); m.Host.Router.Route(2, truncated);
                }
                m.Host.Router.Route(2, new SessionControl { Step = SessionStep.Request,
                    Session = m.Host.Session.SessionId + 1, Match = 1, Operation = 4 }.Encode());
                m.Host.Router.Route(2, new SessionControl { Step = SessionStep.Request,
                    Session = m.Host.Session.SessionId, Match = 2, Operation = 4 }.Encode());
                Assert.AreEqual(0u, m.Host.Session.GetPlayer(2).LifeId);
            }
        }
    }
}
