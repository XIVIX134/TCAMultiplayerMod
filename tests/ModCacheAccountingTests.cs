using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using NUnit.Framework;
using TCAMultiplayer.Compatibility;

namespace TCAMP.Tests
{
    [TestFixture]
    public class ModCacheAccountingTests
    {
        private const string Game = "cache-count-fixture";
        private string _root;
        private ModContentStore _store;

        [SetUp] public void Setup()
        {
            _root = Path.Combine(Path.GetTempPath(), "TCAMP-CacheCount-" + Guid.NewGuid().ToString("N"));
            Assert.AreEqual("C:\\", Path.GetPathRoot(_root), "This disposable Windows filesystem fixture must use C:.");
            _store = new ModContentStore(Path.Combine(_root, "cache"));
        }

        [TearDown] public void Cleanup()
        {
            string full = Path.GetFullPath(_root);
            Assert.AreEqual(Path.GetTempPath().TrimEnd(Path.DirectorySeparatorChar), Path.GetDirectoryName(full));
            StringAssert.IsMatch(@"^TCAMP-CacheCount-[0-9a-f]{32}$", Path.GetFileName(full));
            ModStoragePaths.RejectLinks(full, full);
            if (Directory.Exists(full)) Directory.Delete(full, true);
        }

        private ModProfileFile Blob(string path, byte[] bytes, bool write = true)
        {
            var file = new ModProfileFile { Path = path, Size = bytes.Length, Sha256 = ModProfileManifest.HashBytes(bytes) };
            for (int offset = 0; offset < bytes.Length; offset += ModProfileManifest.ChunkBytes)
                file.Chunks.Add(ModProfileManifest.HashBytes(bytes.Skip(offset).Take(ModProfileManifest.ChunkBytes).ToArray()));
            if (write)
            {
                string target = _store.BlobPath(file.Sha256);
                Directory.CreateDirectory(Path.GetDirectoryName(target)); File.WriteAllBytes(target, bytes);
            }
            return file;
        }

        private ModProfileManifest LargeProfile()
        {
            var mod = new ModProfileMod { Id = "native:Count", Name = "Count", Source = "Local" };
            mod.Files.Add(Blob("Mod.json", Encoding.UTF8.GetBytes("{\"Name\":\"Count\"}")));
            for (int i = 1; i < 17000; i++) mod.Files.Add(Blob("f" + i, BitConverter.GetBytes(i)));
            var profile = new ModProfileManifest { Game = Game, Mods = new List<ModProfileMod> { mod } };
            profile.Validate(Game); _store.SaveManifest(profile); return profile;
        }

        [Test] public void ValidLargeProfilesAndRetainedVersionsAccountForAllCopiesAndRespectQuotaAndLeases()
        {
            // Seed actual verified blobs directly to avoid quadratic Import
            // preflights dominating this storage-count regression.
            var first = LargeProfile(); _store.BuildProfile(first, CancellationToken.None);
            int firstCount = Directory.EnumerateFiles(_store.Root, "*", SearchOption.AllDirectories).Count();
            Console.WriteLine("CACHE first profile: " + first.Files.Count() + " content files; " + firstCount + " managed files.");
            Assert.Greater(firstCount, 34000);
            long firstSize = _store.SizeBytes(); // Before F10: Too many mod files.
            Assert.AreEqual(Directory.EnumerateFiles(_store.Root, "*", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length), firstSize);
            Assert.Throws<InvalidDataException>(() => ModStoragePaths.EnumerateFiles(_store.Root).Count(), "Content input traversal must retain its separate count bound.");

            var second = ModProfileManifest.Parse(first.Serialize(), Game);
            for (int i = 1; i < 17000; i++) second.Mods[0].Files[i] = Blob("f" + i, BitConverter.GetBytes(-i));
            var changed = second.Mods[0].Files[16999];
            second.Validate(Game); _store.SaveManifest(second);
            _store.Preflight(second); _store.BuildProfile(second, CancellationToken.None);
            var reopened = new ModContentStore(_store.Root);
            int versionsCount = Directory.EnumerateFiles(_store.Root, "*", SearchOption.AllDirectories).Count();
            long size = reopened.SizeBytes();
            Console.WriteLine("CACHE two versions: " + versionsCount + " managed files; " + size + " bytes.");
            Assert.Greater(versionsCount, 68000);
            Assert.AreEqual(Directory.EnumerateFiles(_store.Root, "*", SearchOption.AllDirectories).Sum(p => new FileInfo(p).Length), size);
            Assert.IsTrue(reopened.VerifyProfile(first, CancellationToken.None));
            Assert.IsTrue(reopened.VerifyProfile(second, CancellationToken.None));
            Assert.IsTrue(first.Files.Concat(second.Files).All(reopened.Verified));
            _store.Preflight(first); // Rejoin the existing cached profile with no missing content.
            Assert.Throws<IOException>(() => new ModContentStore(_store.Root, size - 1).Preflight(first));
            Assert.DoesNotThrow(() => new ModContentStore(_store.Root, size).Preflight(first));
            var fullDisk = new ModContentStore(_store.Root) { FreeSpace = () => 0 };
            Assert.Throws<IOException>(() => fullDisk.Preflight(first));

            // A live profile and a live download both survive cleanup by a newly
            // opened cache manager, while an unused materialized version is removed.
            byte[] transferBytes = new byte[ModProfileManifest.ChunkBytes + 1]; transferBytes[0] = 213;
            var transferFile = Blob("download.bin", transferBytes, false);
            var transfer = new ModProfileManifest { Game = Game, Mods = new List<ModProfileMod> {
                new ModProfileMod { Id = "native:Count", Name = "Count", Files = new List<ModProfileFile> { first.Mods[0].Files[0], transferFile } }
            } };
            _store.SaveManifest(transfer);
            _store.StoreChunk(transferFile, 0, transferBytes.Take(ModProfileManifest.ChunkBytes).ToArray(), CancellationToken.None);
            string activeLease = ModActivationJournal.Lease(_store.Root, first.Hash);
            string transferLease = ModActivationJournal.Lease(_store.Root, transfer.Hash);
            string personal = Path.Combine(_root, "personal.txt"); File.WriteAllText(personal, "untouched");
            try
            {
                reopened.ClearUnused(new HashSet<string>());
                Assert.IsTrue(reopened.VerifyProfile(first, CancellationToken.None));
                Assert.IsFalse(Directory.Exists(reopened.ProfileRoot(second.Hash)));
                Assert.IsFalse(File.Exists(reopened.BlobPath(changed.Sha256)));
                CollectionAssert.AreEqual(new[] { 1 }, reopened.MissingChunks(transferFile, CancellationToken.None));
                Assert.IsTrue(File.Exists(Path.Combine(_store.Root, "plans", transfer.Hash + ".json")));
                Assert.AreEqual("untouched", File.ReadAllText(personal));
                Assert.Throws<IOException>(() => reopened.DeleteOwnedDirectory(_root));
                Assert.Throws<IOException>(() => reopened.DeleteOwnedDirectory(reopened.Root));
            }
            finally { File.Delete(activeLease); File.Delete(transferLease); }
            reopened.ClearUnused(new HashSet<string>());
            Assert.IsFalse(Directory.Exists(reopened.ProfileRoot(first.Hash)));
            Assert.IsFalse(File.Exists(Path.Combine(_store.Root, "partial", transferFile.Sha256 + ".part")));
            Assert.AreEqual("untouched", File.ReadAllText(personal));
        }

        [Test] public void ManifestContentLimitIsStill32768()
        {
            var empty = Blob("Mod.json", Array.Empty<byte>(), false);
            var mod = new ModProfileMod { Id = "native:Count", Name = "Count" };
            mod.Files.Add(empty);
            for (int i = 1; i < 32768; i++) mod.Files.Add(new ModProfileFile { Path = "f" + i, Sha256 = empty.Sha256 });
            var manifest = new ModProfileManifest { Game = Game, Mods = new List<ModProfileMod> { mod } };
            Assert.DoesNotThrow(() => manifest.Validate(Game));
            mod.Files.Add(new ModProfileFile { Path = "one-too-many", Sha256 = empty.Sha256 });
            StringAssert.Contains("supported limits", Assert.Throws<InvalidDataException>(() => manifest.Validate(Game)).Message);
        }

#if !CACHE_BASELINE
        [Test] public void AccountingAndEnumerationObserveCancellationDuringTraversal()
        {
            Directory.CreateDirectory(Path.Combine(_store.Root, "small"));
            File.WriteAllText(Path.Combine(_store.Root, "small", "a"), "a");
            File.WriteAllText(Path.Combine(_store.Root, "small", "b"), "b");
            using (var cancel = new CancellationTokenSource())
            using (var files = ModStoragePaths.EnumerateManagedFiles(_store.Root, cancel.Token).GetEnumerator())
            {
                Assert.IsTrue(files.MoveNext()); cancel.Cancel();
                Assert.Throws<OperationCanceledException>(() => files.MoveNext());
                Assert.Throws<OperationCanceledException>(() => _store.SizeBytes(cancel.Token));
                Assert.Throws<OperationCanceledException>(() => _store.Preflight(new ModProfileManifest(), cancel.Token));
                Assert.Throws<OperationCanceledException>(() => _store.ClearUnused(new HashSet<string>(), cancel.Token));
            }
            Assert.AreEqual(2, _store.SizeBytes());
        }

        [Test] public void ManagedTraversalAndDeletionRejectDirectoryJunctions()
        {
            string outside = Path.Combine(_root, "outside"); Directory.CreateDirectory(outside);
            string sentinel = Path.Combine(outside, "sentinel"); File.WriteAllText(sentinel, "untouched");
            string link = Path.Combine(_store.Root, "linked");
            var info = new ProcessStartInfo("cmd.exe", "/c mklink /J \"" + link + "\" \"" + outside + "\"") {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true
            };
            using (var process = Process.Start(info))
            {
                string output = process.StandardOutput.ReadToEnd() + process.StandardError.ReadToEnd(); process.WaitForExit();
                Assert.AreEqual(0, process.ExitCode, output);
            }
            try
            {
                Assert.Throws<InvalidDataException>(() => _store.SizeBytes());
                Assert.Throws<InvalidDataException>(() => _store.DeleteOwnedDirectory(link));
                Assert.AreEqual("untouched", File.ReadAllText(sentinel));
            }
            finally { Directory.Delete(link); } // Remove only the owned junction itself.
        }
#endif
    }
}
