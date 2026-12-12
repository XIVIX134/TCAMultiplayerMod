using System;
using System.Collections.Generic;
using System.Globalization;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Api
{
    /// <summary>A typed view over the session's versioned property store. Use from the game thread.</summary>
    public sealed class SyncedValue<T> : IDisposable
    {
        private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;
        private readonly string _key;
        private readonly T _default;
        private readonly SyncScope _scope;
        private readonly Authority _authority;
        private T _last;
        private bool _disposed;
        public event Action<T> OnChanged;

        internal SyncedValue(string id, T initial, Authority authority, SyncScope scope)
        {
            if (authority > Authority.Owner || scope > SyncScope.Loadout
                || (authority == Authority.Host && scope >= SyncScope.AircraftLife))
                throw new ArgumentException("Use owner authority for per-aircraft values.");
            if (typeof(T) != typeof(int) && typeof(T) != typeof(long) && typeof(T) != typeof(string)
                && typeof(T) != typeof(bool) && typeof(T) != typeof(float) && typeof(T) != typeof(double))
                throw new NotSupportedException("Use int, long, bool, string, float or double.");
            _key = $"tc.{(byte)scope}.{id}";
            if (string.IsNullOrEmpty(id) || !ModPropertyStore.IsValidKey(_key))
                throw new ArgumentException("Use a valid property id of 1 to 43 ASCII characters.", nameof(id));
            _authority = authority;
            _scope = scope;
            _default = initial;
            if (!TryEncode(initial, new ModScopeStamp(scope, 1, 1, 1), out _))
                throw new ArgumentException("Invalid or oversized default value.", nameof(initial));
            _last = Read(TcampApi.LocalPeerId);
            TcampApi.TrackValue(_key, Refresh);
        }

        /// <summary>The host value, or the local player's last host-confirmed value.</summary>
        public T Value => Read(TcampApi.LocalPeerId);
        public T GetForPeer(ulong peerId) => Read(peerId);

        private bool TryEncode(T value, ModScopeStamp stamp, out string encoded)
        {
            encoded = null;
            if (value == null || (value is float f && (float.IsNaN(f) || float.IsInfinity(f)))
                || (value is double d && (double.IsNaN(d) || double.IsInfinity(d)))) return false;
            string text = value is IFormattable number
                ? number.ToString(value is float || value is double ? "R" : null, Invariant)
                : value.ToString();
            encoded = stamp.Prefix + typeof(T).Name + ":" + text;
            return ModPropertyStore.IsValidValue(encoded, out _);
        }

        /// <summary>Owner writes return true when submitted. OnChanged follows the host's confirmation.</summary>
        public bool TrySet(T value)
        {
            if (_disposed || (_authority == Authority.Host && !TcampApi.IsHost)
                || !TcampApi.Capture(_scope, TcampApi.LocalPeerId, out var stamp)
                || !TryEncode(value, stamp, out var encoded)) return false;
            return _authority == Authority.Host
                ? TcampApi.Properties.HostSetMatchProperty(_key, encoded)
                : TcampApi.Properties.SetLocalPlayerProperty(_key, encoded);
        }

        private T Read(ulong peer)
        {
            if (_disposed || !TcampApi.Capture(_scope, peer, out var stamp)) return _default;
            string raw;
            bool found = _authority == Authority.Host
                ? TcampApi.Properties.TryGetMatchProperty(_key, out raw)
                : TcampApi.Properties.TryGetPlayerProperty(peer, _key, out raw);
            if (!found) return _default;
            string prefix = stamp.Prefix + typeof(T).Name + ":";
            if (!raw.StartsWith(prefix, StringComparison.Ordinal)) return _default;
            try
            {
                var value = (T)Convert.ChangeType(raw.Substring(prefix.Length), typeof(T), Invariant);
                if (value is float f && (float.IsNaN(f) || float.IsInfinity(f))
                    || value is double d && (double.IsNaN(d) || double.IsInfinity(d))) return _default;
                return value;
            }
            catch (FormatException) { return _default; }
            catch (OverflowException) { return _default; }
        }

        private void Refresh()
        {
            T next = Value;
            if (EqualityComparer<T>.Default.Equals(next, _last)) return;
            _last = next;
            TcampApi.InvokeSafe(OnChanged, next, _key);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            OnChanged = null;
            TcampApi.UntrackValue(_key, Refresh);
        }
    }

    public static partial class TcampApi
    {
        private static readonly Dictionary<string, Action> Values = new Dictionary<string, Action>(StringComparer.Ordinal);
        private static event Action ScopeChanged;

        public static SyncedValue<T> RegisterSyncedValue<T>(string id, T defaultValue,
            Authority authority = Authority.Host, SyncScope scope = SyncScope.Match)
            => new SyncedValue<T>(id, defaultValue, authority, scope);

        internal static void TrackValue(string key, Action refresh)
        {
            Values.Add(key, refresh);
            ScopeChanged += refresh;
        }

        internal static void UntrackValue(string key, Action refresh)
        {
            if (Values.TryGetValue(key, out var current) && current == refresh)
            {
                ScopeChanged -= refresh;
                Values.Remove(key);
            }
        }

        internal static bool Capture(SyncScope scope, ulong peer, out ModScopeStamp stamp)
            => ModScopeStamp.TryCapture(InSession ? _session : null, scope, peer, out stamp);

        internal static bool IsTypedKey(string key) => key?.StartsWith("tc.", StringComparison.Ordinal) == true;

        internal static bool AcceptOwnerWrite(GameSession session, ulong peer, string key, string value)
        {
            if (!IsTypedKey(key)) return true;
            return key.Length > 5 && key[4] == '.' && key[3] >= '0' && key[3] <= '3' && value != null
                && ModScopeStamp.TryCapture(session, (SyncScope)(key[3] - '0'), peer, out var stamp)
                && value.StartsWith(stamp.Prefix, StringComparison.Ordinal);
        }
    }
}
