using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace TCAMultiplayer.Compatibility
{
    public sealed class ModContentStore
    {
        public string Root { get; }
        public long LimitBytes { get; }
        private readonly object _gate = new object();
        internal Func<long> FreeSpace;
        public ModContentStore(string root, long limitBytes = 8L * 1024 * 1024 * 1024)
        {
            Root = Path.GetFullPath(root); LimitBytes = limitBytes;
            Directory.CreateDirectory(Root); ModStoragePaths.RejectLinks(Root, Root);
            FreeSpace = () => new DriveInfo(Path.GetPathRoot(Root)).AvailableFreeSpace;
        }
        public string BlobPath(string hash) { CheckHash(hash); return ModStoragePaths.Within(Root, "content/" + hash); }
        public string ProfileRoot(string hash) { CheckHash(hash); return ModStoragePaths.Within(Root, "profiles/" + hash); }
        private static void CheckHash(string hash) { if (!ModProfileManifest.IsHash(hash)) throw new InvalidDataException("Invalid content identity."); }
        public long SizeBytes() => SizeBytes(CancellationToken.None);
        public long SizeBytes(CancellationToken token) => ModStoragePaths.EnumerateManagedFiles(Root, token).Sum(p => new FileInfo(p).Length);
        private void NeedSpace(long bytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (bytes < 0 || bytes > LimitBytes || SizeBytes(token) > LimitBytes - bytes) throw new IOException("Mod cache limit reached. Clear unused lobby mods or increase the cache limit.");
            if (FreeSpace() < bytes + 16L * 1024 * 1024) throw new IOException("Not enough free disk space for lobby mods.");
        }

        public ModProfileFile Import(string source, string relative, CancellationToken token)
        {
            lock (_gate)
            {
                var file = new ModProfileFile { Path = relative };
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var sha = SHA256.Create())
                {
                    file.Size = input.Length;
                    if (file.Size > ModProfileManifest.MaxFileBytes) throw new InvalidDataException("Mod file exceeds supported size: " + relative);
                    var buffer = new byte[ModProfileManifest.ChunkBytes]; int count;
                    while ((count = ReadChunk(input, buffer)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        file.Chunks.Add(HashRange(buffer, count)); sha.TransformBlock(buffer, 0, count, null, 0);
                    }
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0); file.Sha256 = ModProfileManifest.Hex(sha.Hash);
                    string blob = BlobPath(file.Sha256);
                    if (Verified(file)) return file;
                    NeedSpace(file.Size, token); Directory.CreateDirectory(Path.GetDirectoryName(blob));
                    string temporary = blob + ".import"; input.Position = 0;
                    try
                    {
                        using (var output = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            while ((count = input.Read(buffer, 0, buffer.Length)) > 0) { token.ThrowIfCancellationRequested(); output.Write(buffer, 0, count); }
                            output.Flush(true);
                        }
                        if (ModProfileManifest.HashFile(temporary) != file.Sha256) throw new IOException("Mod changed while copying: " + relative);
                        Replace(temporary, blob);
                    }
                    finally { if (File.Exists(temporary)) File.Delete(temporary); }
                }
                return file;
            }
        }

        public bool Verified(ModProfileFile file)
        {
            string path = BlobPath(file.Sha256);
            return File.Exists(path) && new FileInfo(path).Length == file.Size && ModProfileManifest.HashFile(path) == file.Sha256;
        }
        public void SaveManifest(ModProfileManifest profile)
        {
            profile.Validate(profile.Game);
            lock (_gate) ModStoragePaths.WriteAtomic(ModStoragePaths.Within(Root, "plans/" + profile.Hash + ".json"), profile.Serialize());
        }
        public ModProfileManifest ReadProfile(string hash, string game)
        {
            var path = ModStoragePaths.Within(ProfileRoot(hash), "manifest.json");
            var result = ModProfileManifest.Parse(ReadLimited(path, ModProfileManifest.MaxManifestBytes), game);
            if (result.Hash != hash) throw new InvalidDataException("Cached profile identity changed.");
            return result;
        }
        public string BuildProfile(ModProfileManifest profile, CancellationToken token)
        {
            profile.Validate(profile.Game);
            lock (_gate)
            {
                string final = ProfileRoot(profile.Hash);
                foreach (var mod in profile.Mods)
                {
                    var definition = mod.Files.Single(f => f.Path.Equals("Mod.json", StringComparison.OrdinalIgnoreCase));
                    var json = ModJson.Parse(Encoding.UTF8.GetString(ReadLimited(BlobPath(definition.Sha256), 1024 * 1024)));
                    string name = (string)json.GetValue("Name", StringComparison.OrdinalIgnoreCase);
                    ulong workshop = (ulong?)json.GetValue("Id", StringComparison.OrdinalIgnoreCase) ?? 0;
                    string id = workshop != 0 ? "workshop:" + workshop : "native:" + name;
                    if (name != mod.Name || id != mod.Id) throw new InvalidDataException("Downloaded mod identity differs from the reviewed list.");
                    ModProfileManifest.ValidateAssets(json, mod);
                }
                if (Directory.Exists(final) && VerifyProfile(profile, token)) return final;
                if (Directory.Exists(final)) throw new InvalidDataException("Prepared lobby files were changed. Clear that unused profile before rebuilding it.");
                NeedSpace(profile.TotalBytes, token);
                string staging = ModStoragePaths.Within(Root, "preparing/" + profile.Hash + "-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                try
                {
                    Directory.CreateDirectory(Path.Combine(staging, "mods"));
                    for (int i = 0; i < profile.Mods.Count; i++)
                        foreach (var file in profile.Mods[i].Files)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!Verified(file)) throw new InvalidDataException("Cached file failed verification: " + file.Path);
                            string target = ModStoragePaths.Within(staging, "mods/" + i.ToString("D4") + "/" + file.Path);
                            Directory.CreateDirectory(Path.GetDirectoryName(target)); File.Copy(BlobPath(file.Sha256), target);
                        }
                    var loadOrder = new { Mods = profile.Mods.Select(m => new { Name = m.Name, IsEnabled = true }).ToArray() };
                    ModStoragePaths.WriteAtomic(Path.Combine(staging, "ModLoadOrder.json"), Encoding.UTF8.GetBytes(Newtonsoft.Json.JsonConvert.SerializeObject(loadOrder)));
                    ModStoragePaths.WriteAtomic(Path.Combine(staging, "manifest.json"), profile.Serialize());
                    token.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(Path.GetDirectoryName(final)); Directory.Move(staging, final);
                    return final;
                }
                finally { if (Directory.Exists(staging)) DeleteOwnedDirectory(staging); }
            }
        }
        public bool VerifyProfile(ModProfileManifest profile, CancellationToken token)
        {
            string root = ProfileRoot(profile.Hash);
            if (!File.Exists(Path.Combine(root, "manifest.json"))) return false;
            var expected = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < profile.Mods.Count; i++)
                foreach (var file in profile.Mods[i].Files)
                {
                    token.ThrowIfCancellationRequested();
                    string path = ModStoragePaths.Within(root, "mods/" + i.ToString("D4") + "/" + file.Path); expected.Add(path);
                    if (!File.Exists(path) || new FileInfo(path).Length != file.Size || ModProfileManifest.HashFile(path) != file.Sha256) return false;
                }
            return ModStoragePaths.EnumerateFiles(Path.Combine(root, "mods"), token).All(expected.Contains);
        }

        public int[] MissingChunks(ModProfileFile file, CancellationToken token)
        {
            lock (_gate)
            {
                if (Verified(file)) return Array.Empty<int>();
                if (file.Size == 0)
                {
                    if (file.Sha256 != ModProfileManifest.HashBytes(Array.Empty<byte>())) throw new InvalidDataException("Invalid empty file hash.");
                    ModStoragePaths.WriteAtomic(BlobPath(file.Sha256), Array.Empty<byte>()); return Array.Empty<int>();
                }
                string partial = Partial(file), bitmap = partial + ".bits";
                var bits = ReadBits(bitmap, file.Chunks.Count); var missing = new List<int>();
                using (var input = File.Exists(partial) ? File.OpenRead(partial) : null)
                {
                    var buffer = new byte[ModProfileManifest.ChunkBytes];
                    for (int i = 0; i < file.Chunks.Count; i++)
                    {
                        token.ThrowIfCancellationRequested(); bool valid = false;
                        if (input != null && bits[i] != 0)
                        {
                            input.Position = (long)i * buffer.Length; int count = ReadChunk(input, buffer);
                            valid = count == ChunkLength(file, i) && HashRange(buffer, count) == file.Chunks[i];
                        }
                        if (!valid) { bits[i] = 0; missing.Add(i); }
                    }
                }
                if (missing.Count == 0) { FinishFile(file, partial, bitmap); return Array.Empty<int>(); }
                ModStoragePaths.WriteAtomic(bitmap, bits); return missing.ToArray();
            }
        }

        public void StoreChunk(ModProfileFile file, int index, byte[] bytes, CancellationToken token)
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (index < 0 || index >= file.Chunks.Count || bytes == null || bytes.Length != ChunkLength(file, index)
                    || ModProfileManifest.HashBytes(bytes) != file.Chunks[index]) throw new InvalidDataException("Mod chunk failed verification.");
                string partial = Partial(file), bitmap = partial + ".bits";
                Directory.CreateDirectory(Path.GetDirectoryName(partial));
                if (!File.Exists(partial)) NeedSpace(file.Size, token);
                using (var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
                {
                    if (output.Length != file.Size) output.SetLength(file.Size);
                    output.Position = (long)index * ModProfileManifest.ChunkBytes; output.Write(bytes, 0, bytes.Length); output.Flush(true);
                }
                token.ThrowIfCancellationRequested();
                var bits = ReadBits(bitmap, file.Chunks.Count); bits[index] = 1;
                ModStoragePaths.WriteAtomic(bitmap, bits);
                if (bits.All(b => b != 0)) FinishFile(file, partial, bitmap);
            }
        }
        private void FinishFile(ModProfileFile file, string partial, string bitmap)
        {
            if (ModProfileManifest.HashFile(partial) != file.Sha256)
            { ModStoragePaths.WriteAtomic(bitmap, new byte[file.Chunks.Count]); throw new InvalidDataException("Completed mod file failed verification."); }
            Directory.CreateDirectory(Path.GetDirectoryName(BlobPath(file.Sha256))); Replace(partial, BlobPath(file.Sha256));
            if (File.Exists(bitmap)) File.Delete(bitmap);
        }
        public byte[] ReadChunk(ModProfileFile file, int index)
        {
            if (index < 0 || index >= file.Chunks.Count) throw new InvalidDataException("Invalid requested range.");
            var bytes = new byte[ChunkLength(file, index)];
            using (var input = File.OpenRead(BlobPath(file.Sha256)))
            { input.Position = (long)index * ModProfileManifest.ChunkBytes; if (ReadChunk(input, bytes) != bytes.Length) throw new EndOfStreamException(); }
            if (ModProfileManifest.HashBytes(bytes) != file.Chunks[index]) throw new InvalidDataException("Host cache changed. Prepare the lobby again.");
            return bytes;
        }
        public void Preflight(ModProfileManifest profile)
            => Preflight(profile, CancellationToken.None);
        public void Preflight(ModProfileManifest profile, CancellationToken token)
        {
            lock (_gate)
            {
                long missing = 0;
                foreach (var file in profile.Files.GroupBy(f => f.Sha256).Select(g => g.First()))
                {
                    token.ThrowIfCancellationRequested();
                    if (!Verified(file) && !File.Exists(Partial(file))) missing += file.Size;
                }
                NeedSpace(missing + (Directory.Exists(ProfileRoot(profile.Hash)) ? 0 : profile.TotalBytes), token);
            }
        }
        public void ClearUnused(ISet<string> protectedProfiles)
            => ClearUnused(protectedProfiles, CancellationToken.None);
        public void ClearUnused(ISet<string> protectedProfiles, CancellationToken token)
        {
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                protectedProfiles = new HashSet<string>(protectedProfiles);
                protectedProfiles.UnionWith(ModActivationJournal.Protected(Root));
                var retainedFiles = new HashSet<string>(StringComparer.Ordinal);
                string profiles = Path.Combine(Root, "profiles");
                foreach (string id in protectedProfiles)
                {
                    token.ThrowIfCancellationRequested();
                    string manifestPath = ModStoragePaths.Within(ProfileRoot(id), "manifest.json");
                    if (!File.Exists(manifestPath)) manifestPath = ModStoragePaths.Within(Root, "plans/" + id + ".json");
                    var profile = Newtonsoft.Json.JsonConvert.DeserializeObject<ModProfileManifest>(File.ReadAllText(manifestPath));
                    profile.Validate(profile.Game); foreach (var file in profile.Files) retainedFiles.Add(file.Sha256);
                }
                if (Directory.Exists(profiles)) foreach (string directory in Directory.EnumerateDirectories(profiles))
                {
                    token.ThrowIfCancellationRequested();
                    if (!protectedProfiles.Contains(Path.GetFileName(directory))) DeleteOwnedDirectory(directory, token);
                }
                string content = Path.Combine(Root, "content");
                if (Directory.Exists(content)) foreach (string path in ModStoragePaths.EnumerateManagedFiles(content, token))
                    if (!retainedFiles.Contains(Path.GetFileName(path))) File.Delete(path);
                string partial = Path.Combine(Root, "partial");
                if (Directory.Exists(partial)) foreach (string path in ModStoragePaths.EnumerateManagedFiles(partial, token))
                    if (!retainedFiles.Contains(Path.GetFileName(path).Split('.')[0])) File.Delete(path);
                string preparing = Path.Combine(Root, "preparing");
                if (Directory.Exists(preparing)) foreach (string directory in Directory.EnumerateDirectories(preparing))
                {
                    token.ThrowIfCancellationRequested();
                    if (!protectedProfiles.Any(id => Path.GetFileName(directory).StartsWith(id + "-", StringComparison.Ordinal))) DeleteOwnedDirectory(directory, token);
                }
                string plans = Path.Combine(Root, "plans");
                if (Directory.Exists(plans)) foreach (string path in ModStoragePaths.EnumerateManagedFiles(plans, token))
                    if (!protectedProfiles.Contains(Path.GetFileNameWithoutExtension(path))) File.Delete(path);
            }
        }
        internal void DeleteOwnedDirectory(string path, CancellationToken token = default)
        {
            string full = Path.GetFullPath(path), prefix = Root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase) || full == Root) throw new IOException("Refusing to remove unowned files.");
            ModStoragePaths.RejectLinks(Root, full);
            foreach (string file in ModStoragePaths.EnumerateManagedFiles(full, token)) { } // Reject nested links before recursive deletion.
            token.ThrowIfCancellationRequested();
            Directory.Delete(full, true);
        }
        private string Partial(ModProfileFile file) => ModStoragePaths.Within(Root, "partial/" + file.Sha256 + ".part");
        private static byte[] ReadBits(string path, int count) => File.Exists(path) && new FileInfo(path).Length == count ? File.ReadAllBytes(path) : new byte[count];
        internal static int ChunkLength(ModProfileFile file, int index) => (int)Math.Min(ModProfileManifest.ChunkBytes, file.Size - (long)index * ModProfileManifest.ChunkBytes);
        internal static int ReadChunk(Stream stream, byte[] buffer)
        { int total = 0, n; while (total < buffer.Length && (n = stream.Read(buffer, total, buffer.Length - total)) > 0) total += n; return total; }
        private static string HashRange(byte[] bytes, int count) { using (var sha = SHA256.Create()) return ModProfileManifest.Hex(sha.ComputeHash(bytes, 0, count)); }
        internal static byte[] ReadLimited(string path, int max)
        { if (new FileInfo(path).Length > max) throw new InvalidDataException("Mod metadata exceeds size limit."); return File.ReadAllBytes(path); }
        private static void Replace(string source, string target) { if (File.Exists(target)) File.Replace(source, target, null); else File.Move(source, target); }
    }
}
