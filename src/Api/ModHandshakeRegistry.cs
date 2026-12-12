using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace TCAMultiplayer.Api
{
    /// <summary>
    /// Deterministic registry of gameplay-affecting mod compatibility tags.
    /// Folded into a single compact <c>+M/&lt;8hex&gt;</c> suffix appended to
    /// <see cref="TCAMultiplayer.Core.PluginMetadata.NetworkVersionFor"/> only when
    /// at least one tag is active, keeping Steam's 128-byte lobby metadata cap intact.
    /// </summary>
    internal static class ModHandshakeRegistry
    {
        internal const int MaxModIdBytes = 64;
        internal const int MaxFingerprintLength = 128;
        internal const int MaxNetworkVersionBytes = 128;

        private sealed class Entry
        {
            public long Token;
            public string ModId;
            public string Fingerprint;
        }

        private static readonly object Sync = new object();
        private static readonly List<Entry> Entries = new List<Entry>();
        private static long _nextToken;
        private static string _cachedSuffix = "";

        internal static event Action Changed;

        /// <summary>
        /// Current compact compatibility suffix (<c>""</c> when no tags are registered,
        /// otherwise <c>"+M/&lt;8 lowercase hex chars&gt;"</c>).
        /// </summary>
        internal static string CurrentSuffix
        {
            get
            {
                lock (Sync)
                    return _cachedSuffix;
            }
        }

        internal static int ActiveCount
        {
            get
            {
                lock (Sync)
                    return Entries.Count;
            }
        }

        internal static IDisposable Register(string modId, string fingerprint)
        {
            if (!IsValidIdentifier(modId))
                throw new ArgumentException("Compatibility modId must be 1..64 ASCII characters in [a-zA-Z0-9._-:].", nameof(modId));
            if (string.IsNullOrWhiteSpace(fingerprint))
                throw new ArgumentException("Compatibility fingerprint must not be empty.", nameof(fingerprint));

            string cleanFingerprint = fingerprint.Trim();
            if (cleanFingerprint.Length > MaxFingerprintLength)
                throw new ArgumentException($"Compatibility fingerprint exceeds {MaxFingerprintLength} characters.", nameof(fingerprint));
            for (int i = 0; i < cleanFingerprint.Length; i++)
            {
                if (char.IsControl(cleanFingerprint[i]))
                    throw new ArgumentException("Compatibility fingerprint must not contain control characters.", nameof(fingerprint));
            }

            long token;
            Action notify;
            lock (Sync)
            {
                token = ++_nextToken;
                Entries.Add(new Entry { Token = token, ModId = modId, Fingerprint = cleanFingerprint });
                RecomputeSuffixLocked();
                notify = Changed;
            }

            InvokeSafe(notify);
            return new RegistrationHandle(token);
        }

        internal static string AppendToNetworkVersion(string baseVersion)
        {
            if (string.IsNullOrEmpty(baseVersion))
                return baseVersion;

            string suffix = CurrentSuffix;
            if (string.IsNullOrEmpty(suffix))
                return baseVersion;

            int maxBaseBytes = MaxNetworkVersionBytes - Encoding.UTF8.GetByteCount(suffix);
            if (Encoding.UTF8.GetByteCount(baseVersion) <= maxBaseBytes)
                return baseVersion + suffix;

            // The game module ID is at the end. Truncating the prefix can admit two
            // different builds when game versions are long or contain non-ASCII text.
            using (var sha = SHA256.Create())
                return "TCAMP/hash/" + Convert.ToBase64String(sha.ComputeHash(Encoding.UTF8.GetBytes(baseVersion))) + suffix;
        }

        internal static bool IsValidIdentifier(string value)
        {
            if (string.IsNullOrEmpty(value) || value.Length > MaxModIdBytes)
                return false;
            for (int i = 0; i < value.Length; i++)
            {
                char c = value[i];
                bool ok = (c >= 'a' && c <= 'z')
                    || (c >= 'A' && c <= 'Z')
                    || (c >= '0' && c <= '9')
                    || c == '.' || c == '_' || c == '-' || c == ':';
                if (!ok)
                    return false;
            }
            return true;
        }

        internal static void ClearForTests()
        {
            Action notify;
            lock (Sync)
            {
                Entries.Clear();
                _cachedSuffix = "";
                notify = Changed;
            }
            InvokeSafe(notify);
        }

        private static void Unregister(long token)
        {
            bool removed = false;
            Action notify = null;
            lock (Sync)
            {
                for (int i = Entries.Count - 1; i >= 0; i--)
                {
                    if (Entries[i].Token == token)
                    {
                        Entries.RemoveAt(i);
                        removed = true;
                        break;
                    }
                }
                if (removed)
                {
                    RecomputeSuffixLocked();
                    notify = Changed;
                }
            }
            if (removed)
                InvokeSafe(notify);
        }

        private static void RecomputeSuffixLocked()
        {
            if (Entries.Count == 0)
            {
                _cachedSuffix = "";
                return;
            }

            var ordered = Entries
                .OrderBy(e => e.ModId, StringComparer.Ordinal)
                .ThenBy(e => e.Fingerprint, StringComparer.Ordinal)
                .ToArray();

            var canonical = new StringBuilder(ordered.Length * 32);
            for (int i = 0; i < ordered.Length; i++)
            {
                canonical.Append(ordered[i].ModId);
                canonical.Append('=');
                canonical.Append(ordered[i].Fingerprint);
                canonical.Append('\n');
            }

            byte[] input = Encoding.UTF8.GetBytes(canonical.ToString());
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(input);
                _cachedSuffix = string.Format(
                    "+M/{0:x2}{1:x2}{2:x2}{3:x2}",
                    hash[0], hash[1], hash[2], hash[3]);
            }
        }

        private static void InvokeSafe(Action callback)
        {
            if (callback == null) return;
            foreach (Delegate d in callback.GetInvocationList())
            {
                try { ((Action)d)(); }
                catch { }
            }
        }

        private sealed class RegistrationHandle : IDisposable
        {
            private long _token;
            public RegistrationHandle(long token) { _token = token; }
            public void Dispose()
            {
                long t = System.Threading.Interlocked.Exchange(ref _token, 0);
                if (t != 0)
                    Unregister(t);
            }
        }
    }
}
