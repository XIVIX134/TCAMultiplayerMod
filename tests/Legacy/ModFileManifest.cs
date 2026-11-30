using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using BepInEx;
using Falcon;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Compatibility
{
    /// <summary>
    /// Hashes and syncs game mod data under Tiny Combat Arena's Mods folder.
    /// Sync deliberately excludes executable/plugin-style files and arbitrary paths.
    /// </summary>
    public sealed class ModFileManifest
    {
        private const string Tag = "MOD-FILES";
        private const int FormatVersion = 3;
        private const int MinSupportedFormatVersion = 1;
        private const string PackageMagic = "TCAMP_MOD_SYNC";
        private const string ModLoadOrderFileName = "ModLoadOrder.json";
        private const int MaxManifestEntries = 8192;
        private const int MaxSyncPackageFiles = 8192;
        private const long MaxSyncFileBytes = 64L * 1024L * 1024L;
        private const long MaxMetadataFileBytes = 1024L * 1024L;
        public const int MaxSyncPackageBytes = 128 * 1024 * 1024;
        private const long MaxPackageBytes = MaxSyncPackageBytes;
        private const long MaxExpandedPackageBytes = MaxSyncPackageBytes;

        internal static Func<string> GameRootResolver = ResolveGameRootPath;
        internal static Func<string, IEnumerable<ExternalModSource>> ExternalModSourceResolver =
            ResolveLoadedGameModSources;

        internal static void ResetResolversForTests()
        {
            // Let any in-flight prewarm drain first so it can't repopulate the
            // cache (or race resolver swaps) after we reset state below.
            WaitForPendingPrewarm();
            lock (PrewarmLock)
            {
                _prewarmTask = null;
            }

            GameRootResolver = ResolveGameRootPath;
            ExternalModSourceResolver = ResolveLoadedGameModSources;
            lock (HashCacheLock)
            {
                FileHashCache.Clear();
                _hashCacheLoadedFrom = null;
                _hashCacheDirty = false;
            }
        }

        private static readonly HashSet<string> BlockedSyncExtensions =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                ".asi",
                ".bat",
                ".cmd",
                ".com",
                ".cs",
                ".dll",
                ".dylib",
                ".exe",
                ".jar",
                ".js",
                ".lnk",
                ".msi",
                ".pif",
                ".ps1",
                ".py",
                ".reg",
                ".scr",
                ".sh",
                ".so",
                ".url",
                ".vbe",
                ".vbs",
                ".wsf"
            };

        public List<ModFileEntry> Files { get; } = new List<ModFileEntry>();
        public string RootLabel { get; private set; } = "Mods";

        /// <summary>
        /// Top-level mod folder → whether that mod is enabled (format v3).
        /// Identical files on disk are still a real mismatch if the game skips
        /// loading them, so verification compares enabled state for shared mods.
        /// </summary>
        public Dictionary<string, bool> EnabledModsByFolder { get; } =
            new Dictionary<string, bool>(StringComparer.Ordinal);

        public string ManifestHash => ComputeManifestHash(Serialize());

        public static string ModsRoot => GetModsRoot();

        public static ModFileManifest Collect()
        {
            return Collect(null);
        }

        private static ModFileManifest Collect(ISet<string> suppressedExternalDestinations)
        {
            // If a background prewarm is still hashing, join it instead of
            // hashing the same files concurrently: waiting costs at most the
            // remaining hash time (never more than doing the work here) and
            // avoids double disk I/O. Collect() then re-reads current disk
            // state itself, so results are identical with or without prewarm.
            WaitForPendingPrewarm();
            EnsureHashCacheLoaded();

            var manifest = new ModFileManifest();
            var seenPaths = new HashSet<string>(StringComparer.Ordinal);
            string root = ModsRoot;
            string rootFull = null;
            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            {
                rootFull = Path.GetFullPath(root);
                foreach (var path in Directory.GetFiles(rootFull, "*", SearchOption.AllDirectories))
                {
                    try
                    {
                        AddFileEntry(manifest, seenPaths, rootFull, path, null);
                    }
                    catch (Exception ex)
                    {
                        Log.Warning(Tag, $"Skipping mod file '{path}': {ex.Message}");
                    }
                }
            }
            else
            {
                Log.Warning(Tag, $"Mods folder not found: {root ?? "(unknown)"}");
            }

            AddExternalModSources(manifest, seenPaths, rootFull, suppressedExternalDestinations);
            AddModLoadOrder(manifest, seenPaths);
            CollectEnabledModStates(manifest, rootFull, suppressedExternalDestinations);

            manifest.Files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            PersistHashCacheIfDirty();
            Log.Info(Tag, $"Collected {manifest.Files.Count} mod files from {root ?? "(unknown)"}");
            return manifest;
        }

        private static void AddExternalModSources(
            ModFileManifest manifest,
            HashSet<string> seenPaths,
            string modsRootFull,
            ISet<string> suppressedExternalDestinations)
        {
            IEnumerable<ExternalModSource> sources;
            try
            {
                sources = ExternalModSourceResolver?.Invoke(modsRootFull) ?? Enumerable.Empty<ExternalModSource>();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Could not enumerate loaded Workshop mods: {ex.Message}");
                return;
            }

            foreach (var source in sources)
            {
                if (source == null || string.IsNullOrWhiteSpace(source.SourceRoot))
                    continue;
                if (string.IsNullOrWhiteSpace(source.DestinationFolder))
                    continue;

                try
                {
                    string sourceRootFull = Path.GetFullPath(source.SourceRoot);
                    if (!Directory.Exists(sourceRootFull))
                        continue;
                    if (!string.IsNullOrWhiteSpace(modsRootFull) && IsSameOrUnder(sourceRootFull, modsRootFull))
                        continue;

                    string destinationFolder = NormalizeManifestPath(source.DestinationFolder);
                    if (destinationFolder.Contains("/") || !IsSafePathSegment(destinationFolder))
                    {
                        Log.Warning(Tag, $"Skipping external mod with unsafe target '{source.DestinationFolder}'");
                        continue;
                    }
                    if (suppressedExternalDestinations != null
                        && suppressedExternalDestinations.Contains(destinationFolder))
                    {
                        continue;
                    }

                    foreach (var path in Directory.GetFiles(sourceRootFull, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            AddFileEntry(manifest, seenPaths, sourceRootFull, path, destinationFolder);
                        }
                        catch (Exception ex)
                        {
                            Log.Warning(Tag, $"Skipping external mod file '{path}': {ex.Message}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Log.Warning(Tag, $"Skipping external mod source '{source.SourceRoot}': {ex.Message}");
                }
            }
        }

        // Record whether each top-level mod folder is enabled so verification
        // can catch a client that has the host's files on disk but the mod
        // switched off in ModLoadOrder.json — same bytes, different loaded data.
        private static void CollectEnabledModStates(
            ModFileManifest manifest,
            string modsRootFull,
            ISet<string> suppressedExternalDestinations)
        {
            var folders = new HashSet<string>(StringComparer.Ordinal);
            foreach (var file in manifest.Files)
            {
                string topFolder = GetTopLevelManifestFolder(file.Path);
                if (!string.IsNullOrWhiteSpace(topFolder))
                    folders.Add(topFolder);
            }
            if (folders.Count == 0)
                return;

            TryReadModLoadOrder(ModLoadOrderPath, out var loadOrder);

            // External (Workshop) sources are pre-filtered to enabled mods.
            var externalFolders = new HashSet<string>(StringComparer.Ordinal);
            foreach (var source in ResolveExternalModSourcesSafely(modsRootFull))
            {
                if (source == null || string.IsNullOrWhiteSpace(source.DestinationFolder))
                    continue;
                string destination = NormalizeManifestPath(source.DestinationFolder);
                if (suppressedExternalDestinations != null
                    && suppressedExternalDestinations.Contains(destination))
                {
                    continue;
                }
                externalFolders.Add(destination);
            }

            foreach (string folder in folders)
            {
                if (externalFolders.Contains(folder))
                {
                    manifest.EnabledModsByFolder[folder] = true;
                    continue;
                }
                if (string.IsNullOrWhiteSpace(modsRootFull))
                    continue;

                string name;
                try
                {
                    string modDefinitionPath = ResolveModsSafePath(modsRootFull, folder + "/Mod.json");
                    if (!File.Exists(modDefinitionPath)
                        || !TryReadJsonStringProperty(File.ReadAllText(modDefinitionPath), "Name", out name)
                        || string.IsNullOrWhiteSpace(name))
                    {
                        continue;
                    }
                }
                catch
                {
                    continue;
                }

                var entry = loadOrder.Mods
                    .FirstOrDefault(mod => mod != null && string.Equals(mod.Name, name, StringComparison.Ordinal));
                // The game treats a mod missing from ModLoadOrder.json as
                // enabled (it appends an enabled entry on the next load).
                manifest.EnabledModsByFolder[folder] = entry == null || entry.IsEnabled;
            }
        }

        public byte[] Serialize()
        {
            using (var ms = new MemoryStream())
            using (var w = new BinaryWriter(ms, Encoding.UTF8))
            {
                w.Write(FormatVersion);
                w.Write(RootLabel ?? "Mods");
                w.Write(Files.Count);
                foreach (var file in Files.OrderBy(f => f.Path, StringComparer.Ordinal))
                {
                    w.Write(file.Path ?? "");
                    w.Write(file.Sha256 ?? "");
                    w.Write(file.Size);
                    w.Write(file.SyncAllowed);
                }

                // v3: per-mod enabled states, sorted for a stable manifest hash.
                w.Write(EnabledModsByFolder.Count);
                foreach (var kvp in EnabledModsByFolder.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    w.Write(kvp.Key);
                    w.Write(kvp.Value);
                }
                return ms.ToArray();
            }
        }

        public static ModFileManifest Deserialize(byte[] data)
        {
            var manifest = new ModFileManifest();
            if (data == null || data.Length == 0)
                return manifest;

            using (var ms = new MemoryStream(data))
            using (var r = new BinaryReader(ms, Encoding.UTF8))
            {
                int version = r.ReadInt32();
                if (version < MinSupportedFormatVersion || version > FormatVersion)
                    throw new InvalidDataException($"Unsupported mod manifest version {version}");

                manifest.RootLabel = r.ReadString();
                int count = r.ReadInt32();
                if (count < 0 || count > MaxManifestEntries)
                    throw new InvalidDataException($"Invalid mod manifest entry count {count}");

                for (int i = 0; i < count; i++)
                {
                    string path = NormalizeManifestPath(r.ReadString());
                    string sha256 = r.ReadString() ?? "";
                    long size = r.ReadInt64();
                    bool syncAllowed = r.ReadBoolean();
                    if (!IsAllowedManifestPath(path))
                        throw new InvalidDataException($"Unsafe mod manifest path '{path}'");

                    manifest.Files.Add(new ModFileEntry
                    {
                        Path = path,
                        Sha256 = sha256,
                        Size = size,
                        SyncAllowed = syncAllowed && IsAllowedSyncPath(path, size)
                    });
                }

                if (version >= 3)
                {
                    int modCount = r.ReadInt32();
                    if (modCount < 0 || modCount > MaxManifestEntries)
                        throw new InvalidDataException($"Invalid mod manifest enabled-state count {modCount}");
                    for (int i = 0; i < modCount; i++)
                    {
                        string folder = NormalizeManifestPath(r.ReadString());
                        bool enabled = r.ReadBoolean();
                        if (!IsSafePathSegment(folder))
                            throw new InvalidDataException($"Unsafe mod folder '{folder}'");
                        manifest.EnabledModsByFolder[folder] = enabled;
                    }
                }
            }

            manifest.Files.Sort((a, b) => string.CompareOrdinal(a.Path, b.Path));
            return manifest;
        }

        public ModManifestDiff CompareTo(ModFileManifest host)
        {
            var diff = new ModManifestDiff();
            if (host == null)
                return diff;

            var localByPath = Files.ToDictionary(f => f.Path, StringComparer.Ordinal);
            var hostByPath = host.Files.ToDictionary(f => f.Path, StringComparer.Ordinal);

            foreach (var hostFile in host.Files)
            {
                if (!localByPath.TryGetValue(hostFile.Path, out var localFile))
                {
                    diff.Missing.Add(hostFile);
                    if (!hostFile.SyncAllowed)
                        diff.Unsyncable.Add(hostFile.Path);
                    continue;
                }

                // ModLoadOrder.json hashes the FULL enabled-mod list, so it always
                // differs once the client has any extra mods (now allowed) and a
                // sync of it would wipe the client's extra mods. Never treat it as a
                // blocking change — only real shared mod files must match. (Size was
                // already excluded; the Sha256 path was the missing half that left
                // every client with extra mods permanently "1 changed".)
                bool isLoadOrder = IsModLoadOrderPath(hostFile.Path);
                bool sizeChanged = !isLoadOrder && localFile.Size != hostFile.Size;
                bool hashChanged = !isLoadOrder
                    && !string.Equals(localFile.Sha256, hostFile.Sha256, StringComparison.Ordinal);
                if (hashChanged || sizeChanged)
                {
                    diff.Changed.Add(hostFile);
                    if (!hostFile.SyncAllowed)
                        diff.Unsyncable.Add(hostFile.Path);
                }
            }

            foreach (var localFile in Files)
            {
                if (IsModLoadOrderPath(localFile.Path) && !hostByPath.ContainsKey(localFile.Path))
                    continue;
                if (!hostByPath.ContainsKey(localFile.Path))
                    diff.Extra.Add(localFile);
            }

            // A shared mod the host runs enabled must be enabled locally too —
            // the files matching on disk means nothing if the game skips
            // loading them. Folders unknown to either side are left alone
            // (missing files are already flagged above).
            foreach (var kvp in host.EnabledModsByFolder)
            {
                if (!kvp.Value)
                    continue;
                if (EnabledModsByFolder.TryGetValue(kvp.Key, out bool localEnabled) && !localEnabled)
                    diff.DisabledSharedMods.Add(kvp.Key);
            }

            return diff;
        }

        public byte[] BuildSyncPackage(ModFileManifest client)
        {
            if (client == null)
                client = new ModFileManifest();

            var diff = client.CompareTo(this);
            if (diff.Unsyncable.Count > 0)
                throw new InvalidOperationException("Cannot sync blocked mod files: " + string.Join(", ", diff.Unsyncable.Take(5)));

            string root = ModsRoot;
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
                throw new DirectoryNotFoundException("Mods folder not found");

            string rootFull = Path.GetFullPath(root);
            using (var package = new MemoryStream())
            using (var writer = new BinaryWriter(package, Encoding.UTF8))
            {
                writer.Write(PackageMagic);
                writer.Write(FormatVersion);

                byte[] manifestData = Serialize();
                writer.Write(manifestData.Length);
                writer.Write(manifestData);

                var required = diff.RequiredHostFiles.ToList();
                writer.Write(required.Count);
                foreach (var file in required)
                {
                    if (!file.SyncAllowed)
                        throw new InvalidOperationException($"File is not allowed to sync: {file.Path}");
                    if (!IsAllowedSyncPath(file.Path, file.Size))
                        throw new InvalidOperationException($"Unsafe sync file: {file.Path}");

                    string sourcePath = ResolveSourcePath(rootFull, file);
                    if (!File.Exists(sourcePath))
                        throw new FileNotFoundException($"Host mod file missing during sync: {file.Path}", sourcePath);
                    if (new FileInfo(sourcePath).Length != file.Size)
                        throw new InvalidOperationException($"Host mod file changed during sync: {file.Path}");

                    byte[] bytes = File.ReadAllBytes(sourcePath);
                    writer.Write(file.Path);
                    writer.Write(bytes.Length);
                    writer.Write(bytes);

                    if (package.Length > MaxPackageBytes)
                        throw new InvalidOperationException("Mod sync package is too large");
                }

                var deletions = diff.Extra
                    .Where(extra => !IsModLoadOrderPath(extra.Path) && IsAllowedSyncPath(extra.Path, extra.Size))
                    .ToList();
                writer.Write(deletions.Count);
                foreach (var extra in deletions)
                {
                    writer.Write(extra.Path);
                    if (package.Length > MaxPackageBytes)
                        throw new InvalidOperationException("Mod sync package is too large");
                }

                return package.ToArray();
            }
        }

        public static SyncApplyResult ApplySyncPackage(byte[] packageData, string expectedHostManifestHash)
        {
            if (string.IsNullOrWhiteSpace(expectedHostManifestHash))
                return SyncApplyResult.Failed("Mod sync requires an approved host manifest");
            if (packageData == null || packageData.Length == 0)
                return SyncApplyResult.Failed("Empty sync package");
            if (packageData.Length > MaxPackageBytes)
                return SyncApplyResult.Failed("Sync package is too large");

            string root = ModsRoot;
            if (string.IsNullOrWhiteSpace(root))
                return SyncApplyResult.Failed("Mods folder path is unavailable");

            Directory.CreateDirectory(root);
            string rootFull = Path.GetFullPath(root);

            try
            {
                int filesWritten = 0;
                int filesDeleted = 0;
                long expandedBytes = 0;
                string backupPath;

                using (var ms = new MemoryStream(packageData))
                using (var reader = new BinaryReader(ms, Encoding.UTF8))
                {
                    string magic = reader.ReadString();
                    if (!string.Equals(magic, PackageMagic, StringComparison.Ordinal))
                        return SyncApplyResult.Failed("Invalid mod sync package");

                    int version = reader.ReadInt32();
                    if (version != FormatVersion)
                        return SyncApplyResult.Failed($"Unsupported mod sync package version {version}");

                    int manifestLength = reader.ReadInt32();
                    if (manifestLength <= 0 || manifestLength > MaxPackageBytes)
                        return SyncApplyResult.Failed("Invalid host manifest in sync package");
                    byte[] hostManifestData = reader.ReadBytes(manifestLength);

                    string actualManifestHash = ComputeManifestHash(hostManifestData);
                    if (!string.IsNullOrWhiteSpace(expectedHostManifestHash)
                        && !string.Equals(actualManifestHash, expectedHostManifestHash, StringComparison.Ordinal))
                    {
                        return SyncApplyResult.Failed("Host manifest hash changed during sync");
                    }

                    int fileCount = reader.ReadInt32();
                    if (fileCount < 0 || fileCount > MaxSyncPackageFiles)
                        return SyncApplyResult.Failed("Invalid mod sync file count");

                    var writes = new List<SyncPackageFile>(fileCount);
                    for (int i = 0; i < fileCount; i++)
                    {
                        string relative = NormalizeManifestPath(reader.ReadString());
                        int length = reader.ReadInt32();
                        if (!IsAllowedSyncPath(relative, length))
                            return SyncApplyResult.Failed($"Blocked unsafe mod file: {relative}");

                        expandedBytes += length;
                        if (expandedBytes > MaxExpandedPackageBytes)
                            return SyncApplyResult.Failed("Sync package expands too large");

                        byte[] bytes = reader.ReadBytes(length);
                        if (bytes.Length != length)
                            return SyncApplyResult.Failed("Truncated mod sync package");

                        ResolveApplyPath(rootFull, relative);
                        writes.Add(new SyncPackageFile { RelativePath = relative, Bytes = bytes });
                    }

                    int deleteCount = reader.ReadInt32();
                    if (deleteCount < 0 || deleteCount > MaxSyncPackageFiles)
                        return SyncApplyResult.Failed("Invalid mod sync delete count");

                    var deletions = new List<string>(deleteCount);
                    for (int i = 0; i < deleteCount; i++)
                    {
                        string relative = NormalizeManifestPath(reader.ReadString());
                        if (IsModLoadOrderPath(relative) || !IsAllowedSyncPath(relative, 0))
                            continue;

                        ResolveModsSafePath(rootFull, relative);
                        deletions.Add(relative);
                    }

                    backupPath = BackupModsFolder(rootFull);
                    Log.Info(Tag, $"Backed up Mods folder before sync: {backupPath}");

                    // Everything past the backup mutates the Mods folder. On any
                    // failure, put the previous state back instead of leaving the
                    // client half-synced with only a manual backup to dig out.
                    var writtenRelatives = new List<string>();
                    var deletedRelatives = new List<string>();
                    bool loadOrderTouched = false;
                    try
                    {
                        foreach (var file in writes)
                        {
                            string target = ResolveApplyPath(rootFull, file.RelativePath);
                            Directory.CreateDirectory(Path.GetDirectoryName(target));
                            File.WriteAllBytes(target, file.Bytes);
                            writtenRelatives.Add(file.RelativePath);
                            if (IsModLoadOrderPath(file.RelativePath))
                                loadOrderTouched = true;
                            filesWritten++;
                        }

                        foreach (var relative in deletions)
                        {
                            string target = ResolveModsSafePath(rootFull, relative);
                            if (File.Exists(target))
                            {
                                File.Delete(target);
                                deletedRelatives.Add(relative);
                                filesDeleted++;
                            }
                        }

                        var hostManifest = Deserialize(hostManifestData);
                        var disabledExternalMods = DisableExternalModsForDeletedPaths(deletions, rootFull);
                        loadOrderTouched |= disabledExternalMods.EntriesChanged > 0;
                        loadOrderTouched |= EnableHostEnabledModsInLoadOrder(hostManifest, writes, rootFull);
                        var localManifest = Collect(disabledExternalMods.DestinationFolders);
                        var remaining = localManifest.CompareTo(hostManifest);
                        if (!remaining.IsCompatible)
                            throw new InvalidOperationException(
                                $"Local mods still differ after sync ({remaining.ToSummary()})");
                    }
                    catch (Exception applyEx)
                    {
                        bool restored = TryRestoreFromBackup(
                            rootFull, backupPath, writtenRelatives, deletedRelatives, loadOrderTouched);
                        return SyncApplyResult.Failed(restored
                            ? $"{applyEx.Message} — restored previous Mods folder from backup"
                            : $"{applyEx.Message} — automatic restore failed; backup kept at {backupPath}");
                    }
                }

                return new SyncApplyResult
                {
                    Success = true,
                    FilesWritten = filesWritten,
                    FilesDeleted = filesDeleted,
                    BackupPath = backupPath,
                    Message = $"Synced {filesWritten} file(s), removed {filesDeleted} extra file(s). Backup: {backupPath}"
                };
            }
            catch (Exception ex)
            {
                return SyncApplyResult.Failed(ex.Message);
            }
        }

        public static bool IsAllowedSyncPath(string path, long size)
        {
            if (IsModLoadOrderPath(path))
                return size >= 0 && size <= MaxMetadataFileBytes;
            if (!IsAllowedManifestPath(path))
                return false;
            if (size < 0 || size > MaxSyncFileBytes)
                return false;

            string ext = Path.GetExtension(path) ?? "";
            return !BlockedSyncExtensions.Contains(ext);
        }

        private static bool IsAllowedManifestPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;
            path = NormalizeManifestPath(path);
            if (IsModLoadOrderPath(path))
                return true;
            if (Path.IsPathRooted(path))
                return false;
            if (path.IndexOf(':') >= 0)
                return false;
            if (path.Split('/').Any(part => part == "." || part == ".." || part.Length == 0))
                return false;

            // Files must belong to a mod folder. This keeps stray root-level
            // files out while allowing normal TCA mod data, metadata, audio,
            // images, and Unity asset payloads such as "assets<mod name>".
            return path.Split('/').Length >= 2;
        }

        private static void AddFileEntry(
            ModFileManifest manifest,
            HashSet<string> seenPaths,
            string sourceRootFull,
            string sourcePath,
            string destinationFolder)
        {
            string relativePath = GetSafeRelativePath(sourceRootFull, sourcePath);
            if (!string.IsNullOrWhiteSpace(destinationFolder))
                relativePath = NormalizeManifestPath(destinationFolder + "/" + relativePath);

            if (!IsAllowedManifestPath(relativePath))
                return;

            var info = new FileInfo(sourcePath);
            var entry = new ModFileEntry
            {
                Path = relativePath,
                Size = info.Length,
                Sha256 = ComputeFileHash(sourcePath),
                SyncAllowed = IsAllowedSyncPath(relativePath, info.Length),
                SourcePath = sourcePath
            };
            AddEntry(manifest, seenPaths, entry);
        }

        private static void AddModLoadOrder(ModFileManifest manifest, HashSet<string> seenPaths)
        {
            string loadOrderPath = ModLoadOrderPath;
            if (string.IsNullOrWhiteSpace(loadOrderPath) || !File.Exists(loadOrderPath))
                return;

            try
            {
                var info = new FileInfo(loadOrderPath);
                var entry = new ModFileEntry
                {
                    Path = ModLoadOrderFileName,
                    Size = info.Length,
                    Sha256 = ComputeModLoadOrderHash(loadOrderPath),
                    SyncAllowed = IsAllowedSyncPath(ModLoadOrderFileName, info.Length),
                    SourcePath = loadOrderPath
                };
                AddEntry(manifest, seenPaths, entry);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Skipping {ModLoadOrderFileName}: {ex.Message}");
            }
        }

        private static void AddEntry(
            ModFileManifest manifest,
            HashSet<string> seenPaths,
            ModFileEntry entry)
        {
            entry.Path = NormalizeManifestPath(entry.Path);
            if (!seenPaths.Add(entry.Path))
                return;
            manifest.Files.Add(entry);
        }

        private static string GetSafeRelativePath(string rootFull, string fullPath)
        {
            var rootUri = new Uri(AppendDirectorySeparator(rootFull));
            var fileUri = new Uri(Path.GetFullPath(fullPath));
            string relative = Uri.UnescapeDataString(rootUri.MakeRelativeUri(fileUri).ToString());
            return NormalizeManifestPath(relative);
        }

        private static string NormalizeManifestPath(string path)
        {
            path = (path ?? "").Replace('\\', '/').TrimStart('/');
            while (path.Contains("//"))
                path = path.Replace("//", "/");
            return path;
        }

        private static string ResolveSourcePath(string modsRootFull, ModFileEntry file)
        {
            if (file == null)
                throw new ArgumentNullException(nameof(file));
            if (IsModLoadOrderPath(file.Path))
            {
                string path = ModLoadOrderPath;
                if (string.IsNullOrWhiteSpace(path))
                    throw new InvalidDataException($"{ModLoadOrderFileName} path is unavailable");
                return path;
            }
            if (!string.IsNullOrWhiteSpace(file.SourcePath))
                return Path.GetFullPath(file.SourcePath);
            return ResolveModsSafePath(modsRootFull, file.Path);
        }

        private static string ResolveApplyPath(string modsRootFull, string relativePath)
        {
            relativePath = NormalizeManifestPath(relativePath);
            if (IsModLoadOrderPath(relativePath))
            {
                string path = ModLoadOrderPath;
                if (string.IsNullOrWhiteSpace(path))
                    throw new InvalidDataException($"{ModLoadOrderFileName} path is unavailable");
                return path;
            }
            return ResolveModsSafePath(modsRootFull, relativePath);
        }

        /// <summary>
        /// Best-effort undo of a failed sync apply: written files are restored
        /// from (or removed if absent from) the pre-sync backup, deleted files
        /// are copied back, and ModLoadOrder.json is restored when it was
        /// touched. Returns false when the restore itself failed — the backup
        /// folder is left in place either way.
        /// </summary>
        private static bool TryRestoreFromBackup(
            string rootFull,
            string backupPath,
            List<string> writtenRelatives,
            List<string> deletedRelatives,
            bool loadOrderTouched)
        {
            try
            {
                foreach (string relative in writtenRelatives)
                {
                    if (IsModLoadOrderPath(relative))
                        continue; // handled below with the other load-order edits

                    string target = ResolveModsSafePath(rootFull, relative);
                    string source = Path.Combine(backupPath, relative.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(source))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        OverwriteFile(source, target);
                    }
                    else if (File.Exists(target))
                    {
                        File.SetAttributes(target, FileAttributes.Normal);
                        File.Delete(target);
                    }
                }

                foreach (string relative in deletedRelatives)
                {
                    string target = ResolveModsSafePath(rootFull, relative);
                    string source = Path.Combine(backupPath, relative.Replace('/', Path.DirectorySeparatorChar));
                    if (File.Exists(source) && !File.Exists(target))
                    {
                        Directory.CreateDirectory(Path.GetDirectoryName(target));
                        OverwriteFile(source, target);
                    }
                }

                if (loadOrderTouched)
                {
                    string loadOrderPath = ModLoadOrderPath;
                    string source = Path.Combine(backupPath, ModLoadOrderFileName);
                    if (!string.IsNullOrWhiteSpace(loadOrderPath))
                    {
                        if (File.Exists(source))
                            OverwriteFile(source, loadOrderPath);
                        else if (File.Exists(loadOrderPath))
                        {
                            // No pre-sync load order existed; drop the one the
                            // failed sync created.
                            File.SetAttributes(loadOrderPath, FileAttributes.Normal);
                            File.Delete(loadOrderPath);
                        }
                    }
                }

                Log.Info(Tag, "Restored Mods folder from pre-sync backup after failed apply");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Could not restore Mods folder from backup: {ex.Message}");
                return false;
            }
        }

        private static void OverwriteFile(string source, string target)
        {
            if (File.Exists(target))
                File.SetAttributes(target, FileAttributes.Normal);
            File.Copy(source, target, overwrite: true);
        }

        /// <summary>
        /// A synced mod that isn't enabled in the client's ModLoadOrder.json
        /// never loads — the files arrive but the game ignores them. After
        /// applying host files, enable every shared mod the host runs enabled:
        /// both folders we just wrote AND folders whose files already matched
        /// but were locally switched off (the "same bytes, mod disabled" hole).
        /// Returns true when ModLoadOrder.json was modified.
        /// </summary>
        private static bool EnableHostEnabledModsInLoadOrder(
            ModFileManifest hostManifest,
            IEnumerable<SyncPackageFile> writes,
            string modsRootFull)
        {
            try
            {
                var topFolders = new HashSet<string>(StringComparer.Ordinal);
                foreach (var file in writes ?? Enumerable.Empty<SyncPackageFile>())
                {
                    string topFolder = GetTopLevelManifestFolder(file.RelativePath);
                    if (!string.IsNullOrWhiteSpace(topFolder))
                        topFolders.Add(topFolder);
                }
                if (hostManifest != null)
                {
                    foreach (var kvp in hostManifest.EnabledModsByFolder)
                        if (kvp.Value)
                            topFolders.Add(kvp.Key);
                }
                if (topFolders.Count == 0)
                    return false;

                string loadOrderPath = ModLoadOrderPath;
                if (string.IsNullOrWhiteSpace(loadOrderPath))
                    return false;
                if (!TryReadModLoadOrder(loadOrderPath, out var loadOrder))
                    return false;

                bool changed = false;
                int enabledCount = 0;
                foreach (string folder in topFolders)
                {
                    string modDefinitionPath;
                    try { modDefinitionPath = ResolveModsSafePath(modsRootFull, folder + "/Mod.json"); }
                    catch { continue; }
                    if (!File.Exists(modDefinitionPath))
                        continue;

                    string name = null;
                    try
                    {
                        if (!TryReadJsonStringProperty(File.ReadAllText(modDefinitionPath), "Name", out name))
                            continue;
                    }
                    catch { continue; }
                    if (string.IsNullOrWhiteSpace(name))
                        continue;

                    var entry = loadOrder.Mods
                        .FirstOrDefault(mod => mod != null && string.Equals(mod.Name, name, StringComparison.Ordinal));
                    if (entry == null)
                    {
                        loadOrder.Mods.Add(new ModLoadOrderData.ModEntry { Name = name, IsEnabled = true });
                        enabledCount++;
                        changed = true;
                    }
                    else if (!entry.IsEnabled)
                    {
                        entry.IsEnabled = true;
                        enabledCount++;
                        changed = true;
                    }
                }

                if (!changed)
                    return false;

                string loadOrderDirectory = Path.GetDirectoryName(loadOrderPath);
                if (!string.IsNullOrWhiteSpace(loadOrderDirectory))
                    Directory.CreateDirectory(loadOrderDirectory);
                File.WriteAllText(loadOrderPath, SerializeModLoadOrder(loadOrder));
                Log.Info(Tag, $"Enabled {enabledCount} synced mod(s) in {ModLoadOrderFileName}");
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Could not update {ModLoadOrderFileName} for synced mods: {ex.Message}");
                return false;
            }
        }

        private static ExternalModDisablePlan DisableExternalModsForDeletedPaths(
            IEnumerable<string> deletedRelativePaths,
            string modsRootFull)
        {
            var plan = BuildExternalModDisablePlan(deletedRelativePaths, modsRootFull);
            if (plan.ModNames.Count == 0)
                return plan;

            string loadOrderPath = ModLoadOrderPath;
            if (string.IsNullOrWhiteSpace(loadOrderPath))
                return plan;

            if (!TryReadModLoadOrder(loadOrderPath, out var loadOrder))
                return plan;

            bool changed = false;
            foreach (string modName in plan.ModNames)
            {
                if (string.IsNullOrWhiteSpace(modName))
                    continue;

                var entry = loadOrder.Mods
                    .FirstOrDefault(mod => mod != null && string.Equals(mod.Name, modName, StringComparison.Ordinal));
                if (entry == null)
                {
                    loadOrder.Mods.Add(new ModLoadOrderData.ModEntry
                    {
                        Name = modName,
                        IsEnabled = false
                    });
                    plan.EntriesChanged++;
                    changed = true;
                }
                else if (entry.IsEnabled)
                {
                    entry.IsEnabled = false;
                    plan.EntriesChanged++;
                    changed = true;
                }
            }

            if (!changed)
                return plan;

            string loadOrderDirectory = Path.GetDirectoryName(loadOrderPath);
            if (!string.IsNullOrWhiteSpace(loadOrderDirectory))
                Directory.CreateDirectory(loadOrderDirectory);
            File.WriteAllText(loadOrderPath, SerializeModLoadOrder(loadOrder));
            Log.Info(Tag, $"Disabled {plan.EntriesChanged} extra Workshop mod(s) in {ModLoadOrderFileName}");
            return plan;
        }

        private static ExternalModDisablePlan BuildExternalModDisablePlan(
            IEnumerable<string> deletedRelativePaths,
            string modsRootFull)
        {
            var plan = new ExternalModDisablePlan();
            var deletedTopFolders = new HashSet<string>(StringComparer.Ordinal);
            foreach (string relativePath in deletedRelativePaths ?? Enumerable.Empty<string>())
            {
                string topFolder = GetTopLevelManifestFolder(relativePath);
                if (!string.IsNullOrWhiteSpace(topFolder))
                    deletedTopFolders.Add(topFolder);
            }

            if (deletedTopFolders.Count == 0)
                return plan;

            foreach (var source in ResolveExternalModSourcesSafely(modsRootFull))
            {
                if (source == null || string.IsNullOrWhiteSpace(source.DestinationFolder))
                    continue;

                string destinationFolder = NormalizeManifestPath(source.DestinationFolder);
                if (!deletedTopFolders.Contains(destinationFolder))
                    continue;

                string sourceRootFull = null;
                try
                {
                    sourceRootFull = string.IsNullOrWhiteSpace(source.SourceRoot)
                        ? null
                        : Path.GetFullPath(source.SourceRoot);
                }
                catch
                {
                }

                if (string.IsNullOrWhiteSpace(sourceRootFull)
                    || !Directory.Exists(sourceRootFull)
                    || (!string.IsNullOrWhiteSpace(modsRootFull) && IsSameOrUnder(sourceRootFull, modsRootFull)))
                {
                    continue;
                }

                plan.DestinationFolders.Add(destinationFolder);
                string modName = !string.IsNullOrWhiteSpace(source.ModName)
                    ? source.ModName
                    : TryReadModName(sourceRootFull);
                if (!string.IsNullOrWhiteSpace(modName))
                    plan.ModNames.Add(modName);
            }

            return plan;
        }

        private static IEnumerable<ExternalModSource> ResolveExternalModSourcesSafely(string modsRootFull)
        {
            try
            {
                return ExternalModSourceResolver?.Invoke(modsRootFull) ?? Enumerable.Empty<ExternalModSource>();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Could not enumerate loaded Workshop mods: {ex.Message}");
                return Enumerable.Empty<ExternalModSource>();
            }
        }

        private static string GetTopLevelManifestFolder(string relativePath)
        {
            relativePath = NormalizeManifestPath(relativePath);
            int slash = relativePath.IndexOf('/');
            return slash <= 0 ? null : relativePath.Substring(0, slash);
        }

        private static string TryReadModName(string sourceRootFull)
        {
            try
            {
                string modDefinitionPath = Path.Combine(sourceRootFull, "Mod.json");
                if (!File.Exists(modDefinitionPath))
                    return null;

                return TryReadJsonStringProperty(File.ReadAllText(modDefinitionPath), "Name", out string name)
                    ? name
                    : null;
            }
            catch
            {
                return null;
            }
        }

        private static string ResolveModsSafePath(string rootFull, string relativePath)
        {
            relativePath = NormalizeManifestPath(relativePath);
            if (!IsAllowedManifestPath(relativePath) || IsModLoadOrderPath(relativePath))
                throw new InvalidDataException($"Unsafe mod path '{relativePath}'");

            string target = Path.GetFullPath(Path.Combine(rootFull, relativePath.Replace('/', Path.DirectorySeparatorChar)));
            string rootWithSlash = AppendDirectorySeparator(rootFull);
            if (!target.StartsWith(rootWithSlash, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Mod path escapes Mods folder: {relativePath}");
            return target;
        }

        private static string BackupModsFolder(string rootFull)
        {
            string backupRoot = Path.Combine(GetGameRootFromModsRoot(rootFull), "TCAMP_ModBackups");
            Directory.CreateDirectory(backupRoot);

            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss");
            string target = Path.Combine(backupRoot, "Mods_" + stamp);
            int suffix = 1;
            while (Directory.Exists(target))
            {
                target = Path.Combine(backupRoot, "Mods_" + stamp + "_" + suffix.ToString("00"));
                suffix++;
            }

            Directory.CreateDirectory(target);
            CopyDirectory(rootFull, target);
            CopyModLoadOrderToBackup(target);
            return target;
        }

        private static void CopyModLoadOrderToBackup(string backupPath)
        {
            string loadOrderPath = ModLoadOrderPath;
            if (string.IsNullOrWhiteSpace(loadOrderPath) || !File.Exists(loadOrderPath))
                return;

            string target = Path.Combine(backupPath, ModLoadOrderFileName);
            File.Copy(loadOrderPath, target, overwrite: false);
        }

        private static string GetGameRootFromModsRoot(string rootFull)
        {
            string trimmed = rootFull.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string parent = Path.GetDirectoryName(trimmed);
            return string.IsNullOrWhiteSpace(parent) ? rootFull : parent;
        }

        private static void CopyDirectory(string source, string destination)
        {
            foreach (var directory in Directory.GetDirectories(source, "*", SearchOption.AllDirectories))
            {
                string relative = GetSafeRelativePath(source, directory);
                Directory.CreateDirectory(Path.Combine(destination, relative.Replace('/', Path.DirectorySeparatorChar)));
            }

            foreach (var file in Directory.GetFiles(source, "*", SearchOption.AllDirectories))
            {
                string relative = GetSafeRelativePath(source, file);
                string target = Path.Combine(destination, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(target));
                File.Copy(file, target, overwrite: false);

                var sourceInfo = new FileInfo(file);
                var targetInfo = new FileInfo(target);
                targetInfo.Attributes = FileAttributes.Normal;
                targetInfo.CreationTimeUtc = sourceInfo.CreationTimeUtc;
                targetInfo.LastWriteTimeUtc = sourceInfo.LastWriteTimeUtc;
                targetInfo.LastAccessTimeUtc = sourceInfo.LastAccessTimeUtc;
                targetInfo.Attributes = sourceInfo.Attributes;
            }
        }

        private static string AppendDirectorySeparator(string path)
        {
            if (string.IsNullOrEmpty(path))
                return path;
            char last = path[path.Length - 1];
            return last == Path.DirectorySeparatorChar || last == Path.AltDirectorySeparatorChar
                ? path
                : path + Path.DirectorySeparatorChar;
        }

        // Manifest collection runs on the main thread and can be triggered
        // repeatedly (per client manifest, per sync request, verdict retries).
        // Cache per-file hashes by size + mtime so repeat Collect() calls only
        // stat files instead of rehashing the whole Mods folder every time.
        private sealed class FileHashCacheEntry
        {
            public long Size;
            public long WriteTimeTicks;
            public string Sha256;
        }

        private static readonly object HashCacheLock = new object();
        private static readonly Dictionary<string, FileHashCacheEntry> FileHashCache =
            new Dictionary<string, FileHashCacheEntry>(StringComparer.OrdinalIgnoreCase);

        // ── Background hash-cache prewarm ───────────────────────────────
        // On the very first run (no persisted cache yet) the initial Collect()
        // SHA-256-hashes the whole Mods folder, which froze the main thread for
        // ~1.4 s at handshake time. Prewarm moves exactly that hashing to a
        // ThreadPool worker: it populates the shared FileHashCache (and the
        // persisted cache file) as a side effect and produces no manifest, so
        // when/what Collect() returns is completely unchanged — a later
        // Collect() just finds warm cache entries and becomes stat-only.
        private static readonly object PrewarmLock = new object();
        private static Task _prewarmTask;

        /// <summary>
        /// Starts hashing all manifest-eligible mod files on a background
        /// thread so the first real <see cref="Collect()"/> doesn't stall the
        /// main thread. MUST be called from the main thread: mod roots and
        /// external Workshop sources are resolved synchronously here (they
        /// read game state), and only pure file I/O + hashing runs on the
        /// worker. Idempotent while a prewarm is in flight; strictly
        /// best-effort — any failure just means Collect() hashes on demand.
        /// </summary>
        public static void BeginHashCachePrewarm()
        {
            List<PrewarmRoot> roots;
            try
            {
                roots = SnapshotPrewarmRoots();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Mod hash prewarm skipped (could not resolve mod roots): {ex.Message}");
                return;
            }
            if (roots.Count == 0)
                return;

            lock (PrewarmLock)
            {
                if (_prewarmTask != null && !_prewarmTask.IsCompleted)
                    return; // already warming
                _prewarmTask = Task.Run(() => PrewarmHashCache(roots));
            }
        }

        /// <summary>
        /// Blocks until a pending prewarm finishes (bounded). Called by
        /// Collect() as the synchronous fallback: if a manifest is needed
        /// before the prewarm completes, we wait for the shared work instead
        /// of racing it, then proceed exactly as before.
        /// </summary>
        private static void WaitForPendingPrewarm()
        {
            Task prewarm;
            lock (PrewarmLock)
            {
                prewarm = _prewarmTask;
            }
            if (prewarm == null || prewarm.IsCompleted)
                return;

            try
            {
                // Generous bound: strictly shorter than hashing everything here
                // on a healthy disk, but never hangs Collect() forever if the
                // worker is wedged (e.g. antivirus holding file locks).
                prewarm.Wait(TimeSpan.FromSeconds(30));
            }
            catch
            {
                // Prewarm failures never propagate; Collect() hashes on demand.
            }
        }

        internal static bool WaitForPrewarmForTests(int millisecondsTimeout)
        {
            Task prewarm;
            lock (PrewarmLock)
            {
                prewarm = _prewarmTask;
            }
            if (prewarm == null)
                return true;
            try
            {
                return prewarm.Wait(millisecondsTimeout);
            }
            catch
            {
                return true; // faulted counts as finished
            }
        }

        private sealed class PrewarmRoot
        {
            public string RootFull;
            public string DestinationFolder; // null for the Mods root itself
        }

        /// <summary>
        /// Main-thread snapshot of every root Collect() would hash, mirroring
        /// Collect()'s own filtering (external sources validated the same way
        /// as <see cref="AddExternalModSources"/>). No Unity/game APIs are
        /// touched after this returns.
        /// </summary>
        private static List<PrewarmRoot> SnapshotPrewarmRoots()
        {
            var roots = new List<PrewarmRoot>();
            string root = ModsRoot;
            string rootFull = null;
            if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
            {
                rootFull = Path.GetFullPath(root);
                roots.Add(new PrewarmRoot { RootFull = rootFull });
            }

            foreach (var source in ResolveExternalModSourcesSafely(rootFull))
            {
                if (source == null || string.IsNullOrWhiteSpace(source.SourceRoot))
                    continue;
                if (string.IsNullOrWhiteSpace(source.DestinationFolder))
                    continue;

                try
                {
                    string sourceRootFull = Path.GetFullPath(source.SourceRoot);
                    if (!Directory.Exists(sourceRootFull))
                        continue;
                    if (!string.IsNullOrWhiteSpace(rootFull) && IsSameOrUnder(sourceRootFull, rootFull))
                        continue;

                    string destinationFolder = NormalizeManifestPath(source.DestinationFolder);
                    if (destinationFolder.Contains("/") || !IsSafePathSegment(destinationFolder))
                        continue;

                    roots.Add(new PrewarmRoot
                    {
                        RootFull = sourceRootFull,
                        DestinationFolder = destinationFolder
                    });
                }
                catch
                {
                    // Skip unreadable source; Collect() applies the same rules.
                }
            }
            return roots;
        }

        /// <summary>
        /// Worker body: pure BCL file enumeration + hashing into the shared,
        /// lock-guarded FileHashCache. Per-file failures are skipped exactly
        /// like Collect() skips them; the warmed cache is persisted so even a
        /// cancelled session pays the first-run hash cost only once.
        /// </summary>
        private static void PrewarmHashCache(List<PrewarmRoot> roots)
        {
            try
            {
                EnsureHashCacheLoaded();

                int hashed = 0;
                foreach (var prewarmRoot in roots)
                {
                    foreach (var path in Directory.GetFiles(prewarmRoot.RootFull, "*", SearchOption.AllDirectories))
                    {
                        try
                        {
                            string relativePath = GetSafeRelativePath(prewarmRoot.RootFull, path);
                            if (!string.IsNullOrWhiteSpace(prewarmRoot.DestinationFolder))
                                relativePath = NormalizeManifestPath(prewarmRoot.DestinationFolder + "/" + relativePath);
                            if (!IsAllowedManifestPath(relativePath))
                                continue;

                            ComputeFileHash(path);
                            hashed++;
                        }
                        catch
                        {
                            // Best-effort per file; Collect() will log skips.
                        }
                    }
                }

                PersistHashCacheIfDirty();
                Log.Info(Tag, $"Prewarmed hash cache for {hashed} mod file(s) on a background thread");
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Mod hash cache prewarm failed (Collect() will hash on demand): {ex.Message}");
            }
        }

        // The hash cache is also persisted to disk (BepInEx's cache folder) so
        // launches after the first skip the ~1.4 s whole-Mods-folder SHA-256
        // pass entirely — entries are still validated per file by size + mtime,
        // so results are byte-identical to a fresh hash. Cache I/O is strictly
        // best-effort: a corrupt, missing, or unwritable cache file only costs
        // a re-hash and can never fail Collect().
        private const int HashCacheFileVersion = 1;
        private const string HashCacheFileName = "TCAMP_ModHashCache.json";
        private const int MaxHashCacheEntries = 16384;
        private static string _hashCacheLoadedFrom;
        private static bool _hashCacheDirty;

        internal static string HashCachePathForTests => GetHashCachePath();

        private sealed class PersistedHashCache
        {
            public int Version;
            public Dictionary<string, FileHashCacheEntry> Entries =
                new Dictionary<string, FileHashCacheEntry>();
        }

        private static string GetHashCachePath()
        {
            try
            {
                string gameRoot = GetGameRoot();
                if (string.IsNullOrWhiteSpace(gameRoot))
                    return null;
                return Path.Combine(Path.Combine(Path.Combine(gameRoot, "BepInEx"), "cache"), HashCacheFileName);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Merges the persisted hash cache into the in-memory cache once per
        /// cache location. Invalid files (corrupt JSON, wrong version, bad
        /// entries) are ignored wholesale or per entry — never thrown.
        /// </summary>
        private static void EnsureHashCacheLoaded()
        {
            string cachePath = GetHashCachePath();
            if (string.IsNullOrWhiteSpace(cachePath))
                return;

            lock (HashCacheLock)
            {
                if (string.Equals(_hashCacheLoadedFrom, cachePath, StringComparison.OrdinalIgnoreCase))
                    return;
                // Mark attempted even on failure so a corrupt file is not
                // re-parsed on every Collect().
                _hashCacheLoadedFrom = cachePath;

                try
                {
                    if (!File.Exists(cachePath))
                        return;

                    var persisted = Newtonsoft.Json.JsonConvert
                        .DeserializeObject<PersistedHashCache>(File.ReadAllText(cachePath));
                    if (persisted == null
                        || persisted.Version != HashCacheFileVersion
                        || persisted.Entries == null)
                    {
                        Log.Warning(Tag, "Ignoring unusable mod hash cache file (wrong version or shape)");
                        return;
                    }

                    int loaded = 0;
                    foreach (var kvp in persisted.Entries)
                    {
                        if (loaded >= MaxHashCacheEntries)
                            break;
                        if (string.IsNullOrWhiteSpace(kvp.Key))
                            continue;
                        var entry = kvp.Value;
                        if (entry == null || entry.Size < 0 || !IsValidSha256Hex(entry.Sha256))
                            continue;
                        if (FileHashCache.ContainsKey(kvp.Key))
                            continue;
                        FileHashCache[kvp.Key] = entry;
                        loaded++;
                    }
                    if (loaded > 0)
                        Log.Info(Tag, $"Loaded {loaded} persisted mod file hash(es) from cache");
                }
                catch (Exception ex)
                {
                    Log.Warning(Tag, $"Could not load mod hash cache (will re-hash): {ex.Message}");
                }
            }
        }

        /// <summary>
        /// Writes the in-memory hash cache to disk when new hashes were
        /// computed since the last save. Failures are logged and retried on
        /// the next Collect(); they never propagate.
        /// </summary>
        private static void PersistHashCacheIfDirty()
        {
            string cachePath = GetHashCachePath();
            if (string.IsNullOrWhiteSpace(cachePath))
                return;

            PersistedHashCache snapshot;
            lock (HashCacheLock)
            {
                if (!_hashCacheDirty)
                    return;
                _hashCacheDirty = false;

                snapshot = new PersistedHashCache { Version = HashCacheFileVersion };
                foreach (var kvp in FileHashCache)
                    snapshot.Entries[kvp.Key] = kvp.Value;
                // Saving implies the on-disk state now matches this location's
                // in-memory state; don't merge the stale file back over it.
                _hashCacheLoadedFrom = cachePath;
            }

            try
            {
                string directory = Path.GetDirectoryName(cachePath);
                if (!string.IsNullOrWhiteSpace(directory))
                    Directory.CreateDirectory(directory);

                string json = Newtonsoft.Json.JsonConvert.SerializeObject(snapshot);
                string tempPath = cachePath + ".tmp";
                File.WriteAllText(tempPath, json);
                if (File.Exists(cachePath))
                    File.Delete(cachePath);
                File.Move(tempPath, cachePath);
            }
            catch (Exception ex)
            {
                lock (HashCacheLock)
                {
                    _hashCacheDirty = true; // retry on the next Collect()
                }
                Log.Warning(Tag, $"Could not persist mod hash cache: {ex.Message}");
            }
        }

        private static bool IsValidSha256Hex(string value)
        {
            if (value == null || value.Length != 64)
                return false;
            foreach (char c in value)
            {
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!isHex)
                    return false;
            }
            return true;
        }

        private static string ComputeFileHash(string path)
        {
            var info = new FileInfo(path);
            string key = info.FullName;
            long size = info.Length;
            long writeTicks = info.LastWriteTimeUtc.Ticks;

            lock (HashCacheLock)
            {
                if (FileHashCache.TryGetValue(key, out var cached)
                    && cached.Size == size
                    && cached.WriteTimeTicks == writeTicks)
                {
                    return cached.Sha256;
                }
            }

            string hash;
            using (var sha = SHA256.Create())
            using (var stream = File.OpenRead(path))
            {
                hash = ToHex(sha.ComputeHash(stream));
            }

            lock (HashCacheLock)
            {
                if (FileHashCache.Count > MaxHashCacheEntries)
                    FileHashCache.Clear();
                FileHashCache[key] = new FileHashCacheEntry
                {
                    Size = size,
                    WriteTimeTicks = writeTicks,
                    Sha256 = hash
                };
                _hashCacheDirty = true;
            }
            return hash;
        }

        private static string ComputeModLoadOrderHash(string path)
        {
            if (!TryReadModLoadOrder(path, out var loadOrder))
                return ComputeFileHash(path);

            var sb = new StringBuilder();
            sb.Append("enabled-order-v1\n");
            if (loadOrder.Mods != null)
            {
                foreach (var mod in loadOrder.Mods)
                {
                    if (mod == null || !mod.IsEnabled || string.IsNullOrWhiteSpace(mod.Name))
                        continue;
                    sb.Append(mod.Name).Append('\n');
                }
            }

            return ComputeManifestHash(Encoding.UTF8.GetBytes(sb.ToString()));
        }

        private static bool TryReadModLoadOrder(string path, out ModLoadOrderData loadOrder)
        {
            loadOrder = new ModLoadOrderData();
            try
            {
                if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                    return true;

                string json = File.ReadAllText(path);
                if (string.IsNullOrWhiteSpace(json))
                    return true;

                return TryParseModLoadOrder(json, out loadOrder);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Could not parse {ModLoadOrderFileName}: {ex.Message}");
                loadOrder = new ModLoadOrderData();
                return false;
            }
        }

        private static bool TryParseModLoadOrder(string json, out ModLoadOrderData loadOrder)
        {
            loadOrder = new ModLoadOrderData();
            if (string.IsNullOrWhiteSpace(json))
                return true;

            try
            {
                var parsed = Newtonsoft.Json.JsonConvert.DeserializeObject<ModLoadOrderData>(json);
                if (parsed == null)
                    return true;
                if (parsed.Mods == null)
                    parsed.Mods = new List<ModLoadOrderData.ModEntry>();
                loadOrder = parsed;
                return true;
            }
            catch
            {
                loadOrder = new ModLoadOrderData();
                return false;
            }
        }

        private static string SerializeModLoadOrder(ModLoadOrderData loadOrder)
        {
            return Newtonsoft.Json.JsonConvert.SerializeObject(
                loadOrder ?? new ModLoadOrderData(),
                Newtonsoft.Json.Formatting.Indented);
        }

        private static bool TryReadJsonStringProperty(string json, string propertyName, out string value)
        {
            value = null;
            try
            {
                var parsed = Newtonsoft.Json.Linq.JObject.Parse(json ?? "");
                var token = parsed[propertyName];
                if (token == null || token.Type != Newtonsoft.Json.Linq.JTokenType.String)
                    return false;
                value = (string)token;
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string ComputeManifestHash(byte[] data)
        {
            using (var sha = SHA256.Create())
            {
                return ToHex(sha.ComputeHash(data ?? new byte[0]));
            }
        }

        private static string ToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            foreach (var b in bytes)
                sb.Append(b.ToString("x2"));
            return sb.ToString();
        }

        public sealed class ModFileEntry
        {
            public string Path;
            public string Sha256;
            public long Size;
            public bool SyncAllowed;
            internal string SourcePath;
        }

        public sealed class ModManifestDiff
        {
            public List<ModFileEntry> Missing { get; } = new List<ModFileEntry>();
            public List<ModFileEntry> Changed { get; } = new List<ModFileEntry>();
            public List<ModFileEntry> Extra { get; } = new List<ModFileEntry>();
            public List<string> Unsyncable { get; } = new List<string>();
            /// <summary>Shared mods the host runs enabled but this side has disabled.</summary>
            public List<string> DisabledSharedMods { get; } = new List<string>();
            // Extra files (mods the CLIENT has that the host lacks) don't affect
            // the host-driven session, so they never block verification —
            // requiring zero Extra meant a client with even one extra file could
            // NEVER verify. Note that a user-initiated SYNC still mirrors the
            // host: it deletes extra sync-safe files and disables extra Workshop
            // mods (after a Mods-folder backup and an explicit UI warning).
            // Shared mods must also be ENABLED the same way, or the same bytes
            // load different game data.
            public bool IsCompatible =>
                Missing.Count == 0 && Changed.Count == 0 && DisabledSharedMods.Count == 0;
            public IEnumerable<ModFileEntry> RequiredHostFiles => Missing.Concat(Changed);

            public string ToSummary()
            {
                if (IsCompatible)
                    return "Mods match";

                var parts = new List<string>();
                if (Missing.Count > 0) parts.Add($"{Missing.Count} missing");
                if (Changed.Count > 0) parts.Add($"{Changed.Count} changed");
                if (DisabledSharedMods.Count > 0) parts.Add($"{DisabledSharedMods.Count} disabled");
                if (Extra.Count > 0) parts.Add($"{Extra.Count} extra");
                if (Unsyncable.Count > 0) parts.Add($"{Unsyncable.Count} blocked");
                return string.Join(", ", parts.ToArray());
            }
        }

        public sealed class SyncApplyResult
        {
            public bool Success;
            public int FilesWritten;
            public int FilesDeleted;
            public string BackupPath;
            public string Message;

            public static SyncApplyResult Failed(string message)
            {
                return new SyncApplyResult { Success = false, Message = message ?? "Sync failed" };
            }
        }

        private sealed class SyncPackageFile
        {
            public string RelativePath;
            public byte[] Bytes;
        }

        private sealed class ExternalModDisablePlan
        {
            public HashSet<string> DestinationFolders { get; } = new HashSet<string>(StringComparer.Ordinal);
            public HashSet<string> ModNames { get; } = new HashSet<string>(StringComparer.Ordinal);
            public int EntriesChanged;
        }

        internal sealed class ExternalModSource
        {
            public string SourceRoot;
            public string DestinationFolder;
            public string ModName;
        }

        // Plain DTO mirroring the on-disk ModLoadOrder.json shape, (de)serialized
        // with Newtonsoft.Json (the same library the game itself ships and uses
        // in DataLoader). We keep our own type instead of the game's
        // Assembly-CSharp ModLoadOrder so this logic stays loadable and testable
        // outside a running game.
        private sealed class ModLoadOrderData
        {
            public List<ModEntry> Mods = new List<ModEntry>();

            public sealed class ModEntry
            {
                public string Name = "";
                // The game treats a mod missing an IsEnabled property as enabled,
                // so absent JSON fields must leave this true.
                public bool IsEnabled = true;
            }
        }

        private static string GetModsRoot()
        {
            string gameRoot = GetGameRoot();
            return string.IsNullOrWhiteSpace(gameRoot) ? null : Path.Combine(gameRoot, "Mods");
        }

        private static string ModLoadOrderPath
        {
            get
            {
                string gameRoot = GetGameRoot();
                return string.IsNullOrWhiteSpace(gameRoot)
                    ? null
                    : Path.Combine(gameRoot, ModLoadOrderFileName);
            }
        }

        private static string GetGameRoot()
        {
            try
            {
                return GameRootResolver?.Invoke();
            }
            catch
            {
                return null;
            }
        }

        private static string ResolveGameRootPath()
        {
            try
            {
                string gameRoot = Paths.GameRootPath;
                if (!string.IsNullOrWhiteSpace(gameRoot))
                    return gameRoot;
            }
            catch
            {
            }

            try
            {
                string cwd = Environment.CurrentDirectory;
                return string.IsNullOrWhiteSpace(cwd) ? null : cwd;
            }
            catch
            {
                return null;
            }
        }

        private static IEnumerable<ExternalModSource> ResolveLoadedGameModSources(string modsRootFull)
        {
            var result = new List<ExternalModSource>();
            try
            {
                foreach (var mod in GameData.Mods)
                {
                    if (mod == null || mod.Paths == null || mod.Definition == null)
                        continue;
                    if (!mod.IsEnabled)
                        continue;

                    string sourceRoot = mod.Paths.BasePath;
                    if (string.IsNullOrWhiteSpace(sourceRoot) || !Directory.Exists(sourceRoot))
                        continue;
                    if (!string.IsNullOrWhiteSpace(modsRootFull) && IsSameOrUnder(sourceRoot, modsRootFull))
                        continue;

                    string destinationFolder = GetDestinationFolderForLoadedMod(mod);
                    if (string.IsNullOrWhiteSpace(destinationFolder))
                        continue;

                    result.Add(new ExternalModSource
                    {
                        SourceRoot = sourceRoot,
                        DestinationFolder = destinationFolder,
                        ModName = mod.Definition.Name
                    });
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Loaded Workshop mod enumeration failed: {ex.Message}");
            }

            return result;
        }

        private static string GetDestinationFolderForLoadedMod(GameMod mod)
        {
            if (mod.Definition.Id != 0)
                return mod.Definition.Id.ToString();

            string name = mod.Definition.Name;
            if (string.IsNullOrWhiteSpace(name) && mod.Paths != null)
                name = new DirectoryInfo(mod.Paths.BasePath).Name;
            return SanitizeFolderName(name);
        }

        private static string SanitizeFolderName(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return null;

            var invalid = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(value.Length);
            foreach (char c in value.Trim())
            {
                if (invalid.Contains(c) || c == '/' || c == '\\' || c == ':')
                    sb.Append('_');
                else
                    sb.Append(c);
            }

            string result = sb.ToString().Trim('.', ' ');
            if (result.Length > 96)
                result = result.Substring(0, 96).Trim('.', ' ');
            return string.IsNullOrWhiteSpace(result) ? null : result;
        }

        private static bool IsSafePathSegment(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return false;
            if (value == "." || value == "..")
                return false;
            if (value.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                return false;
            return value.IndexOf('/') < 0 && value.IndexOf('\\') < 0 && value.IndexOf(':') < 0;
        }

        private static bool IsModLoadOrderPath(string path)
        {
            return string.Equals(NormalizeManifestPath(path), ModLoadOrderFileName, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSameOrUnder(string path, string root)
        {
            if (string.IsNullOrWhiteSpace(path) || string.IsNullOrWhiteSpace(root))
                return false;

            string fullPath = Path.GetFullPath(path);
            string fullRoot = AppendDirectorySeparator(Path.GetFullPath(root));
            return fullPath.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)
                || string.Equals(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    fullRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar),
                    StringComparison.OrdinalIgnoreCase);
        }
    }
}
