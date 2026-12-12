using System;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using TCAMultiplayer.Compatibility;

namespace TCAMP.Tests
{
    [TestFixture]
    public class ModContentStoreTests
    {
        private string _root, _source;
        private ModContentStore _store;
        internal const string Game = "test-game/build-A";
        [SetUp] public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "TCAMP-Profile-" + Guid.NewGuid().ToString("N"));
            _source = Path.Combine(_root, "personal", "MyMod"); Directory.CreateDirectory(_source);
            File.WriteAllText(Path.Combine(_source, "Mod.json"), "{\"Name\":\"My Mod\",\"Description\":\"Test game content\"}");
            File.WriteAllBytes(Path.Combine(_source, "data.bin"), Data(ModProfileManifest.ChunkBytes * 3 + 17));
            _store = new ModContentStore(Path.Combine(_root, "cache"));
        }
        [TearDown] public void Cleanup() { if (Directory.Exists(_root)) Directory.Delete(_root, true); }
        internal static byte[] Data(int length) { var value = new byte[length]; new Random(73).NextBytes(value); return value; }
        private ModProfileManifest Capture() => ModProfileManifest.Capture(Game,
            new[] { new ModProfileSource { Id = "native:My Mod", Name = "My Mod", Source = "Local", Root = _source } }, _store, CancellationToken.None);

        [Test] public void ProfilePreparationNeverWritesPersonalFiles()
        {
            string before = ModProfileManifest.HashFile(Path.Combine(_source, "data.bin"));
            var manifest = Capture(); string profile = _store.BuildProfile(manifest, CancellationToken.None);
            Assert.IsTrue(_store.VerifyProfile(manifest, CancellationToken.None));
            Assert.AreEqual(before, ModProfileManifest.HashFile(Path.Combine(_source, "data.bin")));
            Assert.AreNotEqual(_source, profile);
            File.WriteAllText(Path.Combine(_source, "data.bin"), "personal edit");
            Assert.IsTrue(_store.VerifyProfile(manifest, CancellationToken.None), "Managed copy must not be a hard link to the user's file");
        }
        [Test] public void CacheSurvivesNewStoreInstancesAndKeepsDifferentVersions()
        {
            var first = Capture(); _store.BuildProfile(first, CancellationToken.None);
            File.WriteAllBytes(Path.Combine(_source, "data.bin"), Data(111));
            var second = Capture(); _store.BuildProfile(second, CancellationToken.None);
            var reopened = new ModContentStore(_store.Root);
            Assert.IsTrue(reopened.VerifyProfile(first, CancellationToken.None));
            Assert.IsTrue(reopened.VerifyProfile(second, CancellationToken.None));
            Assert.IsTrue(first.Files.Concat(second.Files).All(reopened.Verified));
        }
        [Test] public void SameSizeTimestampChangeIsDetectedAndOriginalIsPreserved()
        {
            var first = Capture(); string path = Path.Combine(_source, "data.bin"); var stamp = File.GetLastWriteTimeUtc(path);
            byte[] bytes = File.ReadAllBytes(path); bytes[0] ^= 1; File.WriteAllBytes(path, bytes); File.SetLastWriteTimeUtc(path, stamp);
            var second = Capture();
            Assert.AreNotEqual(first.ContentHash, second.ContentHash);
            CollectionAssert.AreEqual(bytes, File.ReadAllBytes(path));
        }
        [Test] public void ResumeReusesVerifiedRangesAndRepairsOnlyCorruptRanges()
        {
            var manifest = Capture(); var file = manifest.Files.Single(f => f.Path == "data.bin");
            var client = new ModContentStore(Path.Combine(_root, "client-cache"));
            client.StoreChunk(file, 0, _store.ReadChunk(file, 0), CancellationToken.None);
            client.StoreChunk(file, 2, _store.ReadChunk(file, 2), CancellationToken.None);
            client = new ModContentStore(client.Root);
            CollectionAssert.AreEqual(new[] { 1, 3 }, client.MissingChunks(file, CancellationToken.None));
            string partial = Path.Combine(client.Root, "partial", file.Sha256 + ".part");
            using (var stream = File.OpenWrite(partial)) { stream.Position = 2L * ModProfileManifest.ChunkBytes; stream.WriteByte(255); }
            CollectionAssert.AreEqual(new[] { 1, 2, 3 }, client.MissingChunks(file, CancellationToken.None));
            foreach (int index in client.MissingChunks(file, CancellationToken.None)) client.StoreChunk(file, index, _store.ReadChunk(file, index), CancellationToken.None);
            Assert.IsTrue(client.Verified(file));
            CollectionAssert.IsEmpty(new ModContentStore(client.Root).MissingChunks(file, CancellationToken.None));
        }
        [Test] public void DownloadRepairsAnExistingCorruptSingleChunkAndReusesItOnRejoin()
        {
            var file = Capture().Files.Single(f => f.Path == "Mod.json");
            var client = new ModContentStore(Path.Combine(_root, "client-cache"));
            var bytes = _store.ReadChunk(file, 0);
            client.StoreChunk(file, 0, bytes, CancellationToken.None);
            File.WriteAllBytes(client.BlobPath(file.Sha256), new byte[bytes.Length]);
            CollectionAssert.AreEqual(new[] { 0 }, client.MissingChunks(file, CancellationToken.None));
            client.BeginTransferBatch();
            try { client.StoreChunk(file, 0, bytes, CancellationToken.None); }
            finally { client.EndTransferBatch(); }
            Assert.IsTrue(client.Verified(file));
            CollectionAssert.IsEmpty(new ModContentStore(client.Root).MissingChunks(file, CancellationToken.None));
        }

        [Test] public void PreflightSeesSpaceUsedByAnotherStoreAfterTheFirstTransfer()
        {
            var profile = Capture();
            var client = new ModContentStore(Path.Combine(_root, "client-cache"), profile.TotalBytes * 2 + 16);
            client.Preflight(profile);
            var other = new ModContentStore(client.Root);
            other.SaveManifest(profile);
            Assert.Throws<IOException>(() => client.Preflight(profile));
        }

        [Test] public void BadChunkAndCancelledWriteNeverBecomeVerifiedContent()
        {
            var file = Capture().Files.Single(f => f.Path == "data.bin"); var client = new ModContentStore(Path.Combine(_root, "client-cache"));
            byte[] bytes = _store.ReadChunk(file, 0); bytes[0] ^= 1;
            Assert.Throws<InvalidDataException>(() => client.StoreChunk(file, 0, bytes, CancellationToken.None));
            Assert.Throws<OperationCanceledException>(() => client.StoreChunk(file, 0, _store.ReadChunk(file, 0), new CancellationToken(true)));
            Assert.IsFalse(client.Verified(file));
        }
        [Test] public void FullDiskAndLockedDestinationLeaveNormalSetupAndExistingProfileIntact()
        {
            var profile = Capture(); _store.BuildProfile(profile, CancellationToken.None);
            var client = new ModContentStore(Path.Combine(_root, "full-cache")) { FreeSpace = () => 0 };
            Assert.Throws<IOException>(() => client.Preflight(profile));
            Assert.IsTrue(_store.VerifyProfile(profile, CancellationToken.None)); Assert.IsTrue(File.Exists(Path.Combine(_source, "data.bin")));
        }
        [Test] public void CacheCleanupKeepsActiveAndRecoveryProfilesAndOnlyOwnsItsDirectory()
        {
            var first = Capture(); _store.BuildProfile(first, CancellationToken.None);
            File.WriteAllBytes(Path.Combine(_source, "data.bin"), Data(12)); var second = Capture(); _store.BuildProfile(second, CancellationToken.None);
            _store.ClearUnused(new System.Collections.Generic.HashSet<string> { first.Hash });
            Assert.IsTrue(_store.VerifyProfile(first, CancellationToken.None));
            Assert.IsFalse(Directory.Exists(_store.ProfileRoot(second.Hash)));
            Assert.IsTrue(File.Exists(Path.Combine(_source, "data.bin")));
            Assert.Throws<IOException>(() => _store.DeleteOwnedDirectory(Path.Combine(_root, "personal")));
        }
        [TestCase("../escape")] [TestCase("x/../../escape")] [TestCase("C:/escape")]
        [TestCase("file:stream")] [TestCase("NUL.json")] [TestCase("x/COM1.txt")]
        [TestCase("trailing. ")] [TestCase("scripts/run.ps1")] [TestCase("plugin.DLL")]
        [TestCase("dir\\file.json")] [TestCase("x//file.json")]
        public void UnsafeContentPathsAreRejected(string path) => Assert.IsFalse(ModStoragePaths.IsContentPath(path));
        [Test] public void DuplicatePathsMissingDependenciesAndChangedGameAreRejected()
        {
            var profile = Capture(); profile.Mods[0].Files.Add(profile.Mods[0].Files[0]);
            Assert.Throws<InvalidDataException>(() => profile.Validate(Game));
            profile = Capture(); profile.Mods[0].Dependencies.Add("missing");
            Assert.Throws<InvalidDataException>(() => profile.Validate(Game));
            profile = Capture(); Assert.Throws<InvalidDataException>(() => profile.Validate("another-game"));
        }
        [Test] public void SourceLabelsDoNotForceAnUnnecessaryRestartForIdenticalLoadedContent()
        {
            var first = Capture(); var second = ModProfileManifest.Parse(first.Serialize(), Game); second.Mods[0].Source = "Steam Workshop";
            second.Validate(Game);
            Assert.AreNotEqual(first.Hash, second.Hash); Assert.AreEqual(first.ContentHash, second.ContentHash);
        }
        [Test] public void FileLargerThanOldPackageLimitIsProcessedInBoundedChunks()
        {
            const long size = 130L * 1024 * 1024;
            using (var stream = File.Create(Path.Combine(_source, "data.bin"))) stream.SetLength(size);
            var manifest = Capture(); var file = manifest.Files.Single(f => f.Path == "data.bin");
            Assert.AreEqual(size, file.Size); Assert.IsTrue(_store.Verified(file));
            Assert.AreEqual(ModProfileManifest.ChunkBytes, _store.ReadChunk(file, 0).Length);
            Assert.LessOrEqual(_store.ReadChunk(file, file.Chunks.Count - 1).Length, ModProfileManifest.ChunkBytes);
        }
        [Test] public void LockedCachedFileAndCancelledPreparationCannotReplacePersonalSetup()
        {
            var profile = Capture(); var file = profile.Files.Single(f => f.Path == "data.bin");
            using (var locked = new FileStream(_store.BlobPath(file.Sha256), FileMode.Open, FileAccess.Read, FileShare.None))
                Assert.Throws<IOException>(() => _store.BuildProfile(profile, CancellationToken.None));
            Assert.IsFalse(Directory.Exists(_store.ProfileRoot(profile.Hash)));
            Assert.Throws<OperationCanceledException>(() => _store.BuildProfile(profile, new CancellationToken(true)));
            Assert.IsTrue(File.Exists(Path.Combine(_source, "data.bin")));
        }
        [Test] public void UnlistedProfileFileOrADeceptiveModNameCannotPassVerification()
        {
            var profile = Capture(); var path = _store.BuildProfile(profile, CancellationToken.None);
            File.WriteAllText(Path.Combine(path, "mods", "0000", "unexpected.json"), "{}");
            Assert.IsFalse(_store.VerifyProfile(profile, CancellationToken.None));
            var altered = ModProfileManifest.Parse(profile.Serialize(), Game); altered.Mods[0].Name = "Different mod"; altered.Validate(Game);
            Assert.Throws<InvalidDataException>(() => _store.BuildProfile(altered, CancellationToken.None));
        }
        [Test] public void ActiveDownloadLeaseProtectsPartialRangesFromAnotherCacheManager()
        {
            var profile = Capture(); var file = profile.Files.Single(f => f.Path == "data.bin");
            var client = new ModContentStore(Path.Combine(_root, "client-cache")); client.SaveManifest(profile);
            client.StoreChunk(file, 0, _store.ReadChunk(file, 0), CancellationToken.None);
            string lease = ModActivationJournal.Lease(client.Root, profile.Hash);
            try
            {
                new ModContentStore(client.Root).ClearUnused(new System.Collections.Generic.HashSet<string>());
                CollectionAssert.DoesNotContain(client.MissingChunks(file, CancellationToken.None), 0);
            }
            finally { File.Delete(lease); }
        }
        [Test] public void ExecutablesInsideAPersonalModAreNeverImportedOrRemoved()
        {
            File.WriteAllText(Path.Combine(_source, "author-tool.exe"), "personal tool");
            var profile = Capture(); _store.BuildProfile(profile, CancellationToken.None);
            Assert.IsFalse(profile.Files.Any(f => f.Path.EndsWith(".exe")));
            Assert.AreEqual("personal tool", File.ReadAllText(Path.Combine(_source, "author-tool.exe")));
        }
        [Test] public void ARequiredAssetOutsideTheApprovedModCannotBeActivated()
        {
            File.WriteAllText(Path.Combine(_source, "Mod.json"), "{\"Name\":\"My Mod\",\"Description\":\"Test\",\"Assets\":[\"../private.asset\"]}");
            Assert.Throws<InvalidDataException>(() => Capture());
        }
    }
}
