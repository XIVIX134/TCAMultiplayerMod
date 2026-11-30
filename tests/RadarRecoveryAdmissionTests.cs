using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Combat;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class RadarRecoveryAdmissionTests
    {
        private static TransportConfig Config() => new TransportConfig {
            MaxConnections = 2, KeepaliveInterval = .1f, EndpointRefreshInterval = 0,
            TimeoutSeconds = 10, ReconnectGraceSeconds = 30 };

        private sealed class Client : IDisposable
        {
            internal readonly ConnectionManager Connection;
            internal LobbyManager Lobby;
            internal WorldSyncChannel States;
            internal bool Pump = true;
            private WorldInventory _baseline;

            internal Client(string recovery = null)
            {
                var config = Config();
                Connection = new ConnectionManager(new DirectUdpTransport(config), config);
                if (recovery != null) Connection.ConfigureRecoveryStore(recovery);
                Connection.OnSessionCreated += session => {
                    Lobby = new LobbyManager(session, Connection, Connection.Router);
                    Lobby.AcceptJoinBaseline = data => {
                        _baseline = WorldCodec.ReadInventory(data);
                        Assert.IsNotNull(_baseline);
                        States?.Dispose();
                        States = new WorldSyncChannel(session, Connection, _baseline.Scope);
                        States.AcceptJoinBaseline(data);
                    };
                    // This managed test replaces only native materialization. The
                    // actual scoped baseline must arrive before Ready can be sent.
                    Lobby.JoinBaselineApplied = () => _baseline != null && _baseline.Objects.All(item =>
                        States.World.Objects.TryGetValue(item.Id, out var record)
                        && !ReplicatedWorld.Newer(item.Version, record.Version));
                    Lobby.OnAllPlayersLoaded += () => session.StateMachine.TryTransition(GameState.InGame);
                };
            }

            public void Dispose() { States?.Dispose(); Lobby?.Dispose(); Connection.Dispose(); }
        }

        private sealed class RadarEndpoint : IDisposable
        {
            private readonly FloatingOriginService _origin = new FloatingOriginService();
            private readonly AircraftSpawner _spawner;
            private readonly RemoteAircraftManager _remotes;
            internal readonly RadarSyncSystem Radar;

            internal RadarEndpoint(ConnectionManager connection, Func<ulong, uint?> stream, PacketRouter router = null)
            {
                _spawner = new AircraftSpawner(_origin);
                _remotes = new RemoteAircraftManager(connection.Session, _spawner, _origin);
                Radar = new RadarSyncSystem(connection.Session, connection, router ?? connection.Router, _remotes);
                Radar.UseWorldAuthority(stream);
            }

            public void Dispose() { Radar.Dispose(); _remotes.Dispose(); _spawner.Dispose(); _origin.Dispose(); }
        }

        private static void SetField(NativeWorldReplication adapter, string name, object value)
            => typeof(NativeWorldReplication).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(adapter, value);

        private static byte[] Frame(RadarLockPacket packet)
            => PacketSerializer.Serialize(PacketType.RadarLock, PacketSerializer.SerializeRadarLock(packet));

        private static RadarLockPacket Lock(WorldScope scope, uint sequence, uint stream = 1, bool locked = true)
        {
            var packet = RadarRecoveryTests.Lock(sequence, stream, locked);
            packet.SessionId = scope.Session; packet.MatchId = scope.Match;
            return packet;
        }

        private static WorldActorState Actor(WorldSyncChannel channel, ulong id)
            => channel.World.Objects.TryGetValue(id, out var record) ? WorldActorState.Deserialize(record.Payload) : null;

        [Test]
        public void AuthenticatedSameLifeReturnAdoptsLowRadarSequenceOnHostAndObserver_RejectsRetiredAndQueuedOldRequests()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("RadarRecoveryAdmission"));
            var recovery = Path.Combine(Path.GetTempPath(), "tcamp-radar-admission-" + Guid.NewGuid().ToString("N"));
            var clock = Stopwatch.StartNew();
            LobbyManager.TimeProvider = () => (float)clock.Elapsed.TotalSeconds;
            var config = Config();
            try
            {
                using (var host = new ConnectionManager(new DirectUdpTransport(config), config))
                using (var old = new Client(recovery))
                using (var fresh = new Client(recovery))
                using (var observer = new Client())
                {
                    host.HostSession("Host", 0); host.Session.MaxPlayersTotal = 3;
                    using (var lobby = new LobbyManager(host.Session, host, host.Router))
                    {
                        WorldSyncChannel states = null;
                        Action pump = () => {
                            host.Update(.01f); lobby.Update(); states?.Update(.01f);
                            foreach (var client in new[] { old, fresh, observer }) if (client.Pump) {
                                client.Connection.Update(.01f);
                                if (client.Connection.HasSession) client.Lobby.Update();
                            }
                            Thread.Sleep(5);
                        };
                        Action<Func<bool>, string> until = (done, message) => {
                            var timeout = Stopwatch.StartNew();
                            while (!done() && timeout.Elapsed.TotalSeconds < 5) pump();
                            Assert.IsTrue(done(), message);
                        };
                        var udp = (UdpClient)typeof(DirectUdpTransport).GetField("_udpClient", BindingFlags.Instance | BindingFlags.NonPublic)
                            .GetValue(host.Transport);
                        int port = ((IPEndPoint)udp.Client.LocalEndPoint).Port;
                        old.Connection.JoinSession("127.0.0.1", port);
                        until(() => old.Connection.Session?.LocalPeerId == 2, "initial pilot admission");
                        observer.Connection.JoinSession("127.0.0.1", port);
                        until(() => observer.Connection.Session?.LocalPeerId == 3, "third observer admission");
                        host.Session.MatchId = 7;
                        foreach (var phase in new[] { GameState.Loading, GameState.Spawning, GameState.InGame })
                            Assert.IsTrue(host.Session.StateMachine.TryTransition(phase));
                        var owner = host.Session.GetPlayer(2); var target = host.Session.GetPlayer(3);
                        owner.LifeId = 9; owner.LoadoutEpoch = 4; owner.IsAlive = true;
                        owner.ParticipatedMatch = 7; owner.AwaitingFirstAircraft = false; owner.IsModsVerified = true;
                        owner.SelectedAircraft = "Su-25 VVS"; owner.SelectedLoadout = "Used stores";
                        owner.Kills = 7; owner.Deaths = 3;
                        target.LifeId = 4; target.LoadoutEpoch = 1; target.IsAlive = true; target.ParticipatedMatch = 7;
                        var scope = new WorldScope(host.Session.SessionId, 7);
                        Func<double> now = () => 500 + clock.Elapsed.TotalSeconds;
                        observer.States = new WorldSyncChannel(observer.Connection.Session, observer.Connection, scope, now);
                        using (var input = new WorldInputChannel(host.Session, host, scope, now))
                        using (states = new WorldSyncChannel(host.Session, host, scope, now))
                        using (var replica = new WorldReturningMotionTests.Replica(true, host.Session))
                        {
                            var actor = states.World.Create(WorldObjectKind.Aircraft, 2, 9, owner.SelectedAircraft, new WorldActorState {
                                Motion = new AircraftStatePacket { PlayerId = 2, SequenceNumber = 1, Timestamp = 7200, RotW = 1 },
                                Alive = true, LoadoutEpoch = 4, Loadout = "Used stores", GunAmmo = 37, Flares = 11, Chaff = 6 }.Serialize());
                            var damage = states.World.Create(WorldObjectKind.Damage, 2, 9, owner.SelectedAircraft, new WorldDamageState {
                                Actor = actor.Id, Parts = new[] { new WorldDamageState.Part { Key = "Hull#0", Hp = 695 } } }.Serialize());
                            var pending = new HashSet<(ulong Peer, uint Life)>();
                            var adapter = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
                            SetField(adapter, "_session", host.Session); SetField(adapter, "_states", states);
                            SetField(adapter, "_inputs", input); SetField(adapter, "_remotes", replica.Manager);
                            SetField(adapter, "_playerObjects", new Dictionary<ulong, ulong> { [2] = actor.Id });
                            SetField(adapter, "_pendingAircraftStreams", pending);
                            lobby.CaptureJoinBaseline = states.CaptureJoinBaseline;
                            int grants = 0, accepted = 0, delivered = 0;
                            lobby.ResetReturningInput = peer => { grants++; adapter.ResetReturningInput(peer); };
                            input.Command += (peer, command) => {
                                var state = Actor(states, actor.Id);
                                var motion = PacketSerializer.DeserializeAircraftState(command.Payload);
                                if (!NativeWorldReplication.TryPrepareAircraftMotion(states.World.Objects[actor.Id], command.Life,
                                    pending.Contains((peer, command.Life)), ref motion)) return;
                                state.Motion = motion; states.World.Update(actor.Id, state.Serialize());
                                pending.Remove((peer, command.Life));
                            };
                            using (var hostRadar = new RadarEndpoint(host, adapter.GetAircraftInputStream, new PacketRouter()))
                            using (var observerRadar = new RadarEndpoint(observer.Connection, _ => 1))
                            {
                                // Use the production admission gate and packets. Only native
                                // Radar.LockTarget / CaptureAmmo are represented by a canonical
                                // actor update here; Unity materialization is the parent’s check.
                                host.Router.Register(PacketType.RadarLock, (peer, frame) => {
                                    delivered++;
                                    var (_, payload) = PacketSerializer.Deserialize(frame);
                                    var request = PacketSerializer.DeserializeRadarLock(payload);
                                    if (!hostRadar.Radar.TryAcceptRadarLock(peer, request)) return;
                                    accepted++;
                                    var state = Actor(states, actor.Id);
                                    state.RadarActive = request.RadarActive;
                                    state.RadarTarget = request.IsLocked ? request.TargetId : 0;
                                    states.World.Update(actor.Id, state.Serialize());
                                });
                                old.Connection.SendReliable(1, Frame(Lock(scope, 900000)));
                                until(() => accepted == 1 && Actor(observer.States, actor.Id)?.RadarTarget == 3,
                                    "old high-sequence lock is canonical on host and observer");
                                var oldCanonical = states.World.Objects[actor.Id];
                                old.Pump = false;
                                fresh.Connection.ConfigureRecoveryStore(recovery);
                                Assert.IsTrue(fresh.Connection.CanReconnect); fresh.Connection.Reconnect();
                                until(() => fresh.Connection.Session?.LocalPeerId == 2, "fresh process private returning admission");
                                Assert.IsTrue(fresh.Connection.Session.IsReturningPlayer);
                                Assert.IsTrue(owner.IsJoiningMission); Assert.IsNull(adapter.GetAircraftInputStream(2));
                                hostRadar.Radar.CleanupPeerRadar(2);
                                // The native radar is cleared by disconnect cleanup;
                                // preserve that CaptureAmmo boundary in this managed test.
                                var cleared = Actor(states, actor.Id);
                                cleared.RadarTarget = 0; cleared.RadarActive = false;
                                states.World.Update(actor.Id, cleared.Serialize());
                                adapter.ResetReturningInput(2);
                                Assert.IsFalse(pending.Contains((2UL, 9u)), "admission alone cannot start a stream");
                                int before = delivered;
                                fresh.Connection.SendReliable(1, Frame(Lock(scope, 1)));
                                until(() => delivered > before, "unready radar reaches the validated receive boundary");
                                Assert.AreEqual(1, accepted);
                                owner.IsModsVerified = true;
                                fresh.Connection.Session.GetLocalPlayer().IsModsVerified = true;
                                lobby.PublishLobbyState();
                                until(() => fresh.Lobby.CanJoinRunningMission, "returning mission is available");
                                fresh.Lobby.JoinRunningMission();
                                until(() => fresh.Connection.Session.StateMachine.CurrentState == GameState.Loading, "scoped mission load");
                                fresh.Lobby.SendLoadingComplete(7);
                                until(() => fresh.Connection.Session.StateMachine.CurrentState == GameState.InGame, "scoped baseline and verified entry");
                                Assert.AreEqual(1, grants); Assert.IsNull(adapter.GetAircraftInputStream(2));
                                host.Router.Route(2, Frame(Lock(scope, 900001)));
                                Assert.AreEqual(1, accepted, "already-queued old request is rejected while the first new pose is pending");
                                fresh.Connection.SendUnreliable(1, WorldCodec.Input(new WorldInput {
                                    Scope = scope, Life = 9, LoadoutEpoch = 4, Kind = WorldInputKind.AircraftPose,
                                    Sequence = 1, HostTime = now(), Payload = PacketSerializer.SerializeAircraftState(new AircraftStatePacket {
                                        PlayerId = 2, SequenceNumber = 0, Timestamp = 2, PosX = 175, RotW = 1 }) }));
                                until(() => adapter.GetAircraftInputStream(2) == 2 && Actor(fresh.States, actor.Id)?.Motion.SequenceNumber == 2,
                                    "first returned pose publishes the shared new stream to its owner");
                                until(() => Actor(observer.States, actor.Id)?.RadarTarget == 0,
                                    "observer drops the previous stream's lock before a fresh lock");
                                fresh.Connection.Session.RestoreAircraftOnJoin = false; // Successful native restore boundary.
                                using (var freshRadar = new RadarEndpoint(fresh.Connection, _ => Actor(fresh.States, actor.Id)?.Motion.SequenceNumber))
                                {
                                    Assert.IsTrue(freshRadar.Radar.TryCreateRadarLockPacket(3, true, true, out var freshLock));
                                    Assert.AreEqual(1u, freshLock.Sequence); Assert.AreEqual(2u, freshLock.AircraftStream);
                                    fresh.Connection.SendReliable(1, Frame(freshLock));
                                    until(() => accepted == 2 && Actor(observer.States, actor.Id)?.Motion.SequenceNumber == 2
                                        && Actor(observer.States, actor.Id)?.RadarTarget == 3
                                        && observer.States.World.Objects[actor.Id].Version == states.World.Objects[actor.Id].Version,
                                        "fresh low lock reaches host and third observer");
                                    Assert.IsTrue(freshRadar.Radar.TryCreateRadarLockPacket(0, false, true, out var unlock));
                                    fresh.Connection.SendReliable(1, Frame(unlock));
                                    until(() => accepted == 3 && Actor(observer.States, actor.Id)?.RadarTarget == 0,
                                        "fresh low unlock reaches host and observer");
                                    int deliveredBeforeRetiredRoute = delivered;
                                    old.Connection.SendReliable(1, Frame(Lock(scope, 900002)));
                                    for (int i = 0; i < 15; i++) pump();
                                    Assert.AreEqual(deliveredBeforeRetiredRoute, delivered, "old transport route is revoked");
                                    host.Router.Route(2, Frame(Lock(scope, 900003)));
                                    host.Router.Route(2, Frame(freshLock)); // Reordered fresh lock before its unlock.
                                    Assert.AreEqual(3, accepted, "neither delayed era can revive an unlocked radar");
                                    observer.Connection.Router.Route(1, WorldCodec.Record(oldCanonical));
                                    host.SendReliable(3, Frame(Lock(scope, 900004)));
                                    for (int i = 0; i < 15; i++) pump();
                                    Assert.AreEqual(0UL, Actor(states, actor.Id).RadarTarget);
                                    Assert.AreEqual(0UL, Actor(observer.States, actor.Id).RadarTarget,
                                        "old canonical versions and raw relays cannot roll the observer back");
                                }
                                Assert.AreEqual(37, Actor(states, actor.Id).GunAmmo);
                                CollectionAssert.AreEqual(damage.Payload, states.World.Objects[damage.Id].Payload);
                                Assert.AreEqual(9u, owner.LifeId); Assert.AreEqual(4u, owner.LoadoutEpoch);
                                Assert.AreEqual(7, owner.Kills); Assert.AreEqual(3, owner.Deaths);
                            }
                        }
                    }
                }
            }
            finally
            {
                LobbyManager.TimeProvider = () => 0;
                if (Directory.Exists(recovery)) Directory.Delete(recovery, true);
            }
        }
    }
}
