using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.Serialization;
using System.Threading;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class WorldReturningPoseAdmissionTests
    {
        private static TransportConfig Config() => new TransportConfig {
            MaxConnections = 1, KeepaliveInterval = .1f, EndpointRefreshInterval = 0,
            TimeoutSeconds = 10, ReconnectGraceSeconds = 30 };

        private sealed class Client : IDisposable
        {
            internal readonly ConnectionManager Connection;
            internal LobbyManager Lobby;
            internal bool Pump = true;
            internal Client(string recovery)
            {
                var config = Config();
                Connection = new ConnectionManager(new DirectUdpTransport(config), config);
                Connection.ConfigureRecoveryStore(recovery);
                Connection.OnSessionCreated += s => {
                    Lobby = new LobbyManager(s, Connection, Connection.Router);
                    Lobby.AcceptJoinBaseline = _ => { };
                    Lobby.JoinBaselineApplied = () => true;
                    Lobby.OnAllPlayersLoaded += () => s.StateMachine.TryTransition(GameState.InGame);
                };
            }
            public void Dispose() { Lobby?.Dispose(); Connection.Dispose(); }
        }

        private static void SetAdapterField(NativeWorldReplication adapter, string name, object value)
            => typeof(NativeWorldReplication).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic).SetValue(adapter, value);

        private static void SendPose(Client client, WorldScope scope, uint inputSequence, uint sourceSequence,
            float processClock, double x, double hostTime)
        {
            client.Connection.SendUnreliable(1, WorldCodec.Input(new WorldInput {
                Scope = scope, Life = 9, LoadoutEpoch = 4, Kind = WorldInputKind.AircraftPose,
                Sequence = inputSequence, HostTime = hostTime,
                Payload = AmmoBeltAircraftRequest.Serialize(new AircraftStatePacket {
                    PlayerId = 2, SequenceNumber = sourceSequence, Timestamp = processClock,
                    PosX = x, PosY = 500, RotW = 1 }, "") }));
        }

        [Test]
        public void VerifiedFreshProcessAdmissionResetsInputAndAdoptsPose_RetiredConnectionCannotMoveIt()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("ReturningPoseAdmission"));
            var recovery = Path.Combine(Path.GetTempPath(), "tcamp-pose-admission-" + Guid.NewGuid().ToString("N"));
            var clock = Stopwatch.StartNew();
            LobbyManager.TimeProvider = () => (float)clock.Elapsed.TotalSeconds;
            var config = Config();
            try
            {
                using (var host = new ConnectionManager(new DirectUdpTransport(config), config))
                using (var old = new Client(recovery))
                using (var fresh = new Client(recovery))
                {
                    // Reload the replacement's recovery store after the first process
                    // saves its proof, as a genuinely fresh process would do at startup.
                    host.HostSession("Host", 0); host.Session.MaxPlayersTotal = 2;
                    using (var lobby = new LobbyManager(host.Session, host, host.Router))
                    {
                        Action pump = () => {
                            host.Update(.01f); lobby.Update();
                            foreach (var c in new[] { old, fresh }) if (c.Pump) {
                                c.Connection.Update(.01f); if (c.Connection.HasSession) c.Lobby.Update();
                            }
                            Thread.Sleep(5);
                        };
                        Action<Func<bool>, string> until = (done, message) => {
                            var timeout = Stopwatch.StartNew();
                            while (!done() && timeout.Elapsed.TotalSeconds < 4) pump();
                            Assert.IsTrue(done(), message);
                        };
                        var udp = (UdpClient)typeof(DirectUdpTransport).GetField("_udpClient", BindingFlags.Instance | BindingFlags.NonPublic)
                            .GetValue(host.Transport);
                        int port = ((IPEndPoint)udp.Client.LocalEndPoint).Port;
                        old.Connection.JoinSession("127.0.0.1", port);
                        until(() => old.Connection.Session?.LocalPeerId == 2, "initial private admission");
                        host.Session.MatchId = 7;
                        foreach (var phase in new[] { GameState.Loading, GameState.Spawning, GameState.InGame })
                            Assert.IsTrue(host.Session.StateMachine.TryTransition(phase));
                        var player = host.Session.GetPlayer(2);
                        player.LifeId = 9; player.IsAlive = true; player.LoadoutEpoch = 4;
                        player.ParticipatedMatch = 7; player.AwaitingFirstAircraft = false;
                        player.SelectedAircraft = "Su-25 VVS"; player.SelectedLoadout = "Used stores";
                        player.IsModsVerified = true; player.Kills = 7; player.Deaths = 3;
                        var scope = new WorldScope(host.Session.SessionId, 7);
                        Func<double> now = () => 500 + clock.Elapsed.TotalSeconds;
                        using (var input = new WorldInputChannel(host.Session, host, scope, now))
                        using (var states = new WorldSyncChannel(host.Session, host, scope, now))
                        using (var replica = new WorldReturningMotionTests.Replica(true, host.Session))
                        {
                            var actor = states.World.Create(WorldObjectKind.Aircraft, 2, 9, "Su-25 VVS", new WorldActorState {
                                Motion = new AircraftStatePacket { PlayerId = 2, RotW = 1 }, Alive = true,
                                LoadoutEpoch = 4, Loadout = "Used stores", GunAmmo = 37, Flares = 11, Chaff = 6 }.Serialize());
                            var damage = states.World.Create(WorldObjectKind.Damage, 2, 9, "Su-25 VVS", new WorldDamageState {
                                Actor = actor.Id, Parts = new[] { new WorldDamageState.Part { Key = "Hull#0", Hp = 695 } } }.Serialize());
                            int accepted = 0, grants = 0;
                            var pendingStreams = new HashSet<(ulong Peer, uint Life)>();
                            input.Command += (peer, command) => {
                                Assert.AreEqual(2UL, peer); accepted++;
                                var state = WorldActorState.Deserialize(states.World.Objects[actor.Id].Payload);
                                Assert.IsTrue(AmmoBeltAircraftRequest.TryDeserialize(command.Payload, out var motion, out _));
                                bool newStream = pendingStreams.Contains((peer, command.Life));
                                if (!NativeWorldReplication.TryPrepareAircraftMotion(states.World.Objects[actor.Id], command.Life, newStream, ref motion)) return;
                                state.Motion = motion;
                                var canonical = states.World.Update(actor.Id, state.Serialize());
                                pendingStreams.Remove((peer, command.Life));
                                replica.Manager.HandleWorldStatePacket(canonical, state.Motion, (float)now());
                            };
                            // Use the real joining seam without initializing native patches.
                            var adapter = (NativeWorldReplication)FormatterServices.GetUninitializedObject(typeof(NativeWorldReplication));
                            SetAdapterField(adapter, "_session", host.Session); SetAdapterField(adapter, "_states", states);
                            SetAdapterField(adapter, "_inputs", input); SetAdapterField(adapter, "_remotes", replica.Manager);
                            SetAdapterField(adapter, "_playerObjects", new Dictionary<ulong, ulong> { [2] = actor.Id });
                            SetAdapterField(adapter, "_pendingAircraftStreams", pendingStreams);
                            lobby.CaptureJoinBaseline = states.CaptureJoinBaseline;
                            lobby.ResetReturningInput = peer => { grants++; adapter.ResetReturningInput(peer); };

                            SendPose(old, scope, 900000, 900000, 7200, 100, now());
                            until(() => accepted == 1, "old aircraft input must reach its managed native receiver");
                            Assert.AreEqual(100, replica.Peer.Buffer.GetInterpolatedState((float)now()).PosX);
                            old.Pump = false; // process crash: retain the old connection at the host
                            fresh.Connection.ConfigureRecoveryStore(recovery);
                            Assert.IsTrue(fresh.Connection.CanReconnect);
                            fresh.Connection.Reconnect();
                            until(() => fresh.Connection.Session?.LocalPeerId == 2, "replacement process must pass private returning admission");
                            Assert.IsTrue(fresh.Connection.Session.IsReturningPlayer);
                            Assert.IsTrue(player.IsJoiningMission);
                            adapter.ResetReturningInput(2);
                            Assert.IsFalse(replica.Peer.ResetMotionPending, "admission is not mission-entry permission yet");
                            SendPose(fresh, scope, 1, 0, 2, 175, now());
                            for (int i = 0; i < 15; i++) pump();
                            Assert.AreEqual(1, accepted);

                            player.IsModsVerified = true; fresh.Connection.Session.GetLocalPlayer().IsModsVerified = true;
                            lobby.PublishLobbyState();
                            until(() => fresh.Lobby.CanJoinRunningMission, "returning player can enter the existing mission");
                            fresh.Lobby.JoinRunningMission();
                            until(() => fresh.Connection.Session.StateMachine.CurrentState == GameState.Loading, "returning mission load");
                            fresh.Lobby.SendLoadingComplete(7);
                            until(() => fresh.Connection.Session.StateMachine.CurrentState == GameState.InGame, "verified baseline and entry grant");
                            Assert.AreEqual(1, grants); Assert.IsTrue(replica.Peer.ResetMotionPending);

                            // A fresh-looking high-sequence old datagram must fail at
                            // retired connection routing, rather than win on timestamp.
                            SendPose(old, scope, 900001, 900001, 7201, 999999, now());
                            SendPose(fresh, scope, 1, 0, 2, 175, now());
                            until(() => accepted >= 2, "new process low sequence must be accepted after the grant");
                            for (int i = 0; i < 15; i++) pump();
                            Assert.AreEqual(2, accepted, "the retired connection cannot inject a pose");
                            Assert.AreEqual(175, replica.Peer.Buffer.GetInterpolatedState((float)now() + 2).PosX, .001);
                            SendPose(fresh, scope, 2, 1, 2.1f, 205, now());
                            until(() => accepted == 3, "the returned aircraft must continue moving");
                            Assert.AreEqual(205, replica.Peer.Buffer.GetInterpolatedState((float)now() + 3).PosX, .001);
                            var restored = WorldActorState.Deserialize(states.World.Objects[actor.Id].Payload);
                            Assert.AreEqual(37, restored.GunAmmo); Assert.AreEqual(11, restored.Flares);
                            CollectionAssert.AreEqual(damage.Payload, states.World.Objects[damage.Id].Payload);
                            Assert.AreEqual(9u, player.LifeId); Assert.AreEqual(4u, player.LoadoutEpoch);
                            Assert.AreEqual(7, player.Kills); Assert.AreEqual(3, player.Deaths);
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
