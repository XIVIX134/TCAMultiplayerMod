using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using TCAMultiplayer.Core;

namespace TCAMultiplayer.Transport
{
    /// <summary>
    /// Thread-safe, N-player direct UDP transport.
    /// <para>
    /// Host listens on a UDP port; clients connect via IP:port.
    /// A background receive thread offers raw packets to a bounded ingress queue;
    /// <see cref="Update"/> drains the queue on the main thread and fires events.
    /// <see cref="Send"/> / <see cref="Broadcast"/> may be called from any thread.
    /// </para>
    /// <para>
    /// Reliability (ACK/retransmit) is NOT implemented here — that is T10's responsibility.
    /// The <c>reliable</c> flag is stored in packet headers for future use.
    /// </para>
    /// </summary>
    public sealed class DirectUdpTransport : ITransport, ITransportDiagnostics, IFrameSendTransport, ITransportAdmission
    {
        private const string Tag = "UDP";
        Func<bool> ITransportAdmission.CanAcceptPendingConnection { get; set; }
        Func<ulong, bool> ITransportAdmission.IsAdmittedWire { get; set; }
        int ITransportAdmission.ConnectionLimit => _config.MaxConnections;

        // ── Packet types (first byte of every packet) ────────────────
        private const byte PKT_DATA        = 0x00;
        private const byte PKT_CONNECT     = 0x01;
        private const byte PKT_CONNECT_ACK = 0x02;
        private const byte PKT_DISCONNECT  = 0x03;
        private const byte PKT_PING        = 0x04;
        private const byte PKT_PONG        = 0x05;
        private const byte PKT_DATA_V2     = 0x06;
        private const byte PKT_CONNECT_REJECT = 0x07;
        private const byte PKT_CONNECT_REJECT_V2 = 0x08;
        private const byte PKT_CONNECT_CHALLENGE = 0x09;

        /// <summary>Magic bytes to validate CONNECT packets: ASCII "TCAM".</summary>
        private static readonly byte[] ConnectMagic = { 0x54, 0x43, 0x41, 0x4D };
        private const byte LegacyProtocolVersion = 1;
        private const byte ConnectProtocolVersion = 2;
        // CONNECT format carrying the host's address-bound cookie. Data/ACKs stay V2.
        private const byte ConnectCookieVersion = 3;
        private const int ConnectHeaderSize = 1 + 4 + 1 + 8; // type + magic + protocol version + client token
        private const int ConnectCookieSize = 16;
        private const int ConnectChallengeSize = 1 + 8 + ConnectCookieSize; // type + echoed token + cookie
        // Unauthenticated senders can neither reserve wires without answering a
        // cookie at their own address nor turn the host into a reply flood.
        private const long ConnectCookieBucketMilliseconds = 10000;
        internal const int MaxUnadmittedWiresPerAddress = 2;
        private const int MaxHandshakeRepliesPerAddressPerSecond = 8;
        private const int MaxHandshakeRepliesPerSecond = 256;
        private const int ConnectAckSize = 1 + 8 + 8;        // type + assigned peer ID + echoed token
        private const int ConnectRejectSize = 1 + 8;         // scoped type + echoed client token

        /// <summary>V2 data header: [PKT_DATA_V2][client incarnation 8][reliable flag 1]. Legacy uses the last 2 bytes.</summary>
        private const int DataHeaderBytes = 10;
        private const int LegacyDataHeaderBytes = 2;

        /// <summary>Send scratch buffers larger than this are not retained (mirrors PacketWriter).</summary>
        private const int MaxRetainedScratchBytes = 64 * 1024;

        /// <summary>
        /// Per-thread scratch for the byte[] Send/Broadcast path: payload is copied
        /// once at offset <see cref="DataHeaderBytes"/>, then per-peer headers are
        /// stamped in place instead of allocating a packet per peer.
        /// </summary>
        [ThreadStatic]
        private static byte[] _sendScratch;

        /// <summary>
        /// Max packets processed per <see cref="Update"/> call. Steady-state traffic is far
        /// below this, so the budget only engages during bursts (e.g. catch-up after a stall),
        /// spreading the processing cost across frames instead of hitching a single frame.
        /// Retained packets drain FIFO on subsequent frames. Ingress drops new packets
        /// at its count/byte limits and discards packets older than two seconds.
        /// Existing handshake retries and application reliability recover packet loss.
        /// </summary>
        private const int MaxPacketsPerUpdate = 256;

        // Covers the default 40-second connection grace and 30-second reliable
        // retry horizon without retaining a session-long token history. Capacity
        // bounds metadata even during repeated connect/disconnect churn.
        internal const int MaxRetiredClientTokens = 1024;
        internal const long RetiredClientTokenMilliseconds = 120000;

        // ── ITransport events ────────────────────────────────────────
        public event Action<ulong, byte[]> OnDataReceived;
        public event Action<ulong> OnPeerConnected;
        public event Action<ulong> OnPeerDisconnected;
        public event Action<string> OnStatusChanged;

        // ── ITransport properties ────────────────────────────────────
        public bool IsHost { get; private set; }
        public bool IsConnected { get; private set; }
        public ulong LocalPeerId { get; private set; }
        public IReadOnlyCollection<ulong> ConnectedPeers => _connectedPeerIds;
        public string StatusMessage { get; private set; } = "";

        // ── Configuration ────────────────────────────────────────────
        private readonly TransportConfig _config;
        private ulong _clientToken;
        private bool _hasConnectAttempt;
        private byte[] _connectCookie;
        private HMACSHA256 _cookieMac;
        private readonly byte[] _cookieInput = new byte[16 + 2 + 8 + 8];
        private readonly Dictionary<IPAddress, int> _handshakeReplies = new Dictionary<IPAddress, int>();
        private long _handshakeReplyWindowMs = -1;
        private int _handshakeReplyTotal;

        // ── Socket & threading ───────────────────────────────────────
        private UdpClient _udpClient;
        private Thread _receiveThread;
        private volatile bool _isRunning;
        private ReceiveState _receiveState;

        private sealed class ReceiveState
        {
            internal readonly UdpClient Client;
            internal readonly BoundedDatagramQueue Queue;
            internal Exception Failure;

            internal ReceiveState(UdpClient client, BoundedDatagramQueue queue)
            { Client = client; Queue = queue; }
        }

        // ── Peer tracking ────────────────────────────────────────────
        // ConcurrentDictionary for peer→endpoint: read from any thread (Send/Broadcast),
        // written on main thread (Update). Lock-free TryGetValue for the send hot-path.
        private readonly ConcurrentDictionary<ulong, IPEndPoint> _peerEndpoints
            = new ConcurrentDictionary<ulong, IPEndPoint>();

        // Regular collections below are main-thread-only (accessed exclusively from Update).
        // Keyed directly on IPEndPoint (value-based Equals/GetHashCode) to avoid
        // per-datagram string allocations. Keys are never mutated after insertion:
        // the receive loop hands us a fresh IPEndPoint per datagram.
        private readonly Dictionary<IPEndPoint, ulong> _endpointToPeer = new Dictionary<IPEndPoint, ulong>();
        private readonly ConcurrentDictionary<ulong, byte> _peerProtocolVersions =
            new ConcurrentDictionary<ulong, byte>();
        // Host sends read the destination token on any thread, like its endpoint/protocol.
        private readonly ConcurrentDictionary<ulong, ulong> _peerTokens = new ConcurrentDictionary<ulong, ulong>();
        private readonly Dictionary<ulong, ulong> _tokenToPeer = new Dictionary<ulong, ulong>();
        private readonly HashSet<ulong> _retiredClientTokens = new HashSet<ulong>();
        private readonly Queue<(ulong Token, long RetiredAt)> _retiredClientTokenOrder
            = new Queue<(ulong, long)>();
        private readonly HashSet<ulong> _connectedPeerIds = new HashSet<ulong>();
        private readonly Dictionary<ulong, long> _lastReceivedMs = new Dictionary<ulong, long>();
        private readonly Dictionary<ulong, float> _lastRttMs = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, float> _smoothedRttMs = new Dictionary<ulong, float>();
        private readonly Dictionary<ulong, uint> _nextPingIds = new Dictionary<ulong, uint>();
        private readonly Dictionary<ulong, Dictionary<uint, long>> _pendingPingSentMs =
            new Dictionary<ulong, Dictionary<uint, long>>();
        // Peers past TimeoutSeconds but inside the reconnect grace window. They stay
        // registered (keepalives keep flowing) until the grace expires or data resumes.
        private readonly HashSet<ulong> _lostPeers = new HashSet<ulong>();
        private ulong _nextPeerId = 2; // Host is always 1; clients start at 2

        // ── Diagnostics ───────────────────────────────────────────────
        private long _lastAnyReceiveMs;
        private long _metricsWindowStartedMs;
        private long _windowPacketsSent;
        private long _windowPacketsReceived;
        private long _windowBytesSent;
        private long _windowBytesReceived;
        private int _lastWindowPacketsSent;
        private int _lastWindowPacketsReceived;
        private float _lastOutgoingKbps;
        private float _lastIncomingKbps;
        private bool _hasReceivedPacket;
        private string _routeDescription = "OS default route";

        // ── Client-side handshake state ──────────────────────────────
        private volatile bool _waitingForConnection;
        private IPEndPoint _hostEndpoint;
        private long _connectSentMs;
        private long _connectStartedMs;
        private long _lastConnectLogMs;
        private int _connectAttemptCount;

        // ── Async hostname resolution (client connect) ──────────────
        // Dns.GetHostAddresses can block for seconds on slow resolvers, so
        // hostname input is resolved on a worker thread and the connect is
        // finished in Update(). IP-literal input keeps the synchronous path.
        private volatile bool _resolvingHostname;
        private string _pendingConnectAddress;
        private int _pendingConnectPort;
        private int _resolveGeneration; // bumped per attempt/shutdown to discard stale resolves
        private HostResolveResult _pendingResolveResult; // accessed only via Interlocked

        private sealed class HostResolveResult
        {
            public int Generation;
            public IPEndPoint EndPoint;
            public Exception Error;
        }

        // ── Keepalive timing (Stopwatch for thread-safe, Unity-independent time) ─
        private long _lastKeepaliveMs;
        private long _lastEndpointRefreshMs;
        private readonly Stopwatch _clock = new Stopwatch();

        // ── Disposal ─────────────────────────────────────────────────
        private bool _disposed;

        public DirectUdpTransport(TransportConfig config)
        {
            _config = config ?? throw new ArgumentNullException(nameof(config));
            _clientToken = _config.ClientToken != 0 ? _config.ClientToken : GenerateClientToken();
            _clock.Start();
        }

        // ═══════════════════════════════════════════════════════════════
        // ITransport — Lifecycle
        // ═══════════════════════════════════════════════════════════════

        /// <inheritdoc />
        public void StartHost(int port)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(DirectUdpTransport));
            if (_isRunning)
            {
                Log.Warning(Tag, "StartHost called while already running");
                return;
            }

            try
            {
                _udpClient = CreateUdpClient(port);
                var secret = new byte[32];
                using (var random = RandomNumberGenerator.Create()) random.GetBytes(secret);
                _cookieMac?.Dispose();
                _cookieMac = new HMACSHA256(secret);
                _handshakeReplyWindowMs = -1;
                _handshakeReplyTotal = 0;
                _handshakeReplies.Clear();
                IsHost = true;
                IsConnected = true; // Host is always "connected" once listening
                LocalPeerId = 1;
                _isRunning = true;
                _lastKeepaliveMs = _clock.ElapsedMilliseconds;
                _lastEndpointRefreshMs = _lastKeepaliveMs;
                _lastAnyReceiveMs = _lastKeepaliveMs;
                _metricsWindowStartedMs = _lastKeepaliveMs;

                StartReceiveThread();
                SetStatus($"Hosting on {GetLocalEndpointText()}");
                Log.Info(Tag, $"Hosting on {GetLocalEndpointText()} ({_routeDescription})");
            }
            catch (Exception ex)
            {
                Log.Error(Tag, $"Failed to start host on port {port}: {ex.Message}");
                throw;
            }
        }

        /// <inheritdoc />
        public void Connect(string address, int port)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(DirectUdpTransport));
            if (_isRunning)
            {
                Log.Warning(Tag, "Connect called while already running");
                return;
            }

            // A new explicit attempt restarts application sequences/admission.
            // It must not look like a route refresh of the previous wire peer if
            // its one-shot DISCONNECT was lost. A configured token seeds only the
            // first attempt; retries and live NAT refreshes keep this attempt's token.
            if (_hasConnectAttempt)
            {
                ulong previousToken = _clientToken;
                do { _clientToken = GenerateClientToken(); } while (_clientToken == previousToken);
            }
            _hasConnectAttempt = true;
            _connectCookie = null;

            if (IPAddress.TryParse(address, out var ipAddress))
            {
                // IP literal — no DNS involved, connect synchronously as before.
                try
                {
                    BeginClientConnect(new IPEndPoint(ipAddress, port));
                }
                catch (Exception ex)
                {
                    Log.Error(Tag, $"Failed to connect to {address}:{port}: {ex.Message}");
                    throw;
                }
                return;
            }

            // Hostname — Dns.GetHostAddresses runs synchronously and can block
            // for seconds on slow resolvers, so resolve on a worker thread and
            // finish the connect in Update() (main thread).
            IsHost = false;
            IsConnected = false;
            LocalPeerId = 0;
            _isRunning = true;
            _waitingForConnection = false; // set once resolution completes
            _resolvingHostname = true;
            _pendingConnectAddress = address;
            _pendingConnectPort = port;
            Interlocked.Exchange(ref _pendingResolveResult, null);
            int generation = Interlocked.Increment(ref _resolveGeneration);

            SetStatus($"Resolving {address}...");
            Log.Info(Tag, $"Resolving {address} on worker thread before connecting to port {port}");

            ThreadPool.QueueUserWorkItem(_ =>
            {
                var result = new HostResolveResult { Generation = generation };
                try
                {
                    result.EndPoint = ResolveRemoteEndPoint(address, port);
                }
                catch (Exception ex)
                {
                    result.Error = ex;
                }
                Interlocked.Exchange(ref _pendingResolveResult, result);
            });
        }

        /// <summary>
        /// Starts the client-side connection attempt against an already-resolved
        /// host endpoint. Main thread only. Throws on socket setup failure.
        /// </summary>
        private void BeginClientConnect(IPEndPoint hostEndpoint)
        {
            _hostEndpoint = hostEndpoint;
            _udpClient = CreateUdpClient(0, _hostEndpoint.Address); // OS-assigned local port
            IsHost = false;
            IsConnected = false;
            LocalPeerId = 0; // Assigned by host in CONNECT_ACK
            _isRunning = true;
            _resolvingHostname = false;
            _waitingForConnection = true;
            _lastKeepaliveMs = _clock.ElapsedMilliseconds;
            _lastEndpointRefreshMs = _lastKeepaliveMs;
            _lastAnyReceiveMs = _lastKeepaliveMs;
            _metricsWindowStartedMs = _lastKeepaliveMs;
            _connectStartedMs = _lastKeepaliveMs;
            _lastConnectLogMs = _connectStartedMs;
            _connectAttemptCount = 0;

            StartReceiveThread();
            SendConnectPacket(countAsConnectAttempt: true);

            SetStatus($"Connecting to {_hostEndpoint.Address}:{_hostEndpoint.Port}");
            Log.Info(Tag, $"Connecting from {GetLocalEndpointText()} to {_hostEndpoint} " +
                          $"({_routeDescription}, clientToken=0x{_clientToken:X16})");
        }

        /// <summary>
        /// Consumes the worker-thread DNS result, if available. Returns true once
        /// the connection attempt is underway; false while still resolving or after
        /// a failed resolve (which shuts the transport down and sets a status).
        /// Main thread only.
        /// </summary>
        private bool TryFinishPendingResolve()
        {
            var result = Interlocked.Exchange(ref _pendingResolveResult, null);
            if (result == null || result.Generation != _resolveGeneration)
                return false; // no result yet, or stale resolve from a previous attempt

            _resolvingHostname = false;

            if (result.Error != null)
            {
                Log.Error(Tag, $"Failed to connect to {_pendingConnectAddress}:{_pendingConnectPort}: {result.Error.Message}");
                SetStatus($"Could not resolve {_pendingConnectAddress}");
                Shutdown();
                return false;
            }

            try
            {
                BeginClientConnect(result.EndPoint);
                return true;
            }
            catch (Exception ex)
            {
                Log.Error(Tag, $"Failed to connect to {_pendingConnectAddress}:{_pendingConnectPort}: {ex.Message}");
                SetStatus($"Failed to connect to {_pendingConnectAddress}:{_pendingConnectPort}");
                Shutdown();
                return false;
            }
        }

        /// <inheritdoc />
        public void Disconnect()
        {
            if (!_isRunning) return;

            // Notify all peers before shutting down
            if (IsHost)
            {
                foreach (var kvp in _peerEndpoints)
                {
                    SendRawTo(BuildDisconnectPacket(kvp.Key), kvp.Value);
                }
            }
            else if (_hostEndpoint != null)
            {
                SendRawTo(BuildDisconnectPacket(1), _hostEndpoint);
            }

            Shutdown();
            Log.Info(Tag, "Disconnected");
        }

        /// <inheritdoc />
        public void DisconnectPeer(ulong peerId)
        {
            if (!_isRunning || peerId == 0)
                return;

            if (IsHost)
            {
                if (!_peerEndpoints.TryGetValue(peerId, out var endpoint))
                    return;

                // A pending/replacement wire may share a reused UDP endpoint.
                // Legacy tokenless closes cannot identify a shared incarnation.
                bool sharedEndpoint = false;
                foreach (var peer in _peerEndpoints)
                    if (peer.Key != peerId && peer.Value.Equals(endpoint)) { sharedEndpoint = true; break; }
                if (!sharedEndpoint)
                    SendRawTo(BuildDisconnectPacket(peerId), endpoint);
                RemovePeer(peerId);
                SetStatus($"Peer {peerId} disconnected");
                OnPeerDisconnected?.Invoke(peerId);
                return;
            }

            if (peerId == 1)
                Disconnect();
        }

        // ═══════════════════════════════════════════════════════════════
        // ITransport — Send / Broadcast (thread-safe, lock-free)
        // ═══════════════════════════════════════════════════════════════

        /// <inheritdoc />
        public void Send(ulong peerId, byte[] data, bool reliable)
        {
            if (data == null || data.Length == 0) return;
            if (!TryResolveSendEndpoint(peerId, out var endpoint)) return;

            // Copy payload once into per-thread scratch with header room in front,
            // then stamp the wire header in place (no per-send allocation).
            var scratch = GetSendScratch(data.Length);
            Buffer.BlockCopy(data, 0, scratch, DataHeaderBytes, data.Length);
            byte stampedVersion = 0;
            StampAndSendFrame(peerId, scratch, DataHeaderBytes, data.Length, reliable, endpoint, ref stampedVersion);
        }

        /// <inheritdoc />
        public void Broadcast(byte[] data, bool reliable, ulong? except = null)
        {
            if (data == null || data.Length == 0) return;

            if (IsHost)
            {
                if (_peerEndpoints.IsEmpty) return;

                // Single payload copy into scratch; header restamped only when the
                // peer protocol version changes (all-V2 in practice → stamped once).
                var scratch = GetSendScratch(data.Length);
                Buffer.BlockCopy(data, 0, scratch, DataHeaderBytes, data.Length);
                byte stampedVersion = 0;

                // ConcurrentDictionary enumeration is snapshot-safe
                foreach (var kvp in _peerEndpoints)
                {
                    if (except.HasValue && kvp.Key == except.Value) continue;
                    StampAndSendFrame(kvp.Key, scratch, DataHeaderBytes, data.Length, reliable, kvp.Value, ref stampedVersion);
                }
            }
            else
            {
                // Client only knows the host
                if (except.HasValue && except.Value == 1) return;
                var hostEndpoint = _hostEndpoint;
                if (hostEndpoint != null)
                {
                    var scratch = GetSendScratch(data.Length);
                    Buffer.BlockCopy(data, 0, scratch, DataHeaderBytes, data.Length);
                    byte stampedVersion = 0;
                    StampAndSendFrame(1, scratch, DataHeaderBytes, data.Length, reliable, hostEndpoint, ref stampedVersion);
                }
            }
        }

        /// <inheritdoc />
        public void SendFrame(ulong peerId, byte[] buffer, int offset, int length, bool reliable)
        {
            if (buffer == null || length <= 0) return;
            if (offset < DataHeaderBytes)
            {
                Log.Warning(Tag, $"SendFrame: offset {offset} lacks {DataHeaderBytes}-byte header room");
                return;
            }
            if (!TryResolveSendEndpoint(peerId, out var endpoint)) return;

            byte stampedVersion = 0;
            StampAndSendFrame(peerId, buffer, offset, length, reliable, endpoint, ref stampedVersion);
        }

        /// <inheritdoc />
        public void BroadcastFrame(byte[] buffer, int offset, int length, bool reliable, ulong? except = null)
        {
            if (buffer == null || length <= 0) return;
            if (offset < DataHeaderBytes)
            {
                Log.Warning(Tag, $"BroadcastFrame: offset {offset} lacks {DataHeaderBytes}-byte header room");
                return;
            }

            byte stampedVersion = 0;
            if (IsHost)
            {
                // ConcurrentDictionary enumeration is snapshot-safe
                foreach (var kvp in _peerEndpoints)
                {
                    if (except.HasValue && kvp.Key == except.Value) continue;
                    StampAndSendFrame(kvp.Key, buffer, offset, length, reliable, kvp.Value, ref stampedVersion);
                }
            }
            else
            {
                // Client only knows the host
                if (except.HasValue && except.Value == 1) return;
                var hostEndpoint = _hostEndpoint;
                if (hostEndpoint != null)
                    StampAndSendFrame(1, buffer, offset, length, reliable, hostEndpoint, ref stampedVersion);
            }
        }

        private bool TryResolveSendEndpoint(ulong peerId, out IPEndPoint endpoint)
        {
            if (IsHost)
            {
                // Lock-free lookup via ConcurrentDictionary
                if (!_peerEndpoints.TryGetValue(peerId, out endpoint))
                {
                    Log.Debug(Tag, $"Send: unknown peer {peerId}");
                    return false;
                }
                return true;
            }

            if (peerId != 1)
            {
                Log.Debug(Tag, $"Client can only send to host (peer 1), got {peerId}");
                endpoint = null;
                return false;
            }

            endpoint = _hostEndpoint;
            return endpoint != null;
        }

        private static byte[] GetSendScratch(int payloadLength)
        {
            int needed = DataHeaderBytes + payloadLength;
            var scratch = _sendScratch;
            if (scratch == null || scratch.Length < needed)
            {
                scratch = new byte[Math.Max(needed, 2048)];
                if (scratch.Length <= MaxRetainedScratchBytes)
                    _sendScratch = scratch;
            }
            return scratch;
        }

        /// <summary>
        /// Stamps the peer-appropriate data header into the headroom directly before
        /// <paramref name="offset"/> and sends header+payload in one datagram.
        ///   V2:     [PKT_DATA_V2][client incarnation 8][reliable flag][payload]
        ///   legacy: [PKT_DATA][reliable flag][payload]
        /// <paramref name="stampedVersion"/> caches which header currently occupies the
        /// headroom. V2 host broadcasts must also stamp each destination's token.
        /// </summary>
        private void StampAndSendFrame(ulong peerId, byte[] buffer, int offset, int length,
            bool reliable, IPEndPoint endpoint, ref byte stampedVersion)
        {
            bool isV2 = _peerProtocolVersions.TryGetValue(peerId, out byte protocolVersion)
                        && protocolVersion >= ConnectProtocolVersion;

            if (isV2)
            {
                if (stampedVersion != ConnectProtocolVersion)
                {
                    int h = offset - DataHeaderBytes;
                    buffer[h] = PKT_DATA_V2;
                    buffer[h + 9] = reliable ? (byte)1 : (byte)0;
                    stampedVersion = ConnectProtocolVersion;
                }
                ulong token = _clientToken;
                if (IsHost && !_peerTokens.TryGetValue(peerId, out token)) return;
                WriteUInt64LE(buffer, offset - DataHeaderBytes + 1, token);
                SendRawTo(buffer, offset - DataHeaderBytes, length + DataHeaderBytes, endpoint);
            }
            else
            {
                if (stampedVersion != LegacyProtocolVersion)
                {
                    buffer[offset - 2] = PKT_DATA;
                    buffer[offset - 1] = reliable ? (byte)1 : (byte)0;
                    stampedVersion = LegacyProtocolVersion;
                }
                SendRawTo(buffer, offset - LegacyDataHeaderBytes, length + LegacyDataHeaderBytes, endpoint);
            }
        }

        // ═══════════════════════════════════════════════════════════════
        // ITransport — Update (main thread only)
        // ═══════════════════════════════════════════════════════════════

        /// <inheritdoc />
        public void Update()
        {
            if (!_isRunning) return;

            // 0. Client: finish an async hostname resolve started by Connect().
            //    While resolving there is no socket yet, so nothing else to do.
            if (_resolvingHostname && !TryFinishPendingResolve())
                return;

            var receiveState = _receiveState;
            var receiveFailure = receiveState == null ? null : Interlocked.Exchange(ref receiveState.Failure, null);
            if (receiveFailure != null)
            {
                var peers = new List<ulong>(_connectedPeerIds);
                bool wasClient = !IsHost;
                Disconnect();
                string reason = $"UDP receive failed: {receiveFailure.Message}";
                Log.Error(Tag, reason);
                SetStatus(reason);
                foreach (ulong peerId in peers)
                    OnPeerDisconnected?.Invoke(peerId);
                if (wasClient && peers.Count == 0)
                    OnPeerDisconnected?.Invoke(1); // Failure before the host acknowledged our join.
                return;
            }

            // 1. Drain receive queue → process protocol on main thread.
            //    Budgeted per frame: a burst beyond MaxPacketsPerUpdate carries over
            //    to the next Update. Queue admission and stale expiry remain bounded.
            int processedThisUpdate = 0;
            while (processedThisUpdate < MaxPacketsPerUpdate && _isRunning
                && ReferenceEquals(receiveState, _receiveState) && receiveState != null
                && receiveState.Queue.TryDequeue(out var item))
            {
                ProcessRawPacket(item.Sender, item.Data);
                processedThisUpdate++;
            }

            // 2. Client: retry CONNECT if still waiting for ACK
            if (_waitingForConnection && !IsConnected)
            {
                long nowMs = _clock.ElapsedMilliseconds;
                if (nowMs - _connectSentMs > 1000) // Retry every 1 second
                {
                    SendConnectPacket(countAsConnectAttempt: true);
                }

                if (nowMs - _lastConnectLogMs >= 5000)
                {
                    _lastConnectLogMs = nowMs;
                    float elapsedSeconds = (nowMs - _connectStartedMs) / 1000f;
                    SetStatus($"No UDP response from {_hostEndpoint.Address}:{_hostEndpoint.Port}");
                    Log.Warning(Tag, $"Still waiting for CONNECT_ACK from {_hostEndpoint} " +
                                     $"after {elapsedSeconds:0}s ({_connectAttemptCount} attempts). " +
                                     $"Local socket is {GetLocalEndpointText()} via {_routeDescription}.");
                }
            }

            // 3. Keepalive pings + timeout checks
            ProcessKeepalive();
            ProcessEndpointRefresh();
            UpdateMetricsWindow();
        }

        /// <inheritdoc />
        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Disconnect();
        }

        public NetworkQualitySnapshot GetNetworkQuality()
        {
            UpdateMetricsWindow();

            float rtt = 0f;
            float lastRtt = 0f;
            foreach (float value in _smoothedRttMs.Values)
                rtt = Math.Max(rtt, value);
            foreach (float value in _lastRttMs.Values)
                lastRtt = Math.Max(lastRtt, value);

            long nowMs = _clock.ElapsedMilliseconds;
            float secondsSinceReceive = _lastAnyReceiveMs > 0
                ? (float)Math.Max(0.0, (nowMs - _lastAnyReceiveMs) / 1000.0)
                : float.PositiveInfinity;

            return new NetworkQualitySnapshot
            {
                HasData = IsConnected || _connectedPeerIds.Count > 0 || _hasReceivedPacket,
                SmoothedRttMs = rtt,
                LastRttMs = lastRtt,
                SecondsSinceLastReceive = secondsSinceReceive,
                ConnectedPeerCount = _connectedPeerIds.Count,
                RecentPacketsSent = _lastWindowPacketsSent,
                RecentPacketsReceived = _lastWindowPacketsReceived,
                RecentOutgoingKbps = _lastOutgoingKbps,
                RecentIncomingKbps = _lastIncomingKbps,
                LocalEndpoint = GetLocalEndpointText(),
                RemoteEndpoint = _hostEndpoint?.ToString() ?? "",
                RouteDescription = _routeDescription ?? "",
                StatusMessage = StatusMessage ?? ""
            };
        }

        // ═══════════════════════════════════════════════════════════════
        // Protocol — Packet processing (main thread only)
        // ═══════════════════════════════════════════════════════════════

        private void ProcessRawPacket(IPEndPoint sender, byte[] data)
        {
            if (data == null || data.Length == 0) return;

            Interlocked.Increment(ref _windowPacketsReceived);
            Interlocked.Add(ref _windowBytesReceived, data.Length);
            _hasReceivedPacket = true;
            _lastAnyReceiveMs = _clock.ElapsedMilliseconds;

            byte pktType = data[0];
            if (pktType == PKT_CONNECT_REJECT || pktType == PKT_CONNECT_REJECT_V2)
            {
                // Rejections belong to pending handshakes, never to a live peer.
                // Reject invalid scope before it can refresh peer liveness, too.
                HandleConnectReject(sender, data);
                return;
            }
            if (pktType == PKT_CONNECT_CHALLENGE)
            {
                HandleConnectChallenge(sender, data);
                return;
            }
            if (pktType == PKT_CONNECT)
            {
                // A CONNECT proves liveness only through its own token checks;
                // an address-only match must not keep a silent peer alive.
                HandleConnect(sender, data);
                return;
            }

            // Update last-received timestamp for already-known peers
            ulong knownPeerId;
            bool senderKnown;
            if (IsHost && pktType == PKT_DATA_V2)
            {
                // Resolve by the live wire token even when explicit reconnect
                // reuses an endpoint. A pending wire cannot impersonate the old
                // admitted wire, and a retired token cannot address its successor.
                if (!TryMapTokenizedPacket(sender, data, out knownPeerId)) return;
                senderKnown = true;
            }
            else senderKnown = _endpointToPeer.TryGetValue(sender, out knownPeerId);
            if (pktType == PKT_DATA || pktType == PKT_DATA_V2)
            {
                // Reject before reliability can ACK/deduplicate a sequence from
                // another explicit connection. Endpoint reuse alone proves no
                // incarnation, and a legacy frame cannot bypass a V2 handshake.
                if (!senderKnown || !_peerProtocolVersions.TryGetValue(knownPeerId, out byte version)) return;
                if ((pktType == PKT_DATA_V2) != (version >= ConnectProtocolVersion)) return;
                if (!IsHost && (!IsConnected || _waitingForConnection
                    || (pktType == PKT_DATA_V2 && (data.Length < 11
                        || ReadUInt64LE(data, 1) != _clientToken)))) return;
            }
            if (pktType == PKT_DISCONNECT && (!senderKnown || !IsCurrentDisconnect(knownPeerId, data))) return;
            if (senderKnown)
            {
                _lastReceivedMs[knownPeerId] = _clock.ElapsedMilliseconds;

                // Data resumed from a peer inside the reconnect grace window
                if (_lostPeers.Remove(knownPeerId))
                {
                    SetStatus($"Peer {knownPeerId} recovered");
                    Log.Info(Tag, $"Peer {knownPeerId} reconnected after dropout");
                }
            }

            switch (pktType)
            {
                case PKT_CONNECT_ACK: HandleConnectAck(sender, data); break;
                case PKT_DISCONNECT:  if (senderKnown) HandleDisconnect(knownPeerId); break;
                case PKT_DATA:        if (senderKnown) HandleData(knownPeerId, data);   break;
                case PKT_DATA_V2:     if (senderKnown) HandleDataV2(knownPeerId, data); break;
                case PKT_PING:        if (!IsHost || senderKnown) HandlePing(sender, data); break;
                case PKT_PONG:        if (senderKnown) HandlePong(knownPeerId, data); break;
                default:
                    Log.Debug(Tag, $"Unknown packet type 0x{pktType:X2} from {sender}");
                    break;
            }
        }

        /// <summary>
        /// Host-side: validate CONNECT, assign peer ID, send ACK, fire event.
        /// Handles duplicate CONNECTs from the same endpoint (re-ACK).
        /// </summary>
        private void HandleConnect(IPEndPoint sender, byte[] data)
        {
            if (!IsHost) return;

            // Validate:
            //   v1 legacy: [PKT_CONNECT][magic 4 bytes]
            //   v2:        [PKT_CONNECT][magic 4 bytes][version][client token 8 bytes][mod version UTF-8]
            if (data.Length < 1 + ConnectMagic.Length)
            {
                Log.Debug(Tag, $"CONNECT too short from {sender}");
                return;
            }
            for (int i = 0; i < ConnectMagic.Length; i++)
            {
                if (data[1 + i] != ConnectMagic[i])
                {
                    Log.Debug(Tag, $"Invalid CONNECT magic from {sender}");
                    return;
                }
            }

            byte connectVersion = data.Length >= ConnectHeaderSize ? data[1 + ConnectMagic.Length] : LegacyProtocolVersion;
            bool hasCookie = connectVersion == ConnectCookieVersion && data.Length >= ConnectHeaderSize + ConnectCookieSize;
            bool isV2Connect = connectVersion == ConnectProtocolVersion || hasCookie;
            byte protocolVersion = isV2Connect ? ConnectProtocolVersion : LegacyProtocolVersion;

            ulong clientToken = 0;
            if (isV2Connect)
                clientToken = ReadUInt64LE(data, 1 + ConnectMagic.Length + 1);
            string clientModVersion = isV2Connect
                ? ReadUtf8Suffix(data, hasCookie ? ConnectHeaderSize + ConnectCookieSize : ConnectHeaderSize)
                : "";

            // A legacy or tokenless CONNECT carries no attempt to challenge, so it
            // can never reserve a wire. Every client of this network revision sends
            // a token, and older builds cannot play with this host anyway.
            if (!isV2Connect || clientToken == 0)
            {
                SendLimitedConnectReject("This host needs a newer TCAMP version. Update and try again.",
                    sender, clientToken, protocolVersion);
                return;
            }

            // In particular, a delayed CONNECT from the old incarnation at a
            // reused endpoint must not replace its admitted successor.
            ExpireRetiredClientTokens(_clock.ElapsedMilliseconds);
            if (_retiredClientTokens.Contains(clientToken)) return;

            // Same live token: duplicate CONNECT or NAT/VPN migration. This must
            // precede endpoint lookup because a pending incarnation may share it.
            if (_tokenToPeer.TryGetValue(clientToken, out ulong tokenPeerId))
            {
                UpdatePeerEndpoint(tokenPeerId, sender, "CONNECT token migration");
                RegisterPeerProtocol(tokenPeerId, ConnectProtocolVersion);
                _lastReceivedMs[tokenPeerId] = _clock.ElapsedMilliseconds;
                SendConnectAck(tokenPeerId, clientToken, sender, ConnectProtocolVersion);
                return;
            }

            // A fresh token at an endpoint that already has a wire gets a separate
            // pending wire. Keep its predecessor admitted until the existing private
            // session-proof path authorizes takeover (or it times out). Without the
            // predecessor's token, a CONNECT cannot refresh, re-ACK or downgrade it.

            // Only a sender that receives traffic at this address can return its cookie.
            // Require reachability before version rejection so spoofed packets cannot
            // trigger larger rejection replies or warning-log spam.
            if (!hasCookie || !ConnectCookieMatches(sender, clientToken, data, ConnectHeaderSize))
            {
                if (AllowHandshakeReply(sender.Address)) SendConnectChallenge(sender, clientToken);
                return;
            }

            if (TryBuildVersionMismatch(_config.ModVersion, clientModVersion, localIsHost: true, out string rejectReason))
            {
                Log.Warning(Tag, $"Rejecting {sender}: {rejectReason}");
                SendLimitedConnectReject(rejectReason, sender, clientToken, protocolVersion);
                return;
            }

            // Enforce max connections (0 = host only / no remote peers, < 0 = unlimited)
            if (_config.MaxConnections >= 0 && _connectedPeerIds.Count >= _config.MaxConnections
                && !(((ITransportAdmission)this).CanAcceptPendingConnection?.Invoke() ?? false))
            {
                Log.Warning(Tag, $"Rejecting {sender}: max connections ({_config.MaxConnections}) reached");
                // This endpoint has not completed its handshake, so it cannot
                // recognize an ordinary disconnect as coming from a known host.
                SendLimitedConnectReject("The lobby is full. If you just restarted the game, wait for your previous connection to clear.", sender, clientToken, protocolVersion);
                return;
            }

            // One address cannot hold more than a few unfinished joins at once.
            // Further joiners behind the same router retry their CONNECT each second.
            if (CountUnadmittedWires(sender.Address) >= MaxUnadmittedWiresPerAddress)
            {
                Log.Debug(Tag, $"Deferring CONNECT from {sender}: address has unfinished joins");
                return;
            }

            // Accept: assign next peer ID, register, ACK, fire event
            ulong newPeerId = _nextPeerId++;
            AddPeer(newPeerId, sender, clientToken, protocolVersion);
            SendConnectAck(newPeerId, clientToken, sender, protocolVersion);

            SetStatus($"Peer {newPeerId} connected");
            Log.Info(Tag, $"Peer {newPeerId} connected from {sender}" +
                          (clientToken != 0 ? $" (token=0x{clientToken:X16})" : " (legacy handshake)"));
            OnPeerConnected?.Invoke(newPeerId);
        }

        /// <summary>
        /// Client-side: receive assigned peer ID from host, complete handshake.
        /// </summary>
        private void HandleConnectAck(IPEndPoint sender, byte[] data)
        {
            if (IsHost) return;

            // v1 legacy: [PKT_CONNECT_ACK][peerId 8 bytes LE]
            // v2:        [PKT_CONNECT_ACK][peerId 8 bytes LE][client token 8 bytes LE][host mod version UTF-8]
            if (data.Length < 9 || (data.Length > 9 && data.Length < ConnectAckSize))
            {
                Log.Debug(Tag, "CONNECT_ACK too short");
                return;
            }

            ulong assignedId = ReadUInt64LE(data, 1);
            if (assignedId < 2) return;
            byte protocolVersion = data.Length >= ConnectAckSize
                ? ConnectProtocolVersion
                : LegacyProtocolVersion;
            if (data.Length >= ConnectAckSize)
            {
                ulong ackToken = ReadUInt64LE(data, 9);
                if (ackToken != _clientToken)
                {
                    Log.Debug(Tag, $"Ignoring CONNECT_ACK for token 0x{ackToken:X16}; " +
                                   $"local token is 0x{_clientToken:X16}");
                    return;
                }
            }
            else
            {
                // Legacy has no attempt proof: it can only negotiate with the
                // requested endpoint, and cannot downgrade a confirmed V2 route.
                if (_hostEndpoint == null || !_hostEndpoint.Equals(sender)
                    || (_peerProtocolVersions.TryGetValue(1, out byte confirmedVersion)
                        && confirmedVersion >= ConnectProtocolVersion)) return;
            }

            string hostModVersion = protocolVersion >= ConnectProtocolVersion
                ? ReadUtf8Suffix(data, ConnectAckSize)
                : "";
            if (TryBuildVersionMismatch(_config.ModVersion, hostModVersion, localIsHost: false, out string rejectReason))
            {
                HandleConnectRejected(sender, rejectReason);
                return;
            }

            if (!_waitingForConnection && IsConnected)
            {
                RegisterPeerProtocol(1, protocolVersion);
                UpdatePeerEndpoint(1, sender, "CONNECT_ACK refresh");
                _hostEndpoint = sender;
                _lastReceivedMs[1] = _clock.ElapsedMilliseconds;
                return;
            }

            if (!_waitingForConnection) return;

            LocalPeerId = assignedId;
            _hostEndpoint = sender;
            IsConnected = true;
            _waitingForConnection = false;

            // Register host as peer 1
            AddPeer(1, sender, 0, protocolVersion);

            SetStatus($"Connected to host at {sender}");
            Log.Info(Tag, $"Connected to host at {sender}, assigned peer ID {assignedId}");
            OnPeerConnected?.Invoke(1);
        }

        private void HandleConnectReject(IPEndPoint sender, byte[] data)
        {
            if (IsHost || !_waitingForConnection || IsConnected
                || _hostEndpoint == null || !_hostEndpoint.Equals(sender)) return;
            // Every attempt initiated here sends V2 CONNECT. A legacy rejection
            // cannot prove which attempt it addresses, even at the same endpoint.
            // Revision 9 uses a distinct type to avoid interpreting old reason
            // text as a token; negotiated legacy ACK/DATA remain supported.
            if (data.Length < ConnectRejectSize || data[0] != PKT_CONNECT_REJECT_V2
                || _clientToken == 0 || ReadUInt64LE(data, 1) != _clientToken) return;
            string reason = ReadUtf8Suffix(data, ConnectRejectSize);
            HandleConnectRejected(sender, reason);
        }

        private void HandleConnectRejected(IPEndPoint sender, string reason)
        {
            if (string.IsNullOrWhiteSpace(reason))
                reason = "Connection rejected by host";

            _waitingForConnection = false;
            IsConnected = false;
            SetStatus(reason);
            Log.Warning(Tag, $"Connection rejected by {sender}: {reason}");

            OnPeerDisconnected?.Invoke(1);
            Shutdown();
            SetStatus(reason);
        }

        /// <summary>
        /// Remote peer sent explicit DISCONNECT. Peer was already resolved
        /// from the sender endpoint in <see cref="ProcessRawPacket"/>.
        /// </summary>
        private void HandleDisconnect(ulong peerId)
        {
            RemovePeer(peerId);
            SetStatus(peerId == 1 && !IsHost ? "Host disconnected" : $"Peer {peerId} disconnected");
            Log.Info(Tag, $"Peer {peerId} disconnected");
            OnPeerDisconnected?.Invoke(peerId);

            // If we're a client and the host disconnected, we're no longer connected
            if (!IsHost && peerId == 1)
                IsConnected = false;
        }

        private byte[] BuildDisconnectPacket(ulong peerId)
        {
            // V2 (network revision 8): [type][destination/client incarnation 8].
            // The same client token scopes departures in both directions. Before
            // a welcome, clients still know the token of their V2 CONNECT attempt.
            bool knownProtocol = _peerProtocolVersions.TryGetValue(peerId, out byte version);
            if (knownProtocol && version < ConnectProtocolVersion)
                return new byte[] { PKT_DISCONNECT };
            ulong token = IsHost
                ? (_peerTokens.TryGetValue(peerId, out ulong peerToken) ? peerToken : 0)
                : _clientToken;
            var packet = new byte[9]; packet[0] = PKT_DISCONNECT;
            WriteUInt64LE(packet, 1, token);
            return packet;
        }

        private bool IsCurrentDisconnect(ulong peerId, byte[] data)
        {
            if (!_peerProtocolVersions.TryGetValue(peerId, out byte version)) return false;
            if (version < ConnectProtocolVersion) return data.Length == 1;
            ulong token = IsHost
                ? (_peerTokens.TryGetValue(peerId, out ulong peerToken) ? peerToken : 0)
                : _clientToken;
            // Never let a delayed legacy byte or a retired token close V2.
            return data.Length == 9 && token != 0 && ReadUInt64LE(data, 1) == token;
        }

        /// <summary>
        /// Data packet from a known peer — strip framing and deliver payload.
        /// Peer was already resolved from the sender endpoint in <see cref="ProcessRawPacket"/>.
        /// </summary>
        private void HandleData(ulong peerId, byte[] data)
        {
            // [PKT_DATA][reliable flag byte][payload...]
            if (data.Length < 3) return; // Need type + flag + at least 1 payload byte

            // data[1] = reliable flag — noted in header but no special handling (T10)
            var payload = new byte[data.Length - 2];
            Buffer.BlockCopy(data, 2, payload, 0, payload.Length);

            OnDataReceived?.Invoke(peerId, payload);
        }

        /// <summary>
        /// Tokenized data frame. Both directions name the client incarnation;
        /// host reception also uses it to preserve identity across NAT migration.
        /// Peer was already resolved (post token migration, which runs first
        /// in <see cref="ProcessRawPacket"/>) from the sender endpoint.
        /// </summary>
        private void HandleDataV2(ulong peerId, byte[] data)
        {
            // [PKT_DATA_V2][client incarnation 8 bytes][reliable flag byte][payload...]
            if (data.Length < 11) return;

            var payload = new byte[data.Length - 10];
            Buffer.BlockCopy(data, 10, payload, 0, payload.Length);

            OnDataReceived?.Invoke(peerId, payload);
        }

        /// <summary>
        /// Respond to PING with PONG immediately.
        /// </summary>
        private void HandlePing(IPEndPoint sender, byte[] data)
        {
            if (data != null && data.Length >= 5)
            {
                var pong = new byte[5];
                pong[0] = PKT_PONG;
                Buffer.BlockCopy(data, 1, pong, 1, 4);
                SendRawTo(pong, sender);
                return;
            }

            SendRawTo(new byte[] { PKT_PONG }, sender);
        }

        private void HandlePong(ulong peerId, byte[] data)
        {
            if (data == null || data.Length < 5)
                return;

            uint pingId = ReadUInt32LE(data, 1);
            if (!_pendingPingSentMs.TryGetValue(peerId, out var pending))
                return;
            if (!pending.TryGetValue(pingId, out long sentMs))
                return;

            pending.Remove(pingId);
            float rttMs = (float)Math.Max(0.0, _clock.ElapsedMilliseconds - sentMs);
            _lastRttMs[peerId] = rttMs;
            if (_smoothedRttMs.TryGetValue(peerId, out float old))
                _smoothedRttMs[peerId] = old + (rttMs - old) * 0.2f;
            else
                _smoothedRttMs[peerId] = rttMs;
        }

        // ═══════════════════════════════════════════════════════════════
        // Keepalive & timeout (main thread)
        // ═══════════════════════════════════════════════════════════════

        private void ProcessKeepalive()
        {
            if (_connectedPeerIds.Count == 0) return;

            long nowMs = _clock.ElapsedMilliseconds;
            long keepaliveMs = (long)(_config.KeepaliveInterval * 1000f);
            long timeoutMs = (long)(_config.TimeoutSeconds * 1000f);
            long graceMs = (long)(_config.ReconnectGraceSeconds * 1000f);

            // Send PING to all peers at the configured interval.
            // Lost peers stay in _peerEndpoints, so pings double as reconnect probes.
            if (nowMs - _lastKeepaliveMs >= keepaliveMs)
            {
                _lastKeepaliveMs = nowMs;
                foreach (var kvp in _peerEndpoints)
                {
                    SendRawTo(BuildPingPacket(kvp.Key, nowMs), kvp.Value);
                }

                // Client: also re-send CONNECT while the host is lost. A re-ACK
                // refreshes the host's view of us (and re-punches NAT) even if
                // the host briefly timed us out.
                if (!IsHost && _lostPeers.Contains(1) && _hostEndpoint != null)
                {
                    SendConnectPacket(countAsConnectAttempt: false);
                }
            }

            // Check for timed-out peers
            List<ulong> timedOut = null;
            foreach (var kvp in _lastReceivedMs)
            {
                long elapsed = nowMs - kvp.Value;
                if (elapsed <= timeoutMs) continue;

                // First timeout: enter the reconnect grace window instead of
                // dropping the peer. Data resuming clears this (ProcessRawPacket).
                if (elapsed <= timeoutMs + graceMs)
                {
                    if (_lostPeers.Add(kvp.Key))
                    {
                        SetStatus($"Peer {kvp.Key} has stopped responding");
                        Log.Warning(Tag, $"Peer {kvp.Key} silent for {_config.TimeoutSeconds}s — " +
                                         $"retrying for up to {_config.ReconnectGraceSeconds}s before disconnecting");
                    }
                    continue;
                }

                if (timedOut == null) timedOut = new List<ulong>();
                timedOut.Add(kvp.Key);
            }

            if (timedOut != null)
            {
                foreach (ulong peerId in timedOut)
                {
                    SetStatus(peerId == 1 && !IsHost ? "Host timed out" : $"Peer {peerId} timed out");
                    Log.Warning(Tag, $"Peer {peerId} timed out " +
                                     $"({_config.TimeoutSeconds}s + {_config.ReconnectGraceSeconds}s grace, no data)");
                    _lostPeers.Remove(peerId);
                    RemovePeer(peerId);

                    if (!IsHost && peerId == 1)
                        IsConnected = false;

                    OnPeerDisconnected?.Invoke(peerId);
                }
            }
        }

        private void ProcessEndpointRefresh()
        {
            if (IsHost || !IsConnected || _hostEndpoint == null)
                return;
            if (_config.EndpointRefreshInterval <= 0f)
                return;

            long nowMs = _clock.ElapsedMilliseconds;
            long intervalMs = (long)(_config.EndpointRefreshInterval * 1000f);
            if (nowMs - _lastEndpointRefreshMs < intervalMs)
                return;

            _lastEndpointRefreshMs = nowMs;
            SendConnectPacket(countAsConnectAttempt: false);
        }

        private byte[] BuildPingPacket(ulong peerId, long nowMs)
        {
            if (!_nextPingIds.TryGetValue(peerId, out uint pingId))
                pingId = 0;
            _nextPingIds[peerId] = pingId + 1;

            if (!_pendingPingSentMs.TryGetValue(peerId, out var pending))
            {
                pending = new Dictionary<uint, long>();
                _pendingPingSentMs[peerId] = pending;
            }
            pending[pingId] = nowMs;

            if (pending.Count > 16)
            {
                var oldest = new List<uint>();
                foreach (var kvp in pending)
                {
                    if (nowMs - kvp.Value > 30000)
                        oldest.Add(kvp.Key);
                }
                foreach (uint id in oldest)
                    pending.Remove(id);
            }

            var ping = new byte[5];
            ping[0] = PKT_PING;
            WriteUInt32LE(ping, 1, pingId);
            return ping;
        }

        // ═══════════════════════════════════════════════════════════════
        // Peer management (main thread only)
        // ═══════════════════════════════════════════════════════════════

        private void AddPeer(ulong peerId, IPEndPoint endpoint, ulong clientToken, byte protocolVersion)
        {
            _peerEndpoints[peerId] = endpoint;  // ConcurrentDictionary — thread-safe write
            _endpointToPeer[endpoint] = peerId;
            _connectedPeerIds.Add(peerId);
            _lastReceivedMs[peerId] = _clock.ElapsedMilliseconds;
            RegisterPeerProtocol(peerId, protocolVersion);
            RegisterPeerToken(peerId, clientToken);
        }

        private void RegisterPeerProtocol(ulong peerId, byte protocolVersion)
        {
            _peerProtocolVersions[peerId] = protocolVersion >= ConnectProtocolVersion
                ? ConnectProtocolVersion
                : LegacyProtocolVersion;
        }

        private void RegisterPeerToken(ulong peerId, ulong clientToken)
        {
            if (clientToken == 0) return;

            if (_peerTokens.TryGetValue(peerId, out ulong oldToken) && oldToken != clientToken)
                _tokenToPeer.Remove(oldToken);

            _peerTokens[peerId] = clientToken;
            _tokenToPeer[clientToken] = peerId;
        }

        private void UpdatePeerEndpoint(ulong peerId, IPEndPoint endpoint, string reason)
        {
            if (_peerEndpoints.TryGetValue(peerId, out var oldEndpoint))
            {
                if (oldEndpoint.Equals(endpoint)) return;

                if (_endpointToPeer.TryGetValue(oldEndpoint, out ulong mappedPeer) && mappedPeer == peerId)
                    _endpointToPeer.Remove(oldEndpoint);
                Log.Info(Tag, $"Peer {peerId} endpoint changed {oldEndpoint} -> {endpoint} ({reason})");
            }
            else
            {
                Log.Info(Tag, $"Peer {peerId} endpoint set to {endpoint} ({reason})");
            }

            _peerEndpoints[peerId] = endpoint;
            _endpointToPeer[endpoint] = peerId;
            _connectedPeerIds.Add(peerId);
        }

        private bool TryMapTokenizedPacket(IPEndPoint sender, byte[] data, out ulong peerId)
        {
            peerId = 0;
            if (data == null || data.Length < 11) return false;
            ulong sourceToken = ReadUInt64LE(data, 1);
            if (sourceToken == 0 || !_tokenToPeer.TryGetValue(sourceToken, out peerId)) return false;

            UpdatePeerEndpoint(peerId, sender, "tokenized data migration");
            _lastReceivedMs[peerId] = _clock.ElapsedMilliseconds;
            return true;
        }

        private void RemovePeer(ulong peerId)
        {
            if (_peerEndpoints.TryRemove(peerId, out var ep))
            {
                if (_endpointToPeer.TryGetValue(ep, out ulong mappedPeer) && mappedPeer == peerId)
                {
                    _endpointToPeer.Remove(ep);
                    // If a refused/expired pending wire shared an endpoint, keep
                    // its still-admitted predecessor's control route available.
                    foreach (var peer in _peerEndpoints)
                        if (peer.Value.Equals(ep)) { _endpointToPeer[ep] = peer.Key; break; }
                }
            }
            _connectedPeerIds.Remove(peerId);
            _lastReceivedMs.Remove(peerId);
            _peerProtocolVersions.TryRemove(peerId, out _);
            _lostPeers.Remove(peerId);
            _lastRttMs.Remove(peerId);
            _smoothedRttMs.Remove(peerId);
            _nextPingIds.Remove(peerId);
            _pendingPingSentMs.Remove(peerId);
            if (_peerTokens.TryGetValue(peerId, out ulong token))
            {
                _peerTokens.TryRemove(peerId, out _);
                _tokenToPeer.Remove(token);
                RetireClientToken(token);
            }
        }

        private void RetireClientToken(ulong token)
        {
            if (token == 0 || !IsHost) return;
            ExpireRetiredClientTokens(_clock.ElapsedMilliseconds);
            if (!_retiredClientTokens.Add(token)) return;
            while (_retiredClientTokenOrder.Count >= MaxRetiredClientTokens)
                _retiredClientTokens.Remove(_retiredClientTokenOrder.Dequeue().Token);
            _retiredClientTokenOrder.Enqueue((token, _clock.ElapsedMilliseconds));
        }

        private void ExpireRetiredClientTokens(long now)
        {
            while (_retiredClientTokenOrder.Count > 0
                && now - _retiredClientTokenOrder.Peek().RetiredAt >= RetiredClientTokenMilliseconds)
                _retiredClientTokens.Remove(_retiredClientTokenOrder.Dequeue().Token);
        }

        // ═══════════════════════════════════════════════════════════════
        // Socket I/O
        // ═══════════════════════════════════════════════════════════════

        private void SendConnectPacket(bool countAsConnectAttempt)
        {
            // [PKT_CONNECT][magic 4 bytes][protocol version][client token 8 bytes][cookie 16, version 3 only][mod version UTF-8]
            var modVersionBytes = Encoding.UTF8.GetBytes(_config.ModVersion ?? "");
            var cookie = _connectCookie;
            int header = ConnectHeaderSize + (cookie != null ? ConnectCookieSize : 0);
            var packet = new byte[header + modVersionBytes.Length];
            packet[0] = PKT_CONNECT;
            Buffer.BlockCopy(ConnectMagic, 0, packet, 1, ConnectMagic.Length);
            packet[1 + ConnectMagic.Length] = cookie != null ? ConnectCookieVersion : ConnectProtocolVersion;
            WriteUInt64LE(packet, 1 + ConnectMagic.Length + 1, _clientToken);
            if (cookie != null)
                Buffer.BlockCopy(cookie, 0, packet, ConnectHeaderSize, ConnectCookieSize);
            if (modVersionBytes.Length > 0)
                Buffer.BlockCopy(modVersionBytes, 0, packet, header, modVersionBytes.Length);

            SendRawTo(packet, _hostEndpoint);
            _connectSentMs = _clock.ElapsedMilliseconds;
            if (countAsConnectAttempt)
                _connectAttemptCount++;
        }

        private void SendConnectAck(ulong peerId, ulong clientToken, IPEndPoint target, byte protocolVersion)
        {
            if (protocolVersion < ConnectProtocolVersion)
            {
                // Legacy ACK: [PKT_CONNECT_ACK][peerId 8 bytes little-endian]
                var legacyPacket = new byte[9];
                legacyPacket[0] = PKT_CONNECT_ACK;
                WriteUInt64LE(legacyPacket, 1, peerId);
                SendRawTo(legacyPacket, target);
                return;
            }

            // [PKT_CONNECT_ACK][peerId 8 bytes little-endian][client token 8 bytes][host mod version UTF-8]
            var modVersionBytes = Encoding.UTF8.GetBytes(_config.ModVersion ?? "");
            var packet = new byte[ConnectAckSize + modVersionBytes.Length];
            packet[0] = PKT_CONNECT_ACK;
            WriteUInt64LE(packet, 1, peerId);
            WriteUInt64LE(packet, 9, clientToken);
            if (modVersionBytes.Length > 0)
                Buffer.BlockCopy(modVersionBytes, 0, packet, ConnectAckSize, modVersionBytes.Length);
            SendRawTo(packet, target);
        }

        private void SendConnectReject(string reason, IPEndPoint target, ulong clientToken, byte protocolVersion)
        {
            var reasonBytes = Encoding.UTF8.GetBytes(reason ?? "Connection rejected by host");
            // Revision 9 V2: [scoped type][client token 8][reason UTF-8]. Keep
            // the original [legacy type][reason] response for legacy CONNECTs.
            bool isV2 = protocolVersion >= ConnectProtocolVersion;
            int headerSize = isV2 ? ConnectRejectSize : 1;
            var packet = new byte[headerSize + reasonBytes.Length];
            packet[0] = isV2 ? PKT_CONNECT_REJECT_V2 : PKT_CONNECT_REJECT;
            if (isV2) WriteUInt64LE(packet, 1, clientToken);
            if (reasonBytes.Length > 0)
                Buffer.BlockCopy(reasonBytes, 0, packet, headerSize, reasonBytes.Length);
            SendRawTo(packet, target);
        }

        private void SendLimitedConnectReject(string reason, IPEndPoint target, ulong clientToken, byte protocolVersion)
        {
            if (AllowHandshakeReply(target.Address)) SendConnectReject(reason, target, clientToken, protocolVersion);
        }

        // [PKT_CONNECT_CHALLENGE][echoed client token 8][cookie 16]. Smaller than any
        // CONNECT it answers, so it cannot amplify traffic toward a forged address.
        private void SendConnectChallenge(IPEndPoint target, ulong clientToken)
        {
            var packet = new byte[ConnectChallengeSize];
            packet[0] = PKT_CONNECT_CHALLENGE;
            WriteUInt64LE(packet, 1, clientToken);
            WriteConnectCookie(target, clientToken, _clock.ElapsedMilliseconds / ConnectCookieBucketMilliseconds, packet, 9);
            SendRawTo(packet, target);
        }

        private bool ConnectCookieMatches(IPEndPoint sender, ulong clientToken, byte[] data, int offset)
        {
            long bucket = _clock.ElapsedMilliseconds / ConnectCookieBucketMilliseconds;
            var expected = new byte[ConnectCookieSize];
            for (long candidate = bucket; candidate >= bucket - 1 && candidate >= 0; candidate--)
            {
                WriteConnectCookie(sender, clientToken, candidate, expected, 0);
                int difference = 0;
                for (int i = 0; i < ConnectCookieSize; i++) difference |= expected[i] ^ data[offset + i];
                if (difference == 0) return true;
            }
            return false;
        }

        // Stateless: HMAC of the sender address, port, attempt token and a 10 s bucket
        // under a secret chosen when hosting starts. Nothing is stored per sender.
        private void WriteConnectCookie(IPEndPoint endpoint, ulong clientToken, long bucket, byte[] output, int offset)
        {
            Array.Clear(_cookieInput, 0, _cookieInput.Length);
            var address = endpoint.Address.GetAddressBytes();
            Buffer.BlockCopy(address, 0, _cookieInput, 0, Math.Min(16, address.Length));
            _cookieInput[16] = (byte)(endpoint.Port >> 8); _cookieInput[17] = (byte)endpoint.Port;
            WriteUInt64LE(_cookieInput, 18, clientToken);
            WriteUInt64LE(_cookieInput, 26, (ulong)bucket);
            var mac = _cookieMac.ComputeHash(_cookieInput);
            Buffer.BlockCopy(mac, 0, output, offset, ConnectCookieSize);
        }

        private bool AllowHandshakeReply(IPAddress address)
        {
            long now = _clock.ElapsedMilliseconds;
            if (_handshakeReplyWindowMs < 0 || now - _handshakeReplyWindowMs >= 1000)
            { _handshakeReplyWindowMs = now; _handshakeReplyTotal = 0; _handshakeReplies.Clear(); }
            if (_handshakeReplyTotal >= MaxHandshakeRepliesPerSecond) return false;
            _handshakeReplies.TryGetValue(address, out int count);
            if (count >= MaxHandshakeRepliesPerAddressPerSecond) return false;
            _handshakeReplies[address] = count + 1; _handshakeReplyTotal++;
            return true;
        }

        private int CountUnadmittedWires(IPAddress address)
        {
            // Without a session admission layer every wire is its own lobby member.
            var admitted = ((ITransportAdmission)this).IsAdmittedWire;
            if (admitted == null) return 0;
            int count = 0;
            foreach (var peer in _peerEndpoints)
                if (peer.Value.Address.Equals(address) && !admitted(peer.Key)) count++;
            return count;
        }

        /// <summary>Client: the host requires its cookie before reserving a wire.</summary>
        private void HandleConnectChallenge(IPEndPoint sender, byte[] data)
        {
            if (IsHost || !_waitingForConnection || IsConnected || _hostEndpoint == null
                || !_hostEndpoint.Equals(sender) || data.Length != ConnectChallengeSize
                || ReadUInt64LE(data, 1) != _clientToken) return;
            bool changed = _connectCookie == null;
            if (!changed)
                for (int i = 0; i < ConnectCookieSize; i++) changed |= _connectCookie[i] != data[9 + i];
            if (!changed) return; // The ordinary one-second retry already carries it.
            _connectCookie = new byte[ConnectCookieSize];
            Buffer.BlockCopy(data, 9, _connectCookie, 0, ConnectCookieSize);
            SendConnectPacket(countAsConnectAttempt: false);
        }

        private UdpClient CreateUdpClient(int port, IPAddress remoteAddress = null)
        {
            bool isListeningSocket = remoteAddress == null;
            var bindAddressText = isListeningSocket ? "" : _config.LocalBindAddress;
            IPAddress bindAddress = IPAddress.Any;
            _routeDescription = isListeningSocket ? "listening on all IPv4 adapters" : "OS automatic routing";
            string ignoredManualBind = null;

            if (!string.IsNullOrWhiteSpace(bindAddressText))
            {
                if (!IPAddress.TryParse(bindAddressText.Trim(), out var configuredBindAddress))
                    throw new FormatException($"Invalid LocalBindAddress '{bindAddressText}'");

                if (configuredBindAddress.AddressFamily != AddressFamily.InterNetwork)
                    throw new NotSupportedException($"Only IPv4 bind addresses are supported: {configuredBindAddress}");

                if (ShouldUseManualBindAddress(configuredBindAddress, remoteAddress, out string ignoreReason))
                {
                    bindAddress = configuredBindAddress;
                    _routeDescription = IPAddress.Any.Equals(bindAddress)
                        ? "manual all-IPv4 bind"
                        : $"manual local bind {bindAddress}";
                }
                else
                {
                    ignoredManualBind = $"ignored LocalBindAddress {configuredBindAddress}: {ignoreReason}";
                    Log.Warning(Tag, $"Ignoring LocalBindAddress {configuredBindAddress} for remote " +
                                     $"{(remoteAddress != null ? remoteAddress.ToString() : "<host>")}: {ignoreReason}");
                }
            }

            // Keep automatic sockets unbound to an individual adapter. Windows can
            // then follow a changed Ethernet/Wi-Fi/VPN route for every datagram.

            if (!string.IsNullOrWhiteSpace(ignoredManualBind))
                _routeDescription = $"{_routeDescription}; {ignoredManualBind}";

            var client = new UdpClient(new IPEndPoint(bindAddress, port));
            try
            {
                client.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, false);
            }
            catch
            {
                // Some platforms reject this after bind. It is only a best-effort hardening knob.
            }
            try
            {
                // Raise OS UDP buffers above Windows' 64 KiB default so multi-peer
                // traffic and large join/Mod Sync bursts do not silently drop in the kernel.
                const int TargetSocketBufferBytes = 1024 * 1024;
                if (client.Client.ReceiveBufferSize < TargetSocketBufferBytes)
                    client.Client.ReceiveBufferSize = TargetSocketBufferBytes;
                if (client.Client.SendBufferSize < TargetSocketBufferBytes)
                    client.Client.SendBufferSize = TargetSocketBufferBytes;
            }
            catch
            {
                // Best-effort OS tuning; continue with platform defaults if restricted.
            }
            return client;
        }

        private static bool ShouldUseManualBindAddress(IPAddress bindAddress, IPAddress remoteAddress, out string ignoreReason)
        {
            ignoreReason = "";
            if (bindAddress == null) { ignoreReason = "no bind address was provided"; return false; }
            if (IPAddress.Any.Equals(bindAddress)) return true;
            bool localLoopback = IPAddress.IsLoopback(bindAddress);
            if (remoteAddress != null && localLoopback != IPAddress.IsLoopback(remoteAddress))
            {
                ignoreReason = "loopback and non-loopback addresses cannot share a route";
                return false;
            }
            if (localLoopback) return true;
            // Gate on whether the address exists, not guesses about VPN names or
            // matching prefixes: gateways can route to other LANs and VPN ranges.
            foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
                if (nic.OperationalStatus == OperationalStatus.Up)
                    foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
                        if (unicast.Address.Equals(bindAddress)) return true;
            ignoreReason = "address is not assigned to an active IPv4 adapter";
            return false;
        }

        private static IPEndPoint ResolveRemoteEndPoint(string address, int port)
        {
            if (IPAddress.TryParse(address, out var ipAddress))
                return new IPEndPoint(ipAddress, port);

            var addresses = Dns.GetHostAddresses(address);
            foreach (var candidate in addresses)
            {
                if (candidate.AddressFamily == AddressFamily.InterNetwork)
                    return new IPEndPoint(candidate, port);
            }

            throw new SocketException((int)SocketError.HostNotFound);
        }

        /// <summary>
        /// Raw UDP send. Thread-safe — <see cref="UdpClient.Send(byte[], int, IPEndPoint)"/>
        /// supports concurrent calls. No locks on the send hot-path.
        /// Failures are logged at debug level and swallowed.
        /// </summary>
        private void SendRawTo(byte[] data, IPEndPoint target)
        {
            // Capture local reference: _udpClient may be nulled by Shutdown on another thread
            var client = _udpClient;
            if (client == null) return;
            if (data == null || target == null) return;
            if (_config.MaxPacketSize > 0 && data != null && data.Length > _config.MaxPacketSize)
            {
                Log.Warning(Tag, $"Sending {data.Length} byte UDP packet to {target}, " +
                                 $"above MaxPacketSize={_config.MaxPacketSize}; VPN/TUN links may drop fragments");
            }

            try
            {
                client.Send(data, data.Length, target);
                Interlocked.Increment(ref _windowPacketsSent);
                Interlocked.Add(ref _windowBytesSent, data.Length);
            }
            catch (ObjectDisposedException)
            {
                // Socket closed during shutdown — expected, no log needed
            }
            catch (SocketException ex)
            {
                Log.Debug(Tag, $"Send to {target} failed: {ex.SocketErrorCode}");
            }
        }

        /// <summary>
        /// Raw UDP send of a buffer segment without copying to an exact-size array.
        /// net472's <see cref="UdpClient"/> has no offset-based send, so this goes
        /// through the underlying <see cref="Socket.SendTo(byte[], int, int, SocketFlags, EndPoint)"/>,
        /// which emits byte-identical datagrams to <see cref="SendRawTo(byte[], IPEndPoint)"/>.
        /// Thread-safe — Socket.SendTo supports concurrent calls. Failures are logged
        /// at debug level and swallowed.
        /// </summary>
        private void SendRawTo(byte[] buffer, int offset, int length, IPEndPoint target)
        {
            // Capture local reference: _udpClient may be nulled by Shutdown on another thread
            var client = _udpClient;
            if (client == null) return;
            if (buffer == null || target == null || length <= 0) return;
            if (offset < 0 || offset + length > buffer.Length) return;
            if (_config.MaxPacketSize > 0 && length > _config.MaxPacketSize)
            {
                Log.Warning(Tag, $"Sending {length} byte UDP packet to {target}, " +
                                 $"above MaxPacketSize={_config.MaxPacketSize}; VPN/TUN links may drop fragments");
            }

            try
            {
                client.Client.SendTo(buffer, offset, length, SocketFlags.None, target);
                Interlocked.Increment(ref _windowPacketsSent);
                Interlocked.Add(ref _windowBytesSent, length);
            }
            catch (ObjectDisposedException)
            {
                // Socket closed during shutdown — expected, no log needed
            }
            catch (NullReferenceException)
            {
                // client.Client can be nulled during shutdown race — expected
            }
            catch (SocketException ex)
            {
                Log.Debug(Tag, $"Send to {target} failed: {ex.SocketErrorCode}");
            }
        }

        private void UpdateMetricsWindow()
        {
            long nowMs = _clock.ElapsedMilliseconds;
            if (_metricsWindowStartedMs <= 0)
                _metricsWindowStartedMs = nowMs;

            long elapsedMs = nowMs - _metricsWindowStartedMs;
            if (elapsedMs < 1000)
                return;

            long sentPackets = Interlocked.Exchange(ref _windowPacketsSent, 0);
            long receivedPackets = Interlocked.Exchange(ref _windowPacketsReceived, 0);
            long sentBytes = Interlocked.Exchange(ref _windowBytesSent, 0);
            long receivedBytes = Interlocked.Exchange(ref _windowBytesReceived, 0);
            float seconds = Math.Max(0.001f, elapsedMs / 1000f);

            _lastWindowPacketsSent = sentPackets > int.MaxValue ? int.MaxValue : (int)sentPackets;
            _lastWindowPacketsReceived = receivedPackets > int.MaxValue ? int.MaxValue : (int)receivedPackets;
            _lastOutgoingKbps = (sentBytes * 8f) / seconds / 1000f;
            _lastIncomingKbps = (receivedBytes * 8f) / seconds / 1000f;
            _metricsWindowStartedMs = nowMs;
        }

        // ── Receive thread ───────────────────────────────────────────

        private void StartReceiveThread()
        {
            var state = new ReceiveState(_udpClient, new BoundedDatagramQueue(() => _clock.ElapsedMilliseconds));
            _receiveState = state;
            _receiveThread = new Thread(() => ReceiveLoop(state))
            {
                IsBackground = true,
                Name = "DirectUdpTransport_Recv"
            };
            _receiveThread.Start();
        }

        /// <summary>
        /// Background receive loop. Offers raw buffers before protocol validation.
        /// Its socket, bounded queue and failure belong exclusively to this run;
        /// even a delayed worker cannot write to a reopened transport's state.
        /// </summary>
        private void ReceiveLoop(ReceiveState state)
        {
            while (!state.Queue.IsClosed)
            {
                try
                {
                    var sender = new IPEndPoint(IPAddress.Any, 0);
                    byte[] data = state.Client.Receive(ref sender);
                    state.Queue.TryEnqueue(sender, data);
                }
                catch (SocketException ex) when (!state.Queue.IsClosed
                    && (ex.SocketErrorCode == SocketError.ConnectionReset
                        || ex.SocketErrorCode == SocketError.ConnectionRefused
                        || ex.SocketErrorCode == SocketError.NetworkReset
                        || ex.SocketErrorCode == SocketError.MessageSize))
                {
                    // ICMP errors and oversized datagrams do not invalidate the UDP socket.
                    continue;
                }
                catch (Exception ex)
                {
                    if (!state.Queue.IsClosed)
                        Interlocked.Exchange(ref state.Failure, ex);
                    break;
                }
            }
        }

        // ═══════════════════════════════════════════════════════════════
        // Shutdown
        // ═══════════════════════════════════════════════════════════════

        private void Shutdown()
        {
            _isRunning = false;
            IsConnected = false;
            _waitingForConnection = false;

            // Revoke retention before closing/joining. A Receive already in flight
            // may still return, but it cannot enqueue after this atomic close/clear.
            _receiveState?.Queue.Close();

            // Invalidate any in-flight worker-thread DNS resolve
            _resolvingHostname = false;
            _pendingConnectAddress = null;
            Interlocked.Increment(ref _resolveGeneration);
            Interlocked.Exchange(ref _pendingResolveResult, null);

            // Close socket — this unblocks the blocking Receive() call in ReceiveLoop
            try { _udpClient?.Close(); }
            catch { /* best-effort */ }
            _udpClient = null;

            // Wait briefly for receive thread to exit
            try { _receiveThread?.Join(500); }
            catch { /* best-effort */ }
            _receiveThread = null;
            if (_receiveState != null) Interlocked.Exchange(ref _receiveState.Failure, null);

            // Clear all peer state
            _peerEndpoints.Clear();
            _endpointToPeer.Clear();
            _peerProtocolVersions.Clear();
            _peerTokens.Clear();
            _tokenToPeer.Clear();
            _retiredClientTokens.Clear();
            _retiredClientTokenOrder.Clear();
            _connectedPeerIds.Clear();
            _lastReceivedMs.Clear();
            _lastRttMs.Clear();
            _smoothedRttMs.Clear();
            _nextPingIds.Clear();
            _pendingPingSentMs.Clear();
            _lostPeers.Clear();
            _handshakeReplies.Clear();
            _handshakeReplyTotal = 0;
            _handshakeReplyWindowMs = -1;
            _cookieMac?.Dispose();
            _cookieMac = null;
            _hostEndpoint = null;
            _hasReceivedPacket = false;
            LocalPeerId = 0;
        }

        // ═══════════════════════════════════════════════════════════════
        // Binary helpers (little-endian ulong for peer IDs)
        // ═══════════════════════════════════════════════════════════════

        private static string ReadUtf8Suffix(byte[] data, int offset)
        {
            if (data == null || offset < 0 || data.Length <= offset)
                return "";
            try
            {
                return Encoding.UTF8.GetString(data, offset, data.Length - offset) ?? "";
            }
            catch
            {
                return "";
            }
        }

        private const int MaxDisplayedVersionLength = 96;

        private static string SanitizeVersionForDisplay(string version)
        {
            if (string.IsNullOrWhiteSpace(version))
                return "unknown/old build";

            var sb = new StringBuilder(Math.Min(version.Length, MaxDisplayedVersionLength + 3));
            for (int i = 0; i < version.Length && sb.Length < MaxDisplayedVersionLength; i++)
            {
                char c = version[i];
                if (c >= 0x20 && c != 0x7F)
                    sb.Append(c);
                else if (c == '\t')
                    sb.Append(' ');
            }
            string cleaned = sb.ToString().Trim();
            if (cleaned.Length == 0)
                return "unknown/old build";
            if (version.Length > MaxDisplayedVersionLength)
                cleaned += "...";
            return cleaned;
        }

        private static bool TryBuildVersionMismatch(string localVersion, string remoteVersion, bool localIsHost, out string reason)
        {
            reason = "";
            if (string.IsNullOrWhiteSpace(localVersion))
                return false;

            if (string.Equals(localVersion, remoteVersion ?? "", StringComparison.Ordinal))
                return false;

            string shownHostVersion = localIsHost
                ? SanitizeVersionForDisplay(localVersion)
                : SanitizeVersionForDisplay(remoteVersion);
            string shownClientVersion = localIsHost
                ? SanitizeVersionForDisplay(remoteVersion)
                : SanitizeVersionForDisplay(localVersion);
            reason = $"TCAMP version mismatch — host {shownHostVersion}, client {shownClientVersion}";
            return true;
        }

        private void SetStatus(string message)
        {
            message = message ?? string.Empty;
            if (message == StatusMessage)
                return;

            StatusMessage = message;
            OnStatusChanged?.Invoke(message);
        }

        private string GetLocalEndpointText()
        {
            try
            {
                return _udpClient?.Client?.LocalEndPoint?.ToString() ?? "<unbound>";
            }
            catch
            {
                return "<unavailable>";
            }
        }

        private static ulong GenerateClientToken()
        {
            var bytes = new byte[8];
            using (var rng = RandomNumberGenerator.Create())
            {
                rng.GetBytes(bytes);
            }

            ulong token = ReadUInt64LE(bytes, 0);
            return token == 0 ? 1UL : token;
        }

        private static void WriteUInt32LE(byte[] buf, int offset, uint value)
        {
            buf[offset]     = (byte)value;
            buf[offset + 1] = (byte)(value >> 8);
            buf[offset + 2] = (byte)(value >> 16);
            buf[offset + 3] = (byte)(value >> 24);
        }

        private static uint ReadUInt32LE(byte[] buf, int offset)
        {
            return (uint)buf[offset]
                 | ((uint)buf[offset + 1] << 8)
                 | ((uint)buf[offset + 2] << 16)
                 | ((uint)buf[offset + 3] << 24);
        }

        private static void WriteUInt64LE(byte[] buf, int offset, ulong value)
        {
            buf[offset]     = (byte)(value);
            buf[offset + 1] = (byte)(value >> 8);
            buf[offset + 2] = (byte)(value >> 16);
            buf[offset + 3] = (byte)(value >> 24);
            buf[offset + 4] = (byte)(value >> 32);
            buf[offset + 5] = (byte)(value >> 40);
            buf[offset + 6] = (byte)(value >> 48);
            buf[offset + 7] = (byte)(value >> 56);
        }

        private static ulong ReadUInt64LE(byte[] buf, int offset)
        {
            return (ulong)buf[offset]
                 | ((ulong)buf[offset + 1] << 8)
                 | ((ulong)buf[offset + 2] << 16)
                 | ((ulong)buf[offset + 3] << 24)
                 | ((ulong)buf[offset + 4] << 32)
                 | ((ulong)buf[offset + 5] << 40)
                 | ((ulong)buf[offset + 6] << 48)
                 | ((ulong)buf[offset + 7] << 56);
        }
    }
}
