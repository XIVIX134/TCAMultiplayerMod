using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Api
{
    /// <summary>
    /// Handler for scoped custom mod channel messages delivered via <see cref="PacketType.ModApiMessage"/>.
    /// Always invoked on the Unity main thread and isolated against exceptions.
    /// </summary>
    public delegate void TcampModMessageHandler(ulong senderPeerId, byte[] payload);

    /// <summary>
    /// Manages persistent string-keyed custom mod channels over <see cref="PacketType.ModApiMessage"/> (120).
    /// Channels registered once in <c>Awake()</c> automatically bind/unbind across sessions and reconnects,
    /// stamp and validate <see cref="GameSession.SessionId"/>, enforce payload and per-peer rate bounds,
    /// and isolate third-party handler exceptions.
    /// </summary>
    internal sealed class ModChannelManager
    {
        private const string Tag = "MOD-API";
        internal const byte WireVersion = 2;
        internal int Delivered { get; private set; }
        internal int Rejected { get; private set; }
        internal int HandlerErrors { get; private set; }
        internal int ChannelCount => _channels.Count;
        internal const int MaxChannelBytes = 64;
        internal const int MaxPayloadBytes = 8192;
        internal const int MaxMessagesPerWindowPerPeer = 64;
        internal const double RateWindowSeconds = 1.0;
        private const double HandlerErrorLogIntervalSeconds = 5.0;

        private sealed class Subscription
        {
            public long Token;
            public SyncScope Scope;
            public TcampModMessageHandler Handler;
        }

        private sealed class RateBucket
        {
            public double WindowStart;
            public int Count;
            public double LastDropLogAt;
        }

        private readonly object _lock = new object();
        private readonly Dictionary<string, List<Subscription>> _channels =
            new Dictionary<string, List<Subscription>>(StringComparer.Ordinal);
        private readonly Dictionary<ulong, RateBucket> _rateBuckets = new Dictionary<ulong, RateBucket>();
        private readonly Dictionary<string, double> _lastErrorLogByChannel =
            new Dictionary<string, double>(StringComparer.Ordinal);
        private readonly Func<double> _clock;
        private long _nextToken;

        private GameSession _session;
        private ConnectionManager _connection;

        internal ModChannelManager(Func<double> clock = null)
        {
            if (clock == null)
            {
                var sw = Stopwatch.StartNew();
                clock = () => sw.Elapsed.TotalSeconds;
            }
            _clock = clock;
        }

        internal static bool IsValidChannelId(string channelId)
        {
            return ModHandshakeRegistry.IsValidIdentifier(channelId);
        }

        internal IDisposable Register(string channelId, TcampModMessageHandler handler, SyncScope scope = SyncScope.Session)
        {
            if (!IsValidChannelId(channelId))
                throw new ArgumentException($"Invalid channelId '{channelId}'. Must be 1..{MaxChannelBytes} ASCII chars in [a-zA-Z0-9._-:].", nameof(channelId));
            if (handler == null)
                throw new ArgumentNullException(nameof(handler));

            if (scope > SyncScope.Loadout) throw new ArgumentOutOfRangeException(nameof(scope));
            long token;
            lock (_lock)
            {
                token = ++_nextToken;
                if (!_channels.TryGetValue(channelId, out var list))
                {
                    list = new List<Subscription>();
                    _channels[channelId] = list;
                }
                if (list.Count != 0 && list[0].Scope != scope)
                    throw new ArgumentException("All handlers on a channel must use the same scope.", nameof(scope));
                list.Add(new Subscription { Token = token, Scope = scope, Handler = handler });
            }

            return new ChannelHandle(this, channelId, token);
        }

        internal void BindSession(GameSession session, ConnectionManager connection)
        {
            UnbindSession();
            if (session == null || connection == null) return;
            Delivered = Rejected = HandlerErrors = 0;
            _session = session;
            _connection = connection;
            _rateBuckets.Clear();
            connection.Router.Register(PacketType.ModApiMessage, HandlePacketRaw);
        }

        internal void UnbindSession()
        {
            if (_connection != null)
            {
                try { _connection.Router.Unregister(PacketType.ModApiMessage, HandlePacketRaw); }
                catch { }
            }
            _session = null;
            _connection = null;
            _rateBuckets.Clear();
        }

        internal bool SendToHost(string channelId, byte[] payload, bool reliable)
        {
            return _session?.IsHost == false && SendToPeer(1, channelId, payload, reliable);
        }

        private bool TryFrame(GameSession session, ulong peer, string channelId, byte[] payload, out byte[] frame)
        {
            frame = null;
            if (channelId == null) return false;
            SyncScope scope;
            lock (_lock)
            {
                if (!_channels.TryGetValue(channelId, out var list)) return false;
                scope = list[0].Scope;
            }
            return ModScopeStamp.TryCapture(session, scope, peer, out var stamp)
                && TrySerializeFrame(session.SessionId, channelId, payload, out frame, stamp);
        }

        internal bool SendToPeer(ulong targetPeerId, string channelId, byte[] payload, bool reliable)
        {
            var session = _session;
            var connection = _connection;
            if (session == null || connection == null || session.SessionId == 0)
                return false;
            if (targetPeerId == 0 || targetPeerId == session.LocalPeerId)
                return false;
            // Star topology: non-host clients can only address the Host (peer 1).
            if (!session.IsHost && targetPeerId != 1)
                return false;
            if (session.IsHost && session.GetPlayer(targetPeerId)?.IsConnected != true)
                return false;
            if (!TryFrame(session, session.IsHost ? targetPeerId : session.LocalPeerId, channelId, payload, out byte[] frame))
                return false;

            if (reliable) connection.SendReliable(targetPeerId, frame);
            else connection.SendUnreliable(targetPeerId, frame);
            return true;
        }

        internal bool Broadcast(string channelId, byte[] payload, ulong? exceptPeerId, bool reliable)
        {
            var session = _session;
            var connection = _connection;
            // Star topology + host authority: only the Host may broadcast.
            if (session == null || connection == null || !session.IsHost || session.SessionId == 0)
                return false;
            if (!TryFrame(session, 0, channelId, payload, out byte[] frame))
                return false;

            if (reliable) connection.BroadcastReliable(frame, exceptPeerId);
            else connection.BroadcastUnreliable(frame, exceptPeerId);
            return true;
        }

        internal static bool TrySerializeFrame(ulong sessionId, string channelId, byte[] payload, out byte[] frame, ModScopeStamp stamp = default)
        {
            frame = null;
            if (sessionId == 0 || !IsValidChannelId(channelId))
                return false;
            int payloadLen = payload?.Length ?? 0;
            if (payloadLen > MaxPayloadBytes)
                return false;

            byte[] channelBytes = Encoding.UTF8.GetBytes(channelId);
            if (channelBytes.Length == 0 || channelBytes.Length > MaxChannelBytes)
                return false;

            // Type, version, session, scope, match, life, epoch, subject, then length-prefixed channel and body.
            var w = PacketWriter.Acquire();
            try
            {
                w.Write((byte)PacketType.ModApiMessage);
                w.Write(WireVersion);
                w.Write(sessionId);
                w.Write((byte)stamp.Scope);
                w.Write(stamp.Match);
                w.Write(stamp.Life);
                w.Write(stamp.Epoch);
                w.Write(stamp.Subject);
                w.Write((byte)channelBytes.Length);
                w.Write(channelBytes);
                w.Write((ushort)payloadLen);
                if (payloadLen > 0)
                    w.Write(payload);
                frame = w.ToArray();
                return true;
            }
            finally
            {
                w.Release();
            }
        }

        internal static bool TryDeserializeFrame(byte[] frame, out ulong sessionId, out string channelId, out byte[] payload, out ModScopeStamp stamp)
        {
            stamp = default;
            sessionId = 0;
            channelId = null;
            payload = null;
            if (frame == null || frame.Length < 35 || frame.Length > 34 + MaxChannelBytes + MaxPayloadBytes)
                return false;
            if (frame[0] != (byte)PacketType.ModApiMessage)
                return false;

            var r = PacketReader.Acquire(frame);
            try
            {
                r.ReadByte(); // PacketType
                byte version = r.ReadByte();
                if (version != WireVersion)
                    return false;
                ulong sid = r.ReadUInt64();
                if (sid == 0)
                    return false;
                stamp = new ModScopeStamp((SyncScope)r.ReadByte(), r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt32(), r.ReadUInt64());
                if (stamp.Scope > SyncScope.Loadout) return false;
                byte chLen = r.ReadByte();
                if (chLen == 0 || chLen > MaxChannelBytes || (r.Length - r.Position) < chLen + 2)
                    return false;
                byte[] chBytes = r.ReadBytes(chLen);
                string ch = Encoding.UTF8.GetString(chBytes);
                if (!IsValidChannelId(ch))
                    return false;
                ushort payLen = r.ReadUInt16();
                if (payLen > MaxPayloadBytes || (r.Length - r.Position) != payLen)
                    return false;
                byte[] body = payLen == 0 ? Array.Empty<byte>() : r.ReadBytes(payLen);
                sessionId = sid;
                channelId = ch;
                payload = body;
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                r.Release();
            }
        }

        internal void HandlePacketRaw(ulong fromPeerId, byte[] data)
        {
            var session = _session;
            if (session == null || session.SessionId == 0) return;
            Rejected++;
            if (session.IsHost ? (fromPeerId == session.LocalPeerId || session.GetPlayer(fromPeerId)?.IsConnected != true)
                : fromPeerId != 1) return;
            if (!TryDeserializeFrame(data, out ulong sessionId, out string channelId, out byte[] payload, out var stamp)
                || sessionId != session.SessionId || !AllowWithinRateLimit(fromPeerId)) return;

            ulong subject = session.IsHost ? fromPeerId : session.LocalPeerId;
            if (!ModScopeStamp.TryCapture(session, stamp.Scope, subject, out var current) || !stamp.SameAs(current)) return;
            Subscription[] subscribers;
            lock (_lock)
            {
                if (!_channels.TryGetValue(channelId, out var list) || list[0].Scope != stamp.Scope) return;
                subscribers = list.ToArray();
            }
            Rejected--;
            Delivered++;
            for (int i = 0; i < subscribers.Length; i++)
            {
                // Isolate each subscriber with its own defensive payload slice if multiple handlers exist.
                byte[] copy = payload;
                if (subscribers.Length > 1 && payload.Length > 0)
                {
                    copy = new byte[payload.Length];
                    Buffer.BlockCopy(payload, 0, copy, 0, payload.Length);
                }

                try
                {
                    subscribers[i].Handler(fromPeerId, copy);
                }
                catch (Exception ex)
                {
                    HandlerErrors++;
                    LogHandlerExceptionRateLimited(channelId, ex);
                }
            }
        }

        internal void ClearForTests()
        {
            UnbindSession();
            lock (_lock)
            {
                _channels.Clear();
                _lastErrorLogByChannel.Clear();
            }
        }

        private bool AllowWithinRateLimit(ulong peerId)
        {
            double now = _clock();
            if (!_rateBuckets.TryGetValue(peerId, out var bucket))
            {
                _rateBuckets[peerId] = new RateBucket { WindowStart = now, Count = 1, LastDropLogAt = double.NegativeInfinity };
                return true;
            }
            if (now - bucket.WindowStart >= RateWindowSeconds)
            {
                bucket.WindowStart = now;
                bucket.Count = 1;
                return true;
            }
            if (bucket.Count >= MaxMessagesPerWindowPerPeer)
            {
                if (now - bucket.LastDropLogAt >= HandlerErrorLogIntervalSeconds)
                {
                    bucket.LastDropLogAt = now;
                    Log.Warning(Tag, $"Rate-limited mod channel messages from peer {peerId} (>{MaxMessagesPerWindowPerPeer}/s)");
                }
                return false;
            }
            bucket.Count++;
            return true;
        }

        private void LogHandlerExceptionRateLimited(string channelId, Exception ex)
        {
            double now = _clock();
            bool shouldLog;
            lock (_lock)
            {
                if (!_lastErrorLogByChannel.TryGetValue(channelId, out double last)
                    || now - last >= HandlerErrorLogIntervalSeconds)
                {
                    _lastErrorLogByChannel[channelId] = now;
                    shouldLog = true;
                }
                else
                {
                    shouldLog = false;
                }
            }
            if (shouldLog)
                Log.Warning(Tag, $"Mod channel '{channelId}' handler threw {ex.GetType().Name}: {ex.Message}");
        }

        private void Unregister(string channelId, long token)
        {
            lock (_lock)
            {
                if (!_channels.TryGetValue(channelId, out var list))
                    return;
                for (int i = list.Count - 1; i >= 0; i--)
                {
                    if (list[i].Token == token)
                    {
                        list.RemoveAt(i);
                        break;
                    }
                }
                if (list.Count == 0)
                    _channels.Remove(channelId);
            }
        }

        private sealed class ChannelHandle : IDisposable
        {
            private readonly ModChannelManager _owner;
            private readonly string _channelId;
            private long _token;

            public ChannelHandle(ModChannelManager owner, string channelId, long token)
            {
                _owner = owner;
                _channelId = channelId;
                _token = token;
            }

            public void Dispose()
            {
                long t = System.Threading.Interlocked.Exchange(ref _token, 0);
                if (t != 0)
                    _owner.Unregister(_channelId, t);
            }
        }
    }
}
