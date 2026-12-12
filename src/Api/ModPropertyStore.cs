using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Api
{
    /// <summary>
    /// Host-authoritative, session-scoped key-value property store for third-party mods
    /// (player properties such as skins/callsigns and match-wide host properties).
    /// Syncs automatically over <see cref="PacketType.ModApiProperties"/> (121) and
    /// delivers full snapshots to late-joining peers.
    /// </summary>
    internal sealed class ModPropertyStore
    {
        private const string Tag = "MOD-API";
        internal const byte WireVersion = 2;
        private static readonly Encoding StrictUtf8 = new UTF8Encoding(false, true);
        internal const int MaxKeyBytes = 48;
        internal const int MaxValueBytes = 256;
        internal const int MaxKeysPerPeer = 32;
        internal const int MaxMatchKeys = 64;
        internal const int MaxUpdatesPerWindowPerPeer = 32;
        internal const double RateWindowSeconds = 1.0;

        private const byte OpSetPlayer = 1;
        private const byte OpSetMatch = 2;
        private const byte OpFullSnapshot = 3;
        private const byte OpRequestSnapshot = 4;

        private sealed class RateBucket
        {
            public double WindowStart;
            public int Count;
        }

        private readonly object _lock = new object();
        private readonly Dictionary<ulong, Dictionary<string, string>> _playerProps =
            new Dictionary<ulong, Dictionary<string, string>>();
        private readonly Dictionary<string, string> _matchProps =
            new Dictionary<string, string>(StringComparer.Ordinal);
        private readonly Dictionary<ulong, RateBucket> _rateBuckets =
            new Dictionary<ulong, RateBucket>();
        private readonly Func<double> _clock;

        // Reliable delivery can reorder messages. Keep client writes independent across keys,
        // including tombstones, without retaining an unbounded history of deleted keys.
        private sealed class ClientWrites
        {
            private const ulong Window = 128;
            private readonly Dictionary<ulong, string> _recent = new Dictionary<ulong, string>();
            private ulong _highest;

            internal bool TryAccept(ulong revision, string key)
            {
                if (revision == 0 || _recent.ContainsKey(revision)) return false;
                if (revision <= _highest)
                {
                    if (_highest - revision >= Window) return false;
                    foreach (var newer in _recent)
                        if (newer.Key > revision && newer.Value == key) return false;
                }
                else
                {
                    if (revision - _highest >= Window) _recent.Clear();
                    else
                        for (ulong i = _highest; i < revision; i++)
                            if (i >= Window - 1) _recent.Remove(i - (Window - 1));
                    _highest = revision;
                }
                _recent.Add(revision, key);
                return true;
            }
        }

        private readonly Dictionary<ulong, ClientWrites> _writes = new Dictionary<ulong, ClientWrites>();
        private ulong _localRevision, _hostRevision, _highestSeen;
        private bool _needSnapshot;
        internal bool WaitingForSnapshot => _needSnapshot;
        internal ulong Revision => _hostRevision;
        private double _nextSnapshotRequest;

        private GameSession _session;
        private ConnectionManager _connection;

        internal event Action<ulong, string, string> PlayerPropertyChanged;
        internal event Action<string, string> MatchPropertyChanged;

        internal ModPropertyStore(Func<double> clock = null)
        {
            if (clock == null)
            {
                var sw = Stopwatch.StartNew();
                clock = () => sw.Elapsed.TotalSeconds;
            }
            _clock = clock;
        }

        internal static bool IsValidKey(string key)
        {
            if (string.IsNullOrEmpty(key) || key.Length > MaxKeyBytes)
                return false;
            for (int i = 0; i < key.Length; i++)
            {
                char c = key[i];
                bool ok = (c >= 'a' && c <= 'z')
                    || (c >= 'A' && c <= 'Z')
                    || (c >= '0' && c <= '9')
                    || c == '.' || c == '_' || c == '-' || c == ':';
                if (!ok)
                    return false;
            }
            return true;
        }

        internal static bool IsValidValue(string value, out string normalized)
        {
            if (string.IsNullOrEmpty(value))
            {
                normalized = null; // null/empty means remove key
                return true;
            }
            if (Encoding.UTF8.GetByteCount(value) > MaxValueBytes)
            {
                normalized = null;
                return false;
            }
            normalized = value;
            return true;
        }

        internal void BindSession(GameSession session, ConnectionManager connection)
        {
            UnbindSession();
            if (session == null || connection == null) return;
            _session = session;
            _connection = connection;
            session.OnPlayerJoined += HandlePlayerJoined;
            session.OnPlayerLeft += HandlePlayerLeft;
            connection.Router.Register(PacketType.ModApiProperties, HandlePacketRaw);
            connection.OnPeerLeft += HandleDisconnected;
            _needSnapshot = !session.IsHost;
            Tick();
        }

        private void HandleDisconnected(ulong peerId)
        {
            _writes.Remove(peerId);
            _rateBuckets.Remove(peerId);
        }

        internal void Tick()
        {
            if (!_needSnapshot || _clock() < _nextSnapshotRequest) return;
            var session = _session;
            var connection = _connection;
            if (session == null || connection == null || session.IsHost || session.SessionId == 0)
                return;
            _nextSnapshotRequest = _clock() + RateWindowSeconds;
            var w = PacketWriter.Acquire();
            try
            {
                w.Write((byte)PacketType.ModApiProperties);
                w.Write(WireVersion);
                w.Write(session.SessionId);
                w.Write(OpRequestSnapshot);
                connection.SendReliable(1, w.ToArray());
            }
            finally { w.Release(); }
        }

        internal void UnbindSession()
        {
            if (_session != null)
            {
                _session.OnPlayerJoined -= HandlePlayerJoined;
                _session.OnPlayerLeft -= HandlePlayerLeft;
            }
            if (_connection != null)
            {
                _connection.OnPeerLeft -= HandleDisconnected;
                try { _connection.Router.Unregister(PacketType.ModApiProperties, HandlePacketRaw); }
                catch { }
            }
            _session = null;
            _connection = null;
            lock (_lock)
            {
                _playerProps.Clear();
                _matchProps.Clear();
                _rateBuckets.Clear();
                _writes.Clear();
                _localRevision = _hostRevision = _highestSeen = 0;
                _needSnapshot = false;
                _nextSnapshotRequest = 0;
            }
        }

        internal bool SetLocalPlayerProperty(string key, string value)
        {
            var session = _session;
            var connection = _connection;
            if (session == null || connection == null || session.SessionId == 0 || session.LocalPeerId == 0)
                return false;
            if (!IsValidKey(key) || !IsValidValue(value, out string normalized))
                return false;

            ulong localPeer = session.LocalPeerId;
            if (session.IsHost)
            {
                if (!ApplyPlayerPropertyLocked(localPeer, key, normalized, out bool changed))
                    return false;
                if (changed)
                {
                    byte[] frame = SerializeSetPlayer(session.SessionId, localPeer, key, normalized, ++_hostRevision);
                    connection.BroadcastReliable(frame);
                    RaisePlayerChanged(localPeer, key, normalized);
                }
                return true;
            }

            // Client validates capacity locally against its mirror before sending to Host.
            lock (_lock)
            {
                if (normalized != null)
                {
                    if (_playerProps.TryGetValue(localPeer, out var map) && !map.ContainsKey(key) && map.Count >= MaxKeysPerPeer)
                        return false;
                }
            }
            byte[] req = SerializeSetPlayer(session.SessionId, localPeer, key, normalized, ++_localRevision);
            connection.SendReliable(1, req);
            return true;
        }

        internal bool HostSetMatchProperty(string key, string value)
        {
            var session = _session;
            var connection = _connection;
            if (session == null || connection == null || !session.IsHost || session.SessionId == 0)
                return false;
            if (!IsValidKey(key) || !IsValidValue(value, out string normalized))
                return false;

            if (!ApplyMatchPropertyLocked(key, normalized, out bool changed))
                return false;
            if (changed)
            {
                byte[] frame = SerializeSetMatch(session.SessionId, key, normalized, ++_hostRevision);
                connection.BroadcastReliable(frame);
                RaiseMatchChanged(key, normalized);
            }
            return true;
        }

        internal bool TryGetPlayerProperty(ulong peerId, string key, out string value)
        {
            value = null;
            if (peerId == 0 || string.IsNullOrEmpty(key))
                return false;
            lock (_lock)
            {
                if (_playerProps.TryGetValue(peerId, out var map) && map.TryGetValue(key, out string found))
                {
                    value = found;
                    return true;
                }
                return false;
            }
        }

        internal void GetPlayerProperties(ulong peerId, Dictionary<string, string> destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            destination.Clear();
            if (peerId == 0) return;
            lock (_lock)
            {
                if (_playerProps.TryGetValue(peerId, out var map))
                {
                    foreach (var kvp in map)
                        destination[kvp.Key] = kvp.Value;
                }
            }
        }

        internal bool TryGetMatchProperty(string key, out string value)
        {
            value = null;
            if (string.IsNullOrEmpty(key))
                return false;
            lock (_lock)
                return _matchProps.TryGetValue(key, out value);
        }

        internal void GetMatchProperties(Dictionary<string, string> destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            destination.Clear();
            lock (_lock)
            {
                foreach (var kvp in _matchProps)
                    destination[kvp.Key] = kvp.Value;
            }
        }

        private void HandlePlayerJoined(PlayerInfo info)
        {
            var session = _session;
            var connection = _connection;
            if (session == null || connection == null || !session.IsHost || info == null
                || info.PeerId == 0 || info.PeerId == session.LocalPeerId || session.SessionId == 0)
                return;

            byte[] snapshot;
            lock (_lock)
            {
                if (_matchProps.Count == 0 && _playerProps.Count == 0)
                    return;
                snapshot = SerializeSnapshotLocked(session.SessionId);
            }
            connection.SendReliable(info.PeerId, snapshot);
        }

        private void HandlePlayerLeft(PlayerInfo info)
        {
            if (info == null || info.PeerId == 0) return;
            List<string> removedKeys = null;
            lock (_lock)
            {
                HandleDisconnected(info.PeerId);
                if (_playerProps.TryGetValue(info.PeerId, out var map))
                {
                    removedKeys = new List<string>(map.Keys);
                    _playerProps.Remove(info.PeerId);
                }
            }
            if (removedKeys != null)
            {
                if (_session.IsHost)
                {
                    ++_hostRevision;
                    _connection.BroadcastReliable(SerializeSnapshotLocked(_session.SessionId));
                }
                for (int i = 0; i < removedKeys.Count; i++)
                    RaisePlayerChanged(info.PeerId, removedKeys[i], null);
            }
        }

        private bool IsNextHostRevision(ulong revision)
        {
            if (revision <= _hostRevision) return false;
            _highestSeen = Math.Max(_highestSeen, revision);
            if (revision == _hostRevision + 1) return true;
            // A gap can hide a deletion on a different key. Request one complete,
            // versioned image, retrying if it was rate-limited or raced another update.
            _needSnapshot = true;
            Tick();
            return false;
        }

        internal void HandlePacketRaw(ulong fromPeerId, byte[] data)
        {
            var session = _session;
            var connection = _connection;
            if (session == null || connection == null || session.SessionId == 0 || data == null || data.Length < 11)
                return;
            if (data[0] != (byte)PacketType.ModApiProperties)
                return;
            if (!session.IsHost && fromPeerId != 1)
                return;

            var r = PacketReader.Acquire(data);
            try
            {
                r.ReadByte(); // PacketType
                if (r.ReadByte() != WireVersion) return;
                ulong sid = r.ReadUInt64();
                if (sid != session.SessionId) return;
                byte op = r.ReadByte();
                if (op != OpRequestSnapshot && r.Length - r.Position < sizeof(ulong)) return;
                ulong revision = op == OpRequestSnapshot ? 0 : r.ReadUInt64();

                if (op == OpSetPlayer)
                {
                    ulong peerId = r.ReadUInt64();
                    if (!TryReadShortString(r, MaxKeyBytes, out string key) || !IsValidKey(key)) return;
                    if (!TryReadNullableValue(r, out string val)) return;
                    if (r.Position != r.Length) return;

                    if (session.IsHost)
                    {
                        if (fromPeerId == session.LocalPeerId || session.GetPlayer(fromPeerId)?.IsConnected != true) return;
                        if (!TryConsumeRateBudget(fromPeerId)) return;
                        if (!TcampApi.AcceptOwnerWrite(session, fromPeerId, key, val)) return;
                        if (!_writes.TryGetValue(fromPeerId, out var writes))
                            _writes[fromPeerId] = writes = new ClientWrites();
                        if (!writes.TryAccept(revision, key)) return;
                        // Anti-spoofing: Host always keys client updates by authenticated sender peer ID.
                        if (!ApplyPlayerPropertyLocked(fromPeerId, key, val, out bool changed)) return;
                        if (changed)
                        {
                            byte[] relay = SerializeSetPlayer(session.SessionId, fromPeerId, key, val, ++_hostRevision);
                            connection.BroadcastReliable(relay);
                            RaisePlayerChanged(fromPeerId, key, val);
                        }
                    }
                    else
                    {
                        if (peerId == 0 || !IsNextHostRevision(revision)) return;
                        if (!ApplyPlayerPropertyLocked(peerId, key, val, out bool changed)) return;
                        _hostRevision = revision;
                        if (changed)
                            RaisePlayerChanged(peerId, key, val);
                    }
                }
                else if (op == OpSetMatch)
                {
                    if (session.IsHost) return; // Clients may never mutate match properties.
                    if (!TryReadShortString(r, MaxKeyBytes, out string key) || !IsValidKey(key)) return;
                    if (!TryReadNullableValue(r, out string val)) return;
                    if (r.Position != r.Length) return;

                    if (!IsNextHostRevision(revision) || !ApplyMatchPropertyLocked(key, val, out bool changed)) return;
                    _hostRevision = revision;
                    if (changed)
                        RaiseMatchChanged(key, val);
                }
                else if (op == OpFullSnapshot)
                {
                    if (session.IsHost) return;
                    if (revision >= _hostRevision && revision >= _highestSeen) ApplySnapshotReader(r, revision);
                }
                else if (op == OpRequestSnapshot)
                {
                    if (!session.IsHost || fromPeerId == session.LocalPeerId || session.GetPlayer(fromPeerId)?.IsConnected != true) return;
                    if (r.Position != r.Length) return;
                    if (!TryConsumeRateBudget(fromPeerId)) return;
                    byte[] snapshot;
                    lock (_lock)
                    {
                        snapshot = SerializeSnapshotLocked(session.SessionId);
                    }
                    connection.SendReliable(fromPeerId, snapshot);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Malformed ModApiProperties packet from peer {fromPeerId}: {ex.Message}");
            }
            finally
            {
                r.Release();
            }
        }

        private void ApplySnapshotReader(PacketReader r, ulong revision)
        {
            ushort matchCount = r.ReadUInt16();
            if (matchCount > MaxMatchKeys) return;
            var newMatch = new Dictionary<string, string>(matchCount, StringComparer.Ordinal);
            for (int i = 0; i < matchCount; i++)
            {
                if (!TryReadShortString(r, MaxKeyBytes, out string k) || !IsValidKey(k)) return;
                if (!TryReadNullableValue(r, out string v) || v == null) return;
                newMatch[k] = v;
            }

            ushort peerCount = r.ReadUInt16();
            if (peerCount > 64) return;
            var newPlayers = new Dictionary<ulong, Dictionary<string, string>>(peerCount);
            for (int i = 0; i < peerCount; i++)
            {
                ulong peerId = r.ReadUInt64();
                ushort count = r.ReadUInt16();
                if (peerId == 0 || count > MaxKeysPerPeer) return;
                var map = new Dictionary<string, string>(count, StringComparer.Ordinal);
                for (int j = 0; j < count; j++)
                {
                    if (!TryReadShortString(r, MaxKeyBytes, out string k) || !IsValidKey(k)) return;
                    if (!TryReadNullableValue(r, out string v) || v == null) return;
                    map[k] = v;
                }
                newPlayers[peerId] = map;
            }

            if (r.Position != r.Length) return;

            var matchDiffs = new List<(string Key, string Value)>();
            var playerDiffs = new List<(ulong PeerId, string Key, string Value)>();

            lock (_lock)
            {
                _highestSeen = _hostRevision = revision;
                _needSnapshot = false;
                foreach (var old in _matchProps)
                    if (!newMatch.ContainsKey(old.Key)) matchDiffs.Add((old.Key, null));
                foreach (var cur in newMatch)
                    if (!_matchProps.TryGetValue(cur.Key, out string prev) || !string.Equals(prev, cur.Value, StringComparison.Ordinal))
                        matchDiffs.Add((cur.Key, cur.Value));

                foreach (var oldPeer in _playerProps)
                {
                    newPlayers.TryGetValue(oldPeer.Key, out var incomingMap);
                    foreach (var oldKv in oldPeer.Value)
                    {
                        if (incomingMap == null || !incomingMap.ContainsKey(oldKv.Key))
                            playerDiffs.Add((oldPeer.Key, oldKv.Key, null));
                    }
                }
                foreach (var curPeer in newPlayers)
                {
                    _playerProps.TryGetValue(curPeer.Key, out var prevMap);
                    foreach (var curKv in curPeer.Value)
                    {
                        if (prevMap == null || !prevMap.TryGetValue(curKv.Key, out string prevVal)
                            || !string.Equals(prevVal, curKv.Value, StringComparison.Ordinal))
                            playerDiffs.Add((curPeer.Key, curKv.Key, curKv.Value));
                    }
                }

                _matchProps.Clear();
                foreach (var kvp in newMatch) _matchProps[kvp.Key] = kvp.Value;
                _playerProps.Clear();
                foreach (var kvp in newPlayers) _playerProps[kvp.Key] = kvp.Value;
            }

            for (int i = 0; i < matchDiffs.Count; i++)
                RaiseMatchChanged(matchDiffs[i].Key, matchDiffs[i].Value);
            for (int i = 0; i < playerDiffs.Count; i++)
                RaisePlayerChanged(playerDiffs[i].PeerId, playerDiffs[i].Key, playerDiffs[i].Value);
        }

        private bool ApplyPlayerPropertyLocked(ulong peerId, string key, string normalizedValue, out bool changed)
        {
            changed = false;
            lock (_lock)
            {
                if (normalizedValue == null)
                {
                    if (_playerProps.TryGetValue(peerId, out var existing) && existing.Remove(key))
                    {
                        if (existing.Count == 0) _playerProps.Remove(peerId);
                        changed = true;
                    }
                    return true;
                }

                if (!_playerProps.TryGetValue(peerId, out var map))
                {
                    map = new Dictionary<string, string>(StringComparer.Ordinal);
                    _playerProps[peerId] = map;
                }
                if (!map.ContainsKey(key) && map.Count >= MaxKeysPerPeer)
                    return false;
                if (map.TryGetValue(key, out string current) && string.Equals(current, normalizedValue, StringComparison.Ordinal))
                    return true;
                map[key] = normalizedValue;
                changed = true;
                return true;
            }
        }

        private bool ApplyMatchPropertyLocked(string key, string normalizedValue, out bool changed)
        {
            changed = false;
            lock (_lock)
            {
                if (normalizedValue == null)
                {
                    changed = _matchProps.Remove(key);
                    return true;
                }
                if (!_matchProps.ContainsKey(key) && _matchProps.Count >= MaxMatchKeys)
                    return false;
                if (_matchProps.TryGetValue(key, out string current) && string.Equals(current, normalizedValue, StringComparison.Ordinal))
                    return true;
                _matchProps[key] = normalizedValue;
                changed = true;
                return true;
            }
        }

        private bool TryConsumeRateBudget(ulong peerId)
        {
            double now = _clock();
            lock (_lock)
            {
                if (!_rateBuckets.TryGetValue(peerId, out var bucket))
                {
                    bucket = new RateBucket { WindowStart = now, Count = 1 };
                    _rateBuckets[peerId] = bucket;
                    return true;
                }
                if (now - bucket.WindowStart >= RateWindowSeconds)
                {
                    bucket.WindowStart = now;
                    bucket.Count = 1;
                    return true;
                }
                if (bucket.Count >= MaxUpdatesPerWindowPerPeer)
                    return false;
                bucket.Count++;
                return true;
            }
        }

        internal byte[] SerializeSnapshotLocked(ulong sessionId)
        {
            var w = PacketWriter.Acquire();
            try
            {
                w.Write((byte)PacketType.ModApiProperties);
                w.Write(WireVersion);
                w.Write(sessionId);
                w.Write(OpFullSnapshot);
                w.Write(_hostRevision);

                w.Write((ushort)_matchProps.Count);
                foreach (var kvp in _matchProps)
                {
                    WriteShortString(w, kvp.Key);
                    WriteNullableValue(w, kvp.Value);
                }

                w.Write((ushort)_playerProps.Count);
                foreach (var peerEntry in _playerProps)
                {
                    w.Write(peerEntry.Key);
                    w.Write((ushort)peerEntry.Value.Count);
                    foreach (var kvp in peerEntry.Value)
                    {
                        WriteShortString(w, kvp.Key);
                        WriteNullableValue(w, kvp.Value);
                    }
                }
                return w.ToArray();
            }
            finally { w.Release(); }
        }

        internal static byte[] SerializeSetPlayer(ulong sessionId, ulong peerId, string key, string value, ulong revision)
        {
            var w = PacketWriter.Acquire();
            try
            {
                w.Write((byte)PacketType.ModApiProperties);
                w.Write(WireVersion);
                w.Write(sessionId);
                w.Write(OpSetPlayer);
                w.Write(revision);
                w.Write(peerId);
                WriteShortString(w, key);
                WriteNullableValue(w, value);
                return w.ToArray();
            }
            finally { w.Release(); }
        }

        internal static byte[] SerializeSetMatch(ulong sessionId, string key, string value, ulong revision)
        {
            var w = PacketWriter.Acquire();
            try
            {
                w.Write((byte)PacketType.ModApiProperties);
                w.Write(WireVersion);
                w.Write(sessionId);
                w.Write(OpSetMatch);
                w.Write(revision);
                WriteShortString(w, key);
                WriteNullableValue(w, value);
                return w.ToArray();
            }
            finally { w.Release(); }
        }

        private static void WriteShortString(PacketWriter w, string text)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(text);
            w.Write((byte)bytes.Length);
            w.Write(bytes);
        }

        private static bool TryReadShortString(PacketReader r, int maxBytes, out string text)
        {
            text = null;
            if (r.Length - r.Position < 1) return false;
            byte len = r.ReadByte();
            if (len == 0 || len > maxBytes || (r.Length - r.Position) < len) return false;
            text = StrictUtf8.GetString(r.ReadBytes(len));
            return true;
        }

        private static void WriteNullableValue(PacketWriter w, string value)
        {
            if (value == null)
            {
                w.Write((ushort)0);
                return;
            }
            byte[] bytes = Encoding.UTF8.GetBytes(value);
            w.Write((ushort)bytes.Length);
            if (bytes.Length > 0) w.Write(bytes);
        }

        private static bool TryReadNullableValue(PacketReader r, out string value)
        {
            value = null;
            if (r.Length - r.Position < 2) return false;
            ushort len = r.ReadUInt16();
            if (len > MaxValueBytes || (r.Length - r.Position) < len) return false;
            if (len == 0) { value = null; return true; }
            value = StrictUtf8.GetString(r.ReadBytes(len));
            return true;
        }

        private void RaisePlayerChanged(ulong peerId, string key, string value)
        {
            var evt = PlayerPropertyChanged;
            if (evt == null) return;
            foreach (Delegate d in evt.GetInvocationList())
            {
                try { ((Action<ulong, string, string>)d)(peerId, key, value); }
                catch (Exception ex) { Log.Warning(Tag, $"OnPlayerPropertyChanged subscriber threw {ex.GetType().Name}: {ex.Message}"); }
            }
        }

        private void RaiseMatchChanged(string key, string value)
        {
            var evt = MatchPropertyChanged;
            if (evt == null) return;
            foreach (Delegate d in evt.GetInvocationList())
            {
                try { ((Action<string, string>)d)(key, value); }
                catch (Exception ex) { Log.Warning(Tag, $"OnMatchPropertyChanged subscriber threw {ex.GetType().Name}: {ex.Message}"); }
            }
        }
    }
}
