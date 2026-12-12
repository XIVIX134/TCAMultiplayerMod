using System;
using System.Collections.Generic;
using System.Linq;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Api;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [TestFixture, NonParallelizable]
    public class ModApiV2Tests
    {
        private ConnectionManager _host;
        private GameSession Session => _host.Session;

        [SetUp]
        public void SetUp()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("ModApiV2"));
            TcampApi.ResetForTests();
            _host = new ConnectionManager(new FakeNetworkHarness().CreateHost(1));
        }

        [TearDown]
        public void TearDown()
        {
            TcampApi.ResetForTests();
            _host.Dispose();
        }

        private void Bind()
        {
            _host.HostSession("Host", 7995);
            Session.AddPlayer(2, "Visitor");
            TcampApi.BindSession(Session, _host, null, null, null);
        }

        private static void Fly(GameSession session, uint match = 5)
        {
            session.MatchId = match;
            foreach (var state in new[] { GameState.Loading, GameState.Spawning, GameState.InGame })
                Assert.IsTrue(session.StateMachine.TryTransition(state));
            foreach (var player in session.Players.Values)
            {
                player.LifeId = 3;
                player.LoadoutEpoch = 1;
                player.IsAlive = true;
            }
            TcampApi.Tick();
        }

        [Test]
        public void TypedValuesResetWithScopeAndReuseExistingSnapshotForLateJoin()
        {
            using var score = TcampApi.RegisterSyncedValue("example.score", 0);
            using var name = TcampApi.RegisterSyncedValue("example.name", "default", scope: SyncScope.Session);
            var changes = new List<int>();
            score.OnChanged += _ => throw new Exception("subscriber");
            score.OnChanged += changes.Add;
            Assert.IsFalse(score.TrySet(9));
            Bind();
            Assert.IsFalse(score.TrySet(9));
            Assert.IsTrue(name.TrySet("flight 1"));
            Fly(Session);
            Assert.IsTrue(score.TrySet(10));
            Assert.IsTrue(score.TrySet(10));
            Assert.IsFalse(TcampApi.HostSetMatchProperty("tc.1.example.score", "override"));
            Assert.IsFalse(name.TrySet(new string('界', 200)));
            var snapshot = TcampApi.Properties.SerializeSnapshotLocked(Session.SessionId);
            using var client = new GameSession(false) { SessionId = Session.SessionId, LocalPeerId = 2 };
            client.StateMachine.TryTransition(GameState.ClientLobby);
            client.AddPlayer(2, "Visitor");
            TcampApi.BindSession(client, _host, null, null, null);
            TcampApi.Properties.HandlePacketRaw(1, snapshot);
            Assert.AreEqual("flight 1", name.Value);
            Assert.AreEqual(0, score.Value);
            Fly(client);
            Assert.AreEqual(10, score.Value);
            Assert.IsFalse(score.TrySet(99));
            TcampApi.Properties.HandlePacketRaw(1, snapshot);
            client.MatchId++;
            TcampApi.Tick();
            Assert.AreEqual(0, score.Value);
            Assert.AreEqual("flight 1", name.Value);
            CollectionAssert.AreEqual(new[] { 10, 0, 10, 0 }, changes);
            TcampApi.UnbindSession();
            Assert.AreEqual("default", name.Value);
        }

        [Test]
        public void OwnerValuesAreBoundToAuthenticatedPeerAndRejectOldLoadoutsBeforeTakingRevision()
        {
            using var state = TcampApi.RegisterSyncedValue("paint.index", 0, Authority.Owner, SyncScope.Loadout);
            Bind();
            Fly(Session);
            Assert.IsTrue(state.TrySet(12));
            Assert.AreEqual(12, state.Value);
            const string key = "tc.3.paint.index";
            Assert.IsTrue(TcampApi.Properties.TryGetPlayerProperty(1, key, out var oldValue));
            void Request(string value, ulong version) => TcampApi.Properties.HandlePacketRaw(2,
                ModPropertyStore.SerializeSetPlayer(Session.SessionId, 1, key, value, version));
            Request(oldValue, 1);
            Assert.AreEqual(12, state.GetForPeer(2));
            Session.GetPlayer(2).LoadoutEpoch++;
            Assert.AreEqual(0, state.GetForPeer(2));
            Request(oldValue, 400);
            Request("000000050000000300000002:Int32:77", 2);
            Assert.AreEqual(77, state.GetForPeer(2));
            Request(null, 3);
            Assert.AreEqual(77, state.GetForPeer(2));
            Assert.AreEqual(12, state.Value);
            Session.GetPlayer(1).LifeId++;
            TcampApi.Tick();
            Assert.AreEqual(0, state.Value);
        }

        [Test]
        public void TypedValuesCheckBoundsAndRemoveSubscribersOnDispose()
        {
            Bind();
            Fly(Session);
            using var value = TcampApi.RegisterSyncedValue("temp", 1.5d);
            Assert.IsFalse(value.TrySet(double.PositiveInfinity));
            Assert.IsFalse(value.TrySet(double.NaN));
            Assert.IsTrue(value.TrySet(2.25d));
            Assert.AreEqual(2.25d, value.Value);
            Assert.Throws<NotSupportedException>(() => TcampApi.RegisterSyncedValue("bad", DateTime.Now));
            Assert.Throws<ArgumentException>(() => TcampApi.RegisterSyncedValue("temp", 1));
            Assert.Throws<ArgumentException>(() => TcampApi.RegisterSyncedValue("bad", 1, Authority.Host, SyncScope.Loadout));
            value.Dispose();
            Assert.IsFalse(value.TrySet(3));
            Assert.AreEqual(0, TcampApi.GetDiagnostics().SyncedValues);
        }

        [Test]
        public void ChannelsRejectScopeDowngradesWrongLifeStaleLoadoutAndDepartedPeer()
        {
            Bind();
            Fly(Session);
            int received = 0;
            using var registration = TcampApi.RegisterChannel("test.scoped", (_, data) => received++, SyncScope.Loadout);
            using var fault = TcampApi.RegisterChannel("test.scoped", (_, data) => throw new Exception("bad"), SyncScope.Loadout);
            Assert.Throws<ArgumentException>(() => TcampApi.RegisterChannel("test.scoped", (_, data) => { }));
            Assert.IsFalse(TcampApi.Broadcast("test.scoped", null));
            Assert.IsTrue(TcampApi.SendToPeer(2, "test.scoped", new byte[] { 1 }));
            var player = Session.GetPlayer(2);
            byte[] Make(ModScopeStamp stamp)
            {
                Assert.IsTrue(ModChannelManager.TrySerializeFrame(Session.SessionId, "test.scoped", null, out var frame, stamp));
                return frame;
            }
            var valid = Make(new ModScopeStamp(SyncScope.Loadout, 5, 3, 1, 2));
            void Deliver(byte[] frame) => TcampApi.Channels.HandlePacketRaw(2, frame);
            Deliver(valid);
            Deliver(Make(default));
            Deliver(Make(new ModScopeStamp(SyncScope.Loadout, 4, 3, 1, 2)));
            Deliver(Make(new ModScopeStamp(SyncScope.Loadout, 5, 3, 1, 3)));
            player.LoadoutEpoch = 2;
            Deliver(valid);
            player.LoadoutEpoch = 1;
            player.LifeId++;
            Deliver(valid);
            player.LifeId--;
            player.IsConnected = false;
            Deliver(valid);
            player.IsConnected = true;
            Session.StateMachine.TryTransition(GameState.ReturningToLobby);
            Deliver(valid);
            Assert.AreEqual(1, received);
            var diag = TcampApi.GetDiagnostics();
            Assert.AreEqual(1, diag.MessagesDelivered);
            Assert.AreEqual(7, diag.MessagesRejected);
            Assert.AreEqual(1, diag.HandlerErrors);
        }

        [Test]
        public void LifecycleEventsDoNotRepeatOnRebuildAndRequestsCarryOriginalScope()
        {
            Bind();
            int started = 0, rearmed = 0, respawned = 0, offline = 0, online = 0, ended = 0;
            TcampApi.OnAircraftLifeStarted += p => { if (p.PeerId == 2) started++; };
            TcampApi.OnAircraftRearmed += p => { if (p.PeerId == 2) rearmed++; };
            TcampApi.OnAircraftRespawned += p => { if (p.PeerId == 2) respawned++; };
            TcampApi.OnPeerDisconnected += _ => offline++;
            TcampApi.OnPeerReconnected += _ => online++;
            TcampApi.OnMatchEnded += _ => ended++;
            Fly(Session);
            var player = Session.GetPlayer(2);
            Assert.IsTrue(TcampApi.TryGetPlayer(2, out var initial));
            TcampApi.Tick();
            var id = initial.Aircraft;
            Assert.AreEqual(TcampRequestResult.WorldUnavailable, TcampApi.HostRepairAircraft(id));
            Assert.IsFalse(TcampApi.TryGetAircraftSnapshot(2, out _));
            player.IsConnected = false;
            TcampApi.Tick();
            Assert.AreEqual(TcampRequestResult.Disconnected, TcampApi.HostRepairAircraft(id));
            player.IsConnected = true;
            TcampApi.Tick();
            player.LoadoutEpoch++;
            TcampApi.Tick();
            Assert.AreEqual(TcampRequestResult.StaleLoadout, TcampApi.HostRefillStation(id, 1, 4));
            player.IsAlive = false;
            TcampApi.Tick();
            Assert.AreEqual(TcampRequestResult.NotAlive, TcampApi.HostSetAmmo(id, 55));
            player.LifeId++;
            player.IsAlive = true;
            TcampApi.Tick();
            TcampApi.Tick();
            Assert.AreEqual(TcampRequestResult.StaleLife, TcampApi.HostApplyDamage(id, 1));
            Session.StateMachine.TryTransition(GameState.ReturningToLobby);
            TcampApi.Tick();
            Assert.AreEqual(TcampRequestResult.StaleMatch, TcampApi.HostSetAmmo(id, 55));
            TcampApi.UnbindSession();
            Assert.AreEqual((2, 1, 1, 1, 1, 1), (started, rearmed, respawned, offline, online, ended));
        }

        [Test]
        public void LoadingANewMatchDoesNotReportThePreviousLifeAsASpawn()
        {
            Bind();
            Fly(Session);
            int first = 0, respawned = 0;
            TcampApi.OnAircraftLifeStarted += _ => first++;
            TcampApi.OnAircraftRespawned += _ => respawned++;
            foreach (var state in new[] { GameState.ReturningToLobby, GameState.HostingLobby, GameState.Loading })
            {
                if (state == GameState.Loading) Session.MatchId++;
                Assert.IsTrue(Session.StateMachine.TryTransition(state));
                TcampApi.Tick();
            }
            Assert.AreEqual(0, first);
            Session.BeginPlayerLife(1);
            Session.BeginPlayerLife(2);
            Session.StateMachine.TryTransition(GameState.Spawning);
            TcampApi.Tick();
            Assert.AreEqual(2, first);
            Assert.AreEqual(0, respawned);
        }

        [Test]
        public void ImmutableAircraftSnapshotDoesNotRetainMutableWorldArrays()
        {
            var record = new WorldRecord(new WorldScope(55, 6), 7, 10, WorldObjectKind.Aircraft, 2, 9, "Test", Array.Empty<byte>());
            var state = new WorldActorState { LoadoutEpoch = 4, GunAmmo = 11, StoreReserves = new Dictionary<string, int> { ["type"] = 6 },
                Stores = new[] { new WorldStoreSlot { Station = 1, Type = "type", Count = 5 } } };
            var damage = new WorldDamageState { Actor = 7, Parts = new[] { new WorldDamageState.Part { Key = "Hull", Hp = 23 } } };
            var copy = new TcampAircraftSnapshot(record, state, damage);
            state.StoreReserves["type"] = 0;
            state.Stores[0].Count = 0;
            damage.Parts[0].Hp = 0;
            Assert.AreEqual(11, copy.GunAmmo);
            Assert.AreEqual(5, copy.Stores[0].Count);
            Assert.AreEqual(6, copy.StoreReserves["type"]);
            Assert.AreEqual(23, copy.Damage[0].HitPoints);
            Assert.Throws<NotSupportedException>(() => ((IDictionary<string, int>)copy.StoreReserves).Clear());
            damage.Actor++;
            Assert.IsFalse(new TcampAircraftSnapshot(record, state, damage).HasDamageSnapshot);
        }

        [Test]
        public void DependenciesAreValidatedAfterRegistrationAndBeforeOpeningTransport()
        {
            using var mod = TcampApi.RegisterMod("example.mode", new Version(1, 0), new ModDependency("example.lib", new Version(2, 0)));
            Assert.Throws<InvalidOperationException>(() => _host.HostSession("Host", 7995));
            Assert.IsNull(_host.Session);
            using (TcampApi.RegisterMod("example.lib", new Version(1, 9)))
            {
                StringAssert.Contains("1.9", TcampApi.GetModIssues().Single());
                Assert.Throws<InvalidOperationException>(() => _host.JoinSession("localhost", 7995));
            }
            using var library = TcampApi.RegisterMod("example.lib", new Version(2, 0));
            Assert.IsEmpty(TcampApi.GetModIssues());
            Assert.AreEqual(2, TcampApi.GetDiagnostics().RegisteredMods);
            Bind();
            Assert.Throws<InvalidOperationException>(() => TcampApi.RegisterMod("late", new Version(1, 0)));
        }

        [Test]
        public void CustomModeSharesOneLobbySelectorAndObjectivePaysOnlyOnHostCompletion()
        {
            using var other = TcampApi.RegisterGameMode("example.b", "Other");
            using var mode = TcampApi.RegisterGameMode("example.a", "Example");
            using var choice = TcampApi.RegisterLobbyChoice("example.points", "Bonus", new[] { "50", "100" });
            using var objective = TcampApi.RegisterObjective("example.progress", 3, mode);
            Bind();
            using var scores = new Game.ScoreTracker(Session, _host.Router, () => 10f, _host);
            TcampApi.BindSession(Session, _host, null, null, null, scores);
            int started = 0;
            mode.OnHostMatchStarted += _ => started++;
            objective.OnHostCompleted += peer => TcampApi.HostAwardPoints(peer, int.Parse(choice.Selected), "Goal");
            var rows = ModLobbyRegistry.GetSettingSnapshot();
            Assert.AreEqual(2, rows.Length);
            rows.Single(r => r.Id == "tcamp.rules").OnHostClick(null);
            rows.Single(r => r.Id == "example.points").OnHostClick(null);
            Assert.IsTrue(mode.IsSelected);
            Assert.AreEqual("100", choice.Selected);
            Assert.IsFalse(objective.HostAdvance(2));
            Fly(Session);
            Assert.IsFalse(other.HostSelect());
            Assert.IsFalse(choice.HostSelect(0));
            Assert.IsTrue(objective.HostAdvance(2, 2));
            Assert.IsTrue(objective.HostAdvance(2, int.MaxValue));
            Assert.IsFalse(objective.HostAdvance(2));
            Assert.AreEqual(100, Session.GetPlayer(2).Points);
            Assert.AreEqual(3, objective.Progress);
            Session.MatchId++;
            TcampApi.Tick();
            Assert.AreEqual(0, objective.Progress);
            Assert.AreEqual(2, started);
            Assert.AreEqual(100, Session.GetPlayer(2).Points);
        }
    }
}
