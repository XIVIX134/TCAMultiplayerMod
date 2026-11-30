using System;
using System.Collections;
using System.IO;
using System.Linq;
using System.Reflection;
using BepInEx.Logging;
using NUnit.Framework;
using TCAMultiplayer.Compatibility;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Tests.TestDoubles;

namespace TCAMultiplayer.Tests
{
    [NonParallelizable]
    public class ModSyncApprovalTests
    {
        private string _root;
        private GameSession _session;
        private ConnectionManager _connection;
        private LegacyModManifestCollector _collector;
        private ModFileManifest _hostManifest;
        private byte[] _package;

        [SetUp]
        public void SetUp()
        {
            if (!Log.IsInitialized) Log.Init(new ManualLogSource("SyncApprovalTests"));
            LegacyModManifestCollector.RestartRequired = false;
            ModFileManifest.ResetResolversForTests();
            _root = Path.Combine(Path.GetTempPath(), "TCAMP_Approval_" + Guid.NewGuid().ToString("N"));
            string hostRoot = Path.Combine(_root, "Host"), clientRoot = Path.Combine(_root, "Client");
            Directory.CreateDirectory(Path.Combine(hostRoot, "Mods", "TestMod", "Data"));
            Directory.CreateDirectory(Path.Combine(clientRoot, "Mods"));
            File.WriteAllText(Path.Combine(hostRoot, "Mods", "TestMod", "Mod.json"), "{\"Name\":\"Test Mod\"}");
            File.WriteAllText(Path.Combine(hostRoot, "Mods", "TestMod", "Data", "unit.json"), "{\"value\":42}");
            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            ModFileManifest.GameRootResolver = () => hostRoot;
            _hostManifest = ModFileManifest.Collect();
            _package = _hostManifest.BuildSyncPackage(new ModFileManifest());
            ModFileManifest.GameRootResolver = () => clientRoot;
            _session = new GameSession(false) { LocalPeerId = 2 };
            _session.AddPlayer(2, "Client");
            _connection = new ConnectionManager(new FakeNetworkHarness().CreateClient(2));
            _collector = new LegacyModManifestCollector(_session, _connection, _connection.Router);
        }

        [TearDown]
        public void TearDown()
        {
            _collector?.Dispose(); _connection?.Dispose(); _session?.Dispose();
            LegacyModManifestCollector.RestartRequired = false;
            ModFileManifest.ResetResolversForTests();
            if (_root != null && Directory.Exists(_root)) Directory.Delete(_root, true);
        }

        private void Offer(ModFileManifest manifest)
            => _connection.Router.Route(1, PacketSerializer.Serialize(PacketType.ModCompatibilityResult,
                PacketSerializer.SerializeModCompatibilityResult(new ModCompatibilityResultPacket
                { PeerId = 2, IsCompatible = false, RejectionReason = "Mismatch", HostModVersion = PluginMetadata.NetworkVersion,
                    HostManifestData = manifest.Serialize() })));

        private void Chunk(uint transfer, int index = 0, byte[] package = null)
        {
            package = package ?? new byte[1920];
            int length = Math.Min(960, package.Length - index * 960);
            var bytes = new byte[length];
            Buffer.BlockCopy(package, index * 960, bytes, 0, length);
            _connection.Router.Route(1, PacketSerializer.Serialize(PacketType.ModSyncChunk,
                PacketSerializer.SerializeModSyncChunk(new ModSyncChunkPacket
                { PeerId = 2, TransferId = transfer, ChunkIndex = index, ChunkCount = (package.Length + 959) / 960,
                    TotalBytes = package.Length, ChunkData = bytes })));
        }

        private IDictionary Incoming => (IDictionary)typeof(LegacyModManifestCollector)
            .GetField("_incomingTransfers", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(_collector);

        [TestCase(false)]
        [TestCase(true)]
        public void UnapprovedOrCancelledChunks_DoNotStartATransfer(bool cancelled)
        {
            if (cancelled) { Offer(_hostManifest); _collector.RequestSyncFromHost(); _collector.CancelSync(); }
            Chunk(7);
            Assert.AreEqual(0, Incoming.Count);
            Assert.IsFalse(_collector.IsSyncInProgress);
        }

        [Test]
        public void ApprovalPinsTransferAndExpiresBeforeAndDuringDelivery()
        {
            Offer(_hostManifest); _collector.RequestSyncFromHost();
            _collector.Update(31);
            Assert.IsFalse(_collector.IsSyncInProgress);
            Chunk(7);
            Assert.AreEqual(0, Incoming.Count);
            _collector.RequestSyncFromHost();
            Chunk(8); Chunk(9);
            Assert.AreEqual(1, Incoming.Count);
            Assert.IsTrue(Incoming.Contains(8u));
            _collector.Update(31);
            Assert.IsFalse(_collector.IsSyncInProgress);
            Chunk(8, 1);
            Assert.AreEqual(0, Incoming.Count);
        }

        [Test]
        public void ChangedManifest_InvalidatesExistingApproval()
        {
            Offer(_hostManifest); _collector.RequestSyncFromHost(); Chunk(7);
            Offer(new ModFileManifest());
            Assert.IsFalse(_collector.IsSyncInProgress);
            Assert.AreEqual(0, Incoming.Count);
            Chunk(7, 1);
            Assert.AreEqual(0, Incoming.Count);
        }

        [Test]
        public void ApprovedPackage_InstallsThenRequiresRestartWithoutNativeReload()
        {
            string status = null;
            _collector.OnSyncStatus += message => status = message;
            Offer(_hostManifest); _collector.RequestSyncFromHost();
            for (int index = 0; index < (_package.Length + 959) / 960; index++) Chunk(7, index, _package);
            Assert.AreEqual("{\"value\":42}", File.ReadAllText(Path.Combine(_root, "Client", "Mods", "TestMod", "Data", "unit.json")));
            Assert.IsTrue(LegacyModManifestCollector.RestartRequired);
            Assert.IsFalse(_collector.IsSyncInProgress);
            StringAssert.Contains("Restart the game", status);
            Assert.IsFalse(ModManifestCollector.RestartRequired, "Legacy reference code must not control production admission.");
        }

        [Test]
        public void PackageApplication_RequiresPinnedManifest()
        {
            var result = ModFileManifest.ApplySyncPackage(_package, null);
            Assert.IsFalse(result.Success);
            StringAssert.Contains("approved", result.Message);
            Assert.IsFalse(File.Exists(Path.Combine(_root, "Client", "Mods", "TestMod", "Data", "unit.json")));
        }

        [TestCase(PluginMetadata.Version, false)]
        [TestCase(PluginMetadata.NetworkVersion, true)]
        public void Host_RequiresWireRevisionEvenWithFileCheckingDisabled(string version, bool accepted)
        {
            using (var session = new GameSession(true))
            using (var connection = new ConnectionManager(new FakeNetworkHarness().CreateHost()))
            using (var collector = new LegacyModManifestCollector(session, connection, connection.Router)
                { ModCheckingEnabled = false })
            {
                var player = session.AddPlayer(2, "Client");
                Assert.IsFalse(player.IsModsVerified, "File checking disabled must not bypass protocol compatibility");
                connection.Router.Route(2, PacketSerializer.Serialize(PacketType.ModManifest,
                    PacketSerializer.SerializeModManifest(new ModManifestPacket
                    { PeerId = 2, ModVersion = version, ManifestData = Array.Empty<byte>() })));
                Assert.AreEqual(accepted, player.IsModsVerified);
            }
        }

        [TestCase(PluginMetadata.Version, false)]
        [TestCase(PluginMetadata.NetworkVersion, true)]
        public void Client_RejectsCompatibleVerdictFromDifferentWireRevision(string version, bool expected)
        {
            bool accepted = false;
            _collector.OnCompatibilityAccepted += () => accepted = true;
            _connection.Router.Route(1, PacketSerializer.Serialize(PacketType.ModCompatibilityResult,
                PacketSerializer.SerializeModCompatibilityResult(new ModCompatibilityResultPacket
                { PeerId = 2, IsCompatible = true, HostModVersion = version })));
            Assert.AreEqual(expected, accepted);
        }
    }
}
