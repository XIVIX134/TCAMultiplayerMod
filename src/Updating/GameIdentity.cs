using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Updating
{
    public sealed class GameIdentity
    {
        public string Version;
        public string ModuleId;
        public string Sha256;
        // null: no branch evidence; unknown: explicit but unsupported/conflicting evidence.
        public string Branch;
        public string SteamBuild;
        public string AssemblyPath;
        public string SteamManifestPath;
        public string SteamManifestIdentity;
        public bool IsValid => !string.IsNullOrWhiteSpace(Version) && Guid.TryParse(ModuleId, out var id)
            && id != Guid.Empty && UpdateCatalog.IsHash(Sha256);

        public bool BuiltInCompatible => IsValid && (Branch == null || Branch == PluginMetadata.GameBranch)
            && Version == PluginMetadata.SupportedGameVersion && ModuleId == PluginMetadata.SupportedGameModuleId
            && string.Equals(Sha256, PluginMetadata.SupportedGameSha256, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrEmpty(SteamBuild) || SteamBuild == PluginMetadata.SupportedSteamBuild);

        public bool SameInstallation(GameIdentity other) => other != null && Version == other.Version
            && ModuleId == other.ModuleId && Sha256 == other.Sha256 && Branch == other.Branch
            && SteamBuild == other.SteamBuild && AssemblyPath == other.AssemblyPath
            && SteamManifestPath == other.SteamManifestPath && SteamManifestIdentity == other.SteamManifestIdentity;

        public bool FilesUnchanged() => File.Exists(AssemblyPath)
            && string.Equals(ModUpdater.ComputeFileSha256(AssemblyPath), Sha256, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrEmpty(SteamManifestPath) || (File.Exists(SteamManifestPath)
                && ManifestIdentity(File.ReadAllText(SteamManifestPath)) == SteamManifestIdentity));

        // Called on Unity's main thread. No game-specific type or Steam DLL version dependency.
        public static GameIdentity Capture(string version, string dataPath)
        {
            var identity = new GameIdentity { Version = version,
                AssemblyPath = Path.GetFullPath(Path.Combine(dataPath, "Managed", "Assembly-CSharp.dll")) };
            try
            {
                var assembly = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "Assembly-CSharp")
                    ?? Assembly.ReflectionOnlyLoadFrom(identity.AssemblyPath);
                identity.ModuleId = assembly.ManifestModule.ModuleVersionId.ToString("D");
                identity.Sha256 = ModUpdater.ComputeFileSha256(identity.AssemblyPath);
                ReadSteam(identity);
                var gameDirectory = Directory.GetParent(Path.GetFullPath(dataPath));
                var steamApps = gameDirectory?.Parent?.Parent;
                if (steamApps != null && steamApps.Name.Equals("steamapps", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var path in Directory.EnumerateFiles(steamApps.FullName, "appmanifest_*.acf"))
                    {
                        string text = File.ReadAllText(path);
                        if (!string.Equals(ManifestValue(text, "installdir"), gameDirectory.Name, StringComparison.OrdinalIgnoreCase)) continue;
                        identity.SteamManifestPath = path;
                        identity.SteamManifestIdentity = ManifestIdentity(text);
                        string build = ManifestValue(text, "buildid");
                        string branch = MapSteamBranch(ManifestValue(text, "BetaKey"));
                        if (string.IsNullOrEmpty(build) || ManifestValue(text, "StateFlags") != "4"
                            || (identity.Branch != null && identity.Branch != branch)
                            || (!string.IsNullOrEmpty(identity.SteamBuild) && identity.SteamBuild != build))
                            identity.Branch = "unknown";
                        else { identity.Branch = branch; identity.SteamBuild = build; }
                        break;
                    }
                }
            }
            catch (Exception ex) { identity.Branch = "unknown"; Log.Warning("UPDATER", "Game detection failed: " + ex.Message); }
            return identity;
        }

        public static string MapSteamBranch(string branch) => string.IsNullOrEmpty(branch) || branch == "public" ? "S"
            : branch == "testers" ? "T" : "unknown";

        private static void ReadSteam(GameIdentity identity)
        {
            try
            {
                var steam = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name.StartsWith("Facepunch.Steamworks", StringComparison.Ordinal));
                var client = steam?.GetType("Steamworks.SteamClient");
                if (!(client?.GetProperty("IsValid")?.GetValue(null) is bool valid) || !valid) return;
                var apps = steam.GetType("Steamworks.SteamApps");
                var branchProperty = apps?.GetProperty("CurrentBetaName");
                var buildProperty = apps?.GetProperty("BuildId");
                if (branchProperty == null || buildProperty == null) return;
                string branch = branchProperty.GetValue(null) as string;
                string build = Convert.ToString(buildProperty.GetValue(null), System.Globalization.CultureInfo.InvariantCulture);
                if (!Regex.IsMatch(build ?? "", @"\A[1-9]\d*\z")) return;
                identity.Branch = MapSteamBranch(branch);
                identity.SteamBuild = build;
            }
            catch { /* Steam unavailable is not evidence of Stable. Match verified files instead. */ }
        }

        internal static string ManifestValue(string text, string key) => Regex.Match(text ?? "",
            "\"" + Regex.Escape(key) + "\"\\s*\"([^\"]*)\"", RegexOptions.IgnoreCase).Groups[1].Value;
        internal static string ManifestIdentity(string text) => ManifestValue(text, "buildid") + "|"
            + ManifestValue(text, "BetaKey") + "|" + ManifestValue(text, "StateFlags");
    }
}
