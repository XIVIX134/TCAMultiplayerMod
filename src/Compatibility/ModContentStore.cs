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
        private long? _trackedSizeBytes;
        private int _transferBatchDepth;
        private readonly Dictionary<string, ActivePartial> _activePartials = new Dictionary<string, ActivePartial>(StringComparer.Ordinal);
        internal Func<long> FreeSpace;
        private sealed class ActivePartial : IDisposable
        {
            internal string Key, PartialPath, BitmapPath;
            internal FileStream PartialStream, BitmapStream;
            internal byte[] Bits;
            internal int RemainingChunks;
            public void Dispose()
            {
                try { PartialStream?.Dispose(); } catch { }
                try { BitmapStream?.Dispose(); } catch { }
                PartialStream = null;
                BitmapStream = null;
            }
        }
        internal void BeginTransferBatch()
        {
            lock (_gate)
            {
                if (_transferBatchDepth++ == 0) _trackedSizeBytes = null;
            }
        }
        internal void EndTransferBatch()
        {
            lock (_gate)
            {
                if (_transferBatchDepth > 0) _transferBatchDepth--;
                if (_transferBatchDepth == 0)
                {
                    CloseAllActivePartials();
                    _trackedSizeBytes = null;
                }
            }
        }
        private void CloseAllActivePartials()
        {
            if (_activePartials.Count == 0) return;
            foreach (var active in _activePartials.Values) active.Dispose();
            _activePartials.Clear();
        }
        private void CloseActivePartial(string sha256)
        {
            if (_activePartials.TryGetValue(sha256, out var active))
            {
                active.Dispose();
                _activePartials.Remove(sha256);
            }
        }
        public ModContentStore(string root, long limitBytes = 8L * 1024 * 1024 * 1024)
        {
            Root = Path.GetFullPath(root); LimitBytes = limitBytes;
            Directory.CreateDirectory(Root);
            ModStoragePaths.RejectLinks(Root, Root);
            Directory.CreateDirectory(ModStoragePaths.Within(Root, "partial"));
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
            if (bytes < 0 || bytes > LimitBytes) throw new IOException("Mod cache limit reached. Clear unused lobby mods or increase the cache limit.");
            long current = _trackedSizeBytes ?? (_trackedSizeBytes = SizeBytes(token)).Value;
            if (current > LimitBytes - bytes)
            {
                current = SizeBytes(token);
                _trackedSizeBytes = current;
                if (current > LimitBytes - bytes) throw new IOException("Mod cache limit reached. Clear unused lobby mods or increase the cache limit.");
            }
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
                        }
                        if (ModProfileManifest.HashFile(temporary) != file.Sha256) throw new IOException("Mod changed while copying: " + relative);
                        Replace(temporary, blob);
                        if (_trackedSizeBytes.HasValue) _trackedSizeBytes += file.Size;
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
            lock (_gate)
            {
                ModStoragePaths.WriteAtomic(ModStoragePaths.Within(Root, "plans/" + profile.Hash + ".json"), profile.Serialize());
                _trackedSizeBytes = null;
            }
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
                CloseAllActivePartials();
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
                _trackedSizeBytes = null;
                NeedSpace(profile.TotalBytes, token);
                string staging = ModStoragePaths.Within(Root, "preparing/" + profile.Hash + "-" + Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(staging);
                try
                {
                    Directory.CreateDirectory(Path.Combine(staging, "mods"));
                    var copyBuffer = new byte[128 * 1024];
                    for (int i = 0; i < profile.Mods.Count; i++)
                        foreach (var file in profile.Mods[i].Files)
                        {
                            token.ThrowIfCancellationRequested();
                            string target = ModStoragePaths.Within(staging, "mods/" + i.ToString("D4") + "/" + file.Path);
                            Directory.CreateDirectory(Path.GetDirectoryName(target));
                            CopyAndVerifyBlob(file, target, copyBuffer, token);
                        }
                    var loadOrder = new { Mods = profile.Mods.Select(m => new { Name = m.Name, IsEnabled = true }).ToArray() };
                    ModStoragePaths.WriteAtomic(Path.Combine(staging, "ModLoadOrder.json"), Encoding.UTF8.GetBytes(Newtonsoft.Json.JsonConvert.SerializeObject(loadOrder)));
                    ModStoragePaths.WriteAtomic(Path.Combine(staging, "manifest.json"), profile.Serialize());
                    token.ThrowIfCancellationRequested();
                    Directory.CreateDirectory(Path.GetDirectoryName(final)); Directory.Move(staging, final);
                    _trackedSizeBytes = null;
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
                CloseActivePartial(file.Sha256);
                if (Verified(file)) return Array.Empty<int>();
                if (file.Size == 0)
                {
                    if (file.Sha256 != ModProfileManifest.HashBytes(Array.Empty<byte>())) throw new InvalidDataException("Invalid empty file hash.");
                    ModStoragePaths.WriteAtomic(BlobPath(file.Sha256), Array.Empty<byte>()); return Array.Empty<int>();
                }
                string partial = Partial(file), bitmap = partial + ".bits";
                if (!File.Exists(partial))
                {
                    if (File.Exists(bitmap)) File.Delete(bitmap);
                    var all = new int[file.Chunks.Count];
                    for (int i = 0; i < all.Length; i++) all[i] = i;
                    return all;
                }
                var bits = ReadBits(bitmap, file.Chunks.Count); var missing = new List<int>();
                bool dirty = false;
                using (var input = File.OpenRead(partial))
                {
                    var buffer = new byte[ModProfileManifest.ChunkBytes];
                    for (int i = 0; i < file.Chunks.Count; i++)
                    {
                        token.ThrowIfCancellationRequested(); bool valid = false;
                        if (bits[i] != 0)
                        {
                            input.Position = (long)i * buffer.Length; int count = ReadChunk(input, buffer);
                            valid = count == ChunkLength(file, i) && HashRange(buffer, count) == file.Chunks[i];
                        }
                        if (!valid)
                        {
                            if (bits[i] != 0) { bits[i] = 0; dirty = true; }
                            missing.Add(i);
                        }
                    }
                }
                if (missing.Count == 0) { FinishFile(file, partial, bitmap); return Array.Empty<int>(); }
                if (dirty || !File.Exists(bitmap) || new FileInfo(bitmap).Length != bits.Length)
                    ModStoragePaths.WriteAtomic(bitmap, bits, flushToDisk: false);
                return missing.ToArray();
            }
        }

        public void StoreChunk(ModProfileFile file, int index, byte[] bytes, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            if (index < 0 || index >= file.Chunks.Count || bytes == null || bytes.Length != ChunkLength(file, index)
                || ModProfileManifest.HashBytes(bytes) != file.Chunks[index]) throw new InvalidDataException("Mod chunk failed verification.");
            lock (_gate)
            {
                token.ThrowIfCancellationRequested();
                if (file.Chunks.Count == 1)
                {
                    if (file.Chunks[0] != file.Sha256) throw new InvalidDataException("Completed mod file failed verification.");
                    string blob = BlobPath(file.Sha256);
                    // A corrupt existing blob also appears in the missing-range plan.
                    // Keep it in place until the verified replacement is ready.
                    if (Verified(file)) return;
                    long replacedBytes = File.Exists(blob) ? new FileInfo(blob).Length : 0;
                    NeedSpace(file.Size, token);
                    ModStoragePaths.WriteAtomic(blob, bytes, flushToDisk: false);
                    if (_trackedSizeBytes.HasValue) _trackedSizeBytes += file.Size - replacedBytes;
                    return;
                }
                if (_transferBatchDepth > 0)
                {
                    if (!_activePartials.TryGetValue(file.Sha256, out var active))
                    {
                        if (_activePartials.Count >= 8) CloseAllActivePartials();
                        string p = Partial(file), b = p + ".bits";
                        Directory.CreateDirectory(Path.GetDirectoryName(p));
                        bool newPart = !File.Exists(p);
                        if (newPart) NeedSpace(file.Size, token);
                        var pStream = new FileStream(p, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None, 64 * 1024);
                        FileStream bStream = null;
                        try
                        {
                            if (pStream.Length != file.Size) pStream.SetLength(file.Size);
                            if (newPart && _trackedSizeBytes.HasValue) _trackedSizeBytes += file.Size;
                            bStream = new FileStream(b, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
                            var bits = new byte[file.Chunks.Count];
                            if (bStream.Length == bits.Length)
                            {
                                int r = 0, n;
                                while (r < bits.Length && (n = bStream.Read(bits, r, bits.Length - r)) > 0) r += n;
                            }
                            else bStream.SetLength(bits.Length);
                            int rem = 0;
                            for (int i = 0; i < bits.Length; i++) if (bits[i] == 0) rem++;
                            active = new ActivePartial { Key = file.Sha256, PartialPath = p, BitmapPath = b, PartialStream = pStream, BitmapStream = bStream, Bits = bits, RemainingChunks = rem };
                            _activePartials[file.Sha256] = active;
                        }
                        catch
                        {
                            try { bStream?.Dispose(); } catch { }
                            try { pStream.Dispose(); } catch { }
                            throw;
                        }
                    }
                    active.PartialStream.Position = (long)index * ModProfileManifest.ChunkBytes;
                    active.PartialStream.Write(bytes, 0, bytes.Length);
                    if (active.Bits[index] == 0)
                    {
                        active.Bits[index] = 1;
                        active.RemainingChunks--;
                        active.BitmapStream.Position = index;
                        active.BitmapStream.WriteByte(1);
                    }
                    if (active.RemainingChunks == 0)
                    {
                        string p = active.PartialPath, b = active.BitmapPath;
                        CloseActivePartial(file.Sha256);
                        FinishFile(file, p, b);
                    }
                    return;
                }
                string partial = Partial(file), bitmap = partial + ".bits";
                Directory.CreateDirectory(Path.GetDirectoryName(partial));
                bool isNewPartial = !File.Exists(partial);
                if (isNewPartial) NeedSpace(file.Size, token);
                using (var output = new FileStream(partial, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None))
                {
                    if (output.Length != file.Size) output.SetLength(file.Size);
                    output.Position = (long)index * ModProfileManifest.ChunkBytes; output.Write(bytes, 0, bytes.Length);
                }
                if (isNewPartial && _trackedSizeBytes.HasValue) _trackedSizeBytes += file.Size;
                token.ThrowIfCancellationRequested();
                if (MarkChunkComplete(bitmap, file.Chunks.Count, index)) FinishFile(file, partial, bitmap);
            }
        }
        private static bool MarkChunkComplete(string bitmap, int count, int index)
        {
            using (var stream = new FileStream(bitmap, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            {
                if (stream.Length != count) stream.SetLength(count);
                stream.Position = index;
                stream.WriteByte(1);
                stream.Position = 0;
                var bits = new byte[count];
                int read = 0, n;
                while (read < count && (n = stream.Read(bits, read, count - read)) > 0) read += n;
                for (int i = 0; i < count; i++) if (bits[i] == 0) return false;
                return true;
            }
        }
        private void CopyAndVerifyBlob(ModProfileFile file, string target, byte[] buffer, CancellationToken token)
        {
            string blob = BlobPath(file.Sha256);
            if (!File.Exists(blob)) throw new InvalidDataException("Cached file failed verification: " + file.Path);
            using (var input = new FileStream(blob, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (input.Length != file.Size) throw new InvalidDataException("Cached file failed verification: " + file.Path);
                using (var output = new FileStream(target, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var sha = SHA256.Create())
                {
                    long copied = 0;
                    int n;
                    while ((n = input.Read(buffer, 0, buffer.Length)) > 0)
                    {
                        token.ThrowIfCancellationRequested();
                        sha.TransformBlock(buffer, 0, n, null, 0);
                        output.Write(buffer, 0, n);
                        copied += n;
                    }
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    if (copied != file.Size || ModProfileManifest.Hex(sha.Hash) != file.Sha256)
                        throw new InvalidDataException("Cached file failed verification: " + file.Path);
                }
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
                // A previous plan may predate writes by a different cache manager.
                _trackedSizeBytes = null;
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
                CloseAllActivePartials();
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
                _trackedSizeBytes = null;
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
