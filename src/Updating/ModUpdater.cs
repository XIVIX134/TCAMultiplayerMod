using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace TCAMultiplayer.Updating
{
    public sealed class UpdateSettings
    {
        public const string DefaultCatalogUrl = "https://github.com/XIVIX134/TCAMultiplayerMod/releases/download/updater-catalog/updates.json";
        public string CatalogUrl = DefaultCatalogUrl;
        public string CurrentVersion;
        public string CurrentPluginPath;
        public bool AllowExperimental;
        public int TimeoutMilliseconds = 15000;
    }

    public sealed class ModUpdater : IDisposable
    {
        public const int MaxPackageBytes = 64 * 1024 * 1024;
        public const int MaxPluginBytes = 32 * 1024 * 1024;
        private readonly UpdateSettings _settings;
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private readonly Func<string, int, CancellationToken, byte[]> _download;
        private readonly SemaphoreSlim _operation = new SemaphoreSlim(1, 1);

        public ModUpdater(UpdateSettings settings, Func<string, int, CancellationToken, byte[]> download = null)
        {
            _settings = settings ?? throw new ArgumentNullException(nameof(settings));
            _download = download ?? Download;
        }

        public Task<UpdateDecision> CheckAsync(GameIdentity game) => Run(() =>
        {
            var catalog = ReadCatalog();
            if (!game.FilesUnchanged()) throw new InvalidDataException("Game files changed during the check. Restart and check again.");
            string hash = ComputeFileSha256(_settings.CurrentPluginPath);
            return catalog.Select(game, _settings.CurrentVersion, hash, game.BuiltInCompatible,
                _settings.AllowExperimental, UpdateInstaller.ReadFailedPackages(_settings.CurrentPluginPath, game.Sha256));
        });

        public Task<StagedUpdate> StageAsync(UpdateDecision decision, GameIdentity current) => Run(() =>
        {
            if (decision?.Package == null || !decision.Game.SameInstallation(current) || !current.FilesUnchanged())
                throw new InvalidDataException("The game changed since this update was offered. Check again.");
            var catalog = ReadCatalog();
            string installedHash = ComputeFileSha256(_settings.CurrentPluginPath);
            var fresh = catalog.Select(current, _settings.CurrentVersion, installedHash, current.BuiltInCompatible,
                _settings.AllowExperimental, UpdateInstaller.ReadFailedPackages(_settings.CurrentPluginPath, current.Sha256));
            var package = fresh.Package;
            if (package == null || package.Version != decision.Package.Version
                || package.PackageSha256 != decision.Package.PackageSha256 || package.PluginSha256 != decision.Package.PluginSha256)
                throw new InvalidDataException("The approved update changed. Check for updates again.");
            var bytes = _download(package.PackageUrl, MaxPackageBytes, _lifetime.Token);
            if (bytes.LongLength != package.PackageSize || !HashEquals(ComputeSha256(bytes), package.PackageSha256))
                throw new InvalidDataException("The downloaded package failed its size or SHA256 check.");
            var dll = ReadPluginDllFromPackage(bytes);
            if (!HashEquals(ComputeSha256(dll), package.PluginSha256))
                throw new InvalidDataException("The plugin failed its SHA256 check.");
            _lifetime.Token.ThrowIfCancellationRequested();
            if (!current.FilesUnchanged() || !HashEquals(installedHash, ComputeFileSha256(_settings.CurrentPluginPath)))
                throw new InvalidDataException("Game or plugin files changed during download. Check again.");
            return UpdateInstaller.Stage(_settings.CurrentPluginPath, _settings.CurrentVersion, installedHash,
                package.Version, dll, current, fresh.InstalledCompatible);
        });

        private UpdateCatalog ReadCatalog()
        {
            if (!UpdateCatalog.IsHttps(_settings.CatalogUrl)) throw new InvalidDataException("The update catalog requires an HTTPS URL.");
            return UpdateCatalog.Parse(Encoding.UTF8.GetString(_download(_settings.CatalogUrl, 2 * 1024 * 1024, _lifetime.Token)));
        }

        private async Task<T> Run<T>(Func<T> action)
        {
            await _operation.WaitAsync(_lifetime.Token).ConfigureAwait(false);
            try { return await Task.Run(action, _lifetime.Token).ConfigureAwait(false); }
            finally { _operation.Release(); }
        }

        private byte[] Download(string url, int limit, CancellationToken token)
        {
            const int MaxRedirects = 5;
            if (!UpdateCatalog.IsHttps(url)) throw new InvalidDataException("Downloads require HTTPS.");
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
            string currentUrl = url;
            for (int hop = 0; hop <= MaxRedirects; hop++)
            {
                if (!UpdateCatalog.IsHttps(currentUrl))
                    throw new InvalidDataException("Redirect target must use HTTPS.");
                var request = (HttpWebRequest)WebRequest.Create(currentUrl);
                request.UserAgent = "TCAMP-Updater/" + _settings.CurrentVersion;
                request.Timeout = _settings.TimeoutMilliseconds;
                request.ReadWriteTimeout = _settings.TimeoutMilliseconds;
                request.Proxy = WebRequest.DefaultWebProxy;
                // Follow redirects manually so an HTTPS endpoint can never
                // downgrade to plaintext HTTP before URI validation runs.
                request.AllowAutoRedirect = false;
                using (token.Register(request.Abort))
                using (var response = (HttpWebResponse)request.GetResponse())
                {
                    int status = (int)response.StatusCode;
                    if (status == 301 || status == 302 || status == 303 || status == 307 || status == 308)
                    {
                        if (hop == MaxRedirects)
                            throw new InvalidDataException("Too many download redirects.");
                        currentUrl = ResolveHttpsRedirect(response.ResponseUri, response.Headers["Location"]);
                        continue;
                    }
                    if (response.ResponseUri.Scheme != Uri.UriSchemeHttps || response.ContentLength > limit)
                        throw new InvalidDataException("Invalid download response or file too large.");
                    using (var input = response.GetResponseStream()) return ReadBounded(input, limit, token);
                }
            }
            throw new InvalidDataException("Too many download redirects.");
        }

        internal static string ResolveHttpsRedirect(Uri baseUri, string location)
        {
            if (baseUri == null || string.IsNullOrWhiteSpace(location)
                || !Uri.TryCreate(baseUri, location, out var nextUri)
                || !UpdateCatalog.IsHttps(nextUri.AbsoluteUri))
                throw new InvalidDataException("Invalid or non-HTTPS download redirect.");
            return nextUri.AbsoluteUri;
        }

        internal static byte[] ReadBounded(Stream input, int limit, CancellationToken token)
        {
            using (var output = new MemoryStream())
            {
                var buffer = new byte[8192];
                int count;
                while ((count = input.Read(buffer, 0, buffer.Length)) != 0)
                {
                    token.ThrowIfCancellationRequested();
                    if (output.Length + count > limit) throw new InvalidDataException("Downloaded file is too large.");
                    output.Write(buffer, 0, count);
                }
                if (output.Length == 0) throw new InvalidDataException("Downloaded file is empty.");
                return output.ToArray();
            }
        }

        public static byte[] ReadPluginDllFromPackage(byte[] bytes)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxPackageBytes) throw new InvalidDataException("Invalid update package size.");
            using (var stream = new MemoryStream(bytes))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                var entries = archive.Entries.Select(e => new { Entry = e, Name = (e.FullName ?? "").Replace('\\', '/') }).ToArray();
                if (entries.Any(e => e.Name.StartsWith("/", StringComparison.Ordinal) || e.Name.Contains(":")
                    || e.Name.Split('/').Any(seg => seg == "..")))
                    throw new InvalidDataException("Package contains an invalid entry path.");
                var dlls = entries.Where(e => e.Name.EndsWith("TCAMP.dll", StringComparison.OrdinalIgnoreCase)).ToArray();
                if (dlls.Length != 1 || dlls[0].Name != "BepInEx/plugins/TCAMP.dll"
                    || dlls[0].Entry.Length <= 0 || dlls[0].Entry.Length > MaxPluginBytes)
                    throw new InvalidDataException("Package must contain exactly one BepInEx/plugins/TCAMP.dll.");
                if (entries.Any(e => !e.Name.EndsWith("/", StringComparison.Ordinal)
                    && e.Name != "BepInEx/plugins/TCAMP.dll" && e.Name != "README.txt"))
                    throw new InvalidDataException("Package requires an unsupported installation layout.");
                using (var input = dlls[0].Entry.Open()) return ReadBounded(input, MaxPluginBytes, CancellationToken.None);
            }
        }

        public static string ComputeFileSha256(string path)
        {
            using (var input = File.OpenRead(path))
            using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(input));
        }
        public static string ComputeSha256(byte[] bytes) { using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(bytes)); }
        private static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
        internal static bool HashEquals(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
        public void Dispose() { _lifetime.Cancel(); }
    }
}
