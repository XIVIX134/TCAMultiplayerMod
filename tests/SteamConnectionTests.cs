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
        [Test]
        public void SteamUsesPerConnectionSettingsAndIndependentUploadWindows()
        {
            Assert.IsTrue(SteamSocketsNetwork.HasConnectionTuning, "The game wrapper must expose per-connection settings");
            var slow = new SteamTransferRate(0);
            var fast = new SteamTransferRate(0);
            for (int i = 1; i <= 10; i++)
            {
                slow.Observe(i * 200, 524288 + i * 64000L, 524288, 0, 100, 1f);
                fast.Observe(i * 200, 524288 + i * 8000000L, 524288, 0, 100, 1f);
            }
            Assert.Less(slow.BytesPerSecond, 1024 * 1024);
            Assert.Greater(fast.BytesPerSecond, 32 * 1024 * 1024);
            Assert.Greater(fast.BufferBytes, slow.BufferBytes * 8);
            Assert.LessOrEqual(fast.BufferBytes, SteamSocketsNetwork.SendBufferSizeBytes - 4 * 1024 * 1024);
        }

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
                                    using (var collector = new Compatibility.ModManifestCollector(host.Session, host, host.Router,
                                        new Compatibility.ModSyncContext { Ready = () => false }))
                                    {
                                        Assert.IsTrue(collector.CanHostSendChunk(player.PeerId),
                                            "Mod Sync must use the returning player's new Steam connection.");
                                    }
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

        [Test]
        public void PreJoinUnknownLobbyOwner_JoinsAndConnectsOnceSteamPopulatesOwner()
        {
            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update();
                var room = rig.Hub.Rooms.Values.Single();
                rig.ClientIo.HideOwnerBeforeJoin = true;
                rig.Client.PrepareLobbyJoin(room.Lobby);
                rig.Client.Connect("101", 0);
                rig.Pump(12);
                Assert.IsTrue(rig.Client.IsConnected, rig.Client.StatusMessage);
                Assert.AreEqual(1, rig.ClientIo.JoinCalls);
                Assert.AreEqual(1, rig.ClientIo.ConnectCalls);
            }
        }

        [Test]
        public void PreJoinMismatchedNonZeroLobbyOwner_RejectsWithoutJoining()
        {
            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update();
                var room = rig.Hub.Rooms.Values.Single();
                room.Owner = 303; // Non-zero owner disagrees with advertised host_steamid (101).
                rig.Client.PrepareLobbyJoin(room.Lobby);
                rig.Client.Connect("101", 0);
                rig.Pump();
                Assert.IsFalse(rig.Client.IsConnected);
                Assert.AreEqual(0, rig.ClientIo.JoinCalls);
                Assert.AreEqual(0, rig.ClientIo.ConnectCalls);
                StringAssert.Contains("lobby host changed", rig.Client.StatusMessage);
            }
        }

        [Test]
        public void PostJoinMismatchedOrZeroLobbyOwner_RejectsAndLeavesWithoutConnecting()
        {
            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update();
                var room = rig.Hub.Rooms.Values.Single();
                rig.ClientIo.ForceZeroOwner = true;
                rig.Client.PrepareLobbyJoin(room.Lobby);
                rig.Client.Connect("101", 0);
                rig.Pump();
                Assert.IsFalse(rig.Client.IsConnected);
                Assert.AreEqual(1, rig.ClientIo.JoinCalls);
                Assert.AreEqual(0, rig.ClientIo.ConnectCalls);
                CollectionAssert.Contains(rig.ClientIo.LeftLobbies, room.Lobby.Id.Value);
                StringAssert.Contains("lobby host changed", rig.Client.StatusMessage);
            }

            using (var rig = new Rig())
            {
                rig.Host.StartHost(0); rig.Host.Update();
                var room = rig.Hub.Rooms.Values.Single();
                rig.ClientIo.HideOwnerBeforeJoin = true;
                room.Owner = 303; // Hidden (0) pre-join, revealed as wrong owner after JoinLobby succeeds.
                rig.Client.PrepareLobbyJoin(room.Lobby);
                rig.Client.Connect("101", 0);
                rig.Pump();
                Assert.IsFalse(rig.Client.IsConnected);
                Assert.AreEqual(1, rig.ClientIo.JoinCalls);
                Assert.AreEqual(0, rig.ClientIo.ConnectCalls);
                CollectionAssert.Contains(rig.ClientIo.LeftLobbies, room.Lobby.Id.Value);
                StringAssert.Contains("lobby host changed", rig.Client.StatusMessage);
            }
        }

        [Test]
        public void RejectedSteamAck_RecoversOnSameConnectionWithoutRedelivering()
        {
            using (var rig = new Rig())
            {
                rig.Start();
                var sender = new Protocol.ReliabilityLayer(rig.Host, Config());
                var receiver = new Protocol.ReliabilityLayer(rig.Client, Config());
                rig.Host.OnDataReceived += sender.HandleReceived;
                rig.Client.OnDataReceived += receiver.HandleReceived;
                int received = 0;
                receiver.OnDataReady += (_, __) => received++;
                rig.ClientIo.FailSend = true;
                sender.SendReliable(rig.Client.LocalPeerId, new byte[] { 42 });
                rig.Pump();
                Assert.AreEqual(1, received);
                Assert.AreEqual(1, sender.GetTotalPendingCount());
                rig.ClientIo.FailSend = false;
                for (int i = 0; i < 65; i++)
                {
                    sender.Update(1); receiver.Update(1); rig.Pump();
                }
                Assert.AreEqual(0, sender.GetTotalPendingCount());
                Assert.AreEqual(1, received);
                Assert.LessOrEqual(sender.GetStats().ReliableRetransmitted, 1);
            }
        }

        [Test]
        public void LargeReliableChunkOverSteam_SendsAsSingleNativeReliableFrameWithoutFragmentation()
        {
            using (var rig = new Rig())
            {
                rig.Start();
                var hostRel = new Protocol.ReliabilityLayer(rig.Host, Config());
                var clientRel = new Protocol.ReliabilityLayer(rig.Client, Config());
                rig.Host.OnDataReceived += hostRel.HandleReceived;
                rig.Client.OnDataReceived += clientRel.HandleReceived;

                byte[] received = null;
                clientRel.OnDataReady += (_, data) => received = data;

                var chunk = Enumerable.Range(0, Compatibility.ModProfileManifest.ChunkBytes)
                    .Select(i => (byte)(i * 31 % 251)).ToArray();

                int sentBefore = rig.HostIo.Sent.Count;
                hostRel.SendReliable(rig.Client.LocalPeerId, chunk);
                int framesSent = rig.HostIo.Sent.Count - sentBefore;

                Assert.AreEqual(1, framesSent, "64 KiB reliable chunk on Steam must not fragment into 57 micro-datagrams");
                Assert.IsTrue(rig.HostIo.ReliableSends.Last(), "Reliable frame on Steam must use native Steam reliable lane");

                rig.Pump();
                CollectionAssert.AreEqual(chunk, received);
                Assert.AreEqual(0, hostRel.GetPendingCount(rig.Client.LocalPeerId));

                // Payloads larger than SteamP2PTransport.MaxReliableFrameBytes (e.g. a 350 KiB mod manifest)
                // must still fragment within FragmentReassembly.MaxChunkBytes and reassemble cleanly.
                byte[] largeManifest = Enumerable.Range(0, 350 * 1024).Select(i => (byte)(i * 17 % 251)).ToArray();
                received = null;
                sentBefore = rig.HostIo.Sent.Count;
                hostRel.SendReliable(rig.Client.LocalPeerId, largeManifest);
                int manifestFrames = rig.HostIo.Sent.Count - sentBefore;
                Assert.Greater(manifestFrames, 1);
                Assert.LessOrEqual(manifestFrames, 10);
                rig.Pump();
                CollectionAssert.AreEqual(largeManifest, received);
                Assert.AreEqual(0, hostRel.GetPendingCount(rig.Client.LocalPeerId));
            }
        }

        [Test]
        public void SteamModSync_MultiMegabyteAndManySmallFiles_TransfersFastWithoutFragmentationOrStall()
        {
            string root = Path.Combine(Path.GetTempPath(), "tcamp-steam-modsync-" + Guid.NewGuid().ToString("N"));
            try
            {
                string source = Path.Combine(root, "source");
                Directory.CreateDirectory(source);
                File.WriteAllText(Path.Combine(source, "Mod.json"), "{\"Name\":\"Steam Bulk Mod\",\"Description\":\"Test\"}");
                var rng = new Random(1337);
                // Mix 150 small single-chunk files (like JSON/textures) + 8 MiB across larger binary assets.
                for (int i = 0; i < 150; i++)
                {
                    var small = new byte[1024 + (i % 7) * 512];
                    rng.NextBytes(small);
                    File.WriteAllBytes(Path.Combine(source, $"small_{i:D3}.dat"), small);
                }
                for (int i = 0; i < 4; i++)
                {
                    var large = new byte[2 * 1024 * 1024];
                    rng.NextBytes(large);
                    File.WriteAllBytes(Path.Combine(source, $"asset_{i}.bin"), large);
                }

                var hostStore = new Compatibility.ModContentStore(Path.Combine(root, "host-cache"));
                var clientStore = new Compatibility.ModContentStore(Path.Combine(root, "client-cache"));
                const string gameKey = "test-game/steam-perf";
                var hostProfile = Compatibility.ModProfileManifest.Capture(gameKey, new[]
                {
                    new Compatibility.ModProfileSource { Id = "native:Steam Bulk Mod", Name = "Steam Bulk Mod", Source = "Local", Root = source }
                }, hostStore, System.Threading.CancellationToken.None);
                var emptyClientProfile = new Compatibility.ModProfileManifest { Game = gameKey };

                using (var rig = new Rig())
                using (var hostConn = new ConnectionManager(rig.Host, Config()))
                using (var clientConn = new ConnectionManager(rig.Client, Config()))
                {
                    hostConn.HostSession("Host", 0);
                    using (var hostLobby = new LobbyManager(hostConn.Session, hostConn, hostConn.Router))
                    {
                        hostConn.Update(.01f);
                        clientConn.JoinSession("101", 0);
                        using (var clientLobby = new LobbyManager(clientConn.Session, clientConn, clientConn.Router))
                        {
                            for (int i = 0; i < 15; i++) { hostConn.Update(.01f); clientConn.Update(.01f); }
                            Assert.IsTrue(clientConn.IsConnected, clientConn.StatusMessage);

                            using (var hostMod = new Compatibility.ModManifestCollector(hostConn.Session, hostConn, hostConn.Router,
                                new Compatibility.ModSyncContext { Store = hostStore, Game = gameKey, Snapshot = _ => Task.FromResult(hostProfile) }))
                            using (var clientMod = new Compatibility.ModManifestCollector(clientConn.Session, clientConn, clientConn.Router,
                                new Compatibility.ModSyncContext { Store = clientStore, Game = gameKey, Snapshot = _ => Task.FromResult(emptyClientProfile) }))
                            {
                                clientMod.SendManifest();
                                var sw = System.Diagnostics.Stopwatch.StartNew();
                                while (clientMod.CurrentReview?.CanSync != true)
                                {
                                    hostConn.Update(.016f); clientConn.Update(.016f); hostMod.Update(.016f); clientMod.Update(.016f);
                                    if (sw.ElapsedMilliseconds > 10000) Assert.Fail("Review timed out: " + clientMod.Status);
                                    System.Threading.Thread.Sleep(1);
                                }

                                int hostSendsBefore = rig.HostIo.Sent.Count;
                                int totalExpectedChunks = hostProfile.Files.Sum(f => f.Chunks.Count);
                                sw.Restart();
                                clientMod.RequestSyncFromHost();
                                while (clientMod.PreparedProfile == null)
                                {
                                    hostConn.Update(.016f); clientConn.Update(.016f); hostMod.Update(.016f); clientMod.Update(.016f);
                                    if (sw.ElapsedMilliseconds > 15000) Assert.Fail("Steam mod sync timed out: " + clientMod.Status);
                                    System.Threading.Thread.Sleep(1);
                                }
                                sw.Stop();

                                int hostDataSends = rig.HostIo.Sent.Count - hostSendsBefore;
                                Assert.AreEqual(hostProfile.TotalBytes, hostMod.ContentBytesSent);
                                Assert.AreEqual(hostProfile.TotalBytes, clientMod.ContentBytesReceived);
                                Assert.IsTrue(clientStore.VerifyProfile(hostProfile, System.Threading.CancellationToken.None));
                                // Each chunk + ACK should be ~1 frame, never 57 fragmented frames per chunk.
                                Assert.Less(hostDataSends, totalExpectedChunks * 3,
                                    $"Expected ~1 Steam reliable frame per chunk (chunks={totalExpectedChunks}, sends={hostDataSends})");
                                TestContext.WriteLine($"Transferred {hostProfile.TotalBytes / (1024.0 * 1024.0):F2} MiB ({hostProfile.Files.Count()} files, {totalExpectedChunks} chunks) in {sw.ElapsedMilliseconds} ms ({hostDataSends} host Steam sends)");
                            }
                        }
                    }
                }
            }
            finally
            {
                Compatibility.ModManifestCollector.RestartRequired = false;
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Test]
        public void SlowUplinkSteamModSync_AvoidsTcpOverTcpMeltdownAndRespectsPendingReliableBackpressure()
        {
            string root = Path.Combine(Path.GetTempPath(), "tcamp-steam-slow-" + Guid.NewGuid().ToString("N"));
            try
            {
                string source = Path.Combine(root, "source");
                Directory.CreateDirectory(source);
                File.WriteAllText(Path.Combine(source, "Mod.json"), "{\"Name\":\"Slow Uplink Mod\",\"Description\":\"Test\"}");
                var payload = new byte[3 * 1024 * 1024]; // 3 MiB = 48 x 64 KiB chunks (~10s at 300 KiB/s)
                new Random(4242).NextBytes(payload);
                File.WriteAllBytes(Path.Combine(source, "pack.bin"), payload);

                var hostStore = new Compatibility.ModContentStore(Path.Combine(root, "host-cache"));
                var clientStore = new Compatibility.ModContentStore(Path.Combine(root, "client-cache"));
                const string gameKey = "test-game/steam-slow";
                var hostProfile = Compatibility.ModProfileManifest.Capture(gameKey, new[]
                {
                    new Compatibility.ModProfileSource { Id = "native:Slow Uplink Mod", Name = "Slow Uplink Mod", Source = "Local", Root = source }
                }, hostStore, System.Threading.CancellationToken.None);
                var emptyClientProfile = new Compatibility.ModProfileManifest { Game = gameKey };

                using (var rig = new Rig())
                using (var hostConn = new ConnectionManager(rig.Host, Config()))
                using (var clientConn = new ConnectionManager(rig.Client, Config()))
                {
                    // Simulate a slow 300 KiB/s (~2.4 Mbps) home upload with 150ms RTT and 4 MiB Steam send buffer.
                    rig.HostIo.PacedBytesPerSec = 300 * 1024;
                    rig.HostIo.OneWayLatencyMs = 75;
                    rig.HostIo.SendBufferCapBytes = 4 * 1024 * 1024;
                    rig.ClientIo.PacedBytesPerSec = 300 * 1024;
                    rig.ClientIo.OneWayLatencyMs = 75;
                    rig.ClientIo.SendBufferCapBytes = 4 * 1024 * 1024;

                    hostConn.HostSession("Host", 0);
                    using (var hostLobby = new LobbyManager(hostConn.Session, hostConn, hostConn.Router))
                    {
                        hostConn.Update(.02f);
                        clientConn.JoinSession("101", 0);
                        using (var clientLobby = new LobbyManager(clientConn.Session, clientConn, clientConn.Router))
                        {
                            for (int i = 0; i < 60 && !clientConn.IsConnected; i++)
                            {
                                rig.Hub.Now += 20;
                                hostConn.Update(.02f); clientConn.Update(.02f);
                            }
                            Assert.IsTrue(clientConn.IsConnected, clientConn.StatusMessage);

                            using (var hostMod = new Compatibility.ModManifestCollector(hostConn.Session, hostConn, hostConn.Router,
                                new Compatibility.ModSyncContext { Store = hostStore, Game = gameKey, Snapshot = _ => Task.FromResult(hostProfile) }))
                            using (var clientMod = new Compatibility.ModManifestCollector(clientConn.Session, clientConn, clientConn.Router,
                                new Compatibility.ModSyncContext { Store = clientStore, Game = gameKey, Snapshot = _ => Task.FromResult(emptyClientProfile) }))
                            {
                                clientMod.SendManifest();
                                int steps = 0;
                                while (clientMod.CurrentReview?.CanSync != true && steps++ < 500)
                                {
                                    rig.Hub.Now += 20;
                                    hostConn.Update(.02f); clientConn.Update(.02f); hostMod.Update(.02f); clientMod.Update(.02f);
                                    System.Threading.Thread.Sleep(1);
                                }
                                Assert.IsTrue(clientMod.CurrentReview?.CanSync == true, "Review failed: " + clientMod.Status);

                                long simStartMs = rig.Hub.Now;
                                clientMod.RequestSyncFromHost();
                                steps = 0;
                                while (clientMod.PreparedProfile == null && steps++ < 2000)
                                {
                                    rig.Hub.Now += 20;
                                    hostConn.Update(.02f); clientConn.Update(.02f); hostMod.Update(.02f); clientMod.Update(.02f);
                                    System.Threading.Thread.Sleep(1);
                                }
                                Assert.IsNotNull(clientMod.PreparedProfile, "Slow-uplink transfer stalled: " + clientMod.Status);
                                Assert.AreEqual(0, rig.HostIo.LimitExceededDrops, "Host must never overflow Steam SendBufferSize");
                                Assert.AreEqual(0L, hostConn.GetReliabilityStats().ReliableRetransmitted,
                                    "Live Steam reliable stream must not trigger TCP-over-TCP retransmits");
                                Assert.LessOrEqual(rig.HostIo.PeakPendingReliableBytes, 2176 * 1024,
                                    "PendingReliable backpressure should keep Steam buffer lean");
                                Assert.IsTrue(clientStore.VerifyProfile(hostProfile, System.Threading.CancellationToken.None));
                                long simElapsedMs = rig.Hub.Now - simStartMs;
                                double effectiveKiBPerSec = hostProfile.TotalBytes / 1024.0 / (simElapsedMs / 1000.0);
                                TestContext.WriteLine($"Slow-uplink Steam transfer: {hostProfile.TotalBytes / (1024.0 * 1024.0):F2} MiB in {simElapsedMs}ms virtual ({effectiveKiBPerSec:F1} KiB/s on 300 KiB/s pipe), peakBuf={rig.HostIo.PeakPendingReliableBytes / 1024}KiB, retransmits=0");
                            }
                        }
                    }
                }
            }
            finally
            {
                Compatibility.ModManifestCollector.RestartRequired = false;
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Test]
        public void SteamModSync_MidTransferConnectionDrop_ResumesCleanlyViaEpochRetransmit()
        {
            string root = Path.Combine(Path.GetTempPath(), "tcamp-steam-drop-" + Guid.NewGuid().ToString("N"));
            try
            {
                string source = Path.Combine(root, "source");
                Directory.CreateDirectory(source);
                File.WriteAllText(Path.Combine(source, "Mod.json"), "{\"Name\":\"Drop Recovery Mod\",\"Description\":\"Test\"}");
                var payload = new byte[1024 * 1024]; // 1 MiB = 16 chunks
                new Random(999).NextBytes(payload);
                File.WriteAllBytes(Path.Combine(source, "pack.bin"), payload);

                var hostStore = new Compatibility.ModContentStore(Path.Combine(root, "host-cache"));
                var clientStore = new Compatibility.ModContentStore(Path.Combine(root, "client-cache"));
                const string gameKey = "test-game/steam-drop";
                var hostProfile = Compatibility.ModProfileManifest.Capture(gameKey, new[]
                {
                    new Compatibility.ModProfileSource { Id = "native:Drop Recovery Mod", Name = "Drop Recovery Mod", Source = "Local", Root = source }
                }, hostStore, System.Threading.CancellationToken.None);
                var emptyClientProfile = new Compatibility.ModProfileManifest { Game = gameKey };

                using (var rig = new Rig())
                using (var hostConn = new ConnectionManager(rig.Host, Config()))
                using (var clientConn = new ConnectionManager(rig.Client, Config()))
                {
                    rig.HostIo.PacedBytesPerSec = 512 * 1024;
                    rig.HostIo.OneWayLatencyMs = 40;
                    rig.ClientIo.PacedBytesPerSec = 512 * 1024;
                    rig.ClientIo.OneWayLatencyMs = 40;

                    hostConn.HostSession("Host", 0);
                    using (var hostLobby = new LobbyManager(hostConn.Session, hostConn, hostConn.Router))
                    {
                        hostConn.Update(.02f);
                        clientConn.JoinSession("101", 0);
                        using (var clientLobby = new LobbyManager(clientConn.Session, clientConn, clientConn.Router))
                        {
                            for (int i = 0; i < 60 && !clientConn.IsConnected; i++)
                            {
                                rig.Hub.Now += 20;
                                hostConn.Update(.02f); clientConn.Update(.02f);
                            }
                            Assert.IsTrue(clientConn.IsConnected, clientConn.StatusMessage);

                            using (var hostMod = new Compatibility.ModManifestCollector(hostConn.Session, hostConn, hostConn.Router,
                                new Compatibility.ModSyncContext { Store = hostStore, Game = gameKey, Snapshot = _ => Task.FromResult(hostProfile) }))
                            using (var clientMod = new Compatibility.ModManifestCollector(clientConn.Session, clientConn, clientConn.Router,
                                new Compatibility.ModSyncContext { Store = clientStore, Game = gameKey, Snapshot = _ => Task.FromResult(emptyClientProfile) }))
                            {
                                clientMod.SendManifest();
                                int steps = 0;
                                while (clientMod.CurrentReview?.CanSync != true && steps++ < 400)
                                {
                                    rig.Hub.Now += 20;
                                    hostConn.Update(.02f); clientConn.Update(.02f); hostMod.Update(.02f); clientMod.Update(.02f);
                                    System.Threading.Thread.Sleep(1);
                                }
                                Assert.IsTrue(clientMod.CurrentReview?.CanSync == true);

                                clientMod.RequestSyncFromHost();
                                bool dropped = false;
                                steps = 0;
                                while (clientMod.PreparedProfile == null && steps++ < 2000)
                                {
                                    rig.Hub.Now += 20;
                                    if (!dropped && clientMod.ContentBytesReceived >= 256 * 1024)
                                    {
                                        dropped = true;
                                        rig.Hub.Drop(rig.ClientIo.LatestConnection);
                                    }
                                    hostConn.Update(.02f); clientConn.Update(.02f); hostMod.Update(.02f); clientMod.Update(.02f);
                                    System.Threading.Thread.Sleep(1);
                                }
                                Assert.IsTrue(dropped, "Expected mid-transfer connection drop to occur");
                                Assert.IsNotNull(clientMod.PreparedProfile, "Transfer failed to recover after Steam reconnect: " + clientMod.Status);
                                Assert.IsTrue(clientStore.VerifyProfile(hostProfile, System.Threading.CancellationToken.None));
                            }
                        }
                    }
                }
            }
            finally
            {
                Compatibility.ModManifestCollector.RestartRequired = false;
                if (Directory.Exists(root)) Directory.Delete(root, true);
            }
        }

        [Test]
        public void ModSyncChunkCompression_ShrinksCompressibleDataAndSkipsRandomAndRejectsCorrupt()
        {
            var scope = new Compatibility.ModSyncMessage
            {
                Session = 12345,
                Client = Guid.NewGuid().ToString("N"),
                Offer = Guid.NewGuid().ToString("N"),
                Operation = Guid.NewGuid().ToString("N"),
                File = 3,
                Chunk = 7
            };

            // Compressible JSON/FBX-like asset shrinks dramatically with format=2.
            var textPayload = System.Text.Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("{\"Mesh\":\"F15C\",\"Hardpoint\":4,\"Drag\":0.0125}\n", 1400)));
            Array.Resize(ref textPayload, Compatibility.ModProfileManifest.ChunkBytes);
            byte[] compressedFrame = Compatibility.ModSyncProtocol.Chunk(scope, textPayload, allowCompress: true);
            Assert.AreEqual(2, compressedFrame[1], "Compressible chunk should use format=2");
            Assert.Less(compressedFrame.Length, textPayload.Length / 4, "Compressible chunk should shrink >4x");
            var decodedText = Compatibility.ModSyncProtocol.ReadChunk(compressedFrame);
            CollectionAssert.AreEqual(textPayload, decodedText.Data);
            Assert.AreEqual(scope.File, decodedText.Scope.File);
            Assert.AreEqual(scope.Chunk, decodedText.Scope.Chunk);

            // Random incompressible data stays format=1 without bloating.
            var randomPayload = new byte[Compatibility.ModProfileManifest.ChunkBytes];
            new Random(777).NextBytes(randomPayload);
            byte[] rawFrame = Compatibility.ModSyncProtocol.Chunk(scope, randomPayload, allowCompress: true);
            Assert.AreEqual(1, rawFrame[1], "Incompressible chunk must stay raw format=1");
            var decodedRaw = Compatibility.ModSyncProtocol.ReadChunk(rawFrame);
            CollectionAssert.AreEqual(randomPayload, decodedRaw.Data);

            // Corrupt compressed payload must throw InvalidDataException.
            byte[] corrupt = (byte[])compressedFrame.Clone();
            corrupt[corrupt.Length - 3] ^= 0xFF;
            Assert.Throws<InvalidDataException>(() => Compatibility.ModSyncProtocol.ReadChunk(corrupt));
        }

        [Test]
        public void SteamAdaptiveSendRate_RampsUpOnFastLinkAndBacksOffOnSlowLinkEvenWithoutQualityMetrics()
        {
            // Fast 20 MiB/s link with Valve's initial unknown quality (-1 / -1):
            // adaptive controller must climb well above the 4 MiB/s initial rate and lock near ceiling.
            using (var fastRig = new Rig())
            {
                fastRig.HostIo.PacedBytesPerSec = 20 * 1024 * 1024;
                fastRig.HostIo.RespectSendRateCap = true;
                fastRig.HostIo.LastUpdatedSendRate = SteamSocketsNetwork.SendRateInitialBytesPerSec;
                fastRig.HostIo.OneWayLatencyMs = 5;
                fastRig.Host.StartHost(0); fastRig.Host.Update();
                fastRig.Client.Connect("101", 0);
                for (int i = 0; i < 40 && !fastRig.Client.IsConnected; i++)
                {
                    fastRig.Hub.Now += 10;
                    fastRig.Host.Update(); fastRig.Client.Update();
                }
                Assert.IsTrue(fastRig.Client.IsConnected, fastRig.Client.StatusMessage);

                var frame = new byte[64 * 1024];
                var reliable = (IReliableFrameTransport)fastRig.Host;
                for (int step = 0; step < 300; step++) // 6 seconds simulated at 20ms steps
                {
                    fastRig.Hub.Now += 20;
                    while (reliable.GetPendingReliableBytes(2UL) < reliable.ReliableBufferBytes(2UL))
                        if (!reliable.TrySendReliableFrame(2UL, frame)) break;
                    fastRig.Host.Update();
                    fastRig.Client.Update();
                }
                Assert.Greater(fastRig.Host.AdaptiveSendRate(2UL), 12 * 1024 * 1024,
                    "Expected fast-link rate to climb well above 4 MiB/s initial rate");
                Assert.LessOrEqual(fastRig.Host.AdaptiveSendRate(2UL), 26 * 1024 * 1024,
                    "Expected rate controller to stabilize near the 20 MiB/s physical ceiling");
            }

            // Slow 500 KiB/s home uplink with unknown quality (-1 / -1):
            // controller must rapidly back off below 1 MiB/s instead of overdriving at 4 MiB/s.
            using (var slowRig = new Rig())
            {
                slowRig.HostIo.PacedBytesPerSec = 500 * 1024;
                slowRig.HostIo.RespectSendRateCap = true;
                slowRig.HostIo.LastUpdatedSendRate = SteamSocketsNetwork.SendRateInitialBytesPerSec;
                slowRig.HostIo.OneWayLatencyMs = 30;
                slowRig.Host.StartHost(0); slowRig.Host.Update();
                slowRig.Client.Connect("101", 0);
                for (int i = 0; i < 60 && !slowRig.Client.IsConnected; i++)
                {
                    slowRig.Hub.Now += 20;
                    slowRig.Host.Update(); slowRig.Client.Update();
                }
                Assert.IsTrue(slowRig.Client.IsConnected, slowRig.Client.StatusMessage);

                var frame = new byte[64 * 1024];
                var reliable = (IReliableFrameTransport)slowRig.Host;
                for (int step = 0; step < 120; step++) // 2.4 seconds simulated
                {
                    slowRig.Hub.Now += 20;
                    while (reliable.GetPendingReliableBytes(2UL) < reliable.ReliableBufferBytes(2UL))
                        if (!reliable.TrySendReliableFrame(2UL, frame)) break;
                    slowRig.Host.Update();
                    slowRig.Client.Update();
                }
                Assert.Less(slowRig.Host.AdaptiveSendRate(2UL), 900 * 1024,
                    "Expected slow-uplink rate to clamp down near 500 KiB/s");
                Assert.GreaterOrEqual(slowRig.Host.AdaptiveSendRate(2UL), SteamSocketsNetwork.SendRateMinFloorBytesPerSec);
            }
        }
    }
}
