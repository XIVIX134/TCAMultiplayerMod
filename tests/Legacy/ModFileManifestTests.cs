using NUnit.Framework;
using System;
using System.IO;
using System.Linq;
using BepInEx.Logging;
using TCAMultiplayer.Compatibility;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Tests
{
    [TestFixture]
    public class ModFileManifestTests
    {
        private string _tempRoot;

        [OneTimeSetUp]
        public void SetUpLogging()
        {
            if (!Log.IsInitialized)
                Log.Init(new ManualLogSource("Test"));
        }

        [TearDown]
        public void TearDown()
        {
            ModFileManifest.ResetResolversForTests();

            if (!string.IsNullOrEmpty(_tempRoot) && Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }

        [TestCase("3433472232/Data/Database/SAMs.json")]
        [TestCase("3433472232/assetlist.txt")]
        [TestCase("3433472232/assetsTiny Surface Combatants")]
        [TestCase("3433449845/Data/Stores/Missiles/PACT/USSR/ALKALI/dont bother punching out.mp3")]
        [TestCase("ModLoadOrder.json")]
        public void IsAllowedSyncPath_AllowsNormalModFiles(string path)
        {
            Assert.IsTrue(ModFileManifest.IsAllowedSyncPath(path, 1024));
        }

        [TestCase("3433472232/plugin.dll")]
        [TestCase("3433472232/install.ps1")]
        [TestCase("3433472232/run.bat")]
        [TestCase("3433472232/tool.exe")]
        public void IsAllowedSyncPath_BlocksExecutableFiles(string path)
        {
            Assert.IsFalse(ModFileManifest.IsAllowedSyncPath(path, 1024));
        }

        [Test]
        public void CompareTo_MissingAssetPayload_IsSyncable()
        {
            var client = new ModFileManifest();
            var host = new ModFileManifest();
            host.Files.Add(new ModFileManifest.ModFileEntry
            {
                Path = "3433472232/assetsTiny Surface Combatants",
                Sha256 = "abc",
                Size = 2628401,
                SyncAllowed = true
            });

            var diff = client.CompareTo(host);

            Assert.AreEqual(1, diff.Missing.Count);
            Assert.AreEqual(0, diff.Unsyncable.Count);
        }

        [Test]
        public void CompareTo_MissingBlockedDll_IsUnsyncable()
        {
            var client = new ModFileManifest();
            var host = new ModFileManifest();
            host.Files.Add(new ModFileManifest.ModFileEntry
            {
                Path = "3433472232/plugin.dll",
                Sha256 = "abc",
                Size = 1024,
                SyncAllowed = false
            });

            var diff = client.CompareTo(host);

            Assert.AreEqual(1, diff.Missing.Count);
            Assert.AreEqual(1, diff.Unsyncable.Count);
        }

        [Test]
        public void CompareTo_ChangedModLoadOrder_IsNeverBlocking()
        {
            // ModLoadOrder.json hashes the full enabled-mod list, so it always
            // differs once the client has any (allowed) extra mods. It must never
            // count as a changed/blocking file, or every client with extra mods is
            // permanently stuck at "1 changed" and re-syncs forever.
            var client = new ModFileManifest();
            var host = new ModFileManifest();
            client.Files.Add(new ModFileManifest.ModFileEntry
            {
                Path = "ModLoadOrder.json",
                Sha256 = "client",
                Size = 32,
                SyncAllowed = true
            });
            host.Files.Add(new ModFileManifest.ModFileEntry
            {
                Path = "ModLoadOrder.json",
                Sha256 = "host",
                Size = 32,
                SyncAllowed = true
            });

            var diff = client.CompareTo(host);

            Assert.AreEqual(0, diff.Changed.Count);
            Assert.AreEqual(0, diff.Unsyncable.Count);
            Assert.IsTrue(diff.IsCompatible, diff.ToSummary());
        }

        [Test]
        public void CompareTo_ModLoadOrderIgnoresDisabledLocalExtras()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "TCAMP_ModSync_" + Guid.NewGuid().ToString("N"));
            string hostRoot = Path.Combine(_tempRoot, "Host");
            string clientRoot = Path.Combine(_tempRoot, "Client");
            Directory.CreateDirectory(Path.Combine(hostRoot, "Mods"));
            Directory.CreateDirectory(Path.Combine(clientRoot, "Mods"));

            File.WriteAllText(Path.Combine(hostRoot, "ModLoadOrder.json"),
                "{\"Mods\":[{\"Name\":\"Host Mod\",\"IsEnabled\":true}]}");
            File.WriteAllText(Path.Combine(clientRoot, "ModLoadOrder.json"),
                "{\"Mods\":[{\"Name\":\"Host Mod\",\"IsEnabled\":true},{\"Name\":\"Extra Workshop\",\"IsEnabled\":false}]}");

            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            ModFileManifest.GameRootResolver = () => hostRoot;
            var hostManifest = ModFileManifest.Collect();

            ModFileManifest.GameRootResolver = () => clientRoot;
            var clientManifest = ModFileManifest.Collect();

            var diff = clientManifest.CompareTo(hostManifest);

            Assert.IsTrue(diff.IsCompatible, diff.ToSummary());
        }

        [Test]
        public void BuildSyncPackage_CopiesExternalWorkshopSourceAndLoadOrder()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "TCAMP_ModSync_" + Guid.NewGuid().ToString("N"));
            string hostRoot = Path.Combine(_tempRoot, "Host");
            string clientRoot = Path.Combine(_tempRoot, "Client");
            string workshopRoot = Path.Combine(_tempRoot, "SteamWorkshop", "3433472232");
            Directory.CreateDirectory(Path.Combine(hostRoot, "Mods"));
            Directory.CreateDirectory(Path.Combine(clientRoot, "Mods"));
            Directory.CreateDirectory(Path.Combine(workshopRoot, "Data", "Database"));

            string loadOrderJson = "{\n  \"Mods\": [\n    { \"Name\": \"Tiny Surface Combatants\", \"IsEnabled\": true }\n  ]\n}";
            File.WriteAllText(Path.Combine(hostRoot, "ModLoadOrder.json"), loadOrderJson);
            File.WriteAllText(Path.Combine(workshopRoot, "Mod.json"),
                "{ \"Name\": \"Tiny Surface Combatants\", \"Description\": \"Ships\", \"Id\": 3433472232, \"Assets\": [] }");
            File.WriteAllText(Path.Combine(workshopRoot, "Data", "Database", "SAMs.json"), "{ \"Name\": \"SAM\" }");

            ModFileManifest.GameRootResolver = () => hostRoot;
            ModFileManifest.ExternalModSourceResolver = _ => new[]
            {
                new ModFileManifest.ExternalModSource
                {
                    SourceRoot = workshopRoot,
                    DestinationFolder = "3433472232"
                }
            };

            var hostManifest = ModFileManifest.Collect();
            Assert.IsTrue(hostManifest.Files.Any(f => f.Path == "ModLoadOrder.json"));
            Assert.IsTrue(hostManifest.Files.Any(f => f.Path == "3433472232/Mod.json"));
            Assert.IsTrue(hostManifest.Files.Any(f => f.Path == "3433472232/Data/Database/SAMs.json"));

            byte[] package = hostManifest.BuildSyncPackage(new ModFileManifest());

            ModFileManifest.GameRootResolver = () => clientRoot;
            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();

            var result = ModFileManifest.ApplySyncPackage(package, hostManifest.ManifestHash);

            Assert.IsTrue(result.Success, result.Message);
            Assert.AreEqual(loadOrderJson, File.ReadAllText(Path.Combine(clientRoot, "ModLoadOrder.json")));
            Assert.IsTrue(File.Exists(Path.Combine(clientRoot, "Mods", "3433472232", "Mod.json")));
            Assert.IsTrue(File.Exists(Path.Combine(clientRoot, "Mods", "3433472232", "Data", "Database", "SAMs.json")));
        }

        [Test]
        public void CompareTo_SharedModDisabledOnClient_IsIncompatible()
        {
            // Identical files on disk are NOT enough: if the client has the
            // shared mod disabled in ModLoadOrder.json, the game loads different
            // data than the host while "Mods match" — that must fail verification.
            _tempRoot = Path.Combine(Path.GetTempPath(), "TCAMP_ModSync_" + Guid.NewGuid().ToString("N"));
            string hostRoot = Path.Combine(_tempRoot, "Host");
            string clientRoot = Path.Combine(_tempRoot, "Client");
            foreach (string root in new[] { hostRoot, clientRoot })
            {
                Directory.CreateDirectory(Path.Combine(root, "Mods", "1111111111", "Data"));
                File.WriteAllText(Path.Combine(root, "Mods", "1111111111", "Mod.json"),
                    "{ \"Name\": \"Shared Mod\", \"Description\": \"Shared\", \"Id\": 1111111111, \"Assets\": [] }");
                File.WriteAllText(Path.Combine(root, "Mods", "1111111111", "Data", "Units.json"), "{}");
            }

            File.WriteAllText(Path.Combine(hostRoot, "ModLoadOrder.json"),
                "{\"Mods\":[{\"Name\":\"Shared Mod\",\"IsEnabled\":true}]}");
            File.WriteAllText(Path.Combine(clientRoot, "ModLoadOrder.json"),
                "{\"Mods\":[{\"Name\":\"Shared Mod\",\"IsEnabled\":false}]}");

            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            ModFileManifest.GameRootResolver = () => hostRoot;
            var hostManifest = ModFileManifest.Collect();

            ModFileManifest.GameRootResolver = () => clientRoot;
            var clientManifest = ModFileManifest.Collect();

            var diff = clientManifest.CompareTo(hostManifest);

            Assert.IsFalse(diff.IsCompatible, diff.ToSummary());
            Assert.AreEqual(1, diff.DisabledSharedMods.Count);
            StringAssert.Contains("disabled", diff.ToSummary());
        }

        [Test]
        public void ApplySyncPackage_EnablesDisabledSharedMod()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "TCAMP_ModSync_" + Guid.NewGuid().ToString("N"));
            string hostRoot = Path.Combine(_tempRoot, "Host");
            string clientRoot = Path.Combine(_tempRoot, "Client");
            foreach (string root in new[] { hostRoot, clientRoot })
            {
                Directory.CreateDirectory(Path.Combine(root, "Mods", "1111111111", "Data"));
                File.WriteAllText(Path.Combine(root, "Mods", "1111111111", "Mod.json"),
                    "{ \"Name\": \"Shared Mod\", \"Description\": \"Shared\", \"Id\": 1111111111, \"Assets\": [] }");
                File.WriteAllText(Path.Combine(root, "Mods", "1111111111", "Data", "Units.json"), "{}");
            }

            File.WriteAllText(Path.Combine(hostRoot, "ModLoadOrder.json"),
                "{\"Mods\":[{\"Name\":\"Shared Mod\",\"IsEnabled\":true}]}");
            File.WriteAllText(Path.Combine(clientRoot, "ModLoadOrder.json"),
                "{\"Mods\":[{\"Name\":\"Shared Mod\",\"IsEnabled\":false}]}");

            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            ModFileManifest.GameRootResolver = () => hostRoot;
            var hostManifest = ModFileManifest.Collect();

            ModFileManifest.GameRootResolver = () => clientRoot;
            var clientManifest = ModFileManifest.Collect();

            ModFileManifest.GameRootResolver = () => hostRoot;
            byte[] package = hostManifest.BuildSyncPackage(clientManifest);

            ModFileManifest.GameRootResolver = () => clientRoot;
            var result = ModFileManifest.ApplySyncPackage(package, hostManifest.ManifestHash);

            Assert.IsTrue(result.Success, result.Message);
            string loadOrder = File.ReadAllText(Path.Combine(clientRoot, "ModLoadOrder.json"));
            StringAssert.Contains("Shared Mod", loadOrder);
            StringAssert.DoesNotContain("false", loadOrder);
        }

        [Test]
        public void Collect_PersistsHashCache_AndReusesItAcrossLaunches()
        {
            string root = CreateGameRootWithModFile(out string modFilePath, "{ \"Name\": \"Unit A\" }");

            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            ModFileManifest.GameRootResolver = () => root;

            var first = ModFileManifest.Collect();
            string firstHash = GetHash(first, "1111111111/Data/Units.json");

            string cachePath = ModFileManifest.HashCachePathForTests;
            Assert.IsTrue(File.Exists(cachePath), "hash cache file should be written after Collect()");

            // Simulate a fresh launch: the in-memory cache is gone, only the
            // disk cache remains. Tamper with the file bytes while keeping the
            // same size and mtime — if the second Collect() returns the OLD
            // hash, it must have come from the persisted cache, not re-hashing.
            var originalWriteTime = File.GetLastWriteTimeUtc(modFilePath);
            File.WriteAllText(modFilePath, "{ \"Name\": \"Unit B\" }");
            File.SetLastWriteTimeUtc(modFilePath, originalWriteTime);

            ModFileManifest.ResetResolversForTests();
            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            ModFileManifest.GameRootResolver = () => root;

            var second = ModFileManifest.Collect();
            Assert.AreEqual(firstHash, GetHash(second, "1111111111/Data/Units.json"),
                "second launch should serve the hash from the persisted cache without re-hashing");
        }

        [Test]
        public void Collect_ChangedFile_InvalidatesPersistedCacheEntry()
        {
            string root = CreateGameRootWithModFile(out string modFilePath, "{ \"Name\": \"Unit A\" }");

            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            ModFileManifest.GameRootResolver = () => root;

            var first = ModFileManifest.Collect();
            string firstHash = GetHash(first, "1111111111/Data/Units.json");

            // A real edit (new mtime) must beat the persisted cache entry.
            File.WriteAllText(modFilePath, "{ \"Name\": \"Unit B, edited\" }");
            File.SetLastWriteTimeUtc(modFilePath, DateTime.UtcNow.AddMinutes(1));

            ModFileManifest.ResetResolversForTests();
            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            ModFileManifest.GameRootResolver = () => root;

            var second = ModFileManifest.Collect();
            Assert.AreNotEqual(firstHash, GetHash(second, "1111111111/Data/Units.json"),
                "changed file must be re-hashed even with a persisted cache present");
        }

        [Test]
        public void Collect_CorruptHashCache_FallsBackToHashing()
        {
            string root = CreateGameRootWithModFile(out _, "{ \"Name\": \"Unit A\" }");

            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            ModFileManifest.GameRootResolver = () => root;

            var first = ModFileManifest.Collect();
            string cachePath = ModFileManifest.HashCachePathForTests;
            Assert.IsTrue(File.Exists(cachePath));
            File.WriteAllText(cachePath, "not json {{{{ \0 garbage");

            ModFileManifest.ResetResolversForTests();
            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            ModFileManifest.GameRootResolver = () => root;

            var second = ModFileManifest.Collect();
            Assert.AreEqual(first.ManifestHash, second.ManifestHash,
                "corrupt cache must fall back to hashing with identical results");
        }

        private string CreateGameRootWithModFile(out string modFilePath, string contents)
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "TCAMP_ModSync_" + Guid.NewGuid().ToString("N"));
            string root = Path.Combine(_tempRoot, "Game");
            Directory.CreateDirectory(Path.Combine(root, "Mods", "1111111111", "Data"));
            File.WriteAllText(Path.Combine(root, "Mods", "1111111111", "Mod.json"),
                "{ \"Name\": \"Cached Mod\", \"Description\": \"Cache test\", \"Id\": 1111111111, \"Assets\": [] }");
            modFilePath = Path.Combine(root, "Mods", "1111111111", "Data", "Units.json");
            File.WriteAllText(modFilePath, contents);
            return root;
        }

        private static string GetHash(ModFileManifest manifest, string path)
        {
            var entry = manifest.Files.FirstOrDefault(f => f.Path == path);
            Assert.IsNotNull(entry, $"manifest should contain {path}");
            return entry.Sha256;
        }

        [Test]
        public void BeginHashCachePrewarm_WarmsCacheSoCollectSkipsHashing()
        {
            string root = CreateGameRootWithModFile(out string modFilePath, "{ \"Name\": \"Unit A\" }");
            string workshopRoot = Path.Combine(_tempRoot, "SteamWorkshop", "3433472232");
            Directory.CreateDirectory(workshopRoot);
            string workshopFilePath = Path.Combine(workshopRoot, "Mod.json");
            File.WriteAllText(workshopFilePath,
                "{ \"Name\": \"Workshop Mod\", \"Description\": \"WS\", \"Id\": 3433472232, \"Assets\": [] }");

            ModFileManifest.GameRootResolver = () => root;
            ModFileManifest.ExternalModSourceResolver = _ => new[]
            {
                new ModFileManifest.ExternalModSource
                {
                    SourceRoot = workshopRoot,
                    DestinationFolder = "3433472232",
                    ModName = "Workshop Mod"
                }
            };

            ModFileManifest.BeginHashCachePrewarm();
            Assert.IsTrue(ModFileManifest.WaitForPrewarmForTests(10000),
                "prewarm should complete promptly for a tiny mods folder");
            Assert.IsTrue(File.Exists(ModFileManifest.HashCachePathForTests),
                "prewarm should persist the warmed hash cache");

            // Tamper with both files while keeping size and mtime identical —
            // if Collect() returns the ORIGINAL hashes, it must have served
            // them from the prewarmed cache instead of re-hashing.
            string expectedModHash = Sha256Hex("{ \"Name\": \"Unit A\" }");
            var modWriteTime = File.GetLastWriteTimeUtc(modFilePath);
            File.WriteAllText(modFilePath, "{ \"Name\": \"Unit B\" }");
            File.SetLastWriteTimeUtc(modFilePath, modWriteTime);

            var manifest = ModFileManifest.Collect();

            Assert.AreEqual(expectedModHash, GetHash(manifest, "1111111111/Data/Units.json"),
                "Collect() should serve the prewarmed hash without re-hashing");
            Assert.IsNotNull(manifest.Files.FirstOrDefault(f => f.Path == "3433472232/Mod.json"),
                "prewarm must not change which files Collect() reports");
        }

        [Test]
        public void Collect_WithPrewarmInFlight_MatchesPlainCollect()
        {
            string root = CreateGameRootWithModFile(out _, "{ \"Name\": \"Unit A\" }");

            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            ModFileManifest.GameRootResolver = () => root;
            var baseline = ModFileManifest.Collect();
            string cachePath = ModFileManifest.HashCachePathForTests;

            // Genuine cold start: wipe both the in-memory and persisted cache,
            // then race Collect() against a just-started prewarm. Collect()
            // must wait for (or redo) the work and produce identical results.
            ModFileManifest.ResetResolversForTests();
            if (File.Exists(cachePath))
                File.Delete(cachePath);
            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            ModFileManifest.GameRootResolver = () => root;

            ModFileManifest.BeginHashCachePrewarm();
            var manifest = ModFileManifest.Collect();

            Assert.AreEqual(baseline.ManifestHash, manifest.ManifestHash,
                "Collect() during an in-flight prewarm must match a plain Collect()");
        }

        private static string Sha256Hex(string contents)
        {
            using (var sha = System.Security.Cryptography.SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(System.Text.Encoding.UTF8.GetBytes(contents));
                return string.Concat(hash.Select(b => b.ToString("x2")));
            }
        }

        [Test]
        public void ApplySyncPackage_DisablesExtraExternalWorkshopMod()
        {
            _tempRoot = Path.Combine(Path.GetTempPath(), "TCAMP_ModSync_" + Guid.NewGuid().ToString("N"));
            string hostRoot = Path.Combine(_tempRoot, "Host");
            string clientRoot = Path.Combine(_tempRoot, "Client");
            string extraWorkshopRoot = Path.Combine(_tempRoot, "SteamWorkshop", "2222222222");
            Directory.CreateDirectory(Path.Combine(hostRoot, "Mods", "1111111111", "Data"));
            Directory.CreateDirectory(Path.Combine(clientRoot, "Mods"));
            Directory.CreateDirectory(Path.Combine(extraWorkshopRoot, "Data"));

            File.WriteAllText(Path.Combine(hostRoot, "ModLoadOrder.json"),
                "{\"Mods\":[{\"Name\":\"Host Mod\",\"IsEnabled\":true}]}");
            File.WriteAllText(Path.Combine(hostRoot, "Mods", "1111111111", "Mod.json"),
                "{ \"Name\": \"Host Mod\", \"Description\": \"Host\", \"Id\": 1111111111, \"Assets\": [] }");
            File.WriteAllText(Path.Combine(hostRoot, "Mods", "1111111111", "Data", "Host.json"), "{}");

            File.WriteAllText(Path.Combine(clientRoot, "ModLoadOrder.json"),
                "{\"Mods\":[{\"Name\":\"Extra Workshop\",\"IsEnabled\":true}]}");
            File.WriteAllText(Path.Combine(extraWorkshopRoot, "Mod.json"),
                "{ \"Name\": \"Extra Workshop\", \"Description\": \"Extra\", \"Id\": 2222222222, \"Assets\": [] }");
            File.WriteAllText(Path.Combine(extraWorkshopRoot, "Data", "Extra.json"), "{}");

            ModFileManifest.GameRootResolver = () => hostRoot;
            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            var hostManifest = ModFileManifest.Collect();

            ModFileManifest.GameRootResolver = () => clientRoot;
            ModFileManifest.ExternalModSourceResolver = _ => new[]
            {
                new ModFileManifest.ExternalModSource
                {
                    SourceRoot = extraWorkshopRoot,
                    DestinationFolder = "2222222222",
                    ModName = "Extra Workshop"
                }
            };
            var clientManifest = ModFileManifest.Collect();

            ModFileManifest.GameRootResolver = () => hostRoot;
            ModFileManifest.ExternalModSourceResolver = _ => Enumerable.Empty<ModFileManifest.ExternalModSource>();
            byte[] package = hostManifest.BuildSyncPackage(clientManifest);

            ModFileManifest.GameRootResolver = () => clientRoot;
            ModFileManifest.ExternalModSourceResolver = _ => new[]
            {
                new ModFileManifest.ExternalModSource
                {
                    SourceRoot = extraWorkshopRoot,
                    DestinationFolder = "2222222222",
                    ModName = "Extra Workshop"
                }
            };

            var result = ModFileManifest.ApplySyncPackage(package, hostManifest.ManifestHash);

            Assert.IsTrue(result.Success, result.Message);
            Assert.IsTrue(File.Exists(Path.Combine(clientRoot, "Mods", "1111111111", "Mod.json")));
            string loadOrder = File.ReadAllText(Path.Combine(clientRoot, "ModLoadOrder.json"));
            StringAssert.Contains("Host Mod", loadOrder);
            StringAssert.Contains("Extra Workshop", loadOrder);
            StringAssert.Contains("false", loadOrder);
        }
    }
}
