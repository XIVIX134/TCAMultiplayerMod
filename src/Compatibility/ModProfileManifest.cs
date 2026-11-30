using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace TCAMultiplayer.Compatibility
{
    public sealed class ModProfileManifest
    {
        public const int SchemaVersion = 1;
        public const int ChunkBytes = 64 * 1024;
        public const int MaxManifestBytes = 4 * 1024 * 1024;
        public const long MaxFileBytes = 2L * 1024 * 1024 * 1024;
        public const long MaxProfileBytes = 8L * 1024 * 1024 * 1024;
        public int Schema = SchemaVersion;
        public string Game;
        public List<ModProfileMod> Mods = new List<ModProfileMod>();
        private string _hash, _contentHash, _json;
        [JsonIgnore] public string Hash => _hash ?? (_hash = HashBytes(Serialize()));
        [JsonIgnore] public string ContentHash => _contentHash ?? (_contentHash = HashBytes(Encoding.UTF8.GetBytes(ModJson.Serialize(new {
            Game, Mods = Mods.Select(m => new { m.Id, m.Name, Files = m.Files.OrderBy(f => f.Path, StringComparer.Ordinal)
                .Select(f => new { f.Path, f.Sha256, f.Size }).ToArray() }).ToArray() }))));
        [JsonIgnore] public long TotalBytes => Mods.Sum(m => m.Files.Sum(f => f.Size));
        [JsonIgnore] public IEnumerable<ModProfileFile> Files => Mods.SelectMany(m => m.Files);

        internal string Json => _json ?? (_json = ModJson.Serialize(this));
        public byte[] Serialize() => Encoding.UTF8.GetBytes(Json);
        public static ModProfileManifest Parse(byte[] bytes, string game)
        {
            if (bytes == null || bytes.Length == 0 || bytes.Length > MaxManifestBytes) throw new InvalidDataException("Mod list is too large or empty.");
            var json = ModJson.Parse(Encoding.UTF8.GetString(bytes));
            var value = ModJson.Convert<ModProfileManifest>(json); value.Validate(game); return value;
        }

        public void Validate(string game)
        {
            // A validated manifest is an immutable snapshot while it is offered/transferred.
            _hash = null; _contentHash = null; _json = null;
            if (Schema != SchemaVersion || string.IsNullOrWhiteSpace(Game) || Game != game || Mods == null || Mods.Count > 256)
                throw new InvalidDataException("Unsupported mod list or game build.");
            var ids = new HashSet<string>(StringComparer.Ordinal);
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var contents = new Dictionary<string, ModProfileFile>();
            long total = 0; int count = 0;
            foreach (var mod in Mods)
            {
                if (mod == null || !SafeLabel(mod.Id) || !SafeLabel(mod.Name) || !OptionalLabel(mod.Source) || !OptionalLabel(mod.Version) || !ids.Add(mod.Id) || !names.Add(mod.Name)
                    || mod.Files == null || mod.Files.Count == 0 || mod.Dependencies == null || mod.Dependencies.Count > 256)
                    throw new InvalidDataException("Duplicate, missing or invalid mod identity.");
                var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var file in mod.Files)
                {
                    if (file == null || !ModStoragePaths.IsContentPath(file.Path) || !paths.Add(file.Path)
                        || !IsHash(file.Sha256) || file.Size < 0 || file.Size > MaxFileBytes || file.Chunks == null
                        || file.Chunks.Count != (file.Size + ChunkBytes - 1) / ChunkBytes || file.Chunks.Any(h => !IsHash(h)))
                        throw new InvalidDataException("Invalid file in " + mod.Name + ".");
                    total += file.Size;
                    if (contents.TryGetValue(file.Sha256, out var previous)
                        && (previous.Size != file.Size || !previous.Chunks.SequenceEqual(file.Chunks)))
                        throw new InvalidDataException("Conflicting declarations for the same content.");
                    contents[file.Sha256] = file;
                    if (++count > 32768 || total > MaxProfileBytes) throw new InvalidDataException("Mod setup exceeds supported limits.");
                }
                if (!paths.Contains("Mod.json")) throw new InvalidDataException("Missing Mod.json for " + mod.Name + ".");
            }
            for (int i = 0; i < Mods.Count; i++)
                foreach (string dependency in Mods[i].Dependencies)
                    if (!SafeLabel(dependency) || !Mods.Take(i).Any(m => m.Id == dependency || m.Name == dependency))
                        throw new InvalidDataException("Missing or incorrectly ordered dependency " + dependency + " for " + Mods[i].Name + ".");
            if (Serialize().Length > MaxManifestBytes) throw new InvalidDataException("Mod list exceeds transfer limits.");
        }

        public static ModProfileManifest Capture(string game, IEnumerable<ModProfileSource> sources, ModContentStore store, CancellationToken token)
        {
            var manifest = new ModProfileManifest { Game = game };
            foreach (var source in sources)
            {
                token.ThrowIfCancellationRequested();
                var mod = new ModProfileMod { Id = source.Id, Name = source.Name, Source = source.Source };
                foreach (string path in ModStoragePaths.EnumerateFiles(source.Root).OrderBy(p => p, StringComparer.Ordinal))
                {
                    token.ThrowIfCancellationRequested();
                    string relative = path.Substring(Path.GetFullPath(source.Root).TrimEnd(Path.DirectorySeparatorChar).Length + 1).Replace('\\', '/');
                    if (ModStoragePaths.IsExecutableFile(relative)) continue;
                    if (!ModStoragePaths.IsContentPath(relative)) throw new InvalidDataException("Unsupported file in game mod: " + source.Name + "/" + relative);
                    var file = store.Import(path, relative, token); mod.Files.Add(file);
                }
                var definitionFile = mod.Files.SingleOrDefault(f => f.Path.Equals("Mod.json", StringComparison.OrdinalIgnoreCase)) ?? throw new InvalidDataException("Missing Mod.json for " + mod.Name);
                var definition = ModJson.Parse(Encoding.UTF8.GetString(ModContentStore.ReadLimited(store.BlobPath(definitionFile.Sha256), 1024 * 1024)));
                if ((string)definition.GetValue("Name", StringComparison.OrdinalIgnoreCase) != mod.Name) throw new InvalidDataException("Mod identity changed while preparing " + mod.Name);
                var version = definition.GetValue("Version", StringComparison.OrdinalIgnoreCase);
                mod.Version = version?.Type == JTokenType.String || version?.Type == JTokenType.Integer ? version.ToString() : "";
                ValidateAssets(definition, mod);
                // Native TCA does not define dependencies. Read only an explicit TCAMP declaration.
                var dependencies = definition["TCAMP"]?["Dependencies"];
                if (dependencies != null) mod.Dependencies = dependencies.ToObject<List<string>>();
                manifest.Mods.Add(mod);
            }
            manifest.Validate(game); store.SaveManifest(manifest); _ = manifest.ContentHash; return manifest;
        }

        internal static bool SafeLabel(string value) => !string.IsNullOrWhiteSpace(value) && value.Length <= 200 && !value.Any(char.IsControl);
        private static bool OptionalLabel(string value) => string.IsNullOrEmpty(value) || SafeLabel(value);
        internal static void ValidateAssets(JObject definition, ModProfileMod mod)
        {
            var assets = definition.GetValue("Assets", StringComparison.OrdinalIgnoreCase);
            if (assets == null) return;
            if (!(assets is JArray array)) throw new InvalidDataException("Invalid asset list in " + mod.Name);
            foreach (var item in array)
            {
                string path = ((string)item)?.Replace('\\', '/');
                while (path != null && path.StartsWith("./", StringComparison.Ordinal)) path = path.Substring(2);
                if (!ModStoragePaths.IsContentPath(path) || !mod.Files.Any(f => f.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidDataException("Required asset is missing or unsupported in " + mod.Name + ": " + path);
            }
        }
        public static bool IsHash(string value) => value != null && value.Length == 64 && value.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f'));
        public static string HashBytes(byte[] bytes) { using (var sha = SHA256.Create()) return Hex(sha.ComputeHash(bytes)); }
        public static string HashFile(string path) { using (var sha = SHA256.Create()) using (var input = File.OpenRead(path)) return Hex(sha.ComputeHash(input)); }
        internal static string Hex(byte[] bytes) => BitConverter.ToString(bytes).Replace("-", "").ToLowerInvariant();
    }

    public sealed class ModProfileMod
    {
        public string Id, Name, Source, Version;
        public List<string> Dependencies = new List<string>();
        public List<ModProfileFile> Files = new List<ModProfileFile>();
    }
    public sealed class ModProfileFile
    {
        public string Path, Sha256;
        public long Size;
        public List<string> Chunks = new List<string>();
    }
    public sealed class ModProfileSource { public string Id, Name, Root, Source; }
}
