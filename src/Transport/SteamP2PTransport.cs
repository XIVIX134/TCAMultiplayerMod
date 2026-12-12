using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading.Tasks;
using Steamworks;
using Steamworks.Data;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Transport
{
    /// <summary>Steam lobby discovery and authenticated SteamNetworkingSockets connections.</summary>
    public sealed class SteamP2PTransport : ITransport, ITransportFrameLimits, IReliableFrameTransport, ITransportDiagnostics
    {
        private const string Tag = "STEAM";
        private const byte Control = 0xFC, Hello = 1, Welcome = 2, Keepalive = 3;
        internal const int MaxUnreliableFrameBytes = 1200;
        internal const int MaxReliableFrameBytes = 256 * 1024;
        private const int MaxPendingConnections = 16;
        private const int MaxPendingControlBytes = 256;
        private const long PendingHandshakeTimeoutMs = 15000;
        int ITransportFrameLimits.MaxFrameBytes => MaxUnreliableFrameBytes;
        int IReliableFrameTransport.MaxReliableFrameBytes => MaxReliableFrameBytes;
        ulong IReliableFrameTransport.GetReliableConnectionEpoch(ulong peerId)
            => _running && _peers.TryGetValue(peerId, out var peer) && peer.Connection != 0 ? peer.ConnectionEpoch : 0UL;
        int IReliableFrameTransport.GetPendingReliableBytes(ulong peerId)
        {
            if (!_running || !_peers.TryGetValue(peerId, out var peer) || peer.Connection == 0) return int.MaxValue;
            var status = _network.Status(peer.Connection);
            if (!status.HasValue) return 0;
            int inFlight = Math.Max(0, status.Value.PendingReliable) + Math.Max(0, status.Value.SentUnackedReliable);
            float quality = EffectiveQuality(status.Value);
            if (quality > 0f && quality < 0.90f) inFlight = inFlight > int.MaxValue / 4 ? int.MaxValue : inFlight * 4;
            else if (quality > 0f && quality < 0.96f) inFlight = inFlight > int.MaxValue / 2 ? int.MaxValue : inFlight * 2;
            return inFlight;
        }
        private static float EffectiveQuality(ConnectionStatus status)
        {
            float qLocal = status.ConnectionQualityLocal;
            float qRemote = status.ConnectionQualityRemote;
            if (qRemote > 0f && qLocal > 0f) return Math.Min(qLocal, qRemote);
            return qRemote > 0f ? qRemote : qLocal;
        }
        int IReliableFrameTransport.ReliableBufferBytes(ulong peerId)
            => _peers.TryGetValue(peerId, out var peer) ? peer.Rate.BufferBytes : 0;
        internal int AdaptiveSendRate(ulong peerId)
            => _peers.TryGetValue(peerId, out var peer) ? peer.Rate.BytesPerSecond : 0;
        bool IReliableFrameTransport.TrySendReliableFrame(ulong peerId, byte[] data)
        {
            if (!_running || data == null || data.Length == 0 || !_peers.TryGetValue(peerId, out var peer) || peer.Connection == 0) return false;
            if (data.Length > SteamSocketsNetwork.MaxMessageBytes) throw new ArgumentException("Steam message exceeds its size limit.", nameof(data));
            if (!_network.Send(peer.Connection, data, true)) return false;
            peer.TotalReliableSentBytes += data.Length;
            return true;
        }
        private sealed class Peer
        {
            internal ulong Id, SteamId, Nonce, ConnectionEpoch;
            internal uint Connection;
            internal long LastReceived;
            internal long TotalReliableSentBytes;
            internal bool Recovering;
            internal SteamTransferRate Rate;
        }
        private sealed class Pending
        {
            internal ulong SteamId;
            internal long Started;
        }
        private readonly TransportConfig _config;
        private readonly SteamSocketsNetwork _network;
        private readonly Func<long> _now;
        private readonly ConcurrentDictionary<ulong, Peer> _peers = new ConcurrentDictionary<ulong, Peer>();
        private readonly Dictionary<ulong, Peer> _steamPeers = new Dictionary<ulong, Peer>();
        private readonly Dictionary<uint, Pending> _pending = new Dictionary<uint, Pending>();
        private readonly HashSet<ulong> _connectedPeerIds = new HashSet<ulong>();
        private Lobby? _lobby, _requestedLobby;
        private ulong _requestedLobbyId;
        private bool _findingByLobbyId;
        private Task<Lobby?> _lobbyTask;
        private Task<RoomEnter> _joinTask;
        private bool _creatingLobby, _disposed, _nativeConnected;
        private volatile bool _running;
        private ulong _localSteamId, _hostSteamId, _nonce, _hostNonce, _nextPeerId = 2, _nextConnectionEpoch = 1;
        private uint _clientConnection;
        private string _map;
        private long _started, _lastHello, _lastKeepalive, _nextConnect, _lastRateCheck;
        // Steam membership belongs to the account, including across transport replacements.
        private static readonly Dictionary<ulong, (object Owner, ulong Lobby)> LobbyOwners = new Dictionary<ulong, (object, ulong)>();

        public event Action<ulong, byte[]> OnDataReceived;
        public event Action<ulong> OnPeerConnected;
        public event Action<ulong> OnPeerDisconnected;
        public event Action<string> OnStatusChanged;
        public bool IsHost { get; private set; }
        public bool IsConnected { get; private set; }
        public ulong LocalPeerId { get; private set; }
        public IReadOnlyCollection<ulong> ConnectedPeers => _connectedPeerIds;
        public string StatusMessage { get; private set; } = "";
        internal ulong CurrentLobbyId => _lobby?.Id.Value ?? _requestedLobby?.Id.Value ?? _requestedLobbyId;
        private string Version => string.IsNullOrEmpty(_config.ModVersion) ? PluginMetadata.NetworkVersion : _config.ModVersion;

        public SteamP2PTransport(TransportConfig config) : this(config, new SteamSocketsNetwork()) { }
        internal SteamP2PTransport(TransportConfig config, SteamSocketsNetwork network, Func<long> now = null)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _network = network ?? throw new ArgumentNullException(nameof(network));
            var clock = Stopwatch.StartNew();
            _now = now ?? (() => clock.ElapsedMilliseconds);
        }

        internal void PrepareLobbyJoin(Lobby lobby)
        {
            if (_running) throw new InvalidOperationException("Already connecting or connected.");
            _requestedLobby = lobby;
            _requestedLobbyId = lobby.Id.Value;
        }

        internal void PrepareLobbyIdJoin(ulong lobbyId)
        {
            if (_running) throw new InvalidOperationException("Already connecting or connected.");
            _requestedLobby = null;
            _requestedLobbyId = lobbyId;
        }

        private void Begin(bool host, ulong hostSteamId = 0)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(SteamP2PTransport));
            if (_running) throw new InvalidOperationException("Disconnect before starting another connection.");
            if (!_network.IsReady) throw new InvalidOperationException("Steam is unavailable. Start Steam and launch the game through it.");
            ulong localSteamId = _network.LocalId;
            if (localSteamId == 0) throw new InvalidOperationException("Steam could not identify the local player.");
            if (!host && hostSteamId == localSteamId)
                throw new ArgumentException("Choose a lobby hosted by another Steam player.", "address");
            // Identity is valid only after readiness, and cleanup must also work after Steam shuts down.
            _localSteamId = localSteamId;
            _running = true; IsHost = host; IsConnected = host;
            LocalPeerId = host ? 1UL : 0;
            _nonce = NewNonce(); _hostNonce = host ? _nonce : 0;
            _started = _lastKeepalive = _now(); _lastHello = long.MinValue / 2;
            _nextConnect = _started;
            _lastRateCheck = _started;
        }

        public void StartHost(int port)
        {
            Begin(true);
            try
            {
                _network.Listen();
                SetStatus("Creating Steam lobby...");
                _creatingLobby = true;
                int lobbyCapacity = _config.MaxConnections >= 0 ? Math.Max(1, _config.MaxConnections + 1) : 8;
                _lobbyTask = _network.CreateLobby(lobbyCapacity);
            }
            catch { Disconnect(); throw; }
        }

        public void Connect(string address, int port)
        {
            if (!ulong.TryParse(address, out ulong host) || host == 0)
                throw new ArgumentException("Choose a lobby hosted by another Steam player.", nameof(address));
            Begin(false, host); _hostSteamId = host;
            try
            {
                SetStatus("Joining Steam lobby...");
                _creatingLobby = false;
                if (_requestedLobby.HasValue)
                {
                    _findingByLobbyId = false;
                    _lobbyTask = Task.FromResult(_requestedLobby);
                }
                else if (_requestedLobbyId != 0)
                {
                    _findingByLobbyId = true;
                    _lobbyTask = _network.FindLobbyById(_requestedLobbyId, host);
                }
                else
                {
                    _findingByLobbyId = false;
                    _lobbyTask = _network.FindLobby(host);
                }
            }
            catch { Disconnect(); throw; }
        }

        public void Update()
        {
            if (!_running) return;
            try
            {
                if (!_network.IsReady) { Fail("Steam became unavailable. Start Steam and join again."); return; }
                PollLobby();
                if (!_running) return;
                _network.Pump();
                for (int i = 0; i < 512 && _running && _network.TryRead(out var message); i++) Handle(message);
                if (!_running) return;
                Tick();
            }
            catch (Exception ex) { Fail("Steam connection failed: " + ex.Message); }
        }

        private void PollLobby()
        {
            if (_lobbyTask?.IsCompleted == true)
            {
                var task = _lobbyTask; _lobbyTask = null;
                bool wasById = _findingByLobbyId; _findingByLobbyId = false;
                var lobby = task.GetAwaiter().GetResult();
                if (!lobby.HasValue)
                {
                    // If a saved LobbyId expired or changed, fall back once to searching by host SteamId.
                    if (!IsHost && wasById && _hostSteamId != 0)
                    {
                        _requestedLobbyId = 0;
                        _lobbyTask = _network.FindLobby(_hostSteamId);
                        return;
                    }
                    Fail(IsHost ? "Steam could not create the lobby." : "The Steam lobby is no longer available.");
                    return;
                }
                if (IsHost)
                {
                    _lobby = lobby;
                    OwnLobby(lobby.Value);
                    _network.PublishLobby(lobby.Value, Version, ModConfig.HostServerName?.Value ?? "TCA Server", _map,
                        string.Equals(ModConfig.HostSteamLobbyType?.Value, "FriendsOnly", StringComparison.OrdinalIgnoreCase));
                    SetStatus("Steam lobby ready");
                }
                else
                {
                    ValidateLobby(lobby.Value, false);
                    _requestedLobby = lobby;
                    OwnLobby(lobby.Value);
                    _joinTask = _network.JoinLobby(lobby.Value);
                }
            }
            if (_joinTask?.IsCompleted == true)
            {
                var task = _joinTask; _joinTask = null;
                var result = task.GetAwaiter().GetResult();
                if (result != RoomEnter.Success)
                {
                    if (IsConnected) { SetStatus("Steam is retrying lobby membership..."); return; }
                    Fail("Could not join Steam lobby: " + result); return;
                }
                _lobby = _requestedLobby;
                ValidateLobby(_lobby.Value, true);
                SetStatus("Connecting through Steam...");
                OpenClientConnection();
            }
        }

        private void ValidateLobby(Lobby lobby, bool joined)
        {
            var data = _network.Describe(lobby);
            // Steam's GetLobbyOwner returns 0 before JoinLobby completes; require an exact
            // owner match once joined, or whenever Steam already reports a non-zero owner.
            if (data.Host != _hostSteamId || ((joined || data.Owner != 0) && data.Owner != _hostSteamId))
                throw new InvalidOperationException("The lobby host changed. Refresh the lobby list.");
            if (data.Version != Version) throw new InvalidOperationException("Host and client need the same mod version.");
            if (!joined && data.Capacity > 0 && data.Members >= data.Capacity
                && !_network.HasMember(lobby, _localSteamId))
                throw new InvalidOperationException("The lobby is full.");
        }

        private void OpenClientConnection()
        {
            _nextConnect = _now() + 1000;
            _nativeConnected = false;
            if (IsConnected && _lobby.HasValue && !_network.HasMember(_lobby.Value, _localSteamId))
            {
                _requestedLobby = _lobby;
                _joinTask = _network.JoinLobby(_lobby.Value);
                SetStatus("Rejoining Steam lobby...");
                return;
            }
            try { _clientConnection = _network.Connect(_hostSteamId); }
            catch (Exception ex)
            {
                _clientConnection = 0;
                Log.Warning(Tag, "Steam connection attempt failed: " + ex.Message);
                SetStatus("Steam is retrying the connection...");
            }
        }

        private void Handle(SteamSocketEvent message)
        {
            if (message == null || message.Connection == 0) return;
            if (IsHost)
            {
                if (message.Kind == SteamSocketEventKind.Incoming)
                {
                    bool known = _steamPeers.ContainsKey(message.SteamId);
                    bool alreadyPending = _pending.Values.Any(p => p.SteamId == message.SteamId);
                    int reserved = _peers.Count + _pending.Values.Select(p => p.SteamId).Distinct().Count(id => !_steamPeers.ContainsKey(id));
                    if (!_lobby.HasValue || message.SteamId == 0 || message.SteamId == _localSteamId
                        || (!known && !alreadyPending && _config.MaxConnections >= 0 && reserved >= _config.MaxConnections)
                        || (!alreadyPending && _pending.Count >= MaxPendingConnections))
                    { _network.Close(message.Connection, "Lobby unavailable or full"); return; }
                    // At most one pending handshake socket per SteamId so a remote user
                    // cannot accumulate unbounded unauthenticated connections.
                    foreach (var stale in _pending.Where(p => p.Value.SteamId == message.SteamId).Select(p => p.Key).ToArray())
                    { _pending.Remove(stale); _network.Close(stale, "Replaced pending Steam connection"); }
                    _pending[message.Connection] = new Pending { SteamId = message.SteamId, Started = _now() };
                    if (!_network.Accept(message.Connection))
                    { _pending.Remove(message.Connection); _network.Close(message.Connection, "Could not accept connection"); }
                    return;
                }
            }
            else if (message.Connection != _clientConnection || message.SteamId != _hostSteamId) return;

            if (message.Kind == SteamSocketEventKind.Connected)
            {
                if (!IsHost) { _nativeConnected = true; SendHello(); }
                return;
            }
            if (message.Kind == SteamSocketEventKind.Closed)
            {
                _pending.Remove(message.Connection);
                var peer = _peers.Values.FirstOrDefault(p => p.Connection == message.Connection);
                _network.Close(message.Connection, "Release ended Steam connection");
                if (!IsHost) { _clientConnection = 0; _nativeConnected = false; }
                if (peer != null)
                {
                    peer.Connection = 0;
                    if (CanRetry(message.EndReason)) MarkRecovering(peer);
                    else EndPeer(peer, "Player disconnected (" + message.EndReason + ")");
                }
                else if (!IsHost && !CanRetry(message.EndReason)) Fail("Steam connection ended: " + message.EndReason);
                return;
            }
            if (message.Kind != SteamSocketEventKind.Data || message.Data == null || message.Data.Length == 0) return;
            if (message.Data[0] == Control)
            {
                if (message.Data.Length <= MaxPendingControlBytes) HandleControl(message);
                return;
            }
            var sender = _peers.Values.FirstOrDefault(p => p.Connection == message.Connection && p.SteamId == message.SteamId);
            if (sender == null) return;
            Received(sender);
            OnDataReceived?.Invoke(sender.Id, message.Data);
        }

        private void HandleControl(SteamSocketEvent message)
        {
            var data = message.Data;
            if (data.Length < 2) return;
            if (IsHost && data[1] == Hello)
            {
                if (!_pending.TryGetValue(message.Connection, out var pending)
                    && !_peers.Values.Any(p => p.Connection == message.Connection && p.SteamId == message.SteamId)) return;
                if (pending != null && pending.SteamId != message.SteamId) return;
                // The host's lobby-member callback can arrive after the native connection.
                // Accept the socket promptly, but publish no game state until membership is visible.
                if (!_lobby.HasValue || !_network.HasMember(_lobby.Value, message.SteamId)) return;
                if (data.Length < 11 || data[10] != data.Length - 11) return;
                ulong nonce = BitConverter.ToUInt64(data, 2);
                if (nonce == 0 || Encoding.UTF8.GetString(data, 11, data[10]) != Version)
                { _pending.Remove(message.Connection); _network.Close(message.Connection, "Incompatible mod version"); return; }
                if (_steamPeers.TryGetValue(message.SteamId, out var peer) && peer.Nonce != nonce)
                { EndPeer(peer, "Player started a new session"); peer = null; }
                bool added = peer == null;
                if (added)
                {
                    if (_config.MaxConnections >= 0 && _peers.Count >= _config.MaxConnections)
                    { _pending.Remove(message.Connection); _network.Close(message.Connection, "Lobby full"); return; }
                    peer = new Peer { Id = _nextPeerId++, SteamId = message.SteamId, Nonce = nonce };
                    _peers.TryAdd(peer.Id, peer); _steamPeers.Add(peer.SteamId, peer); _connectedPeerIds.Add(peer.Id);
                }
                if (peer.Connection != 0 && peer.Connection != message.Connection) _network.Close(peer.Connection, "Connection replaced");
                if (peer.Connection != message.Connection)
                {
                    peer.ConnectionEpoch = _nextConnectionEpoch++;
                    peer.TotalReliableSentBytes = 0;
                    peer.Rate = new SteamTransferRate(_now());
                    _network.UpdateSendRate(message.Connection, peer.Rate.BytesPerSecond, initialize: true);
                }
                peer.Connection = message.Connection;
                _pending.Remove(message.Connection);
                Received(peer);
                var welcome = new byte[26]; welcome[0] = Control; welcome[1] = Welcome;
                Buffer.BlockCopy(BitConverter.GetBytes(nonce), 0, welcome, 2, 8);
                Buffer.BlockCopy(BitConverter.GetBytes(_hostNonce), 0, welcome, 10, 8);
                Buffer.BlockCopy(BitConverter.GetBytes(peer.Id), 0, welcome, 18, 8);
                _network.Send(peer.Connection, welcome, true);
                if (added) OnPeerConnected?.Invoke(peer.Id);
            }
            else if (!IsHost && data[1] == Welcome && data.Length == 26 && _nativeConnected)
            {
                ulong nonce = BitConverter.ToUInt64(data, 2), hostNonce = BitConverter.ToUInt64(data, 10), id = BitConverter.ToUInt64(data, 18);
                if (nonce != _nonce || hostNonce == 0 || id <= 1) return;
                if (IsConnected && (_hostNonce != hostNonce || LocalPeerId != id))
                { Fail("The host session changed. Join the lobby again."); return; }
                bool added = !IsConnected;
                _hostNonce = hostNonce; LocalPeerId = id; IsConnected = true;
                if (!_peers.TryGetValue(1, out var peer))
                {
                    peer = new Peer { Id = 1, SteamId = _hostSteamId };
                    _peers.TryAdd(1, peer); _steamPeers.Add(_hostSteamId, peer); _connectedPeerIds.Add(1);
                }
                if (peer.Connection != message.Connection)
                {
                    peer.ConnectionEpoch = _nextConnectionEpoch++;
                    peer.TotalReliableSentBytes = 0;
                    peer.Rate = new SteamTransferRate(_now());
                    _network.UpdateSendRate(message.Connection, peer.Rate.BytesPerSecond, initialize: true);
                }
                peer.Connection = message.Connection; Received(peer);
                SetStatus("Steam connection established");
                if (added) OnPeerConnected?.Invoke(1);
            }
            else if (data[1] == Keepalive && data.Length == 2)
            {
                var peer = _peers.Values.FirstOrDefault(p => p.Connection == message.Connection && p.SteamId == message.SteamId);
                if (peer != null) Received(peer);
            }
        }

        private void SendHello()
        {
            byte[] version = Encoding.UTF8.GetBytes(Version);
            if (version.Length > 128) throw new InvalidOperationException("Mod version is too long.");
            var data = new byte[11 + version.Length]; data[0] = Control; data[1] = Hello; data[10] = (byte)version.Length;
            Buffer.BlockCopy(BitConverter.GetBytes(_nonce), 0, data, 2, 8);
            Buffer.BlockCopy(version, 0, data, 11, version.Length);
            _network.Send(_clientConnection, data, true); _lastHello = _now();
        }

        private void Tick()
        {
            long now = _now(), timeout = (long)(Math.Max(.1f, _config.TimeoutSeconds) * 1000);
            long deadline = timeout + (long)(Math.Max(0, _config.ReconnectGraceSeconds) * 1000);
            if (IsHost && !_lobby.HasValue && now - _started > Math.Max(15000, deadline))
            { Fail("Steam lobby creation timed out. Check your internet connection and try again."); return; }
            if (!IsHost && !IsConnected && now - _started > Math.Max(15000, deadline))
            { Fail("Steam could not reach the host. Check that Steam and your internet connection are online."); return; }
            long pendingTimeout = Math.Min(Math.Max(10000, deadline), PendingHandshakeTimeoutMs);
            foreach (var pending in _pending.ToArray())
                if (now - pending.Value.Started > pendingTimeout)
                { _pending.Remove(pending.Key); _network.Close(pending.Key, "Join handshake timed out"); }
            foreach (var peer in _peers.Values.ToArray())
            {
                long silence = now - peer.LastReceived;
                if (silence > deadline) { EndPeer(peer, "Connection timed out after retrying"); if (!_running) return; }
                else if (silence > timeout) MarkRecovering(peer);
            }
            if (!IsHost && _lobby.HasValue && _joinTask == null && _clientConnection == 0 && now >= _nextConnect) OpenClientConnection();
            if (!IsHost && _nativeConnected && (!IsConnected || _peers[1].Connection == 0) && now - _lastHello >= 1000) SendHello();
            UpdateAdaptiveSendRate(now);
            if (now - _lastKeepalive < Math.Max(.05f, _config.KeepaliveInterval) * 1000) return;
            _lastKeepalive = now;
            foreach (var peer in _peers.Values) if (peer.Connection != 0) _network.Send(peer.Connection, new byte[] { Control, Keepalive }, false);
        }

        private void UpdateAdaptiveSendRate(long now)
        {
            if (_peers.IsEmpty || now - _lastRateCheck < 100) return;
            _lastRateCheck = now;
            foreach (var peer in _peers.Values)
            {
                if (peer.Connection == 0) continue;
                var status = _network.Status(peer.Connection);
                if (!status.HasValue) continue;
                var link = status.Value;
                if (peer.Rate.Observe(now, peer.TotalReliableSentBytes, link.PendingReliable,
                    link.SentUnackedReliable, link.Ping, EffectiveQuality(link)))
                    _network.UpdateSendRate(peer.Connection, peer.Rate.BytesPerSecond);
            }
        }

        private void Received(Peer peer)
        {
            peer.LastReceived = _now();
            if (peer.Recovering) SetStatus("Connection recovered");
            peer.Recovering = false;
        }
        private void MarkRecovering(Peer peer)
        {
            if (!peer.Recovering) SetStatus("Connection interrupted; waiting for the network to recover...");
            peer.Recovering = true;
        }
        internal static bool CanRetry(NetConnectionEnd reason) => reason == NetConnectionEnd.Remote_Timeout
            || reason == NetConnectionEnd.Misc_Timeout || reason == NetConnectionEnd.Misc_SteamConnectivity
            || reason == NetConnectionEnd.Local_OfflineMode || reason == NetConnectionEnd.Local_ManyRelayConnectivity
            || reason == NetConnectionEnd.Local_NetworkConfig || reason == NetConnectionEnd.Local_P2P_ICE_NoPublicAddresses
            || reason == NetConnectionEnd.Remote_P2P_ICE_NoPublicAddresses
            || reason == NetConnectionEnd.Misc_NoRelaySessionsToClient || reason == NetConnectionEnd.Misc_P2P_Rendezvous
            || reason == NetConnectionEnd.Misc_P2P_NAT_Firewall || reason == NetConnectionEnd.Misc_PeerSentNoConnection;

        private void EndPeer(Peer peer, string reason)
        {
            _peers.TryRemove(peer.Id, out _); _steamPeers.Remove(peer.SteamId); _connectedPeerIds.Remove(peer.Id);
            if (peer.Connection != 0) _network.Close(peer.Connection, reason);
            if (!IsHost) { Fail(reason); return; }
            SetStatus(reason); OnPeerDisconnected?.Invoke(peer.Id);
        }
        private void Fail(string reason)
        {
            bool notifyClient = _running && !IsHost;
            Disconnect(); SetStatus(reason);
            if (notifyClient) OnPeerDisconnected?.Invoke(1);
        }

        public void Send(ulong peerId, byte[] data, bool reliable)
        {
            if (!_running || data == null || data.Length == 0 || !_peers.TryGetValue(peerId, out var peer) || peer.Connection == 0) return;
            if (data.Length > SteamSocketsNetwork.MaxMessageBytes) throw new ArgumentException("Steam message exceeds its size limit.", nameof(data));
            bool isReliable = reliable || data.Length > MaxUnreliableFrameBytes;
            if (_network.Send(peer.Connection, data, isReliable) && isReliable)
                peer.TotalReliableSentBytes += data.Length;
        }
        public void Broadcast(byte[] data, bool reliable, ulong? except = null)
        { foreach (ulong peer in _peers.Keys) if (peer != except) Send(peer, data, reliable); }
        public void DisconnectPeer(ulong peerId)
        { if (_peers.TryGetValue(peerId, out var peer)) EndPeer(peer, "Disconnected by host"); }
        public void UpdateLobbyMap(string mapName)
        { _map = mapName; if (IsHost && _lobby.HasValue) _network.UpdateMap(_lobby.Value, mapName); }
        public void UpdateLobbyCapacity(int maxPlayersTotal)
        { if (IsHost && _lobby.HasValue) _network.UpdateCapacity(_lobby.Value, Math.Max(1, maxPlayersTotal)); }

        public NetworkQualitySnapshot GetNetworkQuality()
        {
            var result = NetworkQualitySnapshot.Empty(StatusMessage);
            result.ConnectedPeerCount = _peers.Count;
            result.RouteDescription = "SteamNetworkingSockets / Steam Datagram Relay";
            foreach (var peer in _peers.Values)
            {
                if (peer.Connection == 0) continue;
                var status = _network.Status(peer.Connection);
                if (!status.HasValue) continue;
                result.HasData = true;
                result.SmoothedRttMs = result.LastRttMs = Math.Max(result.SmoothedRttMs, status.Value.Ping);
                result.RecentIncomingKbps += status.Value.InBytesPerSec * .008f;
                result.RecentOutgoingKbps += status.Value.OutBytesPerSec * .008f;
                result.SecondsSinceLastReceive = Math.Min(result.SecondsSinceLastReceive, (_now() - peer.LastReceived) / 1000f);
            }
            return result;
        }

        public void Disconnect()
        {
            _running = false; IsConnected = false; _nativeConnected = false;
            ulong localSteamId = _localSteamId; _localSteamId = 0;
            ReleaseLobbyOwnership(localSteamId);
            var lobbyTask = _lobbyTask; _lobbyTask = null;
            if (_creatingLobby && lobbyTask != null) _ = LeaveCreatedLater(lobbyTask, localSteamId);
            _creatingLobby = false;
            var joinTask = _joinTask; _joinTask = null;
            if (joinTask != null && _requestedLobby.HasValue) _ = LeaveJoinedLater(joinTask, _requestedLobby.Value, localSteamId);
            if (_lobby.HasValue) LeaveIfUnowned(_lobby.Value, localSteamId);
            _lobby = _requestedLobby = null; _requestedLobbyId = 0; _findingByLobbyId = false;
            foreach (var peer in _peers.Values) if (peer.Connection != 0) _network.Close(peer.Connection, "Left session");
            foreach (uint connection in _pending.Keys) _network.Close(connection, "Left session");
            if (_clientConnection != 0) _network.Close(_clientConnection, "Left session");
            _network.Stop();
            _peers.Clear(); _steamPeers.Clear(); _connectedPeerIds.Clear(); _pending.Clear();
            _clientConnection = 0; _hostSteamId = 0; LocalPeerId = 0; _nextPeerId = 2;
        }
        private void OwnLobby(Lobby lobby)
        { lock (LobbyOwners) LobbyOwners[_localSteamId] = (this, lobby.Id.Value); }
        private void ReleaseLobbyOwnership(ulong localSteamId)
        {
            lock (LobbyOwners)
                if (localSteamId != 0 && LobbyOwners.TryGetValue(localSteamId, out var owner) && ReferenceEquals(owner.Owner, this)) LobbyOwners.Remove(localSteamId);
        }
        private void LeaveIfUnowned(Lobby lobby, ulong localSteamId)
        {
            lock (LobbyOwners)
            {
                if (localSteamId == 0 || (LobbyOwners.TryGetValue(localSteamId, out var owner) && owner.Lobby == lobby.Id.Value)) return;
                if (_network.IsReady) _network.LeaveLobby(lobby);
            }
        }
        // Capture the cancelled attempt's identity: this transport may start again before completion.
        private async Task LeaveCreatedLater(Task<Lobby?> task, ulong localSteamId)
        { try { var result = await task; if (result.HasValue) LeaveIfUnowned(result.Value, localSteamId); } catch (Exception ex) { Log.Debug(Tag, "Cancelled lobby creation: " + ex.Message); } }
        private async Task LeaveJoinedLater(Task<RoomEnter> task, Lobby lobby, ulong localSteamId)
        { try { if (await task == RoomEnter.Success) LeaveIfUnowned(lobby, localSteamId); } catch (Exception ex) { Log.Debug(Tag, "Cancelled lobby join: " + ex.Message); } }
        public void Dispose() { if (_disposed) return; Disconnect(); _disposed = true; }
        private void SetStatus(string message)
        { if (StatusMessage == message) return; StatusMessage = message; Log.Info(Tag, message); OnStatusChanged?.Invoke(message); }
        private static ulong NewNonce()
        {
            var bytes = new byte[8];
            using (var rng = RandomNumberGenerator.Create()) do { rng.GetBytes(bytes); } while (BitConverter.ToUInt64(bytes, 0) == 0);
            return BitConverter.ToUInt64(bytes, 0);
        }
    }
}
