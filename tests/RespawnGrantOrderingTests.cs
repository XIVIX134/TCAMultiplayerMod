using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.Serialization;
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
    public class RespawnGrantOrderingTests
    {
        private Func<float> _clock;
        [SetUp] public void Setup()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("RespawnGrantOrdering"));
            _clock = LobbyManager.TimeProvider; LobbyManager.TimeProvider = () => 0;
        }
        [TearDown] public void Cleanup() => LobbyManager.TimeProvider = _clock;

        private static byte[] Grant(ulong peer = 2, uint life = 2, ulong session = 51, uint match = 3, bool alive = true)
            => PacketSerializer.Serialize(PacketType.Respawned, PacketSerializer.SerializeAircraftChanged(new AircraftChangedPacket {
                SessionId = session, MatchId = match, PlayerId = peer, LifeId = life, IsAlive = alive,
                AircraftType = "AV8B", LoadoutName = "Strike" }));

        private static byte[] Request(ulong session, uint life)
            => PacketSerializer.Serialize(PacketType.RequestRespawn, PacketSerializer.SerializeLobbyRespawnRequest(
                new LobbyRespawnRequestPacket { SessionId = session, MatchId = 3, PeerId = 2, LifeId = life }));

        // Calls production roster/grant handlers, without constructing a Unity aircraft.
        private sealed class Owner : IDisposable
        {
            internal readonly GameSession Session = new GameSession(false) { SessionId = 51, MatchId = 3, LocalPeerId = 2 };
            internal readonly ConnectionManager Connection = new ConnectionManager(new FakeNetworkHarness().CreateClient(2));
            internal readonly FloatingOriginService Origin = new FloatingOriginService();
            internal readonly AircraftSpawner Spawner;
            internal readonly RemoteAircraftManager Remotes;
            internal readonly RespawnManager Respawn;
            internal readonly LobbyManager Lobby;
            internal readonly WorldSyncChannel States;
            internal readonly ulong Peer;
            internal int Spawns, Losses;
            private uint _revision;
            internal Owner(bool local = true, uint oldLife = 1)
            {
                Peer = local ? 2UL : 3UL;
                foreach (ulong id in new[] { 1UL, 2UL, 3UL })
                {
                    var p = Session.AddPlayer(id, "Pilot " + id);
                    Session.ApplyHostLife(id, oldLife); p.ParticipatedMatch = 3;
                    p.SelectedAircraft = "F-16C"; p.SelectedLoadout = "Clean";
                    p.Kills = 7; p.Deaths = 3; p.Assists = 2; p.AwaitingFirstAircraft = false;
                }
                Session.EndPlayerLife(Peer);
                foreach (var phase in new[] { GameState.ClientLobby, GameState.Loading, GameState.Spawning, GameState.InGame })
                    Assert.IsTrue(Session.StateMachine.TryTransition(phase));
                if (local) Assert.IsTrue(Session.StateMachine.TryTransition(GameState.Respawning));
                Spawner = new AircraftSpawner(Origin); Remotes = new RemoteAircraftManager(Session, Spawner, Origin);
                Lobby = new LobbyManager(Session, Connection, Connection.Router);
                Respawn = new RespawnManager(Session, Connection, Connection.Router, Remotes);
                Respawn.OnPeerRespawned += (peer, _) => { Assert.AreEqual(Peer, peer); Spawns++; };
                States = new WorldSyncChannel(Session, Connection, new WorldScope(51, 3));
                States.World.Changed += r => NativeWorldReplication.ApplyCanonicalAircraftLoss(Session, r,
                    _ => { Losses++; Session.StateMachine.TryTransition(GameState.Respawning); });
            }
            internal PlayerInfo Player => Session.GetPlayer(Peer);
            internal void Roster(uint life = 2, bool alive = true, uint epoch = 1, uint match = 3)
            {
                var packet = new LobbyStatePacket { Revision = ++_revision, ActiveMatch = match, GameStarted = true,
                    Players = Session.Players.Values.Select(p => new LobbyPlayerInfo {
                        PeerId = p.PeerId, PlayerName = p.PlayerName, IsHost = p.PeerId == 1, HasSessionState = true,
                        IsConnected = true, IsLoaded = true, ParticipatedMatch = 3,
                        LifeId = p.PeerId == Peer ? life : p.LifeId,
                        LoadoutEpoch = p.PeerId == Peer ? epoch : p.LoadoutEpoch,
                        IsAlive = p.PeerId == Peer ? alive : p.IsAlive,
                        IsAwaitingRespawn = p.PeerId == Peer ? !alive : p.IsAwaitingRespawn,
                        SelectedAircraft = "AV8B", SelectedLoadout = "Strike", Kills = 7, Deaths = 3, Assists = 2 }).ToArray() };
                Connection.Router.Route(1, PacketSerializer.Serialize(PacketType.LobbyState, PacketSerializer.SerializeLobbyState(packet)));
            }
            internal void ReceiveGrant(uint life = 2) => Connection.Router.Route(1, Grant(Peer, life));
            internal void Terminal(uint life = 2)
            {
                var record = new WorldRecord(new WorldScope(51, 3), 12, 1, WorldObjectKind.Aircraft, Peer, life, "AV8B",
                    new WorldActorState { Motion = new AircraftStatePacket { PlayerId = Peer, RotW = 1 },
                        Alive = false, LoadoutEpoch = 1, GunAmmo = 37, Flares = 11 }.Serialize(), 0);
                Connection.Router.Route(1, WorldCodec.Record(record));
            }
            internal void AssertScores()
            { Assert.AreEqual(7, Player.Kills); Assert.AreEqual(3, Player.Deaths); Assert.AreEqual(2, Player.Assists); }
            public void Dispose()
            { States.Dispose(); Respawn.Dispose(); Lobby.Dispose(); Remotes.Dispose(); Spawner.Dispose(); Origin.Dispose(); Connection.Dispose(); Session.Dispose(); }
        }

        [TestCase(true, true), TestCase(true, false), TestCase(false, true), TestCase(false, false)]
        public void RosterAndGrant_BothOrders_ConsumeExactlyOnce(bool local, bool rosterFirst)
        {
            using (var r = new Owner(local))
            {
                if (rosterFirst) { r.Roster(); Assert.AreEqual(0, r.Spawns); Assert.AreEqual(2u, r.Player.LifeId); }
                r.ReceiveGrant();
                if (!rosterFirst) r.Roster();
                r.ReceiveGrant(); r.Roster(); r.ReceiveGrant();
                Assert.AreEqual(1, r.Spawns); Assert.AreEqual(2u, r.Player.LifeId);
                Assert.IsTrue(r.Player.IsAlive); Assert.IsFalse(r.Player.IsAwaitingRespawn);
                Assert.AreEqual(GameState.InGame, r.Session.StateMachine.CurrentState);
                Assert.AreEqual("AV8B", r.Player.SelectedAircraft); Assert.AreEqual("Strike", r.Player.SelectedLoadout);
                Assert.IsFalse(r.Player.AwaitingFirstAircraft, "client observation must not change returning-aircraft selection semantics");
                r.AssertScores();
            }
        }

        [TestCase(true), TestCase(false)]
        public void TerminalRosterOvertakesGrant_EqualGrantCannotResurrect(bool local)
        {
            using (var r = new Owner(local))
            {
                r.Roster(); r.Roster(alive: false); r.ReceiveGrant(); r.Roster(); r.ReceiveGrant();
                Assert.AreEqual(0, r.Spawns); Assert.AreEqual(2u, r.Player.LifeId);
                Assert.IsFalse(r.Player.IsAlive); Assert.IsTrue(r.Player.IsAwaitingRespawn); r.AssertScores();
            }
        }

        [TestCase(true), TestCase(false)]
        public void CanonicalTerminalBeforeGrant_WithNoPriorActor_InvalidatesObservedPermission(bool local)
        {
            using (var r = new Owner(local))
            {
                Assert.IsEmpty(r.States.World.Objects);
                r.Roster(); r.Terminal(); r.ReceiveGrant(); r.Roster(); r.ReceiveGrant();
                Assert.AreEqual(0, r.Spawns); Assert.IsFalse(r.Player.IsAlive);
                Assert.IsTrue(r.Player.IsAwaitingRespawn); Assert.AreEqual(2u, r.Player.LifeId); r.AssertScores();
            }
        }

        [TestCase(true, true), TestCase(true, false), TestCase(false, true), TestCase(false, false)]
        public void OldSameLifeGrantAfterLaterDeath_NeverRevivesTheLife(bool local, bool rosterFirst)
        {
            using (var r = new Owner(local))
            {
                if (rosterFirst) r.Roster();
                r.ReceiveGrant();
                Assert.IsEmpty(r.States.World.Objects, "the first canonical actor need not have arrived before death");
                r.Terminal(); r.ReceiveGrant(); r.Roster(); r.ReceiveGrant();
                Assert.AreEqual(1, r.Spawns); Assert.IsFalse(r.Player.IsAlive); Assert.IsTrue(r.Player.IsAwaitingRespawn);
                Assert.AreEqual(2u, r.Player.LifeId); r.AssertScores();
            }
        }

        [TestCase(50UL, 3u, 2u, 1UL, true), TestCase(51UL, 2u, 2u, 1UL, true)]
        [TestCase(51UL, 3u, 2u, 3UL, true), TestCase(51UL, 3u, 1u, 1UL, true)]
        [TestCase(51UL, 3u, 0u, 1UL, true), TestCase(51UL, 3u, 2u, 1UL, false)]
        public void InvalidGrantCannotConsumePendingRosterPermission(ulong session, uint match, uint life, ulong sender, bool alive)
        {
            using (var r = new Owner())
            {
                r.Roster(); r.Connection.Router.Route(sender, Grant(life: life, session: session, match: match, alive: alive));
                Assert.AreEqual(0, r.Spawns); Assert.AreEqual(GameState.Respawning, r.Session.StateMachine.CurrentState);
                r.ReceiveGrant(); Assert.AreEqual(1, r.Spawns);
            }
        }

        [Test]
        public void OlderLifeDeathAndRearmEpochCannotConsumeOrResetTheCurrentPermission()
        {
            using (var r = new Owner())
            {
                r.Roster(epoch: 4); r.Terminal(1); r.ReceiveGrant(1); r.ReceiveGrant();
                Assert.IsTrue(r.Player.IsAlive); Assert.AreEqual(4u, r.Player.LoadoutEpoch);
                Assert.AreEqual(1, r.Spawns); r.AssertScores();
            }
        }

        [Test]
        public void CancelledSceneCannotConsumeGrant_AndNextMatchCannotReuseObservedPermission()
        {
            using (var r = new Owner())
            {
                r.Roster(); Assert.IsTrue(r.Session.StateMachine.TryTransition(GameState.ReturningToLobby));
                Assert.IsTrue(r.Session.StateMachine.TryTransition(GameState.ClientLobby));
                r.ReceiveGrant(); Assert.AreEqual(0, r.Spawns);
                r.Session.MatchId = 4;
                foreach (var phase in new[] { GameState.Loading, GameState.Spawning, GameState.InGame, GameState.Respawning })
                    Assert.IsTrue(r.Session.StateMachine.TryTransition(phase));
                r.Connection.Router.Route(1, Grant(match: 4));
                Assert.AreEqual(0, r.Spawns);
                r.Connection.Router.Route(1, Grant(life: 3, match: 4)); Assert.AreEqual(1, r.Spawns);
            }
        }

        [Test]
        public void RosterObservedWrappedHostLife_StillConsumesOnlyItsExactGrant()
        {
            using (var r = new Owner(oldLife: uint.MaxValue))
            {
                r.Roster(1); r.ReceiveGrant(uint.MaxValue); Assert.AreEqual(0, r.Spawns);
                r.ReceiveGrant(1); r.ReceiveGrant(1);
                Assert.AreEqual(1u, r.Player.LifeId); Assert.AreEqual(1, r.Spawns);
            }
        }

        [Test]
        public void ReplacedSessionOrPlayerCannotReuseObservedPermission()
        {
            using (var r = new Owner())
            {
                r.Roster(); r.Session.SessionId = 52;
                r.Connection.Router.Route(1, Grant(session: 52)); Assert.AreEqual(0, r.Spawns);
                r.Session.SessionId = 51; r.Session.RemovePlayer(2);
                var replacement = r.Session.AddPlayer(2, "Replacement"); replacement.LifeId = 2; replacement.IsAlive = true;
                r.ReceiveGrant(); Assert.AreEqual(0, r.Spawns);
            }
        }

        private sealed class Match : IDisposable
        {
            internal readonly FakeNetworkHarness Network;
            internal readonly ConnectionManager Host, Client;
            internal LobbyManager HostLobby, ClientLobby;
            internal RespawnManager HostRespawn, ClientRespawn;
            internal readonly FloatingOriginService Origin = new FloatingOriginService();
            internal readonly List<AircraftSpawner> Spawners = new List<AircraftSpawner>();
            internal readonly List<RemoteAircraftManager> Remotes = new List<RemoteAircraftManager>();
            internal WorldSyncChannel States;
            internal NativeWorldReplication Adapter;
            internal Dictionary<ulong, ulong> Actors = new Dictionary<ulong, ulong>();
            internal bool HoldGrant, HoldEnter, DelayGrants, SawRosterBeforeGrant;
            internal int Spawns, GrantDeliveries;
            internal double FirstGrantSent;
            internal Match()
            {
                Network = new FakeNetworkHarness(new PacketChaosSettings { DecidePacket = info => {
                    if (info.SourcePeerId != 1 || info.Data.Length < 6 || info.Data[0] != 0xfe) return null;
                    if (info.Data[5] == (byte)PacketType.Respawned)
                    {
                        if (FirstGrantSent == 0) FirstGrantSent = Network.Clock.TimeSeconds;
                        if (HoldGrant) return new PacketChaosDecision { Drop = true };
                        // All retransmissions are delayed too, so later rosters overtake them.
                        return new PacketChaosDecision { DelaySeconds = DelayGrants ? .4 : 0, ExtraCopies = 1 };
                    }
                    if (HoldEnter && info.Data[5] == (byte)PacketType.SessionControl)
                    {
                        var frame = info.Data.Skip(5).ToArray();
                        if (SessionControl.Decode(frame)?.Step == SessionStep.Enter) return new PacketChaosDecision { Drop = true };
                    }
                    return null;
                }});
                LobbyManager.TimeProvider = () => (float)Network.Clock.TimeSeconds;
                Host = new ConnectionManager(Network.CreateHost()); Client = new ConnectionManager(Network.CreateClient(2));
                Host.OnSessionCreated += s => {
                    HostLobby = new LobbyManager(s, Host, Host.Router);
                    HostLobby.CaptureJoinBaseline = _ => States.CaptureJoinBaseline(2);
                    HostLobby.ValidateMissionEntry = peer => Adapter.ValidateMissionEntry(peer);
                    HostRespawn = MakeRespawn(s, Host);
                };
                Client.OnSessionCreated += s => {
                    ClientLobby = new LobbyManager(s, Client, Client.Router);
                    ClientLobby.AcceptJoinBaseline = _ => { };
                    ClientLobby.JoinBaselineApplied = () => true;
                    ClientLobby.OnAllPlayersLoaded += () => { Spawns++; s.StateMachine.TryTransition(GameState.InGame); };
                    ClientRespawn = MakeRespawn(s, Client);
                    ClientRespawn.OnPeerRespawned += (_, __) => GrantDeliveries++;
                    ClientLobby.OnLobbyStateChanged += () => {
                        if (s.GetLocalPlayer()?.LifeId == 2 && GrantDeliveries == 0
                            && s.StateMachine.CurrentState == GameState.Respawning) SawRosterBeforeGrant = true;
                    };
                };
                Client.OnSessionEnded += () => { ClientRespawn?.Dispose(); ClientLobby?.Dispose(); };
                Host.HostSession("Host", 7997); Client.JoinSession("fake", 7997); Pump();
                Host.Session.MatchId = 3;
                foreach (var phase in new[] { GameState.Loading, GameState.Spawning, GameState.InGame })
                    Assert.IsTrue(Host.Session.StateMachine.TryTransition(phase));
                var p = Pilot; Host.Session.BeginPlayerLife(2); p.ParticipatedMatch = 3;
                p.IsModsVerified = true; p.IsLoaded = true; p.SelectedAircraft = "AV8B"; p.SelectedLoadout = "Strike";
                p.Kills = 7; p.Deaths = 3; p.Assists = 2;
                States = new WorldSyncChannel(Host.Session, Host, new WorldScope(Host.Session.SessionId, 3));
                // Only the native materialization boundary is substituted; the native
                // admission predicate, session/respawn handlers and private proof run.
                Adapter = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
                Set("_session", Host.Session); Set("_states", States); Set("_playerObjects", Actors);
                Materialize(); Verify();
                Client.Session.MatchId = 3;
                foreach (var phase in new[] { GameState.Loading, GameState.Spawning, GameState.InGame })
                    Assert.IsTrue(Client.Session.StateMachine.TryTransition(phase));
            }
            private void Set(string field, object value) => typeof(NativeWorldReplication)
                .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(Adapter, value);
            private RespawnManager MakeRespawn(GameSession s, ConnectionManager c)
            {
                var spawner = new AircraftSpawner(Origin); Spawners.Add(spawner);
                var remote = new RemoteAircraftManager(s, spawner, Origin); Remotes.Add(remote);
                return new RespawnManager(s, c, c.Router, remote);
            }
            internal PlayerInfo Pilot => Host.Session.GetPlayer(2);
            internal void Pump(int count = 80)
            {
                for (int i = 0; i < count; i++)
                {
                    Network.AdvanceFrame(.02); Host.Update(.02f); Client.Update(.02f);
                    HostLobby?.Update(); if (Client.HasSession) ClientLobby?.Update();
                }
            }
            internal void Verify() { Pilot.IsModsVerified = true; HostLobby.PublishLobbyState(); Pump(20); }
            internal WorldRecord Materialize(uint epoch = 4)
            {
                RetireActor(); Pilot.LoadoutEpoch = epoch; Pilot.AwaitingFirstAircraft = false;
                var record = States.World.Create(WorldObjectKind.Aircraft, 2, Pilot.LifeId, "AV8B", new WorldActorState {
                    Alive = true, LoadoutEpoch = epoch, Motion = new AircraftStatePacket { PlayerId = 2, RotW = 1 },
                    Loadout = "Used stores", GunAmmo = 37, Flares = 11, Chaff = 6 }.Serialize());
                Actors[2] = record.Id;
                return record;
            }
            internal void RetireActor()
            {
                if (Actors.TryGetValue(2, out var id)) States.World.Remove(States.World.Scope, id);
                Actors.Remove(2);
            }
            internal void Approve(bool delivered, bool rosterFirst = false)
            {
                Host.Session.EndPlayerLife(2); Client.Session.EndPlayerLife(2);
                Assert.IsTrue(Client.Session.StateMachine.TryTransition(GameState.Respawning));
                HoldGrant = !delivered; DelayGrants = rosterFirst;
                Host.Router.Route(2, Request(Host.Session.SessionId, 1));
                HostLobby.PublishLobbyState(); Pump(delivered ? 50 : 10);
                TestContext.Progress.WriteLine($"Approval: delivered={delivered}, rosterFirst={rosterFirst}, life={Pilot.LifeId}, alive={Pilot.IsAlive}, awaitingFirst={Pilot.AwaitingFirstAircraft}, callbacks={GrantDeliveries}, phase={Client.Session.StateMachine.CurrentState}");
                Assert.AreEqual(delivered ? 1 : 0, GrantDeliveries);
            }
            internal void DisconnectAndReturn()
            {
                Client.Disconnect(); Host.Transport.DisconnectPeer(2); Pump(10);
                RetireActor(); // deterministic boundary: native maintenance retires old-life actor
                Client.SetTransport(Network.CreateClient(3)); Assert.IsTrue(Client.CanReconnect);
                Client.Reconnect(); Pump(); Verify();
                TestContext.Progress.WriteLine($"Returned: life={Pilot.LifeId}, alive={Pilot.IsAlive}, awaitingFirst={Pilot.AwaitingFirstAircraft}, entryError={Adapter.ValidateMissionEntry(2) ?? "none"}");
                Assert.AreEqual(2UL, Client.Session.LocalPeerId); Assert.AreSame(Pilot, Host.Session.GetPlayer(2));
            }
            internal void Join()
            {
                ClientLobby.JoinRunningMission(); Pump();
                Assert.AreEqual(GameState.Loading, Client.Session.StateMachine.CurrentState);
                ClientLobby.SendLoadingComplete(3); Pump();
            }
            internal void AssertScores()
            { Assert.AreEqual(7, Pilot.Kills); Assert.AreEqual(3, Pilot.Deaths); Assert.AreEqual(2, Pilot.Assists); }
            public void Dispose()
            {
                ClientRespawn?.Dispose(); HostRespawn?.Dispose(); ClientLobby?.Dispose(); HostLobby?.Dispose(); States?.Dispose();
                Client.Dispose(); Host.Dispose(); foreach (var r in Remotes) r.Dispose(); foreach (var s in Spawners) s.Dispose(); Origin.Dispose();
            }
        }

        [Test]
        public void ReliableGrantDelayedPastRoster_IsAppliedOnceDespiteAckedRetransmissionCopies()
        {
            using (var m = new Match())
            {
                m.Approve(true, rosterFirst: true); Assert.Greater(m.FirstGrantSent, 0);
                Assert.IsTrue(m.SawRosterBeforeGrant, "the later reliable roster must actually arrive before permission");
                Assert.AreEqual(GameState.InGame, m.Client.Session.StateMachine.CurrentState);
                Assert.AreEqual(2u, m.Client.Session.GetLocalPlayer().LifeId);
                m.Pump(); Assert.AreEqual(1, m.GrantDeliveries);
            }
        }

        [TestCase(true), TestCase(false)]
        public void RespawnApproval_InitializesHostFirstAircraftMarker_WithoutChangingClientMarker(bool delivered)
        {
            using (var m = new Match())
            {
                m.Approve(delivered);
                Assert.AreEqual(2u, m.Pilot.LifeId); Assert.IsTrue(m.Pilot.IsAlive);
                Assert.IsTrue(m.Pilot.AwaitingFirstAircraft);
                Assert.IsFalse(m.Client.Session.GetLocalPlayer().AwaitingFirstAircraft); m.AssertScores();
            }
        }

        [TestCase(true), TestCase(false)]
        public void DisconnectBeforeFirstPose_RetiresUnusedGrant_AndPrivateReturnGrantsLifeThree(bool delivered)
        {
            using (var m = new Match())
            {
                m.Approve(delivered); var pilot = m.Pilot;
                m.DisconnectAndReturn();
                Assert.AreSame(pilot, m.Pilot); Assert.IsTrue(m.Client.Session.IsReturningPlayer);
                Assert.IsFalse(pilot.IsAlive); Assert.AreEqual(2u, pilot.LifeId); Assert.IsTrue(pilot.AwaitingFirstAircraft);
                Assert.IsNull(m.Adapter.ValidateMissionEntry(2)); m.AssertScores();
                m.Join();
                Assert.AreEqual(3u, pilot.LifeId); Assert.AreEqual(3u, m.Client.Session.GetLocalPlayer().LifeId);
                Assert.IsFalse(m.Client.Session.RestoreAircraftOnJoin); Assert.AreEqual(1, m.Spawns);
                m.Host.Router.Route(2, Request(m.Host.Session.SessionId, 1));
                m.Host.Router.Route(2, Request(m.Host.Session.SessionId, 2));
                Assert.AreEqual(3u, pilot.LifeId); m.AssertScores();
            }
        }

        [Test]
        public void CancelReturningUnusedGrant_EndsLifeThree_AndRetryUsesFour_RejectingOldOperationAndPose()
        {
            using (var m = new Match())
            {
                m.Approve(false); m.DisconnectAndReturn(); m.HoldEnter = true; m.Join();
                ulong op = m.ClientLobby.CurrentJoinOperation;
                Assert.AreEqual(3u, m.Pilot.LifeId); Assert.AreEqual(GameState.CatchingUp, m.Client.Session.StateMachine.CurrentState);
                m.ClientLobby.CancelMissionJoin(); m.Pump(); Assert.IsFalse(m.Pilot.IsAlive);
                m.HoldEnter = false; m.Join();
                Assert.AreEqual(4u, m.Pilot.LifeId); Assert.AreEqual(4u, m.Client.Session.GetLocalPlayer().LifeId);
                m.Client.Router.Route(1, new SessionControl { Step = SessionStep.Enter, Operation = op,
                    Session = m.Host.Session.SessionId, Match = 3, Life = 3 }.Encode());
                m.Client.Router.Route(1, Grant(session: m.Host.Session.SessionId));
                var gate = new WorldInputGate(m.Host.Session, m.States.World.Scope);
                var pose = new WorldInput { Scope = m.States.World.Scope, Life = 3, LoadoutEpoch = 1,
                    Sequence = 1, HostTime = 0, Kind = WorldInputKind.AircraftPose, Payload = new byte[1] };
                Assert.AreEqual(WorldInputRejection.Life, gate.Accept(2, pose, 0));
                Assert.AreEqual(4u, m.Client.Session.GetLocalPlayer().LifeId); Assert.AreEqual(1, m.Spawns); m.AssertScores();
            }
        }

        [Test]
        public void AlreadyMaterializedRespawnLife_ReturnsWithSameLifeEpochAmmoAndDamage()
        {
            using (var m = new Match())
            {
                m.Approve(true); var actor = m.Materialize();
                var damage = m.States.World.Create(WorldObjectKind.Damage, 2, 2, "AV8B", new WorldDamageState {
                    Actor = actor.Id, Parts = new[] { new WorldDamageState.Part { Key = "Hull#0", Hp = 695 } } }.Serialize());
                m.Client.Disconnect(); m.Host.Transport.DisconnectPeer(2); m.Pump(10);
                Assert.IsTrue(m.Pilot.IsAlive); Assert.IsFalse(m.Pilot.AwaitingFirstAircraft);
                m.Client.SetTransport(m.Network.CreateClient(3)); m.Client.Reconnect(); m.Pump(); m.Verify(); m.Join();
                Assert.AreEqual(2u, m.Pilot.LifeId); Assert.AreEqual(4u, m.Pilot.LoadoutEpoch);
                Assert.IsTrue(m.Client.Session.RestoreAircraftOnJoin);
                Assert.AreSame(actor, m.States.World.Objects[actor.Id]); Assert.AreSame(damage, m.States.World.Objects[damage.Id]);
                Assert.AreEqual(37, WorldActorState.Deserialize(actor.Payload).GunAmmo);
                Assert.AreEqual(695, WorldDamageState.Deserialize(damage.Payload).Parts[0].Hp);
                var gate = new WorldInputGate(m.Host.Session, m.States.World.Scope);
                Assert.AreEqual(WorldInputRejection.Loadout, gate.Accept(2, new WorldInput { Scope = m.States.World.Scope,
                    Life = 2, LoadoutEpoch = 1, Kind = WorldInputKind.GunShot, Sequence = 1, HostTime = 0, Payload = new byte[1] }, 0));
                m.AssertScores();
            }
        }

        [Test]
        public void LocalRespawn_DoesNotEmitUnhandledAircraftChangedPacket()
        {
            var sentTypes = new List<PacketType>();
            var harness = new FakeNetworkHarness(new PacketChaosSettings
            {
                DecidePacket = packet =>
                {
                    if (packet.SourcePeerId == 2 && packet.Data != null)
                    {
                        byte[] data = packet.Data;
                        if (data.Length > 5 && data[0] == 0xFE) data = data.Skip(5).ToArray();
                        if (data.Length > 0) sentTypes.Add((PacketType)data[0]);
                    }
                    return null;
                }
            });
            using (var host = new ConnectionManager(harness.CreateHost(1)))
            using (var connection = new ConnectionManager(harness.CreateClient(2)))
            {
                host.HostSession("RespawnTest", 7999);
                connection.JoinSession("fake", 7999);
                for (int i = 0; i < 5; i++) { harness.AdvanceFrame(.02); host.Update(.02f); connection.Update(.02f); }
                Assert.IsTrue(connection.TryCompleteLobbyWelcome(1, 2, host.Session.SessionId));

                var session = connection.Session;
                session.SessionId = 51; session.MatchId = 3; session.LocalPeerId = 2;
                var local = session.GetPlayer(2) ?? session.AddPlayer(2, "Client");
                session.ApplyHostLife(2, 1);
                local.ParticipatedMatch = 3;
                session.EndPlayerLife(2);
                foreach (var phase in new[] { GameState.Loading, GameState.Spawning, GameState.InGame, GameState.Respawning })
                    Assert.IsTrue(session.StateMachine.TryTransition(phase));

                var origin = new FloatingOriginService();
                var spawner = new AircraftSpawner(origin);
                using (var remotes = new RemoteAircraftManager(session, spawner, origin))
                using (var respawn = new RespawnManager(session, connection, connection.Router, remotes))
                {
                    int spawns = 0;
                    respawn.OnPeerRespawned += (peer, _) => { if (peer == 2) spawns++; };
                    sentTypes.Clear();
                    connection.Router.Route(1, Grant(peer: 2, life: 2, session: 51, match: 3, alive: true));
                    for (int i = 0; i < 3; i++) { harness.AdvanceFrame(.02); host.Update(.02f); connection.Update(.02f); }
                    Assert.AreEqual(1, spawns);
                    Assert.AreEqual(2u, local.LifeId);
                    Assert.IsFalse(sentTypes.Contains(PacketType.AircraftChanged),
                        "Respawned already notifies every peer; dead AircraftChanged (0x34) must not be emitted.");
                }
            }
        }

        [Test]
        public void RespawnRequestArrivingInHostingLobby_IsDeniedAndNeverBroadcastsRespawned()
        {
            var hostSentTypes = new List<PacketType>();
            var harness = new FakeNetworkHarness(new PacketChaosSettings
            {
                DecidePacket = packet =>
                {
                    if (packet.SourcePeerId == 1 && packet.Data != null)
                    {
                        byte[] data = packet.Data;
                        if (data.Length > 5 && data[0] == 0xFE) data = data.Skip(5).ToArray();
                        if (data.Length > 0) hostSentTypes.Add((PacketType)data[0]);
                    }
                    return null;
                }
            });
            using (var host = new ConnectionManager(harness.CreateHost(1)))
            using (var client = new ConnectionManager(harness.CreateClient(2)))
            {
                host.HostSession("LobbyGuard", 7999);
                client.JoinSession("fake", 7999);
                for (int i = 0; i < 5; i++) { harness.AdvanceFrame(.02); host.Update(.02f); client.Update(.02f); }
                Assert.IsTrue(client.TryCompleteLobbyWelcome(1, 2, host.Session.SessionId));

                var session = host.Session;
                session.SessionId = 51; session.MatchId = 3;
                var pilot = session.GetPlayer(2) ?? session.AddPlayer(2, "Client");
                session.ApplyHostLife(2, 1);
                session.EndPlayerLife(2); // Still awaiting respawn while host has already returned to HostingLobby!
                Assert.AreEqual(GameState.HostingLobby, session.StateMachine.CurrentState);

                var origin = new FloatingOriginService();
                var spawner = new AircraftSpawner(origin);
                using (var remotes = new RemoteAircraftManager(session, spawner, origin))
                using (var respawn = new RespawnManager(session, host, host.Router, remotes))
                {
                    hostSentTypes.Clear();
                    host.Router.Route(2, Request(session: 51, life: 1));
                    for (int i = 0; i < 5; i++) { harness.AdvanceFrame(.02); host.Update(.02f); client.Update(.02f); }
                    Assert.AreEqual(1u, pilot.LifeId, "Delayed respawn request in HostingLobby must not mint a new life");
                    Assert.IsFalse(hostSentTypes.Contains(PacketType.Respawned),
                        "Host in HostingLobby must never broadcast Respawned");
                    Assert.IsTrue(hostSentTypes.Contains(PacketType.RespawnDenied),
                        "Host in HostingLobby should cleanly send RespawnDenied");
                }
            }
        }
    }
}
