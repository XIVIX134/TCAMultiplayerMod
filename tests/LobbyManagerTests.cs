using System;
using System.Collections.Generic;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class LobbyManagerTests
    {
        [TestCase(false)]
        [TestCase(true)]
        public void RestartControls_ConvergeUnderReorderingAndRejectPriorMatch(bool startBeforeReturn)
        {
            using (var session = new GameSession(false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                var player = session.AddPlayer(2, "Client");
                session.StateMachine.TryTransition(GameState.ClientLobby);
                var router = new PacketRouter();
                using (var lobby = new LobbyManager(session, connection, router))
                {
                    int starts = 0, spawns = 0;
                    lobby.OnGameStarting += _ => starts++;
                    lobby.OnAllPlayersLoaded += () => spawns++;
                    byte[] first = Frame(PacketType.LobbyStartGame, PacketSerializer.SerializeLobbyStartGame(
                        new LobbyStartGamePacket { MatchId = 1, MapName = "ActionIsland2" }));
                    byte[] next = Frame(PacketType.LobbyStartGame, PacketSerializer.SerializeLobbyStartGame(
                        new LobbyStartGamePacket { MatchId = 2, MapName = "ActionIsland2" }));
                    byte[] end = Frame(PacketType.LobbyReturnToLobby, PacketSerializer.SerializeLobbyReturnToLobby(1));
                    router.Route(1, first);
                    session.StateMachine.TryTransition(GameState.Spawning);
                    session.StateMachine.TryTransition(GameState.InGame);
                    router.Route(1, startBeforeReturn ? next : end);
                    router.Route(1, startBeforeReturn ? end : next);
                    Assert.AreEqual(GameState.Loading, session.StateMachine.CurrentState);
                    Assert.AreEqual(2, lobby.MatchId);
                    Assert.AreEqual(2, starts);
                    router.Route(1, end);
                    router.Route(1, first);
                    router.Route(1, next);
                    Assert.AreEqual(GameState.Loading, session.StateMachine.CurrentState);
                    Assert.AreEqual(2, starts);
                    lobby.SendLoadingComplete(1);
                    Assert.IsFalse(player.IsLoaded, "previous asynchronous load completed the new match");
                    router.Route(1, Frame(PacketType.LobbySpawnPlayers, PacketSerializer.SerializeLobbySpawnPlayers(
                        new LobbySpawnPlayersPacket { MatchId = 1, Lives = new[] { new PlayerLifeAssignment { PeerId = 2, LifeId = 1 } } })));
                    Assert.AreEqual(0, spawns);
                    lobby.SendLoadingComplete(2);
                    router.Route(1, Frame(PacketType.LobbySpawnPlayers, PacketSerializer.SerializeLobbySpawnPlayers(
                        new LobbySpawnPlayersPacket { MatchId = 2, Lives = new[] { new PlayerLifeAssignment { PeerId = 2, LifeId = 1 } } })));
                    Assert.AreEqual(GameState.Spawning, session.StateMachine.CurrentState);
                    Assert.AreEqual(1, spawns);
                }
            }
        }

        [Test]
        public void HostLoadingGate_RejectsCompletionForAnotherMatch()
        {
            using (var session = new GameSession(true))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 1;
                session.AddPlayer(1, "Host");
                var peer = session.AddPlayer(2, "Client");
                peer.IsModsVerified = true; peer.IsReady = true;
                session.StateMachine.TryTransition(GameState.HostingLobby);
                var router = new PacketRouter();
                using (var lobby = new LobbyManager(session, connection, router))
                {
                    lobby.StartGame();
                    lobby.SendLoadingComplete();
                    router.Route(2, Frame(PacketType.LobbyLoadingComplete, PacketSerializer.SerializeLobbyLoadingComplete(
                        new LobbyLoadingCompletePacket { PeerId = 2, MatchId = lobby.MatchId + 1 })));
                    Assert.IsFalse(peer.IsLoaded);
                    Assert.AreEqual(GameState.Loading, session.StateMachine.CurrentState);
                    router.Route(2, Frame(PacketType.LobbyLoadingComplete, PacketSerializer.SerializeLobbyLoadingComplete(
                        new LobbyLoadingCompletePacket { PeerId = 2, MatchId = lobby.MatchId })));
                    Assert.AreEqual(GameState.Spawning, session.StateMachine.CurrentState);
                }
            }
        }

        [OneTimeSetUp]
        public void SetUpLogging()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("Test"));
            LobbyManager.TimeProvider = () => 0f;
        }

        [Test]
        public void NewPlayerInfo_DoesNotPreselectCleanLoadout()
        {
            using (var session = new GameSession(isHost: true))
            {
                session.LocalPeerId = 1;

                var player = session.AddPlayer(1, "Host");

                Assert.IsNull(player.SelectedLoadout);
            }
        }

        [Test]
        public void ClientLobbyStateMerge_CopiesRemoteLoadout()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    var state = new LobbyStatePacket
                    {
                        HostName = "TCA Server",
                        MapName = "ActionIsland",
                        SpawnType = Protocol.LobbySpawnType.Air,
                        TimeOfDay = Protocol.TimeOfDay.Evening,
                        GameMode = Protocol.MultiplayerGameMode.TeamDogfight,
                        MaxPlayersTotal = 8,
                        TeamCount = 2,
                        Players = new[]
                        {
                            new LobbyPlayerInfo
                            {
                                PeerId = 1,
                                PlayerName = "Host",
                                SelectedAircraft = "F16A",
                                SelectedAirfield = "ToramaruAirfield",
                                SelectedLoadout = "Dogfight",
                                IsHost = true,
                                Team = Protocol.MultiplayerTeam.Team1
                            },
                            new LobbyPlayerInfo
                            {
                                PeerId = 2,
                                PlayerName = "Client",
                                SelectedAircraft = "MiG-29G",
                                SelectedAirfield = "Expeditionary",
                                SelectedLoadout = "Dogfight",
                                Team = Protocol.MultiplayerTeam.Team2
                            }
                        }
                    };

                    var frame = PacketSerializer.Serialize(
                        PacketType.LobbyState,
                        PacketSerializer.SerializeLobbyState(state));

                    router.Route(1, frame);
                }

                var host = session.GetPlayer(1);
                Assert.IsNotNull(host);
                Assert.AreEqual("Dogfight", host.SelectedLoadout);
                Assert.AreEqual(Core.MultiplayerGameMode.TeamDogfight, session.GameMode);
                Assert.AreEqual(8, session.MaxPlayersTotal);
                Assert.AreEqual(2, session.TeamCount);
                Assert.AreEqual(Core.MultiplayerTeam.Team1, host.Team);
                Assert.AreEqual(Core.MultiplayerTeam.Team2, session.GetPlayer(2)?.Team);
            }
        }

        [Test]
        public void ClientLobbyStateMerge_CopiesCampaignSelection()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    router.Route(1, LobbyStateFrame(new LobbyStatePacket
                    {
                        HostName = "TCA Server",
                        MapName = "CampaignMap",
                        GameMode = Protocol.MultiplayerGameMode.CampaignPvE,
                        CampaignName = "CampaignA",
                        CampaignMissionName = "Mission01",
                        ArenaMissionName = "Arena01",
                        CampaignDisplayName = "Campaign A",
                        CampaignMissionDisplayName = "Mission 01",
                        ArenaMissionDisplayName = "Arena 01",
                        Revision = 1,
                        Players = new[]
                        {
                            new LobbyPlayerInfo { PeerId = 1, PlayerName = "Host", IsHost = true },
                            new LobbyPlayerInfo { PeerId = 2, PlayerName = "Client" }
                        }
                    }));
                }

                Assert.AreEqual(Core.MultiplayerGameMode.CampaignPvE, session.GameMode);
                Assert.AreEqual("CampaignA", session.CampaignMission.CampaignName);
                Assert.AreEqual("Mission01", session.CampaignMission.CampaignMissionName);
                Assert.AreEqual("Arena01", session.CampaignMission.ArenaMissionName);
                Assert.AreEqual("Mission 01", session.CampaignMissionDisplayName);
            }
        }

        [Test]
        public void CampaignPvE_StateMerge_UsesFriendlyTeamForAllPlayers()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    router.Route(1, LobbyStateFrame(new LobbyStatePacket
                    {
                        HostName = "TCA Server",
                        MapName = "CampaignMap",
                        GameMode = Protocol.MultiplayerGameMode.CampaignPvE,
                        CampaignName = "CampaignA",
                        CampaignMissionName = "Mission01",
                        ArenaMissionName = "Arena01",
                        Players = new[]
                        {
                            new LobbyPlayerInfo { PeerId = 1, PlayerName = "Host", IsHost = true },
                            new LobbyPlayerInfo { PeerId = 2, PlayerName = "Client" }
                        }
                    }));
                }

                Assert.AreEqual(Core.MultiplayerTeam.Team1, session.GetPlayer(1)?.Team);
                Assert.AreEqual(Core.MultiplayerTeam.Team1, session.GetPlayer(2)?.Team);
            }
        }

        [Test]
        public void HostSetCampaignPvE_ForcesFriendlyTeamAndCollisionsOn()
        {
            using (var session = new GameSession(isHost: true))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 1;
                session.StateMachine.TryTransition(GameState.HostingLobby);
                var host = session.AddPlayer(1, "Host");
                var peer = session.AddPlayer(2, "Peer");
                host.Team = Core.MultiplayerTeam.None;
                peer.Team = Core.MultiplayerTeam.Team2;
                session.AircraftCollisionsEnabled = false;

                var router = new PacketRouter();
                using (var lobby = new LobbyManager(session, connection, router))
                {
                    lobby.SetGameMode(Core.MultiplayerGameMode.CampaignPvE);

                    Assert.IsTrue(session.AircraftCollisionsEnabled);
                    Assert.AreEqual(Core.MultiplayerTeam.Team1, host.Team);
                    Assert.AreEqual(Core.MultiplayerTeam.Team1, peer.Team);
                }
            }
        }

        [Test]
        public void CampaignCustomLoadouts_AlwaysOnAndNotToggleable()
        {
            using (var session = new GameSession(isHost: true))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 1;
                session.StateMachine.TryTransition(GameState.HostingLobby);
                session.GameMode = Core.MultiplayerGameMode.CampaignPvE;
                session.AddPlayer(1, "Host");
                var peer = session.AddPlayer(2, "Peer");
                peer.IsReady = true;

                var router = new PacketRouter();
                using (var lobby = new LobbyManager(session, connection, router))
                {
                    // Custom aircraft/loadouts are always on in Campaign PvE; an
                    // attempted toggle is a no-op and must not churn the lobby.
                    lobby.SetCampaignCustomLoadouts(false);

                    Assert.IsTrue(session.CampaignAllowCustomLoadouts);
                    Assert.IsTrue(peer.IsReady);
                }
            }
        }

        [Test]
        public void ClientCampaignMissionSelect_RequiresHost()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    router.Route(3, Frame(PacketType.CampaignMissionSelect,
                        PacketSerializer.SerializeCampaignMissionSelect(new CampaignMissionSelectPacket
                        {
                            CampaignName = "Spoof",
                            CampaignMissionName = "Bad",
                            ArenaMissionName = "BadArena",
                            MapName = "BadMap"
                        })));

                    router.Route(1, Frame(PacketType.CampaignMissionSelect,
                        PacketSerializer.SerializeCampaignMissionSelect(new CampaignMissionSelectPacket
                        {
                            CampaignName = "CampaignA",
                            CampaignMissionName = "Mission01",
                            ArenaMissionName = "Arena01",
                            MapName = "CampaignMap",
                            DisplayName = "Mission 01",
                            CampaignDisplayName = "Campaign A",
                            ArenaDisplayName = "Arena 01"
                        })));
                }

                Assert.AreEqual("CampaignA", session.CampaignMission.CampaignName);
                Assert.AreEqual("CampaignMap", session.MapName);
                Assert.AreEqual("Mission 01", session.CampaignMissionDisplayName);
            }
        }

        [Test]
        public void ClientStartGame_CopiesCampaignModeAndSelection()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                session.AddPlayer(2, "Client");
                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    router.Route(1, Frame(PacketType.LobbyStartGame,
                        PacketSerializer.SerializeLobbyStartGame(new LobbyStartGamePacket
                        {
                            MatchId = 1,
                            MapName = "CampaignMap",
                            SpawnType = Protocol.LobbySpawnType.Runway,
                            TimeOfDay = Protocol.TimeOfDay.Morning,
                            GameMode = Protocol.MultiplayerGameMode.CampaignPvE,
                            CampaignName = "CampaignA",
                            CampaignMissionName = "Mission01",
                            ArenaMissionName = "Arena01"
                        })));
                }

                Assert.AreEqual(GameState.Loading, session.StateMachine.CurrentState);
                Assert.AreEqual(Core.MultiplayerGameMode.CampaignPvE, session.GameMode);
                Assert.AreEqual("CampaignA", session.CampaignMission.CampaignName);
                Assert.AreEqual("Mission01", session.CampaignMission.CampaignMissionName);
                Assert.AreEqual("Arena01", session.CampaignMission.ArenaMissionName);
            }
        }

        [Test]
        public void ClientLobbyStateMerge_DoesNotTreatMissingLocalLoadoutAsClean()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                session.AddPlayer(2, "Client");

                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    var state = new LobbyStatePacket
                    {
                        HostName = "TCA Server",
                        MapName = "ActionIsland",
                        Players = new[]
                        {
                            new LobbyPlayerInfo
                            {
                                PeerId = 2,
                                PlayerName = "Client",
                                SelectedAircraft = "AV8B",
                                SelectedAirfield = "ToramaruAirfield",
                                SelectedLoadout = null
                            }
                        }
                    };

                    var frame = PacketSerializer.Serialize(
                        PacketType.LobbyState,
                        PacketSerializer.SerializeLobbyState(state));

                    router.Route(1, frame);
                }

                Assert.IsNull(session.GetLocalPlayer()?.SelectedLoadout);
            }
        }

        [Test]
        public void Dispose_RemovesOnlyLobbyHandlers()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                var router = new PacketRouter();
                int sharedHandlerCalls = 0;
                router.Register(PacketType.LobbyState, (_, __) => sharedHandlerCalls++);

                using (new LobbyManager(session, connection, router))
                {
                    Assert.AreEqual(2, router.GetHandlerCount(PacketType.LobbyState));
                }

                Assert.AreEqual(1, router.GetHandlerCount(PacketType.LobbyState));

                var frame = PacketSerializer.Serialize(
                    PacketType.LobbyState,
                    PacketSerializer.SerializeLobbyState(new LobbyStatePacket()));
                router.Route(1, frame);

                Assert.AreEqual(1, sharedHandlerCalls);
            }
        }

        [Test]
        public void HostLobbyTeamSelect_RejectsPeerSpoofingAnotherPlayer()
        {
            using (var session = new GameSession(isHost: true))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 1;
                session.StateMachine.TryTransition(GameState.HostingLobby);
                session.GameMode = Core.MultiplayerGameMode.TeamDogfight;
                session.TeamCount = 4;
                session.AddPlayer(1, "Host");
                var second = session.AddPlayer(2, "Two");
                var third = session.AddPlayer(3, "Three");
                second.IsModsVerified = true;
                third.IsModsVerified = true;
                var router = new PacketRouter();

                using (new LobbyManager(session, connection, router))
                {
                    var spoofed = PacketSerializer.Serialize(
                        PacketType.LobbyTeamSelect,
                        PacketSerializer.SerializeLobbyTeamSelect(new LobbyTeamSelectPacket
                        {
                            PeerId = 3,
                            Team = Protocol.MultiplayerTeam.Team4
                        }));
                    router.Route(2, spoofed);

                    Assert.AreEqual(Core.MultiplayerTeam.None, third.Team);

                    var legitimate = PacketSerializer.Serialize(
                        PacketType.LobbyTeamSelect,
                        PacketSerializer.SerializeLobbyTeamSelect(new LobbyTeamSelectPacket
                        {
                            PeerId = 2,
                            Team = Protocol.MultiplayerTeam.Team2
                        }));
                    router.Route(2, legitimate);

                    Assert.AreEqual(Core.MultiplayerTeam.Team2, second.Team);
                    Assert.AreEqual(Core.MultiplayerTeam.None, third.Team);
                }
            }
        }

        [Test]
        public void HostTeamDogfight_WithTwoPlayers_AutoAssignsTwoTeams()
        {
            using (var session = new GameSession(isHost: true))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 1;
                session.StateMachine.TryTransition(GameState.HostingLobby);
                var host = session.AddPlayer(1, "Host");
                var peer = session.AddPlayer(2, "Peer");
                session.TeamCount = 4;

                var router = new PacketRouter();
                using (var lobby = new LobbyManager(session, connection, router))
                {
                    lobby.SetGameMode(Core.MultiplayerGameMode.TeamDogfight);

                    Assert.AreEqual(2, session.TeamCount);
                    Assert.AreEqual(Core.MultiplayerTeam.Team1, host.Team);
                    Assert.AreEqual(Core.MultiplayerTeam.Team2, peer.Team);
                }
            }
        }

        [Test]
        public void ClientLobbyStateMerge_PreservesTeamThreeWhenHostUsesThreeTeams()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 3;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    var state = new LobbyStatePacket
                    {
                        HostName = "TCA Server",
                        MapName = "ActionIsland",
                        GameMode = Protocol.MultiplayerGameMode.TeamDogfight,
                        MaxPlayersTotal = 8,
                        TeamCount = 3,
                        Players = new[]
                        {
                            new LobbyPlayerInfo { PeerId = 1, PlayerName = "Host", IsHost = true, Team = Protocol.MultiplayerTeam.Team1 },
                            new LobbyPlayerInfo { PeerId = 2, PlayerName = "Two", Team = Protocol.MultiplayerTeam.Team2 },
                            new LobbyPlayerInfo { PeerId = 3, PlayerName = "Three", Team = Protocol.MultiplayerTeam.Team3 }
                        }
                    };

                    var frame = PacketSerializer.Serialize(
                        PacketType.LobbyState,
                        PacketSerializer.SerializeLobbyState(state));

                    router.Route(1, frame);
                }

                Assert.AreEqual(3, session.TeamCount);
                Assert.AreEqual(Core.MultiplayerTeam.Team3, session.GetPlayer(3)?.Team);
            }
        }

        [Test]
        public void ClientLobbyStateMerge_CopiesModVerificationState()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    router.Route(1, LobbyStateFrame(new LobbyStatePacket
                    {
                        HostName = "TCA Server",
                        MapName = "ActionIsland",
                        Players = new[]
                        {
                            new LobbyPlayerInfo
                            {
                                PeerId = 1,
                                PlayerName = "Host",
                                IsHost = true,
                                IsModsVerified = true,
                                HasModCompatibilityState = true
                            },
                            new LobbyPlayerInfo
                            {
                                PeerId = 2,
                                PlayerName = "Client",
                                IsModsVerified = true,
                                IsModSyncing = false,
                                HasModCompatibilityState = true
                            },
                            new LobbyPlayerInfo
                            {
                                PeerId = 3,
                                PlayerName = "Syncing",
                                IsModsVerified = false,
                                IsModSyncing = true,
                                HasModCompatibilityState = true
                            }
                        }
                    }));
                }

                Assert.AreEqual(true, session.GetPlayer(1)?.IsModsVerified);
                Assert.AreEqual(true, session.GetPlayer(2)?.IsModsVerified);
                Assert.AreEqual(false, session.GetPlayer(2)?.IsModSyncing);
                Assert.AreEqual(false, session.GetPlayer(3)?.IsModsVerified);
                Assert.AreEqual(true, session.GetPlayer(3)?.IsModSyncing);
            }
        }

        [Test]
        public void ClientLobbyStateMerge_IgnoresOlderRevision()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    router.Route(1, LobbyStateFrame(new LobbyStatePacket
                    {
                        HostName = "TCA Server",
                        MapName = "ActionIsland",
                        Revision = 2,
                        Players = new[]
                        {
                            new LobbyPlayerInfo { PeerId = 1, PlayerName = "Host", IsHost = true },
                            new LobbyPlayerInfo { PeerId = 2, PlayerName = "Client", SelectedAircraft = "AV8B" }
                        }
                    }));

                    router.Route(1, LobbyStateFrame(new LobbyStatePacket
                    {
                        HostName = "TCA Server",
                        MapName = "StaleMap",
                        Revision = 1,
                        Players = new[]
                        {
                            new LobbyPlayerInfo { PeerId = 1, PlayerName = "Host", IsHost = true },
                            new LobbyPlayerInfo { PeerId = 2, PlayerName = "Client", SelectedAircraft = "F16A" }
                        }
                    }));
                }

                Assert.AreEqual("ActionIsland", session.MapName);
                Assert.AreEqual("AV8B", session.GetPlayer(2)?.SelectedAircraft);
            }
        }

        [Test]
        public void ClientWelcome_InitializesLocalDefaultsAndDefersSelectionsUntilModVerification()
        {
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                connection.JoinSession("127.0.0.1", 7777);
                var session = connection.Session;
                var router = connection.Router;
                using (var lobby = new LobbyManager(session, connection, router))
                {
                    router.Route(1, Frame(PacketType.LobbyWelcome,
                        PacketSerializer.SerializeLobbyWelcome(new LobbyWelcomePacket
                        {
                            AssignedPeerId = 2,
                            HostName = "TCA Server", Attempt = connection.JoinAttempt, ResumeToken = new string('A', 64), SessionId = 42
                        })));

                    var local = session.GetLocalPlayer();
                    Assert.IsNotNull(local);
                    Assert.AreEqual(2UL, session.LocalPeerId);
                    Assert.IsFalse(string.IsNullOrEmpty(local.SelectedAircraft));
                    Assert.IsFalse(string.IsNullOrEmpty(local.SelectedLoadout));

                    // Before mod verification, only LobbyPlayerJoined is sent so the host
                    // never receives premature unverified selection/ready packets.
                    var preVerifyTypes = transport.SentReliablePacketTypes;
                    Assert.Contains(PacketType.LobbyPlayerJoined, preVerifyTypes);
                    Assert.IsFalse(preVerifyTypes.Contains(PacketType.AircraftSelect));
                    Assert.IsFalse(preVerifyTypes.Contains(PacketType.LoadoutSelect));
                    Assert.IsFalse(preVerifyTypes.Contains(PacketType.LobbyAirfieldSelect));

                    lobby.ToggleReady();
                    Assert.IsFalse(local.IsReady);
                    Assert.IsFalse(transport.SentReliablePacketTypes.Contains(PacketType.LobbyPlayerReady));

                    // Once host accepts mod compatibility, AnnounceLocalPlayer transmits selections
                    // and ToggleReady is allowed.
                    local.IsModsVerified = true;
                    lobby.AnnounceLocalPlayer();
                    lobby.ToggleReady();

                    var postVerifyTypes = transport.SentReliablePacketTypes;
                    Assert.Contains(PacketType.AircraftSelect, postVerifyTypes);
                    Assert.Contains(PacketType.LoadoutSelect, postVerifyTypes);
                    Assert.Contains(PacketType.LobbyAirfieldSelect, postVerifyTypes);
                    Assert.Contains(PacketType.LobbyPlayerReady, postVerifyTypes);
                    Assert.IsTrue(local.IsReady);
                }
            }
        }

        [Test]
        public void HostAcceptsJoinNameBeforeModVerificationButBlocksSelection()
        {
            using (var session = new GameSession(isHost: true))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 1;
                session.StateMachine.TryTransition(GameState.HostingLobby);
                session.AddPlayer(1, "Host");
                var peer = session.AddPlayer(2, "Peer_2");
                peer.IsModsVerified = false;

                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    router.Route(2, Frame(PacketType.LobbyPlayerJoined,
                        PacketSerializer.SerializeLobbyPlayerJoined(new LobbyPlayerJoinedPacket
                        {
                            PeerId = 2,
                            PlayerName = "ClientName"
                        })));

                    router.Route(2, Frame(PacketType.AircraftSelect,
                        PacketSerializer.SerializeLobbyAircraftSelect(new LobbyAircraftSelectPacket
                        {
                            PeerId = 2,
                            AircraftName = "F16A"
                        })));
                }

                var updatedPeer = session.GetPlayer(2);
                Assert.IsNotNull(updatedPeer);
                Assert.AreEqual("ClientName", updatedPeer.PlayerName);
                Assert.IsFalse(updatedPeer.IsModsVerified);
                Assert.AreNotEqual("F16A", updatedPeer.SelectedAircraft);
            }
        }

        [Test]
        public void ClientLobbyState_PreservesLocalNameOverHostPlaceholder()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                session.AddPlayer(2, "ClientName");

                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    router.Route(1, LobbyStateFrame(new LobbyStatePacket
                    {
                        HostName = "TCA Server",
                        MapName = "ActionIsland",
                        Revision = 1,
                        Players = new[]
                        {
                            new LobbyPlayerInfo { PeerId = 1, PlayerName = "Host", IsHost = true },
                            new LobbyPlayerInfo { PeerId = 2, PlayerName = "Peer_2" }
                        }
                    }));
                }

                Assert.AreEqual("ClientName", session.GetPlayer(2)?.PlayerName);
            }
        }

        [Test]
        public void ClientLobby_IgnoresLobbyStateFromNonHostPeer()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    router.Route(3, LobbyStateFrame(new LobbyStatePacket
                    {
                        HostName = "Spoof",
                        MapName = "BadMap",
                        Revision = 1,
                        Players = new[]
                        {
                            new LobbyPlayerInfo { PeerId = 3, PlayerName = "Spoofer" }
                        }
                    }));
                }

                Assert.AreNotEqual("Spoof", session.HostName);
                Assert.AreEqual(0, session.PlayerCount);
            }
        }

        [Test]
        public void ClientLoading_IgnoresStaleLobbyState()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                session.StateMachine.TryTransition(GameState.Loading);
                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    router.Route(1, LobbyStateFrame(new LobbyStatePacket
                    {
                        HostName = "TCA Server",
                        MapName = "LateLobby",
                        Revision = 1,
                        Players = new[]
                        {
                            new LobbyPlayerInfo { PeerId = 1, PlayerName = "Host", IsHost = true },
                            new LobbyPlayerInfo { PeerId = 2, PlayerName = "Client" }
                        }
                    }));
                }

                Assert.AreEqual(GameState.Loading, session.StateMachine.CurrentState);
                Assert.AreNotEqual("LateLobby", session.MapName);
                Assert.AreEqual(0, session.PlayerCount);
            }
        }

        [Test]
        public void HostLoading_IgnoresLateReadyPacket()
        {
            using (var session = new GameSession(isHost: true))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 1;
                session.StateMachine.TryTransition(GameState.HostingLobby);
                session.StateMachine.TryTransition(GameState.Loading);
                var peer = session.AddPlayer(2, "Peer");
                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    router.Route(2, Frame(PacketType.LobbyPlayerReady,
                        PacketSerializer.SerializeLobbyPlayerReady(new LobbyPlayerReadyPacket
                        {
                            PeerId = 2,
                            IsReady = true
                        })));
                }

                Assert.IsFalse(peer.IsReady);
            }
        }

        [Test]
        public void ClientSpawnPlayers_RequiresHostAndLoadingState()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.AddPlayer(2, "Client");
                session.StateMachine.TryTransition(GameState.ClientLobby);
                var router = new PacketRouter();
                int allLoadedCount = 0;

                using (var lobby = new LobbyManager(session, connection, router))
                {
                    lobby.OnAllPlayersLoaded += () => allLoadedCount++;

                    router.Route(1, Frame(PacketType.LobbySpawnPlayers,
                        PacketSerializer.SerializeLobbySpawnPlayers(new LobbySpawnPlayersPacket { Timestamp = 1f, MatchId = 1, Lives = new[] { new PlayerLifeAssignment { PeerId = 2, LifeId = 1 } } })));
                    Assert.AreEqual(GameState.ClientLobby, session.StateMachine.CurrentState);

                    router.Route(1, Frame(PacketType.LobbyStartGame,
                        PacketSerializer.SerializeLobbyStartGame(new LobbyStartGamePacket { MatchId = 1, MapName = "ActionIsland2" })));
                    lobby.SendLoadingComplete();
                    router.Route(3, Frame(PacketType.LobbySpawnPlayers,
                        PacketSerializer.SerializeLobbySpawnPlayers(new LobbySpawnPlayersPacket { Timestamp = 2f, MatchId = 1, Lives = new[] { new PlayerLifeAssignment { PeerId = 2, LifeId = 1 } } })));
                    Assert.AreEqual(GameState.Loading, session.StateMachine.CurrentState);

                    router.Route(1, Frame(PacketType.LobbySpawnPlayers,
                        PacketSerializer.SerializeLobbySpawnPlayers(new LobbySpawnPlayersPacket { Timestamp = 3f, MatchId = 1, Lives = new[] { new PlayerLifeAssignment { PeerId = 2, LifeId = 1 } } })));
                }

                Assert.AreEqual(GameState.Spawning, session.StateMachine.CurrentState);
                Assert.AreEqual(1, allLoadedCount);
            }
        }

        [Test]
        public void LobbySelectionChange_ClearsLocalReady()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                var local = session.AddPlayer(2, "Client");
                local.SelectedAircraft = "AV8B";
                local.IsReady = true;

                var router = new PacketRouter();
                using (var lobby = new LobbyManager(session, connection, router))
                {
                    lobby.SetAircraft("F16A");
                }

                Assert.IsFalse(local.IsReady);
                Assert.AreEqual("F16A", local.SelectedAircraft);
            }
        }

        [Test]
        public void HostSettingsChange_ClearsClientReady()
        {
            using (var session = new GameSession(isHost: true))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 1;
                session.StateMachine.TryTransition(GameState.HostingLobby);
                session.AddPlayer(1, "Host");
                var peer = session.AddPlayer(2, "Peer");
                peer.IsReady = true;

                var router = new PacketRouter();
                using (var lobby = new LobbyManager(session, connection, router))
                {
                    lobby.SetTimeOfDay(TimeOfDaySetting.Evening);
                }

                Assert.IsFalse(peer.IsReady);
            }
        }

        [Test]
        public void HostPeerDisconnect_RefreshesLobbyAndBroadcastsState()
        {
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                connection.HostSession("Host", 7777);
                var session = connection.Session;
                int changedCount = 0;

                using (var lobby = new LobbyManager(session, connection, connection.Router))
                {
                    lobby.OnLobbyStateChanged += () => changedCount++;

                    transport.EmitPeerConnected(2);
                    transport.EmitPeerConnected(3);
                    transport.EmitDataReceived(2, ReliableFrame(1, new SessionHello { Attempt = new string('a', 32) }.Encode()));
                    transport.EmitDataReceived(3, ReliableFrame(1, new SessionHello { Attempt = new string('b', 32) }.Encode()));
                    transport.SentReliablePacketTypes.Clear();

                    transport.EmitPeerDisconnected(2);
                }

                Assert.IsNotNull(session.GetPlayer(2));
                Assert.IsFalse(session.GetPlayer(2).IsConnected);
                Assert.IsNotNull(session.GetPlayer(3));
                Assert.AreEqual(3, session.PlayerCount);
                Assert.GreaterOrEqual(changedCount, 1);
                Assert.Contains(PacketType.LobbyState, transport.SentReliablePacketTypes);
            }
        }

        [Test]
        public void HostLoading_RechecksAllLoadedWhenPeerDisconnects()
        {
            using (var session = new GameSession(isHost: true))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 1;
                session.StateMachine.TryTransition(GameState.HostingLobby);
                var host = session.AddPlayer(1, "Host");
                var loadedPeer = session.AddPlayer(2, "Loaded");
                var missingPeer = session.AddPlayer(3, "Missing");
                host.IsLoaded = true;
                loadedPeer.IsLoaded = true;
                missingPeer.IsLoaded = false;
                session.StateMachine.TryTransition(GameState.Loading);

                var router = new PacketRouter();
                int allLoadedCount = 0;
                using (var lobby = new LobbyManager(session, connection, router))
                {
                    lobby.OnAllPlayersLoaded += () => allLoadedCount++;
                    session.RemovePlayer(3);
                }

                Assert.AreEqual(GameState.Spawning, session.StateMachine.CurrentState);
                Assert.AreEqual(1, allLoadedCount);
            }
        }

        [Test]
        public void ClientConnection_HostDisconnect_EndsSessionAndStopsTransport()
        {
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                connection.JoinSession("127.0.0.1", 7777);
                transport.EmitPeerConnected(1);

                Assert.IsTrue(connection.HasSession);
                Assert.AreEqual(GameState.ClientLobby, connection.Session.StateMachine.CurrentState);

                transport.EmitPeerDisconnected(1);

                Assert.IsFalse(connection.HasSession);
                Assert.IsFalse(transport.IsConnected);
                Assert.AreEqual(1, transport.DisconnectCalls);
            }
        }

        [Test]
        public void ClientReconnect_AllowsHostReliableSequencesToRestart()
        {
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                byte[] packet = ReliableFrame(0, Frame(
                    PacketType.LobbyWelcome,
                    PacketSerializer.SerializeLobbyWelcome(new LobbyWelcomePacket
                    {
                        AssignedPeerId = 2,
                        HostName = "Host", SessionId = 42
                    })));
                int delivered = 0;

                connection.JoinSession("127.0.0.1", 7777);
                transport.EmitPeerConnected(1);
                connection.Router.Register(PacketType.LobbyWelcome, (_, __) => delivered++);
                transport.EmitDataReceived(1, packet);
                Assert.AreEqual(1, delivered);

                connection.Disconnect();
                connection.JoinSession("127.0.0.1", 7777);
                transport.EmitPeerConnected(1);
                connection.Router.Register(PacketType.LobbyWelcome, (_, __) => delivered++);
                transport.EmitDataReceived(1, packet);

                Assert.AreEqual(2, delivered);
            }
        }

        private static byte[] LobbyStateFrame(LobbyStatePacket state)
        {
            return Frame(PacketType.LobbyState, PacketSerializer.SerializeLobbyState(state));
        }

        private static byte[] Frame(PacketType type, byte[] payload)
        {
            return PacketSerializer.Serialize(type, payload);
        }

        [Test]
        public void UnorderedLobbyStateAheadOfReturnToLobby_AppliesCleanlyOnReturn()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                session.LocalPeerId = 2;
                session.AddPlayer(1, "Host").IsHost = true;
                session.AddPlayer(2, "Client");
                foreach (var phase in new[] { GameState.ClientLobby, GameState.Loading, GameState.Spawning, GameState.InGame })
                    Assert.IsTrue(session.StateMachine.TryTransition(phase));
                session.MatchId = 1;
                session.MapName = "ActionIsland2";

                var router = new PacketRouter();
                using (new LobbyManager(session, connection, router))
                {
                    // Unordered reliable delivery: Host's post-match LobbyState (ActiveMatch=0, new map)
                    // arrives BEFORE LobbyReturnToLobby(1).
                    router.Route(1, LobbyStateFrame(new LobbyStatePacket
                    {
                        HostName = "TCA Server",
                        MapName = "SandIslandNext",
                        Revision = 5,
                        ActiveMatch = 0,
                        GameStarted = false,
                        GameLoading = false,
                        Players = new[]
                        {
                            new LobbyPlayerInfo { PeerId = 1, PlayerName = "Host", IsHost = true },
                            new LobbyPlayerInfo { PeerId = 2, PlayerName = "Client" }
                        }
                    }));

                    Assert.AreEqual(GameState.InGame, session.StateMachine.CurrentState);
                    Assert.AreEqual("ActionIsland2", session.MapName, "Deferred post-match state must not mutate active gameplay");

                    // Now LobbyReturnToLobby(1) arrives and transitions back to ClientLobby.
                    router.Route(1, Frame(PacketType.LobbyReturnToLobby,
                        PacketSerializer.SerializeLobbyReturnToLobby(1)));

                    Assert.AreEqual(GameState.ClientLobby, session.StateMachine.CurrentState);
                    Assert.AreEqual("SandIslandNext", session.MapName,
                        "Buffered post-match LobbyState must apply immediately on return to lobby");
                }
            }
        }

        [Test]
        public void ReturningToAircraftClient_AnnounceLocalPlayer_SkipsLockedSelectionPackets()
        {
            using (var session = new GameSession(isHost: false))
            using (var transport = new FakeTransport())
            using (var connection = new ConnectionManager(transport))
            {
                transport.Connect("127.0.0.1", 7777);
                session.LocalPeerId = 2;
                session.StateMachine.TryTransition(GameState.ClientLobby);
                var local = session.AddPlayer(2, "ReturningPilot");
                local.IsModsVerified = true;
                local.IsAlive = true;
                local.AwaitingFirstAircraft = false;
                local.ParticipatedMatch = 1;
                local.SelectedAircraft = "AV8B";
                local.SelectedLoadout = "Air Superiority";
                local.SelectedAirfield = "ToramaruAirfield";

                var router = new PacketRouter();
                using (var lobby = new LobbyManager(session, connection, router))
                {
                    // Host broadcasts that Match 1 is in progress and peer 2 has a live aircraft.
                    router.Route(1, LobbyStateFrame(new LobbyStatePacket
                    {
                        HostName = "TCA Server",
                        MapName = "ActionIsland2",
                        Revision = 1,
                        ActiveMatch = 1,
                        GameStarted = true,
                        Players = new[]
                        {
                            new LobbyPlayerInfo { PeerId = 1, PlayerName = "Host", IsHost = true, HasSessionState = true, ParticipatedMatch = 1, IsAlive = true },
                            new LobbyPlayerInfo
                            {
                                PeerId = 2, PlayerName = "ReturningPilot",
                                SelectedAircraft = "AV8B", SelectedLoadout = "Air Superiority", SelectedAirfield = "ToramaruAirfield",
                                HasSessionState = true, ParticipatedMatch = 1, IsAlive = true, IsConnected = true, LifeId = 7
                            }
                        }
                    }));

                    Assert.IsTrue(lobby.RestoringExistingAircraft);
                    transport.SentReliablePacketTypes.Clear();

                    lobby.AnnounceLocalPlayer();

                    Assert.Contains(PacketType.LobbyPlayerJoined, transport.SentReliablePacketTypes);
                    Assert.IsFalse(transport.SentReliablePacketTypes.Contains(PacketType.AircraftSelect),
                        "Returning-to-aircraft announce must not send AircraftSelect while aircraft is locked");
                    Assert.IsFalse(transport.SentReliablePacketTypes.Contains(PacketType.LoadoutSelect),
                        "Returning-to-aircraft announce must not send LoadoutSelect while aircraft is locked");
                    Assert.IsFalse(transport.SentReliablePacketTypes.Contains(PacketType.LobbyAirfieldSelect),
                        "Returning-to-aircraft announce must not send LobbyAirfieldSelect while aircraft is locked");
                }
            }
        }

        private static byte[] ReliableFrame(uint sequence, byte[] payload)
        {
            var framed = new byte[payload.Length + 5];
            framed[0] = 0xFE;
            framed[1] = (byte)sequence;
            framed[2] = (byte)(sequence >> 8);
            framed[3] = (byte)(sequence >> 16);
            framed[4] = (byte)(sequence >> 24);
            System.Buffer.BlockCopy(payload, 0, framed, 5, payload.Length);
            return framed;
        }

        private sealed class FakeTransport : ITransport
        {
            public bool IsHost { get; private set; }
            public bool IsConnected { get; private set; }
            public ulong LocalPeerId { get; private set; }
            private readonly List<ulong> _connectedPeers = new List<ulong>();
            public IReadOnlyCollection<ulong> ConnectedPeers => _connectedPeers;
            public int DisconnectCalls { get; private set; }
            public List<PacketType> SentReliablePacketTypes { get; } = new List<PacketType>();

            private Action<ulong> _onPeerConnected;
            private Action<ulong> _onPeerDisconnected;
            private Action<ulong, byte[]> _onDataReceived;

            public event Action<ulong, byte[]> OnDataReceived
            {
                add { _onDataReceived += value; }
                remove { _onDataReceived -= value; }
            }
            public event Action<ulong> OnPeerConnected
            {
                add { _onPeerConnected += value; }
                remove { _onPeerConnected -= value; }
            }
            public event Action<ulong> OnPeerDisconnected
            {
                add { _onPeerDisconnected += value; }
                remove { _onPeerDisconnected -= value; }
            }

            public void EmitPeerConnected(ulong peerId)
            {
                if (!_connectedPeers.Contains(peerId))
                    _connectedPeers.Add(peerId);
                _onPeerConnected?.Invoke(peerId);
            }

            public void EmitPeerDisconnected(ulong peerId)
            {
                _connectedPeers.Remove(peerId);
                _onPeerDisconnected?.Invoke(peerId);
            }

            public void EmitDataReceived(ulong peerId, byte[] data)
            {
                _onDataReceived?.Invoke(peerId, data);
            }

            public void StartHost(int port)
            {
                IsHost = true;
                IsConnected = true;
                LocalPeerId = 1;
                _connectedPeers.Clear();
            }

            public void Connect(string address, int port)
            {
                IsHost = false;
                IsConnected = true;
                LocalPeerId = 2;
                _connectedPeers.Clear();
                _connectedPeers.Add(1);
            }

            public void Disconnect()
            {
                DisconnectCalls++;
                IsConnected = false;
                LocalPeerId = 0;
                _connectedPeers.Clear();
            }

            public void DisconnectPeer(ulong peerId)
            {
                _connectedPeers.Remove(peerId);
                if (!IsHost && peerId == 1)
                    Disconnect();
            }

            public void Send(ulong peerId, byte[] data, bool reliable)
            {
                if (data == null || data.Length == 0)
                    return;
                if (data[0] == 0xFF)
                    return;

                if (data[0] == 0xFE && data.Length > 5)
                    SentReliablePacketTypes.Add((PacketType)data[5]);
                else
                    SentReliablePacketTypes.Add((PacketType)data[0]);
            }

            public void Broadcast(byte[] data, bool reliable, ulong? except = null)
            {
            }

            public void Update()
            {
            }

            public void Dispose()
            {
                Disconnect();
            }
        }
    }
}
