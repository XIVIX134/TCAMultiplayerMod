using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace TCAMultiplayer.Compatibility
{
    internal static class ModStoragePaths
    {
        private static readonly HashSet<string> Blocked = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        { ".asi", ".bat", ".cmd", ".com", ".cs", ".dll", ".dylib", ".exe", ".jar", ".js", ".lnk", ".msi", ".pif", ".ps1", ".py", ".reg", ".scr", ".sh", ".so", ".url", ".vbe", ".vbs", ".wsf" };
        internal static bool IsExecutableFile(string path) => Blocked.Contains(Path.GetExtension(path));
        public static bool IsContentPath(string path)
        {
            if (string.IsNullOrEmpty(path) || path.Length > 240 || path.Contains('\\') || path.StartsWith("/", StringComparison.Ordinal)
                || path.Any(c => char.IsControl(c) || ":<>\"|?*".Contains(c)) || Blocked.Contains(Path.GetExtension(path))) return false;
            foreach (string part in path.Split('/'))
            {
                if (part.Length == 0 || part == "." || part == ".." || part.EndsWith(".") || part.EndsWith(" ")) return false;
                string stem = part.Split('.')[0].ToUpperInvariant();
                if (stem == "CON" || stem == "PRN" || stem == "AUX" || stem == "NUL" || stem == "CONIN$" || stem == "CONOUT$"
                    || (stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && "123456789".Contains(stem[3]))) return false;
            }
            return true;
        }
        public static string Within(string root, string relative)
        {
            if (!IsContentPath(relative)) throw new InvalidDataException("Unsafe mod path: " + relative);
            string fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(Path.Combine(fullRoot, relative.Replace('/', Path.DirectorySeparatorChar)));
            if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new InvalidDataException("Path escapes mod storage.");
            RejectLinks(fullRoot.TrimEnd(Path.DirectorySeparatorChar), full); return full;
        }
        public static void RejectLinks(string root, string path)
        {
            string stop = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar);
            for (string current = Path.GetFullPath(path); current != null; current = Path.GetDirectoryName(current))
            {
                if ((File.Exists(current) || Directory.Exists(current)) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidDataException("Linked files or directories cannot be used for mod sync.");
                if (current.Equals(stop, StringComparison.OrdinalIgnoreCase)) return;
            }
            throw new InvalidDataException("Path is outside the owned directory.");
        }
        public static IEnumerable<string> EnumerateFiles(string root, CancellationToken token = default) => EnumerateFiles(root, 32768, token);

        // The store contains blobs, profile copies, metadata and retained versions.
        // Its size is limited in bytes, not by a single content manifest's count.
        public static IEnumerable<string> EnumerateManagedFiles(string root, CancellationToken token = default) => EnumerateFiles(root, null, token);

        private static IEnumerable<string> EnumerateFiles(string root, int? maxFiles, CancellationToken token)
        {
            root = Path.GetFullPath(root);
            token.ThrowIfCancellationRequested(); RejectLinks(root, root);
            // Keep only one lazy enumerator per directory depth, rather than
            // allocating an array or retaining every pending directory/file.
            var pending = new Stack<IEnumerator<string>>();
            pending.Push(Directory.EnumerateFileSystemEntries(root).GetEnumerator());
            int count = 0;
            try
            {
                while (pending.Count > 0)
                {
                    token.ThrowIfCancellationRequested();
                    var entries = pending.Peek();
                    if (!entries.MoveNext()) { pending.Pop().Dispose(); continue; }
                    string entry = entries.Current; RejectLinks(root, entry);
                    if ((File.GetAttributes(entry) & FileAttributes.Directory) != 0)
                        pending.Push(Directory.EnumerateFileSystemEntries(entry).GetEnumerator());
                    else
                    {
                        if (maxFiles.HasValue && ++count > maxFiles.Value) throw new InvalidDataException("Too many mod files.");
                        yield return entry;
                    }
                }
            }
            finally { while (pending.Count > 0) pending.Pop().Dispose(); }
        }
        public static void WriteAtomic(string path, byte[] bytes, bool flushToDisk = true)
        {
            string directory = Path.GetDirectoryName(path);
            Directory.CreateDirectory(directory);
            // Appending a GUID to the destination exceeded Mono's Windows path
            // limit in the observer installation (226 -> 263 characters).
            string temp = Path.Combine(directory, Guid.NewGuid().ToString("N") + ".tmp");
            bool created = false;
            try
            {
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    created = true;
                    output.Write(bytes, 0, bytes.Length);
                    if (flushToDisk) output.Flush(true);
                }
                if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path);
            }
            finally { if (created && File.Exists(temp)) File.Delete(temp); }
        }
    }
}
