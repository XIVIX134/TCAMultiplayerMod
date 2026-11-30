using System;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using NUnit.Framework;
using Steamworks;
using Steamworks.Data;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Tests.TestDoubles;
using TCAMultiplayer.Transport;
using ConnectionManager = TCAMultiplayer.Core.ConnectionManager;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class SteamCleanupTests
    {
        private static TransportConfig Config() => new TransportConfig { MaxConnections = 2, KeepaliveInterval = .1f };

        [OneTimeSetUp]
        public void Logging()
        { if (!Log.IsInitialized) Log.Init(new ManualLogSource("SteamCleanupTests")); }

        [Test]
        public void FakeIdentityThrowsLikeTheNativeBoundaryWhenSteamIsUnavailable()
        {
            var io = new FakeSteamHub().Create(90101); io.Ready = false;
            Assert.Throws<NullReferenceException>(() => { _ = io.LocalId; });
        }

        [Test]
        public void NeverStartedUnavailableTransportCanDisconnectAndDisposeRepeatedly()
        {
            var io = new FakeSteamHub().Create(90102); io.Ready = false;
            var transport = new SteamP2PTransport(Config(), io);
            try
            {
                Assert.DoesNotThrow(() => { transport.Disconnect(); transport.Disconnect(); transport.Dispose(); transport.Dispose(); });
                Assert.AreEqual(0, io.IdentityReads);
                Assert.IsFalse(transport.IsConnected);
                Assert.AreEqual(0UL, transport.LocalPeerId);
            }
            finally { io.Ready = true; transport.Dispose(); }
        }

        [Test]
        public void RealUninitializedSteamBoundaryCanDisconnectAndRejectStartsWithoutNullReferences()
        {
            // This test never initializes Steam, loads steam_api64 or launches the game.
            Assert.IsFalse(SteamClient.IsValid, "The managed test process must not initialize Steam");
            var transport = new SteamP2PTransport(Config());
            Assert.DoesNotThrow(transport.Disconnect);
            StringAssert.Contains("Steam is unavailable", Assert.Throws<InvalidOperationException>(() => transport.StartHost(0)).Message);
            StringAssert.Contains("Steam is unavailable", Assert.Throws<InvalidOperationException>(() => transport.Connect("90103", 0)).Message);
            Assert.DoesNotThrow(() => { transport.Dispose(); transport.Dispose(); });
        }

        [Test]
        public void RealUninitializedNetworkDropsHandlesAndRejectsIdentityWithoutNativeApiCalls()
        {
            Assert.IsFalse(SteamClient.IsValid);
            var network = new SteamSocketsNetwork();
            var flags = BindingFlags.Instance | BindingFlags.NonPublic;
            var client = typeof(SteamSocketsNetwork).GetField("_client", flags);
            var listener = typeof(SteamSocketsNetwork).GetField("_listener", flags);
            client.SetValue(network, new Steamworks.ConnectionManager { Connection = (Connection)77u });
            Assert.DoesNotThrow(() => network.Close(77, "Steam shutdown"));
            Assert.IsNull(client.GetValue(network));
            client.SetValue(network, new Steamworks.ConnectionManager { Connection = (Connection)78u });
            listener.SetValue(network, new SocketManager());
            Assert.DoesNotThrow(() => { network.Stop(); network.Stop(); network.LeaveLobby(default); });
            Assert.IsNull(client.GetValue(network)); Assert.IsNull(listener.GetValue(network));
            StringAssert.Contains("Steam is unavailable", Assert.Throws<InvalidOperationException>(() => { _ = network.LocalId; }).Message);
            Assert.IsFalse(network.TryRead(out _));
        }

        [TestCase(true), TestCase(false)]
        public void UnavailableStartChecksReadinessBeforeIdentity(bool host)
        {
            var io = new FakeSteamHub().Create(90104); io.Ready = false;
            var transport = new SteamP2PTransport(Config(), io);
            try
            {
                var error = Assert.Throws<InvalidOperationException>(() => { if (host) transport.StartHost(0); else transport.Connect("90105", 0); });
                StringAssert.Contains("Steam is unavailable", error.Message);
                Assert.AreEqual(0, io.IdentityReads);
                Assert.AreEqual(0, io.ListenCalls);
                Assert.DoesNotThrow(transport.Disconnect);
            }
            finally { io.Ready = true; transport.Dispose(); }
        }

        [TestCase(true), TestCase(false)]
        public void IdentityFailureBeforeStartStillAllowsCleanup(bool host)
        {
            var io = new FakeSteamHub().Create(90106); io.ThrowIdentityWhileReady = true;
            var transport = new SteamP2PTransport(Config(), io);
            try
            {
                StringAssert.Contains("Steam identity failed", Assert.Throws<InvalidOperationException>(() => {
                    if (host) transport.StartHost(0); else transport.Connect("90107", 0);
                }).Message);
                io.Ready = false;
                Assert.DoesNotThrow(() => { transport.Disconnect(); transport.Dispose(); });
                Assert.AreEqual(0, io.UnavailableIdentityReads);
            }
            finally { io.Ready = true; io.ThrowIdentityWhileReady = false; transport.Dispose(); }
        }

        [Test]
        public void FailedListenerLosingSteamPreservesOriginalErrorAndClearsState()
        {
            var io = new FakeSteamHub().Create(90108); io.FailListen = io.LoseReadyOnListenFailure = true;
            var transport = new SteamP2PTransport(Config(), io);
            try
            {
                StringAssert.Contains("Steam listener failed", Assert.Throws<InvalidOperationException>(() => transport.StartHost(0)).Message);
                Assert.IsFalse(transport.IsConnected);
                Assert.AreEqual(0UL, transport.LocalPeerId);
                Assert.AreEqual(0, io.UnavailableIdentityReads);
                Assert.DoesNotThrow(transport.Dispose);
            }
            finally { io.Ready = true; transport.Dispose(); }
        }

        [Test]
        public void ActiveOwnedLobbyLosingSteamClearsOwnershipWithoutReadingIdentity()
        {
            var hub = new FakeSteamHub(); var io = hub.Create(90109);
            var transport = new SteamP2PTransport(Config(), io);
            transport.StartHost(0); transport.Update();
            var lobby = hub.Rooms.Values.Single().Lobby;
            int reads = io.IdentityReads;
            try
            {
                io.Ready = false;
                Assert.DoesNotThrow(() => { transport.Disconnect(); transport.Dispose(); transport.Dispose(); });
                Assert.AreEqual(reads, io.IdentityReads);
                Assert.IsFalse(transport.IsConnected); Assert.IsEmpty(transport.ConnectedPeers);
                Assert.IsEmpty(io.LeftLobbies, "No native LeaveLobby is possible after Steam shuts down");

                // A later cancelled create for this account/lobby must not find a leaked owner.
                var successorIo = hub.Create(90109);
                var pending = new TaskCompletionSource<Lobby?>(); successorIo.DelayedCreate = pending;
                using (var successor = new SteamP2PTransport(Config(), successorIo))
                { successor.StartHost(0); successor.Disconnect(); pending.SetResult(lobby); }
                CollectionAssert.AreEqual(new[] { lobby.Id.Value }, successorIo.LeftLobbies);
            }
            finally { io.Ready = true; transport.Dispose(); }
        }

        [Test]
        public void PollingAfterSteamShutdownEndsSessionAndAllowsRepeatedCleanup()
        {
            var io = new FakeSteamHub().Create(90110);
            var transport = new SteamP2PTransport(Config(), io);
            try
            {
                transport.StartHost(0); transport.Update(); io.Ready = false;
                Assert.DoesNotThrow(transport.Update);
                Assert.IsFalse(transport.IsConnected);
                StringAssert.Contains("unavailable", transport.StatusMessage);
                Assert.AreEqual(0, io.UnavailableIdentityReads);
                Assert.DoesNotThrow(transport.Dispose);
            }
            finally { io.Ready = true; transport.Dispose(); }
        }

        [TestCase(true), TestCase(false)]
        public void LateCreateOrJoinAfterSteamLossDoesNotReadIdentityOrConnect(bool create)
        {
            var hub = new FakeSteamHub(); var io = hub.Create(90111);
            var lobby = hub.NewLobby(90112, 3); hub.Rooms[lobby.Id.Value].Version = PluginMetadata.NetworkVersion;
            var creation = new TaskCompletionSource<Lobby?>(); var joining = new TaskCompletionSource<RoomEnter>();
            io.DelayedCreate = creation; io.DelayedJoin = joining;
            var transport = new SteamP2PTransport(Config(), io);
            try
            {
                if (create) transport.StartHost(0);
                else { transport.Connect("90112", 0); transport.Update(); }
                transport.Disconnect(); io.Ready = false;
                int reads = io.IdentityReads;
                if (create) creation.SetResult(lobby); else joining.SetResult(RoomEnter.Success);
                Assert.AreEqual(reads, io.IdentityReads);
                Assert.IsEmpty(io.LeftLobbies);
                Assert.AreEqual(0, io.ConnectCalls);
                Assert.DoesNotThrow(transport.Dispose);
            }
            finally { io.Ready = true; transport.Dispose(); }
        }

        [TestCase(true), TestCase(false)]
        public void CancelledCreateOrJoinLeavesLateSuccessfulMembershipWhenReady(bool create)
        {
            var hub = new FakeSteamHub(); var io = hub.Create(90119);
            var lobby = hub.NewLobby(create ? 90119UL : 90120UL, 3);
            hub.Rooms[lobby.Id.Value].Version = PluginMetadata.NetworkVersion;
            var creation = new TaskCompletionSource<Lobby?>(); var joining = new TaskCompletionSource<RoomEnter>();
            io.DelayedCreate = creation; io.DelayedJoin = joining;
            using (var transport = new SteamP2PTransport(Config(), io))
            {
                if (create) transport.StartHost(0);
                else { transport.Connect("90120", 0); transport.Update(); }
                transport.Disconnect();
                int reads = io.IdentityReads;
                if (create) creation.SetResult(lobby); else joining.SetResult(RoomEnter.Success);
                Assert.AreEqual(reads, io.IdentityReads, "Delayed cleanup must use the cancelled attempt's captured account");
                CollectionAssert.AreEqual(new[] { lobby.Id.Value }, io.LeftLobbies);
                Assert.IsFalse(hub.Rooms[lobby.Id.Value].Members.Contains(90119));
                Assert.AreEqual(0, io.ConnectCalls); Assert.IsFalse(transport.IsConnected);
            }
        }

        [Test]
        public void LateFailedCreateCannotEndReplacementSession()
        {
            var hub = new FakeSteamHub(); var io = hub.Create(90121);
            var pending = new TaskCompletionSource<Lobby?>(); io.DelayedCreate = pending;
            using (var transport = new SteamP2PTransport(Config(), io))
            {
                transport.StartHost(0); transport.Disconnect();
                io.DelayedCreate = null; transport.StartHost(0); transport.Update();
                pending.SetException(new InvalidOperationException("Cancelled old operation failed"));
                transport.Update();
                Assert.IsTrue(transport.IsConnected); Assert.IsEmpty(io.LeftLobbies);
                Assert.IsTrue(hub.Rooms.Values.Single().Members.Contains(90121));
            }
        }

        [Test]
        public void LateCancelledJoinCannotLeaveSuccessorsLobbyEvenAfterPredecessorLosesSteam()
        {
            var hub = new FakeSteamHub(); var hostIo = hub.Create(90113); var oldIo = hub.Create(90114);
            using (var host = new SteamP2PTransport(Config(), hostIo))
            using (var old = new SteamP2PTransport(Config(), oldIo))
            {
                host.StartHost(0); host.Update();
                var pending = new TaskCompletionSource<RoomEnter>(); oldIo.DelayedJoin = pending;
                old.Connect("90113", 0); old.Update(); old.Disconnect();
                var nextIo = hub.Create(90114);
                using (var successor = new SteamP2PTransport(Config(), nextIo))
                {
                    successor.Connect("90113", 0); successor.Update();
                    oldIo.Ready = false; pending.SetResult(RoomEnter.Success);
                    old.Disconnect(); old.Dispose();
                    for (int i = 0; i < 8; i++) { host.Update(); successor.Update(); }
                    Assert.IsTrue(successor.IsConnected);
                    Assert.IsTrue(hub.Rooms.Values.Single().Members.Contains(90114));
                    Assert.AreEqual(0, oldIo.UnavailableIdentityReads);
                    Assert.IsEmpty(oldIo.LeftLobbies); Assert.IsEmpty(nextIo.LeftLobbies);
                    oldIo.Ready = true;
                }
            }
        }

        [Test]
        public void LateCancelledCreateCannotLeaveSuccessorsLobby()
        {
            var hub = new FakeSteamHub(); var oldIo = hub.Create(90115);
            var pending = new TaskCompletionSource<Lobby?>(); oldIo.DelayedCreate = pending;
            using (var old = new SteamP2PTransport(Config(), oldIo))
            {
                old.StartHost(0); old.Disconnect();
                var lobby = hub.NewLobby(90115, 3);
                var nextIo = hub.Create(90115); nextIo.DelayedCreate = new TaskCompletionSource<Lobby?>(); nextIo.DelayedCreate.SetResult(lobby);
                using (var successor = new SteamP2PTransport(Config(), nextIo))
                {
                    successor.StartHost(0); successor.Update();
                    pending.SetResult(lobby); old.Disconnect(); old.Dispose();
                    Assert.IsTrue(successor.IsConnected);
                    Assert.IsTrue(hub.Rooms[lobby.Id.Value].Members.Contains(90115));
                    Assert.IsEmpty(oldIo.LeftLobbies); Assert.IsEmpty(nextIo.LeftLobbies);
                }
                CollectionAssert.AreEqual(new[] { lobby.Id.Value }, nextIo.LeftLobbies);
            }
        }

        [Test]
        public void ActivePredecessorCleanupCannotReleaseSuccessorsOwnership()
        {
            var hub = new FakeSteamHub(); var hostIo = hub.Create(90122); var oldIo = hub.Create(90123);
            using (var host = new SteamP2PTransport(Config(), hostIo))
            using (var old = new SteamP2PTransport(Config(), oldIo))
            {
                host.StartHost(0); host.Update(); old.Connect("90122", 0);
                for (int i = 0; i < 8; i++) { host.Update(); old.Update(); }
                Assert.IsTrue(old.IsConnected);
                var nextIo = hub.Create(90123);
                using (var successor = new SteamP2PTransport(Config(), nextIo))
                {
                    successor.Connect("90122", 0); successor.Update();
                    old.Disconnect(); old.Dispose();
                    for (int i = 0; i < 8; i++) { host.Update(); successor.Update(); }
                    Assert.IsTrue(successor.IsConnected);
                    Assert.IsTrue(hub.Rooms.Values.Single().Members.Contains(90123));
                    Assert.IsEmpty(oldIo.LeftLobbies); Assert.IsEmpty(nextIo.LeftLobbies);
                }
                CollectionAssert.AreEqual(new[] { hub.Rooms.Values.Single().Lobby.Id.Value }, nextIo.LeftLobbies);
            }
        }

        [Test]
        public void FailedPublicationLeavesOwnedLobbyOnceAndAllowsRetry()
        {
            var hub = new FakeSteamHub(); var io = hub.Create(90116); io.FailPublish = true;
            using (var transport = new SteamP2PTransport(Config(), io))
            {
                transport.StartHost(0); transport.Update();
                Assert.IsFalse(transport.IsConnected); Assert.AreEqual(1, io.LeftLobbies.Count);
                transport.Disconnect(); Assert.AreEqual(1, io.LeftLobbies.Count);
                io.FailPublish = false; transport.StartHost(0); transport.Update();
                Assert.IsTrue(transport.IsConnected);
            }
            Assert.AreEqual(2, io.LeftLobbies.Distinct().Count());
        }

        [TestCase(false), TestCase(true)]
        public void DefaultSteamToDirectIpUsesActualConnectionManagersAndLocalUdp(bool unavailableFake)
        {
            var hostIo = new FakeSteamHub().Create(90117); hostIo.Ready = false;
            var clientIo = new FakeSteamHub().Create(90118); clientIo.Ready = false;
            ITransport hostSteam = unavailableFake ? new SteamP2PTransport(Config(), hostIo) : new SteamP2PTransport(Config());
            ITransport clientSteam = unavailableFake ? new SteamP2PTransport(Config(), clientIo) : new SteamP2PTransport(Config());
            using (var host = new ConnectionManager(hostSteam, Config()))
            using (var client = new ConnectionManager(clientSteam, Config()))
            using (var hostUdp = new DirectUdpTransport(Config()))
            using (var clientUdp = new DirectUdpTransport(Config()))
            {
                Assert.DoesNotThrow(() => { host.SetTransport(hostUdp); client.SetTransport(clientUdp); });
                Assert.AreSame(hostUdp, host.Transport); Assert.AreSame(clientUdp, client.Transport);
                host.HostSession("Cleanup regression", 0);
                var socket = (UdpClient)typeof(DirectUdpTransport).GetField("_udpClient", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(hostUdp);
                int port = ((IPEndPoint)socket.Client.LocalEndPoint).Port;
                client.JoinSession("127.0.0.1", port);
                // Minimal welcome consumer: session admission is the real ConnectionManager logic.
                client.Router.Register(PacketType.LobbyWelcome, (from, bytes) => {
                    var packet = PacketSerializer.DeserializeLobbyWelcome(PacketSerializer.Deserialize(bytes).payload);
                    if (client.AcceptAdmissionWelcome(packet)) client.Session.LocalPeerId = packet.AssignedPeerId;
                });
                var clock = Stopwatch.StartNew();
                while (clock.ElapsedMilliseconds < 5000 && client.Session.SessionId == 0)
                { host.Update(.01f); client.Update(.01f); Thread.Sleep(5); }
                Assert.IsTrue(host.IsConnected); Assert.IsTrue(client.IsConnected);
                Assert.AreEqual(host.Session.SessionId, client.Session.SessionId); Assert.AreNotEqual(0UL, client.Session.SessionId);
                Assert.AreEqual(2UL, client.Session.LocalPeerId); Assert.IsTrue(host.Session.GetPlayer(2).IsConnected);
                Assert.AreEqual(0, hostIo.IdentityReads + clientIo.IdentityReads);
                Assert.DoesNotThrow(() => { client.Disconnect(); client.Disconnect(); host.Disconnect(); host.Disconnect(); });
                Assert.IsFalse(host.HasSession); Assert.IsFalse(client.HasSession);
            }
        }
    }
}
