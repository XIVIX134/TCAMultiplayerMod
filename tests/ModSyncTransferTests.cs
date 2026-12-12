using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Api;
using TCAMultiplayer.Compatibility;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Transport;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMP.Tests
{
    [TestFixture, NonParallelizable]
    public class ModSyncTransferTests
    {
        private string _root;
        private const string Game = ModContentStoreTests.Game;
        private ModContentStore _hostStore, _clientStore;
        private ModProfileManifest _hostProfile, _clientProfile;
        private FakeNetworkHarness _network;
        private ConnectionManager _hostConnection, _clientConnection;
        private GameSession _hostSession, _clientSession;
        private ModManifestCollector _host, _client;
        private bool _unchanged = true;
        private string _source;
        private Action _extraTick;
        [SetUp] public void Setup()
        {
            _unchanged = true;
            _extraTick = null;
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("ProfileTransferTests"));
            _root = Path.Combine(Path.GetTempPath(), "TCAMP-Transfer-" + Guid.NewGuid().ToString("N"));
            _source = Path.Combine(_root, "source"); Directory.CreateDirectory(_source);
            File.WriteAllText(Path.Combine(_source, "Mod.json"), "{\"Name\":\"Host Mod\",\"Description\":\"Test\"}");
            File.WriteAllBytes(Path.Combine(_source, "content.bin"), ModContentStoreTests.Data(8 * ModProfileManifest.ChunkBytes + 13));
            _hostStore = new ModContentStore(Path.Combine(_root, "host-cache")); _clientStore = new ModContentStore(Path.Combine(_root, "client-cache"));
            _hostProfile = Capture(); _clientProfile = new ModProfileManifest { Game = Game }; Start();
        }
        private ModProfileManifest Capture() => ModProfileManifest.Capture(Game, new[] {
            new ModProfileSource { Id = "native:Host Mod", Name = "Host Mod", Source = "Test host", Root = _source } }, _hostStore, CancellationToken.None);
        private void Start(PacketChaosSettings chaos = null)
        {
            _network = new FakeNetworkHarness(chaos); var hostTransport = _network.CreateHost(); var clientTransport = _network.CreateClient(2);
            var config = new TransportConfig { ModVersion = PluginMetadata.NetworkVersion };
            _hostConnection = new ConnectionManager(hostTransport, config); _clientConnection = new ConnectionManager(clientTransport, config);
            _network.Connect(hostTransport, clientTransport);
            _hostSession = new GameSession(true) { LocalPeerId = 1 }; _hostSession.AddPlayer(1, "Host"); _hostSession.AddPlayer(2, "Client");
            _clientSession = new GameSession(false) { LocalPeerId = 2, SessionId = _hostSession.SessionId }; _clientSession.AddPlayer(2, "Client");
            _host = new ModManifestCollector(_hostSession, _hostConnection, _hostConnection.Router, new ModSyncContext {
                Store = _hostStore, Game = Game, Snapshot = _ => Task.FromResult(_hostProfile), Unchanged = () => _unchanged });
            _client = new ModManifestCollector(_clientSession, _clientConnection, _clientConnection.Router, new ModSyncContext {
                Store = _clientStore, Game = Game, Snapshot = _ => Task.FromResult(_clientProfile) });
            _client.SendManifest();
        }
        private void Stop()
        { _client?.Dispose(); _host?.Dispose(); _clientConnection?.Dispose(); _hostConnection?.Dispose(); _hostSession?.Dispose(); _clientSession?.Dispose(); Thread.Sleep(30); }
        [TearDown] public void Cleanup()
        { Stop(); ModManifestCollector.RestartRequired = false; if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        private void PumpUntil(Func<bool> ready, int milliseconds = 10000)
        {
            var timer = System.Diagnostics.Stopwatch.StartNew();
            while (!ready())
            {
                _network.AdvanceFrame(.02); _network.UpdateAll(); _hostConnection.Update(.02f); _clientConnection.Update(.02f); _host.Update(.02f); _client.Update(.02f);
                _extraTick?.Invoke();
                if (timer.ElapsedMilliseconds > milliseconds) Assert.Fail("Mod sync did not complete: host=" + _host.Status + "; client=" + _client.Status);
                Thread.Sleep(1);
            }
        }
        private void Prepare()
        {
            PumpUntil(() => _client.CurrentReview?.CanSync == true);
            _client.RequestSyncFromHost(); PumpUntil(() => _client.PreparedProfile != null);
        }

        [Test] public void WindowGrowsWithAcknowledgementsAndContractsWhenLatencyOrStallsRise()
        {
            var window = new ModTransferWindow();
            window.Observe(0, 50, 0);
            window.EndFrame(196);
            window.Observe(10, 55, .1f);
            int fast = window.DatagramLimit;
            Assert.Greater(fast, 196);
            window.EndFrame(300);
            window.Observe(290, 150, .2f);
            Assert.AreEqual(fast / 2, window.DatagramLimit);
            window.EndFrame(290);
            window.Observe(290, 50, 1f);
            Assert.Less(window.DatagramLimit, fast / 2);
            Assert.Less(ModTransferWindow.RequestCount(true, 300000, 50),
                ModTransferWindow.RequestCount(true, 50000000, 50));
            Assert.Less(ModTransferWindow.RequestCount(false, 50000000, 500), 32);
        }

        [Test] public void ProgressIsMainThreadDeliveredAndTracksVerifiedWorkIncludingCacheHits()
        {
            TcampApi.ResetForTests();
            try
            {
                var events = new List<ModTransferProgress>();
                TcampApi.OnModTransferChanged += _ => throw new InvalidOperationException("subscriber");
                TcampApi.OnModTransferChanged += events.Add;
                TcampApi.BindSession(_clientSession, _clientConnection, null, null, null, modSync: _client);
                _extraTick = TcampApi.Tick;
                Prepare();
                Assert.AreEqual(ModTransferStage.Checking, events.First().Stage);
                Assert.IsTrue(events.Any(p => p.Stage == ModTransferStage.Downloading));
                Assert.AreEqual(ModTransferStage.Verifying, events[events.Count - 2].Stage);
                var final = events.Last();
                Assert.AreEqual(ModTransferStage.Prepared, final.Stage);
                Assert.AreEqual(_hostProfile.TotalBytes, final.CompletedBytes);
                Assert.AreEqual(_hostProfile.TotalBytes, final.TotalBytes);
                Assert.Greater(final.EncodedBytes, 0);
                Assert.LessOrEqual(final.EncodedBytes, final.TotalBytes);
                Assert.IsNull(final.SecondsRemaining);
                Assert.AreEqual(2, new ModTransferProgress(ModTransferStage.Downloading, 100, 300, 90, 100).SecondsRemaining);
                TcampApi.UnbindSession();
                Assert.AreEqual(ModTransferStage.Idle, TcampApi.ModTransfer.Stage);
            }
            finally { _extraTick = null; TcampApi.ResetForTests(); }
        }

        [Test] public void ApprovedTransferPreparesOnlyManagedFilesAndDoesNotMarkDownloadedContentReady()
        {
            Prepare(); Assert.IsTrue(_clientStore.VerifyProfile(_hostProfile, CancellationToken.None));
            Assert.AreEqual(_hostProfile.TotalBytes, _host.ContentBytesSent);
            Assert.IsFalse(_clientSession.GetLocalPlayer().IsModsVerified);
            Assert.IsFalse(_hostSession.GetPlayer(2).IsModsVerified);
            Assert.IsTrue(ModManifestCollector.RestartRequired);
        }
        [Test] public void RejoinAfterRestartAndAnotherServerReuseTheSameContentWithoutResending()
        {
            Prepare(); Stop(); ModManifestCollector.RestartRequired = false;
            _clientStore = new ModContentStore(_clientStore.Root); Start(); Prepare();
            Assert.AreEqual(0, _host.ContentBytesSent); Assert.AreEqual(0, _client.ContentBytesReceived);
            Assert.AreEqual(0, _client.Progress.EncodedBytes);
            Assert.AreEqual(0, _client.Progress.TotalBytes);
            Stop(); ModManifestCollector.RestartRequired = false; _clientProfile = _hostProfile; Start();
            PumpUntil(() => _clientSession.GetLocalPlayer().IsModsVerified);
            Assert.AreEqual(0, _host.ContentBytesSent); Assert.IsNull(_client.PreparedProfile);
        }
        [Test] public void OneChangedFileDownloadsOnlyThatFile()
        {
            Prepare(); Stop(); ModManifestCollector.RestartRequired = false;
            byte[] changed = ModContentStoreTests.Data(73); File.WriteAllBytes(Path.Combine(_source, "content.bin"), changed);
            _hostProfile = Capture(); Start(); Prepare(); Assert.AreEqual(changed.Length, _host.ContentBytesSent);
        }
        [Test] public void CancellationAndReconnectionResumeVerifiedProgress()
        {
            PumpUntil(() => _client.CurrentReview?.CanSync == true); _client.RequestSyncFromHost();
            PumpUntil(() => _client.ContentBytesReceived >= ModProfileManifest.ChunkBytes * 2);
            _client.CancelSync();
            Assert.AreEqual(ModTransferStage.Cancelled, _client.Progress.Stage);
            Stop(); ModManifestCollector.RestartRequired = false;
            Thread.Sleep(30); Start(); Prepare(); Assert.Less(_host.ContentBytesSent, _hostProfile.TotalBytes);
        }
        [Test] public void DelayedBeginsCannotReviveCancelledOrReplaceCurrentBatchedTransfer()
        {
            var begins = new List<byte[]>();
            int longestBatch = 0;
            _hostConnection.Router.Register(PacketType.ModSyncRequest, (_, data) =>
            {
                var message = ModSyncProtocol.Decode(data);
                if (message.Kind == "begin") begins.Add(data);
                if (message.Kind == "range") longestBatch = Math.Max(longestBatch, message.Count);
            });
            PumpUntil(() => _client.CurrentReview?.CanSync == true);
            _client.RequestSyncFromHost();
            PumpUntil(() => begins.Count > 0);
            _client.CancelSync();
            PumpUntil(() => !_hostSession.GetPlayer(2).IsModSyncing);
            var stale = begins[0];
            _hostConnection.Router.Route(2, stale);
            Assert.IsFalse(_hostSession.GetPlayer(2).IsModSyncing);
            _client.RequestSyncFromHost();
            PumpUntil(() => _hostSession.GetPlayer(2).IsModSyncing);
            _hostConnection.Router.Route(2, stale);
            PumpUntil(() => _client.PreparedProfile != null);
            Assert.Greater(longestBatch, 1);
            Assert.AreEqual(_hostProfile.TotalBytes, _host.ContentBytesSent);
        }
        [Test] public void LossDuplicationAndReorderingUseTheExistingReliableTransport()
        {
            Stop(); Start(new PacketChaosSettings { Seed = 57, LossRate = .1, DuplicateRate = .15, MinimumLatencySeconds = .01,
                MaximumLatencySeconds = .08, ReorderWindowSeconds = .03 }); Prepare();
            Assert.IsTrue(_clientStore.VerifyProfile(_hostProfile, CancellationToken.None));
        }
        [Test] public void UnapprovedAndStaleSessionChunksNeverWriteToTheCache()
        {
            PumpUntil(() => _client.CurrentReview?.CanSync == true);
            var request = new ModSyncMessage { Session = _hostSession.SessionId + 1, Client = Guid.NewGuid().ToString("N"),
                Offer = Guid.NewGuid().ToString("N"), Operation = Guid.NewGuid().ToString("N"), File = 0, Chunk = 0 };
            _clientConnection.Router.Route(1, ModSyncProtocol.Chunk(request, new byte[] { 1 }));
            Assert.AreEqual(0, _client.ContentBytesReceived);
            Assert.IsEmpty(Directory.GetFiles(Path.Combine(_clientStore.Root, "partial"), "*.part"), "Review metadata is allowed; unsolicited payload data is not.");
        }
        [Test] public void HostContentChangeRevokesVerificationAndStopsTransfers()
        {
            _clientProfile = _hostProfile; Stop(); Start(); PumpUntil(() => _hostSession.GetPlayer(2).IsModsVerified);
            _unchanged = false; _host.Update(.1f); Assert.IsFalse(_hostSession.GetPlayer(1).IsModsVerified); Assert.IsFalse(_hostSession.GetPlayer(2).IsModsVerified);
        }
        [Test] public void CancellingOneOfTwoConcurrentJoinersDoesNotStopTheOther()
        {
            var thirdTransport = _network.CreateClient(3);
            // Connect to the same existing host through the fake transport's normal Connect path.
            var hostTransport = (FakeNetworkTransport)_hostConnection.Transport;
            _network.Connect(hostTransport, thirdTransport);
            _hostSession.AddPlayer(3, "Second client");
            using (var connection = new ConnectionManager(thirdTransport, new TransportConfig { ModVersion = PluginMetadata.NetworkVersion }))
            using (var session = new GameSession(false) { LocalPeerId = 3, SessionId = _hostSession.SessionId })
            {
                session.AddPlayer(3, "Second client");
                var store = new ModContentStore(Path.Combine(_root, "second-client"));
                using (var collector = new ModManifestCollector(session, connection, connection.Router, new ModSyncContext {
                    Game = Game, Store = store, Snapshot = _ => Task.FromResult(new ModProfileManifest { Game = Game }) }))
                {
                    _extraTick = () => { connection.Update(.02f); collector.Update(.02f); };
                    collector.SendManifest(); PumpUntil(() => _client.CurrentReview?.CanSync == true && collector.CurrentReview?.CanSync == true);
                    _client.RequestSyncFromHost(); collector.RequestSyncFromHost();
                    PumpUntil(() => _client.ContentBytesReceived >= ModProfileManifest.ChunkBytes);
                    _client.CancelSync(); PumpUntil(() => collector.PreparedProfile != null);
                    Assert.IsNull(_client.PreparedProfile); Assert.IsTrue(store.VerifyProfile(_hostProfile, CancellationToken.None));
                    Assert.AreEqual(_hostProfile.TotalBytes, collector.ContentBytesReceived);
                    _extraTick = null;
                }
            }
        }
    }
}
