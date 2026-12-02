using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Falcon;
using Falcon.Constants;
using Newtonsoft.Json;
using TCAMultiplayer.Core;
using TCAMultiplayer.Updating;
using UnityEngine;

namespace TCAMultiplayer.Compatibility
{
    public static class ModProfileRuntime
    {
        public static ModContentStore Store { get; private set; }
        public static ModProfileManifest Active { get; private set; }
        public static string GameKey => Application.version + "/" + typeof(GameData).Assembly.ManifestModule.ModuleVersionId.ToString("D");
        public static bool IsProfileActive => Active != null;
        public static bool LoadComplete { get; private set; }
        public static string Error { get; private set; }
        public static string ActivationNotice { get; private set; }
        public static ModJoinIntent Rejoin { get; private set; }
        private static readonly List<FileSystemWatcher> Watchers = new List<FileSystemWatcher>();
        private static readonly HashSet<string> Watched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        private static volatile bool _changed;
        private static readonly List<GameMod> Attempted = new List<GameMod>();
        private static string _profileRoot, _leasePath;
        private static bool _restartPending;
        public static bool ContentChanged => _changed;
        internal static bool PreserveNormalOrder { get; private set; }

        public static void Initialize()
        {
            Shutdown();
            Store = new ModContentStore(Path.Combine(BepInEx.Paths.CachePath, "TCAMP", "ModSync"),
                Math.Max(256, ModConfig.ModCacheLimitMiB?.Value ?? 8192) * 1024L * 1024L);
            Active = null; LoadComplete = false; Error = null; ActivationNotice = null; _changed = false; Rejoin = null;
            PreserveNormalOrder = Environment.GetCommandLineArgs().Contains("--tcamp-mod-return-normal");
            ModManifestCollector.RestartRequired = false;
            string argument = Environment.GetCommandLineArgs().FirstOrDefault(a => a.StartsWith("--tcamp-mod-activation=", StringComparison.Ordinal));
            if (argument == null) return; // A normal launch always selects the user's normal setup.
            try
            {
                if (GameData.Core != null) throw new InvalidOperationException("The game loaded mods before profile isolation was installed.");
                var ticket = ModActivationJournal.Consume(Store.Root, argument.Substring("--tcamp-mod-activation=".Length), GameKey, DateTime.UtcNow);
                var profile = Store.ReadProfile(ticket.Profile, GameKey);
                if (!Store.VerifyProfile(profile, CancellationToken.None)) throw new InvalidDataException("Lobby files failed verification. Normal mods restored.");
                Active = profile; _profileRoot = Store.ProfileRoot(profile.Hash); Rejoin = ticket.Join;
                _leasePath = ModActivationJournal.Lease(Store.Root, profile.Hash);
                // The approved order is scoped to our copy; native saves never reach the personal file.
                var order = new { Mods = profile.Mods.Select(m => new { Name = m.Name, IsEnabled = true }).ToArray() };
                ModStoragePaths.WriteAtomic(Path.Combine(_profileRoot, "ModLoadOrder.json"), Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(order)));
                Log.Info("MOD-PROFILE", "Selected isolated lobby profile " + profile.Hash + " (" + profile.Mods.Count + " mods)");
            }
            catch (Exception ex) { Active = null; Rejoin = null; PreserveNormalOrder = true; ActivationNotice = ex.Message; Log.Warning("MOD-PROFILE", ActivationNotice); }
        }

        public static string ModsPath() => IsProfileActive ? Path.Combine(_profileRoot, "mods") : Directories.ModsLoadPath;
        public static string OrderPath() => IsProfileActive ? Path.Combine(_profileRoot, "ModLoadOrder.json") : Directories.ModLoadOrderFilePath;
        public static bool IncludeWorkshop(bool initialized) => initialized && !IsProfileActive;
        internal static void BeginLoad()
        {
            LoadComplete = false; Error = null; Attempted.Clear();
            foreach (var watcher in Watchers) watcher.Dispose(); Watchers.Clear(); Watched.Clear();
            _changed = false;
        }
        internal static void BeforeModLoad(GameMod mod)
        {
            if (mod == null || mod.Paths == null || string.IsNullOrWhiteSpace(mod.Paths.BasePath)) return;
            string fullPath;
            try { fullPath = Path.GetFullPath(mod.Paths.BasePath); }
            catch (Exception ex) { Log.Warning("MOD-PROFILE", $"Skipping invalid mod path '{mod.Paths.BasePath}': {ex.Message}"); return; }
            if (string.Equals(fullPath, Path.GetFullPath(Directories.CoreModPath), StringComparison.OrdinalIgnoreCase)) return;
            Attempted.Add(mod);
            if (!Directory.Exists(fullPath)) return;
            if (Watched.Add(fullPath))
            {
                try
                {
                    var watcher = new FileSystemWatcher(fullPath) { IncludeSubdirectories = true,
                        NotifyFilter = NotifyFilters.FileName | NotifyFilters.DirectoryName | NotifyFilters.LastWrite | NotifyFilters.Size };
                    watcher.Changed += (_, __) => _changed = true; watcher.Created += (_, __) => _changed = true;
                    watcher.Deleted += (_, __) => _changed = true; watcher.Renamed += (_, __) => _changed = true;
                    watcher.Error += (_, __) => _changed = true; watcher.EnableRaisingEvents = true; Watchers.Add(watcher);
                }
                catch (Exception ex)
                {
                    Log.Warning("MOD-PROFILE", $"Could not watch mod folder '{fullPath}': {ex.Message}");
                }
            }
        }
        // A catalog-approved game build starts gameplay only after the update check,
        // when the native loader has already finished without these hooks. Adopt that
        // completed normal load instead of waiting for an EndLoad that cannot arrive.
        internal static void AdoptCompletedNativeLoad()
        {
            if (LoadComplete || GameData.Core == null
                || !(HarmonyLib.AccessTools.Field(typeof(GameData), "WasInitialLoadCompleted")?.GetValue(null) is bool loaded && loaded)) return;
            BeginLoad();
            if (GameData.Mods != null)
            {
                foreach (var mod in GameData.Mods.ToArray())
                    if (mod != null && !mod.IsDuplicate && (mod.IsEnabled || mod.HasError)) BeforeModLoad(mod);
            }
            EndLoad();
        }

        internal static void EndLoad()
        {
            LoadComplete = true;
            if (GameData.Core == null || !GameData.Core.IsLoaded || GameData.Core.HasError) Error = "Core game data did not load successfully.";
            if (Attempted.Any(m => m.HasError || !m.IsLoaded || !m.IsEnabled))
            {
                if (Active != null) Error = "A required lobby mod did not load successfully. Return to normal mods and review the host's setup.";
                else ActivationNotice = "Some normal mods did not load and are not included in the active multiplayer setup.";
            }
            if (Active != null)
            {
                var loaded = GameData.Mods.Where(m => m.IsEnabled && m.IsLoaded && !m.HasError && !m.IsDuplicate).ToArray();
                if (!loaded.Select(m => m.Definition.Name).SequenceEqual(Active.Mods.Select(m => m.Name)))
                    Error = "The native loaded mod list or order differs from the approved lobby setup.";
                for (int i = 0; i < loaded.Length && i < Active.Mods.Count; i++)
                    if (!Path.GetFullPath(loaded[i].Paths.BasePath).TrimEnd('\\', '/').Equals(
                        Path.GetFullPath(Path.Combine(_profileRoot, "mods", i.ToString("D4"))).TrimEnd('\\', '/'), StringComparison.OrdinalIgnoreCase))
                        Error = "The game loaded a mod from an unexpected source.";
            }
            Log.Info("MOD-PROFILE", "Native load complete: " + (Active?.Mods.Count.ToString() ?? "normal") + "; " + (Error ?? "verified native state"));
            PreserveNormalOrder = false;
        }
        public static List<ModProfileSource> CaptureSources()
        {
            if (!LoadComplete || !string.IsNullOrEmpty(Error) || _changed) throw new InvalidOperationException(Error ?? "Mods are loading or changed since loading. Restart before joining.");
            return GameData.Mods.Where(m => m.IsEnabled && m.IsLoaded && !m.HasError && !m.IsDuplicate).Select(m => new ModProfileSource {
                Id = m.Definition.Id != 0 ? "workshop:" + m.Definition.Id : "native:" + m.Definition.Name,
                Name = m.Definition.Name, Root = m.Paths.BasePath,
                Source = m.IsFromSteam ? "Steam Workshop " + m.Definition.Id : "Local game mod" }).ToList();
        }
        public static Task<ModProfileManifest> SnapshotAsync(CancellationToken token)
        {
            var sources = CaptureSources(); string key = GameKey; var active = Active;
            return Task.Run(() =>
            {
                if (active != null)
                {
                    if (!Store.VerifyProfile(active, token)) throw new InvalidDataException("Loaded lobby files changed. Restart with normal mods.");
                    return active;
                }
                var profile = ModProfileManifest.Capture(key, sources, Store, token);
                if (_changed) throw new InvalidDataException("Mods changed while preparing the lobby. Restart before joining.");
                return profile;
            }, token);
        }

        public static bool RestartWith(string profileHash, ModJoinIntent join, out string error)
        {
            error = null;
            try
            {
                if (UpdateHost.Instance?.Staged != null || UpdateHost.Instance?.Busy == true) throw new InvalidOperationException("Finish the TCAMP update before switching mod setups.");
                string token = null;
                if (profileHash != null)
                {
                    var profile = Store.ReadProfile(profileHash, GameKey);
                    var process = Process.GetCurrentProcess(); token = Guid.NewGuid().ToString("N");
                    var ticket = new ModActivation { Token = token, Profile = profileHash, Game = GameKey, CreatedUtc = DateTime.UtcNow,
                        ParentPid = process.Id, ParentStarted = process.StartTime.ToUniversalTime().Ticks, Join = join };
                    ModStoragePaths.WriteAtomic(Path.Combine(Store.Root, "activation.json"), Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(ticket)));
                }
                return RestartProcess(token, out error);
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }
        private static bool RestartProcess(string activation, out string error)
        {
            error = null;
            if (_restartPending) { error = "Restart already requested."; return false; }
            try
            {
                var process = Process.GetCurrentProcess();
                var args = Environment.GetCommandLineArgs().Skip(1).Where(a => !a.StartsWith("--tcamp-mod-activation=", StringComparison.Ordinal) && a != "--tcamp-mod-return-normal").ToList();
                if (activation != null) args.Add("--tcamp-mod-activation=" + activation);
                else args.Add("--tcamp-mod-return-normal");
                var request = new { Pid = process.Id, Started = process.StartTime.ToUniversalTime().Ticks,
                    Exe = process.MainModule.FileName, Args = string.Join(" ", args.Select(UpdateInstaller.QuoteArgument)),
                    GameAssembly = Path.Combine(Application.dataPath, "Managed", "Assembly-CSharp.dll"),
                    GameHash = ModUpdater.ComputeFileSha256(Path.Combine(Application.dataPath, "Managed", "Assembly-CSharp.dll")) };
                string requestPath = Path.Combine(Store.Root, "restart.json");
                ModStoragePaths.WriteAtomic(requestPath, Encoding.UTF8.GetBytes(JsonConvert.SerializeObject(request)));
                string script = BuildRestartScript(requestPath);
                var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), @"WindowsPowerShell\v1.0\powershell.exe"),
                    "-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)))
                    { UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden };
                foreach (string key in start.EnvironmentVariables.Keys.Cast<string>().Where(k => k.StartsWith("DOORSTOP", StringComparison.OrdinalIgnoreCase)).ToArray()) start.EnvironmentVariables.Remove(key);
                using (var helper = Process.Start(start)) if (helper == null || helper.WaitForExit(250)) throw new IOException("The restart helper could not start.");
                _restartPending = true; Application.Quit(); return true;
            }
            catch (Exception ex) { error = ex.Message; return false; }
        }

        // Encode requestPath as Base64 ([A-Za-z0-9+/=]) so Unicode curly single
        // quotes or PowerShell metacharacters in the install path cannot inject code.
        internal static string BuildRestartScript(string requestPath)
        {
            string encodedRequest = Convert.ToBase64String(Encoding.UTF8.GetBytes(requestPath ?? throw new ArgumentNullException(nameof(requestPath))));
            return @"$ErrorActionPreference='Stop';$rp=[Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('" + encodedRequest + @"'));$r=[IO.File]::ReadAllText($rp,[Text.Encoding]::UTF8)|ConvertFrom-Json;
$deadline=[DateTime]::UtcNow.AddMinutes(30);while($true){$p=Get-Process -Id $r.Pid -ErrorAction SilentlyContinue;if(!$p -or $p.StartTime.ToUniversalTime().Ticks -ne $r.Started){break};if([DateTime]::UtcNow -gt $deadline){exit 1};Start-Sleep -Milliseconds 500};
$s=[IO.File]::OpenRead($r.GameAssembly);$sha=[Security.Cryptography.SHA256]::Create();try{$hash=[BitConverter]::ToString($sha.ComputeHash($s)).Replace('-','').ToLowerInvariant()}finally{$s.Dispose();$sha.Dispose()};if($hash -ne $r.GameHash){exit 1};
$i=[Diagnostics.ProcessStartInfo]::new();$i.FileName=$r.Exe;$i.Arguments=$r.Args;$i.WorkingDirectory=[IO.Path]::GetDirectoryName($r.Exe);$i.UseShellExecute=$false;$i.WindowStyle='Hidden';foreach($k in @($i.EnvironmentVariables.Keys)){if($k -like 'DOORSTOP*' -or $k -eq 'BEPINEX_DOORSTOP_DISABLE'){$i.EnvironmentVariables.Remove($k)}};[Diagnostics.Process]::Start($i)|Out-Null;";
        }
        public static HashSet<string> ProtectedProfiles()
        {
            var result = ModActivationJournal.Protected(Store.Root); if (Active != null) result.Add(Active.Hash); return result;
        }
        public static void Shutdown()
        {
            foreach (var watcher in Watchers) watcher.Dispose(); Watchers.Clear(); Watched.Clear();
            if (_leasePath != null) { try { File.Delete(_leasePath); } catch (IOException) { } _leasePath = null; }
        }

    }
    public sealed class ModJoinIntent { public string Transport, Address, Manifest; public int Port; public ulong Session, SteamLobbyId; public bool Host; }
    public sealed class ModActivation
    {
        public string Token, Profile, Game;
        public DateTime CreatedUtc;
        public int ParentPid;
        public long ParentStarted;
        public bool Consumed;
        public ModJoinIntent Join;
    }
}
