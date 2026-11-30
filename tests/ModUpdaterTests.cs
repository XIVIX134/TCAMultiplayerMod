using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using NUnit.Framework;
using TCAMultiplayer.Core;
using TCAMultiplayer.Updating;

namespace TCAMP.Tests
{
    [TestFixture]
    public class ModUpdaterTests
    {
        private string _dir, _target;
        private GameIdentity _game;
        private readonly string _hash = new string('a', 64);
        [SetUp] public void Setup()
        {
            // Exercise literal-path handling, including characters that broke the old batch helper
            // and Unicode curly single quotes that terminate PowerShell string literals.
            _dir = Path.Combine(Path.GetTempPath(), "TCAMP updater ' \u2018\u2019 ! & % [" + Guid.NewGuid().ToString("N") + "]");
            Directory.CreateDirectory(_dir);
            _target = Path.Combine(_dir, "TCAMP.dll");
            File.WriteAllText(_target, "old plugin");
            string gamePath = Path.Combine(_dir, "Assembly-CSharp.dll");
            File.WriteAllText(gamePath, "verified game");
            _game = new GameIdentity { Version = "0.18.2.1T", ModuleId = Guid.NewGuid().ToString("D"),
                AssemblyPath = gamePath, Sha256 = ModUpdater.ComputeFileSha256(gamePath), Branch = "T", SteamBuild = "1234" };
        }
        [TearDown] public void Cleanup() { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); }

        [TestCase("1.4.2-S", true)] [TestCase("v1.4.2-T", true)] [TestCase("0.0.0-T", true)]
        [TestCase("1.4.2", false)] [TestCase("1.4.2.1", false)] [TestCase("1.4.2-preview", false)]
        [TestCase("1.4.2-T+hash", false)] [TestCase("01.4.2-T", false)] [TestCase("1.4.2-t", false)]
        [TestCase("1.4.2-X", false)] [TestCase("1.4.2-T\n", false)] [TestCase("999999999999.0.0-T", false)]
        public void VersionLabelsAreStrict(string value, bool valid) => Assert.AreEqual(valid, ReleaseVersion.TryParse(value, out _));

        private UpdatePackage Package(string version, string branch = "T", string hash = null)
        {
            return new UpdatePackage { Version = version, Branch = branch, Approved = true, Readiness = "recommended", MinimumUpdater = 1,
                NetworkRevision = "5", PackageName = "TCAMP-v" + version + "-plugin.zip", PackageUrl = "https://example.test/" + version + ".zip",
                PackageSize = 100, PackageSha256 = _hash, PluginSha256 = hash ?? _hash,
                Games = new List<GameBuild> { new GameBuild { Version = _game.Version, ModuleId = _game.ModuleId,
                    Sha256 = _game.Sha256, SteamBuild = _game.SteamBuild } } };
        }
        private UpdateCatalog Catalog(params UpdatePackage[] packages) => UpdateCatalog.Parse(JsonConvert.SerializeObject(new UpdateCatalog { Schema = 1, Packages = packages.ToList() }));

        [Test] public void FiltersBranchAndExactBuildBeforeComparingNumericVersions()
        {
            var wrongBuild = Package("99.0.0-T"); wrongBuild.Games[0].Sha256 = new string('b', 64);
            var catalog = Catalog(Package("100.0.0-S", "S"), wrongBuild, Package("1.9.0-T"), Package("1.10.0-T"));
            var result = catalog.Select(_game, "1.8.0-T", "old", true, false);
            Assert.AreEqual("1.10.0-T", result.Package.Version);
            Assert.AreEqual(UpdateAction.Upgrade, result.Action);
            _game.Branch = "S";
            result = catalog.Select(_game, "1.8.0-T", "old", true, true);
            Assert.AreEqual("100.0.0-S", result.Package.Version);
            Assert.AreEqual(UpdateAction.CompatibilitySwitch, result.Action);
        }

        [Test] public void RejectsUnverifiedSteamBuildEvenWhenFilesMatch()
        {
            var catalog = Catalog(Package("1.1.0-T")); _game.SteamBuild = "9999";
            Assert.IsNull(catalog.Select(_game, "1.0.0-T", "old", false, true).Package);
        }

        [Test] public void OfflineSteamRequiresAnUnambiguousFingerprint()
        {
            var stable = Package("1.4.2-S", "S"); var test = Package("1.4.2-T");
            _game.Branch = null; _game.SteamBuild = null;
            Assert.AreEqual("1.4.2-T", Catalog(test).Select(_game, "1.0.0-T", "old", true, false).Package.Version);
            Assert.IsNull(Catalog(test, stable).Select(_game, "1.0.0-T", "old", true, false).Package);
            _game.Branch = "unknown";
            Assert.IsNull(Catalog(test).Select(_game, "1.0.0-T", "old", true, false).Package);
        }

        [TestCase("", "S")] [TestCase("public", "S")] [TestCase("testers", "T")] [TestCase("beta", "unknown")]
        public void OnlyKnownSteamBranchesAreMapped(string branch, string expected) => Assert.AreEqual(expected, GameIdentity.MapSteamBranch(branch));

        [Test] public void ReadinessApprovalRevocationAndMinimumUpdaterAreIndependentOfBranch()
        {
            var regular = Package("1.1.0-T"); var experimental = Package("2.0.0-T"); experimental.Readiness = "experimental";
            var revoked = Package("3.0.0-T"); revoked.Revoked = true;
            var unapproved = Package("4.0.0-T"); unapproved.Approved = false;
            var unsupported = Package("5.0.0-T"); unsupported.MinimumUpdater = 2;
            var catalog = Catalog(regular, experimental, revoked, unapproved, unsupported);
            Assert.AreEqual("1.1.0-T", catalog.Select(_game, "1.0.0-T", "old", true, false).Package.Version);
            Assert.AreEqual("2.0.0-T", catalog.Select(_game, "1.0.0-T", "old", true, true).Package.Version);
        }

        [Test] public void OlderCompatibleReleaseIsNeverAnOrdinaryDowngrade()
        {
            Assert.AreEqual(UpdateAction.None, Catalog(Package("1.0.0-T")).Select(_game, "2.0.0-T", "old", true, false).Action);
            Assert.AreEqual(UpdateAction.CompatibilitySwitch, Catalog(Package("1.0.0-T")).Select(_game, "2.0.0-T", "old", false, false).Action);
        }

        [Test] public void PromotionAtSameNumberIsAnExplicitBranchSwitch()
        {
            var catalog = Catalog(Package("1.5.1-S", "S"), Package("1.5.1-T")); _game.Branch = "S";
            var result = catalog.Select(_game, "1.5.1-T", _hash, true, false);
            Assert.AreEqual(UpdateAction.CompatibilitySwitch, result.Action);
            Assert.AreEqual("1.5.1-S", result.Package.Version);
        }

        [Test] public void SameVersionHashMismatchIsRepairAndIdenticalFilesAreNoOp()
        {
            var catalog = Catalog(Package("1.0.0-T"));
            Assert.AreEqual(UpdateAction.Repair, catalog.Select(_game, "1.0.0-T", "other", true, false).Action);
            Assert.AreEqual(UpdateAction.None, catalog.Select(_game, "1.0.0-T", _hash, true, false).Action);
            Assert.IsTrue(catalog.Select(_game, "1.0.0-T", _hash, false, false).InstalledCompatible);
        }

        [Test] public void FailedPackageIsNotOfferedRepeatedly()
        {
            Assert.IsNull(Catalog(Package("1.1.0-T")).Select(_game, "1.0.0-T", "old", true, false,
                new HashSet<string> { _hash }).Package);
        }

        [Test] public void CatalogRejectsDuplicateIdentitiesKeysAndInvalidRecords()
        {
            Assert.Throws<InvalidDataException>(() => Catalog(Package("1.1.0-T"), Package("1.1.0-T")));
            Assert.Throws<Newtonsoft.Json.JsonReaderException>(() => UpdateCatalog.Parse("{\"Schema\":1,\"Schema\":2,\"Packages\":[]}"));
            foreach (Action<UpdatePackage> corrupt in new Action<UpdatePackage>[] {
                p => p.Branch = "S", p => p.PackageSha256 = "bad", p => p.PackageUrl = "http://example.test/mod.zip",
                p => p.PackageSize = 0, p => p.Readiness = "ready-ish", p => p.Games.Clear(), p => p.Games[0].ModuleId = "bad" })
            { var package = Package("1.1.0-T"); corrupt(package); Assert.Throws<InvalidDataException>(() => Catalog(package)); }
        }

        private static byte[] Zip(byte[] dll, params string[] names)
        {
            using (var memory = new MemoryStream())
            {
                using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
                    foreach (string name in names) using (var stream = zip.CreateEntry(name).Open()) stream.Write(dll, 0, dll.Length);
                return memory.ToArray();
            }
        }

        [Test] public void PackageMustHaveOneExactDllAndNoUnexpectedPayload()
        {
            byte[] dll = { 1, 2, 3 };
            CollectionAssert.AreEqual(dll, ModUpdater.ReadPluginDllFromPackage(Zip(dll, "BepInEx/plugins/TCAMP.dll")));
            CollectionAssert.AreEqual(dll, ModUpdater.ReadPluginDllFromPackage(Zip(dll, "BepInEx\\plugins\\TCAMP.dll", "README.txt")),
                "Windows PowerShell 5.1 backslash ZIP entries must be accepted after normalization");
            foreach (string[] names in new[] { new[] { "../TCAMP.dll" }, new[] { "BepInEx\\..\\TCAMP.dll" },
                new[] { "/BepInEx/plugins/TCAMP.dll" }, new[] { "C:/BepInEx/plugins/TCAMP.dll" },
                new[] { "TCAMP.dll" }, new[] { "BepInEx/plugins/TCAMP.dll", "TCAMP.dll" },
                new[] { "BepInEx/plugins/TCAMP.dll", "BepInEx/plugins/other.dll" }, new[] { "README.txt" } })
                Assert.Throws<InvalidDataException>(() => ModUpdater.ReadPluginDllFromPackage(Zip(dll, names)));
        }

        [Test] public void LauncherBuilders_RejectInvalidStageIdAndEncodeUnicodeQuotesSafely()
        {
            Assert.Throws<InvalidDataException>(() => UpdateInstaller.BuildApplyCommand("a.ps1", "b.json", "bad'; calc #"));
            Assert.IsFalse(UpdateInstaller.IsValidStageId("not-hex"));
            string trickyPath = @"C:\Users\O'Neil\O\u2019Neil\dir $(calc); & [1]\TCAMP.dll".Replace(@"\u2019", "\u2019");
            string validId = new string('a', 32);
            string applyCmd = UpdateInstaller.BuildApplyCommand(trickyPath + ".apply.ps1", trickyPath + ".update.json", validId);
            StringAssert.DoesNotContain("\u2019", applyCmd);
            StringAssert.DoesNotContain("$(calc)", applyCmd);
            string restartScript = TCAMultiplayer.Compatibility.ModProfileRuntime.BuildRestartScript(trickyPath);
            StringAssert.DoesNotContain("\u2019", restartScript);
            StringAssert.DoesNotContain("$(calc)", restartScript);
        }

        [Test] public void DownloadLimitIsEnforcedWhileReading()
        {
            using (var stream = new MemoryStream(new byte[20]))
                Assert.Throws<InvalidDataException>(() => ModUpdater.ReadBounded(stream, 10, CancellationToken.None));
        }

        private UpdateSettings Settings() => new UpdateSettings { CurrentVersion = "0.9.0-T", CurrentPluginPath = _target, CatalogUrl = "https://example.test/updates.json" };

        [Test] public async Task DownloadRevalidatesApprovalHashAndGameBeforeStaging()
        {
            byte[] dll = File.ReadAllBytes(typeof(PluginMetadata).Assembly.Location);
            byte[] zip = Zip(dll, "BepInEx/plugins/TCAMP.dll");
            var package = Package(PluginMetadata.Version, hash: ModUpdater.ComputeSha256(dll));
            package.PackageSize = zip.Length; package.PackageSha256 = ModUpdater.ComputeSha256(zip);
            string json = JsonConvert.SerializeObject(Catalog(package));
            Func<string, int, CancellationToken, byte[]> fetch = (url, max, token) => url.EndsWith("updates.json") ? Encoding.UTF8.GetBytes(json) : zip;
            using (var updater = new ModUpdater(Settings(), fetch))
            {
                var decision = await updater.CheckAsync(_game);
                Assert.AreEqual(PluginMetadata.Version, decision.Package.Version);
                package.Revoked = true; json = JsonConvert.SerializeObject(Catalog(package));
                Assert.ThrowsAsync<InvalidDataException>(async () => await updater.StageAsync(decision, _game));
                package.Revoked = false; json = JsonConvert.SerializeObject(Catalog(package));
                byte[] original = zip; zip = zip.Take(zip.Length - 1).ToArray();
                Assert.ThrowsAsync<InvalidDataException>(async () => await updater.StageAsync(decision, _game));
                zip = original;
                var stage = await updater.StageAsync(decision, _game);
                Assert.AreEqual(package.PluginSha256, ModUpdater.ComputeFileSha256(stage.PendingPath));
                Assert.AreEqual("old plugin", File.ReadAllText(_target));
                Assert.IsNotNull(UpdateInstaller.Resume(_target, _game));
                File.AppendAllText(_game.AssemblyPath, "changed");
                Assert.ThrowsAsync<InvalidDataException>(async () => await updater.StageAsync(decision, _game));
                Assert.IsFalse(UpdateInstaller.StartApply(stage, _game, out _));
            }
        }

        private StagedUpdate Stage(bool compatible = true)
        {
            // Using a real release DLL also exercises PE/assembly-version validation.
            return UpdateInstaller.Stage(_target, "0.9.0-T", ModUpdater.ComputeFileSha256(_target), PluginMetadata.Version,
                File.ReadAllBytes(typeof(PluginMetadata).Assembly.Location), _game, compatible);
        }

        private int Apply(StagedUpdate stage, bool restartStub = false)
        {
            stage.ProcessId = int.MaxValue;
            if (restartStub)
            {
                stage.RestartExecutable = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe");
                stage.RestartArguments = "-NoProfile -NonInteractive -Command exit 0";
            }
            UpdateInstaller.WriteJson(_target + ".update.json", stage);
            string command = UpdateInstaller.BuildApplyCommand(_target + ".apply.ps1", _target + ".update.json", stage.Id, noRestart: !restartStub);
            var info = new ProcessStartInfo("powershell.exe", "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand "
                + Convert.ToBase64String(Encoding.Unicode.GetBytes(command))) { UseShellExecute = false, CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden, RedirectStandardOutput = true, RedirectStandardError = true };
            using (var process = Process.Start(info))
            {
                var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(20000)) { process.Kill(); Assert.Fail("Update helper timed out"); }
                // Keep the expected failure cases quiet; the durable result file is asserted below.
                _ = stdout.Result; _ = stderr.Result;
                return process.ExitCode;
            }
        }

        [Test] public void ActualHelperReplacesAtomicallyKeepsBackupAndTracksStartup()
        {
            var stage = Stage();
            Assert.AreEqual(0, Apply(stage));
            Assert.AreEqual(stage.PluginSha256, ModUpdater.ComputeFileSha256(_target));
            Assert.AreEqual("old plugin", File.ReadAllText(stage.PreviousPath));
            Assert.IsNull(UpdateInstaller.BeginStartup(_target));
            Assert.IsNotNull(UpdateInstaller.BeginStartup(_target), "Uncompleted initialization must be detected on next launch");
            UpdateInstaller.MarkHealthy(_target);
            Assert.IsNull(UpdateInstaller.BeginStartup(_target));
        }

        [TestCase("game")] [TestCase("pending")] [TestCase("target")] [TestCase("locked")]
        public void ActualHelperLeavesOldInstallationOnFailedPreconditions(string failure)
        {
            var stage = Stage();
            if (failure == "game") File.AppendAllText(_game.AssemblyPath, "changed");
            if (failure == "pending") File.AppendAllText(stage.PendingPath, "corrupt");
            if (failure == "target") File.AppendAllText(_target, "manual change");
            string before = ModUpdater.ComputeFileSha256(_target);
            using (failure == "locked" ? new FileStream(_target, FileMode.Open, FileAccess.Read, FileShare.Read) : null)
                Assert.AreNotEqual(0, Apply(stage));
            Assert.AreEqual(before, ModUpdater.ComputeFileSha256(_target));
            StringAssert.StartsWith("Update stopped:", File.ReadAllText(_target + ".result.txt"));
            if (failure == "game") StringAssert.Contains("Game files changed", File.ReadAllText(_target + ".result.txt"));
            if (failure == "pending") StringAssert.Contains("checksum mismatch", File.ReadAllText(_target + ".result.txt"));
            if (failure == "target") StringAssert.Contains("Installed plugin changed", File.ReadAllText(_target + ".result.txt"));
        }

        [Test] public void CompatibleBackupIsStagedAndRestoredAfterFailedStartup()
        {
            byte[] dll = File.ReadAllBytes(typeof(PluginMetadata).Assembly.Location);
            byte[] previous = dll.Concat(new byte[] { 42 }).ToArray();
            File.WriteAllBytes(_target, previous);
            var stage = UpdateInstaller.Stage(_target, PluginMetadata.Version, ModUpdater.ComputeSha256(previous),
                PluginMetadata.Version, dll, _game, true);
            Assert.AreEqual(0, Apply(stage));
            UpdateInstaller.BeginStartup(_target);
            Assert.IsNotNull(UpdateInstaller.BeginStartup(_target));
            var rollback = UpdateInstaller.Recover(_target, _game);
            Assert.IsNotNull(rollback);
            int result = Apply(rollback);
            Assert.AreEqual(0, result, File.ReadAllText(_target + ".result.txt"));
            CollectionAssert.AreEqual(previous, File.ReadAllBytes(_target));
            Assert.IsFalse(rollback.PreviousCompatible, "Do not offer a failed new release as the next rollback");
        }

        [Test] public async Task CancellationDoesNotStageAnUpdate()
        {
            using (var entered = new ManualResetEventSlim())
            using (var updater = new ModUpdater(Settings(), (url, limit, token) => {
                entered.Set(); token.WaitHandle.WaitOne(); token.ThrowIfCancellationRequested(); return new byte[0]; }))
            {
                var check = updater.CheckAsync(_game);
                Assert.IsTrue(entered.Wait(5000)); updater.Dispose();
                try { await check; Assert.Fail("Expected cancellation"); } catch (OperationCanceledException) { }
                Assert.IsFalse(File.Exists(_target + ".pending"));
            }
        }

        [Test] public void RecoveryNeverRestoresAnIncompatibleBackup()
        {
            var stage = Stage(false); Assert.AreEqual(0, Apply(stage));
            Assert.IsNull(UpdateInstaller.Recover(_target, _game));
            Assert.IsTrue(UpdateInstaller.ReadFailedPackages(_target, _game.Sha256).Contains(stage.PluginSha256));
        }

        [Test] public void ExternalHelperRestoresBackupWhenNewProcessCannotInitializePlugin()
        {
            var stage = Stage();
            int result = Apply(stage, restartStub: true);
            Assert.AreEqual(0, result, File.ReadAllText(_target + ".result.txt"));
            Assert.AreEqual("old plugin", File.ReadAllText(_target));
            StringAssert.Contains("backup restored", File.ReadAllText(_target + ".result.txt"));
            Assert.IsTrue(UpdateInstaller.ReadFailedPackages(_target, _game.Sha256).Contains(stage.PluginSha256));
        }

        [Test] public void ExternalHelperAppendsToExistingFailureRecordWithoutNesting()
        {
            string earlier = new string('e', 64);
            File.WriteAllText(_target + ".failed.json", "[\"" + _game.Sha256 + ":" + earlier + "\",\"other:" + earlier + "\"]");
            var stage = Stage();
            Assert.AreEqual(0, Apply(stage, restartStub: true), File.ReadAllText(_target + ".result.txt"));
            var record = Newtonsoft.Json.JsonConvert.DeserializeObject<string[]>(File.ReadAllText(_target + ".failed.json"));
            Assert.AreEqual(3, record.Length);
            var failed = UpdateInstaller.ReadFailedPackages(_target, _game.Sha256);
            Assert.IsTrue(failed.Contains(earlier));
            Assert.IsTrue(failed.Contains(stage.PluginSha256));
        }

        [Test] public void DamagedFailureRecordDoesNotBreakUpdateChecks()
        {
            File.WriteAllText(_target + ".failed.json", "[[\"nested\"],\"x\"]");
            Assert.DoesNotThrow(() => UpdateInstaller.ReadFailedPackages(_target, _game.Sha256));
        }

        [Test] public void GameChangeAfterFailurePreventsRollback()
        {
            var stage = Stage(); Assert.AreEqual(0, Apply(stage));
            File.AppendAllText(_game.AssemblyPath, "new game");
            Assert.IsNull(UpdateInstaller.Recover(_target, _game));
        }

        [Test] public void ManifestIdentityIgnoresLastPlayedButDetectsBranchBuildAndInstallState()
        {
            string text = "\"buildid\" \"1234\" \"BetaKey\" \"testers\" \"StateFlags\" \"4\" \"LastPlayed\" \"1\"";
            Assert.AreEqual("1234|testers|4", GameIdentity.ManifestIdentity(text));
            Assert.AreEqual(GameIdentity.ManifestIdentity(text), GameIdentity.ManifestIdentity(text.Replace("\"1\"", "\"2\"")));
            Assert.AreNotEqual(GameIdentity.ManifestIdentity(text), GameIdentity.ManifestIdentity(text.Replace("testers", "public")));
        }

        [Test] public void CatalogParse_RejectsDeeplyNestedJsonBeyondDepthLimit()
        {
            string deep = new string('[', 64) + new string(']', 64);
            Assert.Throws<JsonReaderException>(() => UpdateCatalog.Parse(deep));
        }

        [Test] public void ResolveHttpsRedirect_RejectsDowngradeAndAllowsHttpsTargets()
        {
            var origin = new Uri("https://releases.example.test/tcamp/updates.json");
            Assert.AreEqual("https://cdn.example.test/v2/mod.zip",
                ModUpdater.ResolveHttpsRedirect(origin, "https://cdn.example.test/v2/mod.zip"));
            Assert.AreEqual("https://releases.example.test/tcamp/v2/mod.zip",
                ModUpdater.ResolveHttpsRedirect(origin, "v2/mod.zip"));

            Assert.Throws<InvalidDataException>(() => ModUpdater.ResolveHttpsRedirect(origin, "http://cdn.example.test/mod.zip"));
            Assert.Throws<InvalidDataException>(() => ModUpdater.ResolveHttpsRedirect(origin, "file:///C:/Windows/win.ini"));
            Assert.Throws<InvalidDataException>(() => ModUpdater.ResolveHttpsRedirect(origin, ""));
            Assert.Throws<InvalidDataException>(() => ModUpdater.ResolveHttpsRedirect(null, "https://cdn.example.test/mod.zip"));
        }
    }
}
