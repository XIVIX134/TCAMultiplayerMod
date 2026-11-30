using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;

namespace TCAMultiplayer.Updating
{
    public sealed class StagedUpdate
    {
        public string Id;
        public string TargetPath;
        public string PendingPath;
        public string PreviousPath;
        public string PreviousVersion;
        public string PreviousSha256;
        public bool PreviousCompatible;
        public string Version;
        public string PluginSha256;
        public GameIdentity Game;
        public int ProcessId;
        public long ProcessStartTicks;
        public string RestartExecutable;
        public string RestartArguments;
        public bool Attempted;
    }

    public static class UpdateInstaller
    {
        public static StagedUpdate Stage(string target, string oldVersion, string oldHash, string version,
            byte[] dll, GameIdentity game, bool previousCompatible)
        {
            target = Path.GetFullPath(target);
            if (!ReleaseVersion.TryParse(version, out var parsed) || !game.IsValid || !game.FilesUnchanged()
                || !ModUpdater.HashEquals(ModUpdater.ComputeFileSha256(target), oldHash))
                throw new InvalidDataException("The installation changed before staging.");
            using (AcquireLock(target))
            {
                string temporary = target + ".download";
                try
                {
                    File.WriteAllBytes(temporary, dll);
                    var assembly = AssemblyName.GetAssemblyName(temporary);
                    if (assembly.Name != "TCAMP" || assembly.Version.ToString(3) != parsed.Number.ToString(3))
                        throw new InvalidDataException("Downloaded DLL identity does not match its release.");
                    var process = Process.GetCurrentProcess();
                    var stage = new StagedUpdate { Id = Guid.NewGuid().ToString("N"), TargetPath = target,
                        PendingPath = target + ".pending", PreviousPath = target + ".previous",
                        PreviousVersion = oldVersion, PreviousSha256 = oldHash, PreviousCompatible = previousCompatible,
                        Version = version, PluginSha256 = ModUpdater.ComputeSha256(dll), Game = game,
                        ProcessId = process.Id, ProcessStartTicks = process.StartTime.ToUniversalTime().Ticks,
                        RestartExecutable = process.MainModule.FileName,
                        RestartArguments = string.Join(" ", Environment.GetCommandLineArgs().Skip(1).Select(QuoteArgument)) };
                    ReplaceOrMove(temporary, stage.PendingPath);
                    WriteJson(target + ".update.json", stage);
                    using (var stream = typeof(UpdateInstaller).Assembly.GetManifestResourceStream("TCAMultiplayer.Updating.ApplyUpdate.ps1"))
                    using (var reader = new StreamReader(stream ?? throw new InvalidDataException("Missing update helper")))
                        File.WriteAllText(target + ".apply.ps1", reader.ReadToEnd(), new UTF8Encoding(false));
                    return stage;
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
        }

        public static bool StartApply(StagedUpdate stage, GameIdentity current, out string error)
        {
            error = null;
            try
            {
                if (stage == null || !IsValidStageId(stage.Id) || !stage.Game.SameInstallation(current) || !current.FilesUnchanged())
                    throw new InvalidDataException("The game changed. Download a compatible update again.");
                var disk = ReadStage(stage.TargetPath + ".update.json");
                if (disk?.Id != stage.Id || !ModUpdater.HashEquals(ModUpdater.ComputeFileSha256(stage.PendingPath), stage.PluginSha256))
                    throw new InvalidDataException("Staged files changed. Download the update again.");
                // Process metadata is refreshed when a staged update is resumed on a later launch.
                var process = Process.GetCurrentProcess();
                disk.ProcessId = process.Id;
                disk.ProcessStartTicks = process.StartTime.ToUniversalTime().Ticks;
                disk.RestartExecutable = process.MainModule.FileName;
                disk.RestartArguments = string.Join(" ", Environment.GetCommandLineArgs().Skip(1).Select(QuoteArgument));
                using (AcquireLock(stage.TargetPath)) WriteJson(stage.TargetPath + ".update.json", disk);
                string command = BuildApplyCommand(stage.TargetPath + ".apply.ps1", stage.TargetPath + ".update.json", stage.Id);
                var start = new ProcessStartInfo { FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                    @"WindowsPowerShell\v1.0\powershell.exe"), Arguments = "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand "
                    + Convert.ToBase64String(Encoding.Unicode.GetBytes(command)), UseShellExecute = false, CreateNoWindow = true,
                    WindowStyle = ProcessWindowStyle.Hidden, WorkingDirectory = Path.GetDirectoryName(stage.TargetPath) };
                foreach (var key in start.EnvironmentVariables.Keys.Cast<string>().Where(k => k.StartsWith("DOORSTOP", StringComparison.OrdinalIgnoreCase)
                    || k.Equals("BEPINEX_DOORSTOP_DISABLE", StringComparison.OrdinalIgnoreCase)).ToArray()) start.EnvironmentVariables.Remove(key);
                using (var helper = Process.Start(start))
                {
                    if (helper == null || helper.WaitForExit(300))
                        throw new IOException("The update helper could not start. Your installed files are unchanged.");
                }
                return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        public static StagedUpdate Resume(string target, GameIdentity game)
        {
            var stage = ReadStage(target + ".update.json");
            return stage != null && IsValidStageId(stage.Id) && stage.TargetPath == Path.GetFullPath(target) && stage.Game.SameInstallation(game)
                && File.Exists(stage.PendingPath) && ModUpdater.HashEquals(ModUpdater.ComputeFileSha256(stage.PendingPath), stage.PluginSha256)
                && ModUpdater.HashEquals(ModUpdater.ComputeFileSha256(target), stage.PreviousSha256) ? stage : null;
        }

        internal static bool IsValidStageId(string id)
        {
            if (string.IsNullOrEmpty(id) || id.Length != 32) return false;
            for (int i = 0; i < id.Length; i++)
            {
                char c = id[i];
                bool hex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!hex) return false;
            }
            return true;
        }

        // Encode filesystem paths as Base64 ([A-Za-z0-9+/=]) so neither ASCII
        // nor PowerShell Unicode curly single quotes, $, backticks or wildcards
        // can ever be parsed as PowerShell syntax.
        internal static string BuildApplyCommand(string scriptPath, string statePath, string updateId, bool noRestart = false)
        {
            if (!IsValidStageId(updateId))
                throw new InvalidDataException("Invalid update stage identifier.");
            string encodedScript = Convert.ToBase64String(Encoding.UTF8.GetBytes(scriptPath ?? throw new ArgumentNullException(nameof(scriptPath))));
            string encodedState = Convert.ToBase64String(Encoding.UTF8.GetBytes(statePath ?? throw new ArgumentNullException(nameof(statePath))));
            return "$s=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + encodedScript + "'));"
                + "$p=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + encodedState + "'));"
                + "& $s -StatePath $p -UpdateId '" + updateId + "'" + (noRestart ? " -NoRestart" : "");
        }

        // Returns the receipt when the previous initialization did not complete successfully.
        public static StagedUpdate BeginStartup(string target)
        {
            var receipt = ReadStage(target + ".receipt.json");
            if (receipt == null || !ModUpdater.HashEquals(ModUpdater.ComputeFileSha256(target), receipt.PluginSha256)) return null;
            if (receipt.Attempted) return receipt;
            receipt.Attempted = true;
            WriteJson(target + ".receipt.json", receipt);
            return null;
        }

        public static void MarkHealthy(string target)
        {
            var receipt = ReadStage(target + ".receipt.json");
            if (receipt != null && ModUpdater.HashEquals(ModUpdater.ComputeFileSha256(target), receipt.PluginSha256))
                File.Delete(target + ".receipt.json");
        }

        public static StagedUpdate Recover(string target, GameIdentity game)
        {
            var receipt = ReadStage(target + ".receipt.json");
            if (receipt == null || !ModUpdater.HashEquals(ModUpdater.ComputeFileSha256(target), receipt.PluginSha256)) return null;
            var failures = ReadFailures(target);
            failures.Add(game.Sha256 + ":" + receipt.PluginSha256.ToLowerInvariant());
            WriteJson(target + ".failed.json", failures.Distinct().Reverse().Take(100).Reverse().ToArray());
            if (!receipt.PreviousCompatible || !receipt.Game.SameInstallation(game) || !game.FilesUnchanged()
                || !File.Exists(receipt.PreviousPath)
                || !ModUpdater.HashEquals(ModUpdater.ComputeFileSha256(receipt.PreviousPath), receipt.PreviousSha256)) return null;
            return Stage(target, receipt.Version, receipt.PluginSha256, receipt.PreviousVersion,
                File.ReadAllBytes(receipt.PreviousPath), game, false);
        }

        public static HashSet<string> ReadFailedPackages(string target, string gameHash) => new HashSet<string>(
            ReadFailures(target).Where(s => s.StartsWith(gameHash + ":", StringComparison.OrdinalIgnoreCase))
                .Select(s => s.Substring(gameHash.Length + 1).ToLowerInvariant()), StringComparer.OrdinalIgnoreCase);

        private static List<string> ReadFailures(string target)
        {
            if (!File.Exists(target + ".failed.json")) return new List<string>();
            // A damaged record must not disable update checks and recovery forever;
            // the next recorded failure rewrites it.
            try { return JsonConvert.DeserializeObject<List<string>>(File.ReadAllText(target + ".failed.json")) ?? new List<string>(); }
            catch (JsonException) { return new List<string>(); }
        }
        private static StagedUpdate ReadStage(string path) => File.Exists(path)
            ? JsonConvert.DeserializeObject<StagedUpdate>(File.ReadAllText(path)) : null;
        internal static FileStream AcquireLock(string target) => new FileStream(target + ".update.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        internal static void WriteJson(string path, object value)
        {
            string temp = path + ".new";
            File.WriteAllText(temp, JsonConvert.SerializeObject(value, Formatting.Indented), new UTF8Encoding(false));
            ReplaceOrMove(temp, path);
        }
        private static void ReplaceOrMove(string source, string target)
        { if (File.Exists(target)) File.Replace(source, target, null); else File.Move(source, target); }

        internal static string QuoteArgument(string value)
        {
            // Windows command-line quoting; values never go through cmd.exe or script interpolation.
            var result = new StringBuilder("\"");
            int slashes = 0;
            foreach (char c in value)
            {
                if (c == '\\') { slashes++; continue; }
                result.Append('\\', c == '"' ? slashes * 2 + 1 : slashes); result.Append(c); slashes = 0;
            }
            return result.Append('\\', slashes * 2).Append('"').ToString();
        }
    }
}
