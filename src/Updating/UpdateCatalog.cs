using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TCAMultiplayer.Updating
{
    public sealed class GameBuild
    {
        public string Version;
        public string ModuleId;
        public string Sha256;
        public string SteamBuild;
        public bool Matches(GameIdentity game) => game != null && Version == game.Version
            && string.Equals(ModuleId, game.ModuleId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(Sha256, game.Sha256, StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrEmpty(game.SteamBuild) || SteamBuild == game.SteamBuild);
    }

    public sealed class UpdatePackage
    {
        public string Version;
        public string Branch;
        public bool Approved;
        public bool Revoked;
        public string Readiness;
        public int MinimumUpdater;
        public string NetworkRevision;
        public List<GameBuild> Games;
        public string PackageName;
        public string PackageUrl;
        public long PackageSize;
        public string PackageSha256;
        public string PluginSha256;
    }

    public enum UpdateAction { None, Upgrade, Repair, CompatibilitySwitch }

    public sealed class UpdateDecision
    {
        public UpdateAction Action;
        public UpdatePackage Package;
        public GameIdentity Game;
        public bool InstalledCompatible;
        public string Message;
    }

    public sealed class UpdateCatalog
    {
        public const int UpdaterVersion = 1;
        public int Schema;
        public List<UpdatePackage> Packages;

        public static UpdateCatalog Parse(string json)
        {
            if (string.IsNullOrWhiteSpace(json))
                throw new InvalidDataException("Empty update catalog");
            // Bound nesting depth and isolate serializer settings from global
            // JsonConvert.DefaultSettings so malformed catalogs cannot overflow
            // the stack or invoke polymorphic type binders.
            JObject root;
            using (var stringReader = new StringReader(json))
            using (var jsonReader = new JsonTextReader(stringReader) { MaxDepth = 32 })
            {
                root = JObject.Load(jsonReader, new JsonLoadSettings
                {
                    DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error
                });
            }
            var serializer = new JsonSerializer
            {
                MaxDepth = 32,
                TypeNameHandling = TypeNameHandling.None
            };
            var catalog = root.ToObject<UpdateCatalog>(serializer);
            if (catalog == null || catalog.Schema != 1 || catalog.Packages == null || catalog.Packages.Count > 2000)
                throw new InvalidDataException("Unsupported or invalid update catalog");
            var identities = new HashSet<string>(StringComparer.Ordinal);
            foreach (var package in catalog.Packages)
            {
                if (package == null || !ReleaseVersion.TryParse(package.Version, out var version)
                    || package.Version != version.ToString() || package.Branch != version.Branch
                    || !identities.Add(package.Version) || package.MinimumUpdater < 1
                    || (package.Readiness != "recommended" && package.Readiness != "experimental")
                    || string.IsNullOrWhiteSpace(package.NetworkRevision)
                    || package.Games == null || package.Games.Count == 0 || package.Games.Count > 100
                    || package.PackageName != "TCAMP-v" + package.Version + "-plugin.zip"
                    || package.PackageSize <= 0 || package.PackageSize > ModUpdater.MaxPackageBytes
                    || !IsHash(package.PackageSha256) || !IsHash(package.PluginSha256)
                    || !IsHttps(package.PackageUrl))
                    throw new InvalidDataException("Invalid or duplicate release in update catalog");
                foreach (var game in package.Games)
                    if (game == null || string.IsNullOrWhiteSpace(game.Version)
                        || !Guid.TryParse(game.ModuleId, out var id) || id == Guid.Empty
                        || !IsHash(game.Sha256) || !Regex.IsMatch(game.SteamBuild ?? "", @"\A[1-9]\d*\z"))
                        throw new InvalidDataException("Release has an invalid game fingerprint");
            }
            return catalog;
        }

        public UpdateDecision Select(GameIdentity game, string installedVersion, string installedHash,
            bool builtInCompatible, bool allowExperimental, ISet<string> failedPackages = null)
        {
            var decision = new UpdateDecision { Game = game, InstalledCompatible = builtInCompatible };
            if (game == null || !game.IsValid || game.Branch == "unknown")
                return Finish(decision, "Game identity is unknown or conflicting; no update selected.");
            var matching = Packages.Where(p => p.Games.Any(g => g.Matches(game))).ToList();
            var branches = matching.Select(p => p.Branch).Distinct().ToArray();
            string branch = game.Branch;
            if (string.IsNullOrEmpty(branch))
            {
                if (branches.Length != 1)
                    return Finish(decision, "Game branch could not be confirmed; no update selected.");
                branch = branches[0];
            }
            matching = matching.Where(p => p.Branch == branch).ToList();
            bool eligible(UpdatePackage p) => p.Approved && !p.Revoked && p.MinimumUpdater <= UpdaterVersion
                && (p.Readiness == "recommended" || allowExperimental)
                && (failedPackages == null || !failedPackages.Contains(p.PluginSha256.ToLowerInvariant()));
            var current = matching.FirstOrDefault(p => p.Version == installedVersion
                && string.Equals(p.PluginSha256, installedHash, StringComparison.OrdinalIgnoreCase));
            if (current != null) decision.InstalledCompatible = current.Approved && !current.Revoked;
            ReleaseVersion.TryParse(installedVersion, out var installed);
            if (installed == null) return Finish(decision, "Installed version is unrecognized; use the manual migration package.");
            if (installed.Branch != branch) decision.InstalledCompatible = false;
            var candidate = matching.Where(eligible).OrderByDescending(p => ParseVersion(p.Version).Number).FirstOrDefault();
            if (candidate == null) return Finish(decision, "No approved update supports this exact game build.");
            int comparison = ParseVersion(candidate.Version).Number.CompareTo(installed.Number);
            if (candidate.Version == installedVersion
                && string.Equals(candidate.PluginSha256, installedHash, StringComparison.OrdinalIgnoreCase))
                return Finish(decision, "TCAMP " + installedVersion + " is up to date.");
            if (!decision.InstalledCompatible || candidate.Branch != installed.Branch)
                decision.Action = UpdateAction.CompatibilitySwitch;
            else if (comparison < 0)
                return Finish(decision, "Keeping your newer compatible TCAMP installation.");
            else decision.Action = comparison == 0 ? UpdateAction.Repair : UpdateAction.Upgrade;
            decision.Package = candidate;
            decision.Message = decision.Action == UpdateAction.Repair
                ? "Your files differ from the published " + candidate.Version + ". Repair is available."
                : decision.Action == UpdateAction.CompatibilitySwitch
                ? "Your game needs TCAMP " + candidate.Version + ". Confirm this compatibility switch."
                : "TCAMP " + candidate.Version + " is available for your game.";
            return decision;
        }

        private static UpdateDecision Finish(UpdateDecision decision, string message) { decision.Message = message; return decision; }
        private static ReleaseVersion ParseVersion(string value) { ReleaseVersion.TryParse(value, out var result); return result; }
        internal static bool IsHash(string value) => Regex.IsMatch(value ?? "", @"\A[a-fA-F0-9]{64}\z");
        internal static bool IsHttps(string value) => Uri.TryCreate(value, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttps && string.IsNullOrEmpty(uri.UserInfo) && string.IsNullOrEmpty(uri.Fragment);
    }
}
