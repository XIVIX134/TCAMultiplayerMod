using System;
using System.Linq;
using System.IO;
using System.Threading.Tasks;
using BepInEx.Logging;
using NUnit.Framework;
using Steamworks;
using Steamworks.Data;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Tests.TestDoubles;
using TCAMultiplayer.Transport;
using ConnectionManager = TCAMultiplayer.Core.ConnectionManager;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class SteamConnectionTests
    {
        private static TransportConfig Config() => new TransportConfig { MaxConnections = 1,
            TimeoutSeconds = 10, ReconnectGraceSeconds = 30, KeepaliveInterval = 2 };
        private sealed class Rig : IDisposable
        {
            internal readonly FakeSteamHub Hub = new FakeSteamHub();
            internal readonly FakeSteamSockets HostIo, ClientIo;
            internal readonly SteamP2PTransport Host, Client;
            internal Rig()
            {
                HostIo = Hub.Create(101); ClientIo = Hub.Create(202);
                Host = new SteamP2PTransport(Config(), HostIo, () => Hub.Now);
                Client = new SteamP2PTransport(Config(), ClientIo, () => Hub.Now);
            }
            internal void Start()
            { Host.StartHost(0); Host.Update(); Client.Connect("101", 0); Pump(); Assert.IsTrue(Client.IsConnected); }
            internal void Pump(int times = 6) { for (int i = 0; i < times; i++) { Host.Update(); Client.Update(); } }
            public void Dispose() { Client.Dispose(); Host.Dispose(); }
        }

        [OneTimeSetUp]
        public void Logging()
        { if (!Log.IsInitialized) Log.Init(new ManualLogSource("SteamTests")); LobbyManager.TimeProvider = () => 0; }

        [Test]
        public void RealSessionWelcome_UsesHostAssignedIdAndOneRosterEntry()
        {
            using (var rig = new Rig())
            using (var host = new ConnectionManager(rig.Host, Config()))
            using (var client = new ConnectionManager(rig.Client, Config()))
            {
                host.HostSession("Host", 0);
                using (var hostLobby = new LobbyManager(host.Session, host, host.Router))
                {
                    host.Update(.01f);
                    client.JoinSession("101", 0);
                    using (var clientLobby = new LobbyManager(client.Session, client, client.Router))
                    {
                        for (int i = 0; i < 12; i++) { host.Update(.01f); client.Update(.01f); }
                        Assert.IsTrue(client.IsConnected);
                        Assert.AreEqual(2UL, client.Session.LocalPeerId);
                        Assert.AreEqual(2UL, rig.Client.LocalPeerId);
                        Assert.AreEqual(host.Session.SessionId, client.Session.SessionId);
                        CollectionAssert.AreEquivalent(new ulong[] { 1, 2 }, client.Session.Players.Keys);
                        Assert.AreEqual(1, rig.ClientIo.JoinCalls);
                        Assert.AreEqual(1, rig.ClientIo.ConnectCalls);
                        ulong session = client.Session.SessionId;
                        rig.Hub.Now = 2000; rig.Hub.Drop(rig.ClientIo.LatestConnection);
                        for (int i = 0; i < 12; i++) { host.Update(.01f); client.Update(.01f); }
                        Assert.IsTrue(client.HasSession);
                        Assert.AreEqual(session, client.Session.SessionId);
                        CollectionAssert.AreEquivalent(new ulong[] { 1, 2 }, client.Session.Players.Keys);
                    }
                }
            }
        }

        [Test]
        public void NetworkFailure_ReconnectsAtFullCapacityWithoutChangingPeerOrEmittingDisconnect()
        {
            using (var rig = new Rig())
            {
                int joined = 0, left = 0;
                rig.Host.OnPeerConnected += _ => joined++;
                rig.Client.OnPeerDisconnected += _ => left++;
                rig.Start();
                ulong peer = rig.Client.LocalPeerId;
                uint old = rig.ClientIo.LatestConnection;
                rig.Hub.Now = 2000; rig.Hub.Drop(old); rig.Pump();
                Assert.IsTrue(rig.Client.IsConnected);
                Assert.AreEqual(peer, rig.Client.LocalPeerId);
                Assert.AreNotEqual(old, rig.ClientIo.LatestConnection);
                Assert.AreEqual(1, joined); Assert.AreEqual(0, left);
                byte[] received = null;
                rig.Host.OnDataReceived += (_, data) => received = data;
                rig.Client.Send(1, new byte[] { 42, 99 }, false); rig.Pump();
                CollectionAssert.AreEqual(new byte[] { 42, 99 }, received);
            }
        }

        [Test]
        public void FreshProcess_AlreadyInFullSteamLobby_ReclaimsSavedPlayerBeforeTimeout()
        {
            string recovery = Path.Combine(Path.GetTempPath(), "tcamp-steam-restart-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var rig = new Rig())
                using (var host = new ConnectionManager(rig.Host, Config()))
                using (var original = new ConnectionManager(rig.Client, Config()))
                {
                    original.ConfigureRecoveryStore(recovery);
                    host.HostSession("Host", 0); host.Session.MaxPlayersTotal = 2; host.Update(.01f);
                    using (var hostLobby = new LobbyManager(host.Session, host, host.Router))
                    {
                        original.JoinSession("101", 0);
                        using (var oldLobby = new LobbyManager(original.Session, original, original.Router))
                        {
                            for (int i = 0; i < 12; i++) { host.Update(.01f); original.Update(.01f); }
                            Assert.AreEqual(2UL, original.Session.LocalPeerId);
                            var player = host.Session.GetPlayer(2); player.Kills = 4;
                            var room = rig.Hub.Rooms.Values.Single();
                            Assert.AreEqual(room.Capacity, room.Members.Count);
                            using (var transport = new SteamP2PTransport(Config(), rig.Hub.Create(202), () => rig.Hub.Now))
                            using (var fresh = new ConnectionManager(transport, Config()))
                            {
                                fresh.ConfigureRecoveryStore(recovery);
                                Assert.IsTrue(fresh.CanReconnect); fresh.Reconnect();
                                using (var freshLobby = new LobbyManager(fresh.Session, fresh, fresh.Router))
                                {
                                    for (int i = 0; i < 20; i++) { host.Update(.01f); fresh.Update(.01f); }
                                    Assert.IsTrue(fresh.HasSession, fresh.StatusMessage);
                                    Assert.AreEqual(2UL, fresh.Session.LocalPeerId);
                                    Assert.IsTrue(fresh.Session.IsReturningPlayer);
                                    Assert.AreSame(player, host.Session.GetPlayer(2)); Assert.AreEqual(4, player.Kills);
                                    Assert.AreEqual(1, host.Transport.ConnectedPeers.Count);
                                    Assert.AreNotEqual(rig.Client.LocalPeerId, transport.LocalPeerId);
                                }
                            }
                        }
                    }
                }
            }
            finally { if (Directory.Exists(recovery)) Directory.Delete(recovery, true); }
        }

        [Test]
        public void SilentNetwork_GetsGraceThenOneBoundedDisconnect()
        {
            using (var rig = new Rig())
            {
                int left = 0; rig.Client.OnPeerDisconnected += _ => left++;
                rig.Start(); rig.HostIo.FailSend = rig.ClientIo.FailSend = true;
                rig.Hub.Now = 11000; rig.Pump();
                Assert.IsTrue(rig.Client.IsConnected); Assert.AreEqual(0, left);
                StringAssert.Contains("interrupted", rig.Client.StatusMessage);
                rig.Hub.Now = 41001; rig.Pump();
                Assert.IsFalse(rig.Client.IsConnected); Assert.AreEqual(1, left);
                rig.Pump(); Assert.AreEqual(1, left);
            }
        }

        [Test]
        public void ExplicitKick_DoesNotAutomaticallyReconnect()
        {
            using (var rig = new Rig())
            {
                rig.Start(); int calls = rig.ClientIo.ConnectCalls;
                rig.Host.DisconnectPeer(rig.Client.LocalPeerId); rig.Pump();
                Assert.IsFalse(rig.Client.IsConnected);
                rig.Hub.Now = 5000; rig.Pump(); Assert.AreEqual(calls, rig.ClientIo.ConnectCalls);
            }
        }

        [Test]
        public void FailedInitialHello_IsRetriedWithoutCreatingDuplicatePlayers()
        {
            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update(); rig.ClientIo.FailSend = true;
                rig.Client.Connect("101", 0); rig.Pump(); Assert.IsFalse(rig.Client.IsConnected);
                rig.ClientIo.FailSend = false; rig.Hub.Now = 1100; rig.Pump();
                Assert.IsTrue(rig.Client.IsConnected); Assert.AreEqual(1, rig.Host.ConnectedPeers.Count);
            }
        }

        [Test]
        public void OldConnectionEvents_CannotEndOrChangeRecoveredSession()
        {
            using (var rig = new Rig())
            {
                rig.Start(); uint old = rig.ClientIo.LatestConnection;
                rig.Hub.Now = 2000; rig.Hub.Drop(old); rig.Pump();
                rig.ClientIo.Enqueue(SteamSocketEventKind.Closed, old, 101, NetConnectionEnd.App_Generic);
                rig.ClientIo.Events.Enqueue(new SteamSocketEvent { Kind = SteamSocketEventKind.Data, Connection = old,
                    SteamId = 101, Data = new byte[] { 99 } });
                int data = 0; rig.Client.OnDataReceived += (_, __) => data++;
                rig.Pump(); Assert.IsTrue(rig.Client.IsConnected); Assert.AreEqual(0, data);
            }
        }

        [Test]
        public void VersionMismatch_DoesNotJoinLobbyOrOpenConnection()
        {
            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update(); rig.Hub.Rooms.Values.Single().Version = "old";
                rig.Client.Connect("101", 0); rig.Pump();
                Assert.AreEqual(0, rig.ClientIo.JoinCalls); Assert.AreEqual(0, rig.ClientIo.ConnectCalls);
                StringAssert.Contains("same mod version", rig.Client.StatusMessage);
            }
        }

        [Test]
        public async Task CancelledLobbyCreation_IsReleasedWithoutReplacingNewLobby()
        {
            using (var rig = new Rig())
            {
                var first = new TaskCompletionSource<Lobby?>(); rig.HostIo.DelayedCreate = first;
                rig.Host.StartHost(0); rig.Host.Disconnect();
                rig.HostIo.DelayedCreate = null; rig.Host.StartHost(0); rig.Host.Update();
                var obsolete = rig.Hub.NewLobby(101, 2); first.SetResult(obsolete);
                await first.Task; await Task.Yield();
                Assert.IsTrue(rig.Host.IsConnected);
                CollectionAssert.Contains(rig.HostIo.LeftLobbies, obsolete.Id.Value);
                Assert.AreEqual(1, rig.Hub.Rooms.Values.Count(r => r.Members.Contains(101)));
            }
        }

        [Test]
        public async Task CancelledJoin_LeavesLateMembershipAndNeverConnects()
        {
            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update();
                var delayed = new TaskCompletionSource<RoomEnter>(); rig.ClientIo.DelayedJoin = delayed;
                rig.Client.Connect("101", 0); rig.Client.Update(); rig.Client.Disconnect();
                delayed.SetResult(RoomEnter.Success); await rig.ClientIo.ActiveJoin; await Task.Yield();
                rig.Pump(); Assert.IsFalse(rig.Client.IsConnected); Assert.AreEqual(0, rig.ClientIo.ConnectCalls);
                Assert.IsFalse(rig.Hub.Rooms.Values.Single().Members.Contains(202));
            }
        }

        [Test]
        public void HostLobbyFailure_EndsConnectionManagerSessionWithReason()
        {
            using (var rig = new Rig())
            using (var host = new ConnectionManager(rig.Host, Config()))
            {
                rig.HostIo.FailPublish = true;
                host.HostSession("Host", 0); host.Update(.01f);
                Assert.IsFalse(host.HasSession); StringAssert.Contains("Publication failed", host.StatusMessage);
                Assert.IsFalse(rig.Hub.Rooms.Values.Single().Members.Contains(101));
            }
        }

        [TestCase(NetConnectionEnd.Local_Rights)]
        [TestCase(NetConnectionEnd.Remote_BadProtocolVersion)]
        public void PermanentFailure_StopsRetrying(NetConnectionEnd reason)
        {
            using (var rig = new Rig())
            {
                rig.Start(); rig.Hub.Drop(rig.ClientIo.LatestConnection, reason); rig.Pump();
                Assert.IsFalse(rig.Client.IsConnected); int calls = rig.ClientIo.ConnectCalls;
                rig.Hub.Now = 5000; rig.Pump(); Assert.AreEqual(calls, rig.ClientIo.ConnectCalls);
            }
        }

        [Test]
        public void TemporaryFailureCreatingNativeConnection_IsRetriedWithinGrace()
        {
            using (var rig = new Rig())
            {
                rig.Start(); rig.ClientIo.ConnectFailures = 1;
                rig.Hub.Now = 2000; rig.Hub.Drop(rig.ClientIo.LatestConnection); rig.Pump();
                Assert.IsTrue(rig.Client.IsConnected);
                rig.Hub.Now = 3100; rig.Pump();
                byte[] data = null; rig.Host.OnDataReceived += (_, bytes) => data = bytes;
                rig.Client.Send(1, new byte[] { 100 }, false); rig.Pump();
                CollectionAssert.AreEqual(new byte[] { 100 }, data);
                Assert.AreEqual(2UL, rig.Client.LocalPeerId);
            }
        }

        [Test]
        public void SessionJoin_AllowsSteamRouteSetupAndStillHasAFiniteDeadline()
        {
            using (var rig = new Rig())
            using (var client = new ConnectionManager(rig.Client, Config()))
            {
                rig.Host.StartHost(0); rig.Host.Update(); rig.ClientIo.FailSend = true;
                client.JoinSession("101", 0);
                client.Update(16);
                Assert.IsTrue(client.HasSession, "A Steam route should not be cut off at the old 15-second join limit");
                client.Update(25);
                Assert.IsFalse(client.HasSession);
                StringAssert.Contains("timed out", client.StatusMessage);
            }
        }

        [Test]
        public void ApplicationDataBeforeWelcome_CannotCompleteAJoin()
        {
            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update(); rig.ClientIo.FailSend = true;
                rig.Client.Connect("101", 0); rig.Pump();
                int received = 0; rig.Client.OnDataReceived += (_, __) => received++;
                rig.ClientIo.Events.Enqueue(new SteamSocketEvent { Kind = SteamSocketEventKind.Data,
                    SteamId = 101, Connection = rig.ClientIo.LatestConnection, Data = new byte[] { 42 } });
                rig.Pump(); Assert.IsFalse(rig.Client.IsConnected); Assert.AreEqual(0, received);
            }
        }

        [Test]
        public void ChangedHostSession_CannotResumeTheOldWorld()
        {
            using (var rig = new Rig())
            {
                rig.Start();
                var welcome = (byte[])rig.HostIo.Sent.First(d => d.Length == 26 && d[0] == 0xFC && d[1] == 2).Clone();
                ulong nonce = BitConverter.ToUInt64(welcome, 10) ^ 128UL;
                Buffer.BlockCopy(BitConverter.GetBytes(nonce == 0 ? 1UL : nonce), 0, welcome, 10, 8);
                rig.ClientIo.Events.Enqueue(new SteamSocketEvent { Kind = SteamSocketEventKind.Data,
                    SteamId = 101, Connection = rig.ClientIo.LatestConnection, Data = welcome });
                rig.Pump(); Assert.IsFalse(rig.Client.IsConnected);
                StringAssert.Contains("host session changed", rig.Client.StatusMessage);
            }
        }

        [Test]
        public async Task CancelledJoin_CannotLeaveAReplacementTransportsSameLobby()
        {
            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update();
                var delayed = new TaskCompletionSource<RoomEnter>(); rig.ClientIo.DelayedJoin = delayed;
                rig.Client.Connect("101", 0); rig.Client.Update(); rig.Client.Disconnect();
                Task<RoomEnter> obsolete = rig.ClientIo.ActiveJoin;
                rig.ClientIo.DelayedJoin = null;
                using (var replacement = new SteamP2PTransport(Config(), rig.ClientIo, () => rig.Hub.Now))
                {
                    replacement.Connect("101", 0); replacement.Update();
                    delayed.SetResult(RoomEnter.Success); await obsolete; await Task.Yield();
                    for (int i = 0; i < 6; i++) { rig.Host.Update(); replacement.Update(); }
                    Assert.IsTrue(replacement.IsConnected);
                    Assert.IsTrue(rig.Hub.Rooms.Values.Single().Members.Contains(202));
                    Assert.IsEmpty(rig.ClientIo.LeftLobbies);
                }
            }
        }

        [Test]
        public async Task HostCreationTimeout_ReleasesALateSuccessfulLobby()
        {
            using (var rig = new Rig())
            {
                var delayed = new TaskCompletionSource<Lobby?>(); rig.HostIo.DelayedCreate = delayed;
                rig.Host.StartHost(0); rig.Hub.Now = 41001; rig.Host.Update();
                Assert.IsFalse(rig.Host.IsConnected);
                StringAssert.Contains("timed out", rig.Host.StatusMessage);
                var lobby = rig.Hub.NewLobby(101, 2); delayed.SetResult(lobby); await delayed.Task; await Task.Yield();
                CollectionAssert.Contains(rig.HostIo.LeftLobbies, lobby.Id.Value);
            }
        }

        [Test]
        public async Task FailedLobbyJoin_DoesNotStartPeerConnection()
        {
            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update();
                var delayed = new TaskCompletionSource<RoomEnter>(); rig.ClientIo.DelayedJoin = delayed;
                rig.Client.Connect("101", 0); rig.Client.Update();
                delayed.SetResult((RoomEnter)2); await rig.ClientIo.ActiveJoin;
                rig.Pump(); Assert.IsFalse(rig.Client.IsConnected); Assert.AreEqual(0, rig.ClientIo.ConnectCalls);
                StringAssert.Contains("Could not join", rig.Client.StatusMessage);
            }
        }

        [Test]
        public void FullHost_RejectsAnAdditionalPeerWhileKeepingExistingPeer()
        {
            using (var rig = new Rig())
            {
                rig.Start(); var extra = rig.Hub.Create(303);
                rig.Hub.Rooms.Values.Single().Members.Add(303);
                extra.Connect(101); rig.Host.Update();
                Assert.AreEqual(1, rig.Host.ConnectedPeers.Count);
                Assert.IsTrue(extra.Events.Any(e => e.Kind == SteamSocketEventKind.Closed));
                Assert.IsTrue(rig.Client.IsConnected);
            }
        }

        [Test]
        public void DelayedLobbyMembership_DoesNotRejectAValidJoinOrExposeGameStateEarly()
        {
            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update(); rig.HostIo.HideRemoteMembership = true;
                rig.Client.Connect("101", 0); rig.Pump();
                Assert.IsFalse(rig.Client.IsConnected); Assert.IsEmpty(rig.Host.ConnectedPeers);
                rig.HostIo.HideRemoteMembership = false; rig.Hub.Now = 1100; rig.Pump();
                Assert.IsTrue(rig.Client.IsConnected); Assert.AreEqual(1, rig.Host.ConnectedPeers.Count);
            }
        }

        [Test]
        public void LostSteamMembership_IsRejoinedDuringConnectionRecovery()
        {
            using (var rig = new Rig())
            {
                rig.Start(); rig.Hub.Rooms.Values.Single().Members.Remove(202);
                rig.Hub.Now = 2000; rig.Hub.Drop(rig.ClientIo.LatestConnection); rig.Pump();
                Assert.IsTrue(rig.Client.IsConnected); Assert.AreEqual(2UL, rig.Client.LocalPeerId);
                Assert.AreEqual(2, rig.ClientIo.JoinCalls);
                Assert.IsTrue(rig.Hub.Rooms.Values.Single().Members.Contains(202));
                byte[] received = null; rig.Host.OnDataReceived += (_, data) => received = data;
                rig.Client.Send(1, new byte[] { 42 }, false); rig.Pump();
                CollectionAssert.AreEqual(new byte[] { 42 }, received);
            }
        }

        [Test]
        public void LargeStateRecord_PreservesExistingReliableFallback()
        {
            using (var rig = new Rig())
            {
                rig.Start();
                var payload = Enumerable.Range(0, 5000).Select(i => (byte)(i % 239)).ToArray();
                byte[] received = null; rig.Host.OnDataReceived += (_, data) => received = data;
                rig.Client.Send(1, payload, false);
                Assert.IsTrue(rig.ClientIo.ReliableSends.Last());
                rig.Pump(); CollectionAssert.AreEqual(payload, received);
            }
        }

        [Test]
        public void SameSteamIdIncomingFlood_ReplacesSinglePendingSlotInsteadOfAccumulating()
        {
            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update();
                var attacker = rig.Hub.Create(303);
                uint first = attacker.Connect(101); rig.Host.Update();
                uint second = attacker.Connect(101); rig.Host.Update();
                uint third = attacker.Connect(101); rig.Host.Update();
                // Previous pending sockets from the same SteamId must be closed immediately.
                Assert.GreaterOrEqual(rig.HostIo.Closed.Count, 2);
                Assert.AreEqual(0, rig.Host.ConnectedPeers.Count);
                Assert.AreNotEqual(first, third); Assert.AreNotEqual(second, third);
            }
        }

        [Test]
        public void ZeroMaxConnections_CreatesSoloSteamLobbyAndRejectsRemotePeers()
        {
            var hub = new FakeSteamHub();
            var hostIo = hub.Create(101);
            var guestIo = hub.Create(202);
            var soloConfig = new TransportConfig { MaxConnections = 0, TimeoutSeconds = 10, ReconnectGraceSeconds = 30 };
            using (var host = new SteamP2PTransport(soloConfig, hostIo, () => hub.Now))
            {
                host.StartHost(0); host.Update();
                var room = hub.Rooms.Values.Single();
                Assert.AreEqual(1, room.Capacity, "MaxConnections=0 must create a 1-member solo Steam lobby");
                guestIo.Connect(101); host.Update();
                Assert.AreEqual(0, host.ConnectedPeers.Count);
                Assert.IsTrue(guestIo.Events.Any(e => e.Kind == SteamSocketEventKind.Closed));
                host.UpdateLobbyCapacity(4);
                Assert.AreEqual(4, room.Capacity);
            }
        }

        [Test]
        public void FriendsOnlyLobby_ReconnectViaRecoveryTicket_RejoinsUsingSavedSteamLobbyId()
        {
            string recovery = Path.Combine(Path.GetTempPath(), "tcamp-steam-friendsonly-" + Guid.NewGuid().ToString("N"));
            try
            {
                using (var rig = new Rig())
                using (var host = new ConnectionManager(rig.Host, Config()))
                using (var original = new ConnectionManager(rig.Client, Config()))
                {
                    original.ConfigureRecoveryStore(recovery);
                    host.HostSession("Host", 0); host.Update(.01f);
                    var room = rig.Hub.Rooms.Values.Single();
                    room.FriendsOnly = true; // Hidden from public FindLobby(host) search!

                    using (var hostLobby = new LobbyManager(host.Session, host, host.Router))
                    {
                        // Initial join comes from clicking the lobby or Steam invite (PrepareLobbyJoin).
                        rig.Client.PrepareLobbyJoin(room.Lobby);
                        original.JoinSession("101", 0);
                        using (var oldLobby = new LobbyManager(original.Session, original, original.Router))
                        {
                            for (int i = 0; i < 12; i++) { host.Update(.01f); original.Update(.01f); }
                            Assert.IsTrue(original.IsConnected);
                            Assert.AreEqual(room.Lobby.Id.Value, rig.Client.CurrentLobbyId);

                            // Simulate restart / reconnect into the SAME FriendsOnly lobby using only saved ticket.
                            var freshIo = rig.Hub.Create(202);
                            using (var freshTransport = new SteamP2PTransport(Config(), freshIo, () => rig.Hub.Now))
                            using (var fresh = new ConnectionManager(freshTransport, Config()))
                            {
                                fresh.ConfigureRecoveryStore(recovery);
                                Assert.IsTrue(fresh.CanReconnect);
                                fresh.Reconnect();
                                using (var freshLobby = new LobbyManager(fresh.Session, fresh, fresh.Router))
                                {
                                    for (int i = 0; i < 20; i++) { host.Update(.01f); fresh.Update(.01f); }
                                    Assert.IsTrue(fresh.HasSession, fresh.StatusMessage);
                                    Assert.IsTrue(fresh.IsConnected, fresh.StatusMessage);
                                    Assert.AreEqual(1, freshIo.FindLobbyByIdCalls);
                                    Assert.AreEqual(0, freshIo.FindLobbyCalls, "Saved FriendsOnly lobby ID must bypass public search");
                                    Assert.AreEqual(2UL, fresh.Session.LocalPeerId);
                                    Assert.IsTrue(fresh.Session.IsReturningPlayer);
                                }
                            }
                        }
                    }
                }
            }
            finally { if (Directory.Exists(recovery)) Directory.Delete(recovery, true); }
        }

        [Test]
        public void StaleSavedLobbyId_FallsBackOnceToHostLookup()
        {
            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update();
                // Prepare a stale/nonexistent LobbyId (999999) before connecting to host 101.
                rig.Client.PrepareLobbyIdJoin(999999UL);
                rig.Client.Connect("101", 0);
                rig.Pump(12);
                Assert.IsTrue(rig.Client.IsConnected, rig.Client.StatusMessage);
                Assert.AreEqual(1, rig.ClientIo.FindLobbyByIdCalls);
                Assert.AreEqual(1, rig.ClientIo.FindLobbyCalls, "Expired LobbyId should fall back to FindLobby(host)");
            }
        }

        [Test]
        public void SteamLobbyVersionBadge_HidesWireGuidAndFormatsShortVersionCleanly()
        {
            const string wire = "TCAMP/12/0.18.2.1T/798383962-4275-468c-9e49-6842a482c000";
            const string versionedWire = "TCAMP/1.0.1-T/12/0.18.2.1T/798383962-4275-468c-9e49-6842a482c000";
            Assert.AreEqual("v" + PluginMetadata.DisplayVersion,
                UI.MultiplayerMenu.FormatLobbyVersionDisplay(wire, null, matchesLocal: true));
            Assert.AreEqual("v1.0.1-T",
                UI.MultiplayerMenu.FormatLobbyVersionDisplay(versionedWire, null, matchesLocal: false));
            Assert.AreEqual("v1.0.0-T",
                UI.MultiplayerMenu.FormatLobbyVersionDisplay(wire, "1.0.0-T", matchesLocal: false));
            Assert.AreEqual("p12 (0.18.2.1T)",
                UI.MultiplayerMenu.FormatLobbyVersionDisplay(wire, null, matchesLocal: false));
            Assert.AreEqual("v0.4.1",
                UI.MultiplayerMenu.FormatLobbyVersionDisplay("0.4.1", null, matchesLocal: false));
            Assert.AreEqual("v?",
                UI.MultiplayerMenu.FormatLobbyVersionDisplay("", null, matchesLocal: false));
        }
    }
}
