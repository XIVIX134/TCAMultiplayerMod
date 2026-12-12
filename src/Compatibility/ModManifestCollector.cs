using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using TCAMultiplayer.Core;
using TCAMultiplayer.Api;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Compatibility
{
    public sealed class ModSyncContext
    {
        public ModContentStore Store;
        public string Game;
        public Func<CancellationToken, Task<ModProfileManifest>> Snapshot;
        public Func<bool> Unchanged = () => true;
        public Func<bool> Ready = () => true;
    }

    public sealed class ModManifestCollector : IDisposable
    {
        private readonly GameSession _session;
        private readonly ConnectionManager _connection;
        private readonly PacketRouter _router;
        private readonly ModSyncContext _context;
        private readonly CancellationTokenSource _lifetime = new CancellationTokenSource();
        private CancellationTokenSource _download;
        private readonly string _client = Guid.NewGuid().ToString("N"), _offer = Guid.NewGuid().ToString("N");
        private readonly Dictionary<ulong, ModSyncMessage> _hellos = new Dictionary<ulong, ModSyncMessage>();
        private readonly Dictionary<ulong, HostTransfer> _hosts = new Dictionary<ulong, HostTransfer>();
        private Task<ModProfileManifest> _snapshot;
        private Task<ModMismatchInfo> _reviewing;
        private Task<ModSyncMessage> _largeOffer;
        private ModSyncMessage _reviewOffer;
        private const int MaxHostQueuedRanges = 256;
        private bool UsesSteam => _connection.Transport is IReliableFrameTransport;
        private const float ChunkStallTimeoutSeconds = 20f;
        private const float ChunkIdleProgressSeconds = 10f;
        private const float ChunkHardTimeoutSeconds = 60f;
        private uint _transfer;
        private readonly Dictionary<ulong, uint> _lastTransfer = new Dictionary<ulong, uint>();
        private long _sampleBytes, _encoded;
        private float _sampleAt;
        private double _rate;
        public ModTransferProgress Progress { get; private set; }
        public event Action<ModTransferProgress> TransferChanged;

        private void Report(ModTransferStage stage)
        {
            Progress = new ModTransferProgress(stage, _received, _total, _encoded, _rate);
            TransferChanged?.Invoke(Progress);
        }

        private void SampleProgress()
        {
            double elapsed = _clock - _sampleAt;
            if (elapsed < .2 && _received < _total) return;
            if (elapsed > 0 && _received > _sampleBytes)
            {
                double measured = (_received - _sampleBytes) / elapsed;
                _rate = _rate == 0 ? measured : _rate * .6 + measured * .4;
            }
            else if (elapsed >= 1) _rate = 0;
            else if (_received == _sampleBytes) return;
            _sampleAt = _clock;
            _sampleBytes = _received;
            Report(ModTransferStage.Downloading);
            OnSyncProgress?.Invoke(_received, _total);
        }

        private ModProfileManifest _local;
        private ModProfileFile[] _localFiles;
        private ModSyncMessage _remote;
        private ModProfileFile[] _remoteFiles;
        private string _operation;
        private string _cacheLease;
        private Task<Queue<Range>> _planning;
        private Task<string> _building;
        private Queue<Range> _ranges;
        private readonly Dictionary<string, PendingRange> _pending = new Dictionary<string, PendingRange>();
        private bool _disposed, _invalid, _helloWanted, _begun, _inTransferBatch;
        private float _clock, _lastHello = -10, _lastBegin, _beginDeadline, _lastChunkReceivedAt;
        private long _received, _total;
        public static bool RestartRequired { get; internal set; }
        public bool IsSyncInProgress { get; private set; }
        public string PreparedProfile { get; private set; }
        public ModMismatchInfo CurrentReview { get; private set; }
        public long ContentBytesSent { get; private set; }
        public long ContentBytesReceived { get; private set; }
        public string Status { get; private set; }
        public event Action OnCompatibilityAccepted;
        public event Action<ModMismatchInfo> OnCompatibilityMismatch;
        public event Action<string> OnSyncStatus;
        public event Action<long, long> OnSyncProgress;
        public event Action OnCompatibilityStateChanged;

        public ModManifestCollector(GameSession session, ConnectionManager connection, PacketRouter router, ModSyncContext context = null)
        {
            _session = session; _connection = connection; _router = router;
            _context = context ?? new ModSyncContext { Store = ModProfileRuntime.Store, Game = ModProfileRuntime.GameKey,
                Snapshot = ModProfileRuntime.SnapshotAsync, Ready = () => ModProfileRuntime.LoadComplete,
                Unchanged = () => ModProfileRuntime.LoadComplete && !ModProfileRuntime.ContentChanged && string.IsNullOrEmpty(ModProfileRuntime.Error) };
            _router.Register(PacketType.ModManifest, OnControl); _router.Register(PacketType.ModCompatibilityResult, OnControl);
            _router.Register(PacketType.ModSyncRequest, OnControl); _router.Register(PacketType.ModSyncChunk, OnChunk);
            SetVerified(_session.LocalPeerId, false);
            if (_context.Ready()) StartSnapshot();
            Status = "Checking loaded game mods...";
        }
        private void StartSnapshot()
        {
            try { _snapshot = _context.Snapshot(_lifetime.Token).ContinueWith(task => {
                var profile = task.GetAwaiter().GetResult(); profile.Validate(_context.Game); _ = profile.Hash; _ = profile.ContentHash; return profile;
            }, _lifetime.Token, TaskContinuationOptions.None, TaskScheduler.Default); }
            catch (Exception ex) { _snapshot = Task.FromException<ModProfileManifest>(ex); }
        }

        public void SendManifest() { _helloWanted = true; if (_local != null) SendHello(); }
        private void SendHello()
        {
            if (_disposed || _invalid || _local == null || _session.SessionId == 0 || _session.LocalPeerId == 0) return;
            if (_session.IsHost) { foreach (var hello in _hellos.ToArray()) Reply(hello.Key, hello.Value); return; }
            var message = Message("hello"); message.Content = _local.ContentHash; message.Loaded = _context.Unchanged();
            Send(1, PacketType.ModManifest, message); _lastHello = _clock;
        }
        private ModSyncMessage Message(string kind) => new ModSyncMessage { Kind = kind, Client = _client,
            Session = _session.SessionId, Wire = _connection.Config.ModVersion, Offer = _remote?.Offer, Plan = _remote?.Plan, Operation = _operation, Transfer = _transfer };
        private void Send(ulong peer, PacketType type, ModSyncMessage message) => _connection.SendReliable(peer, ModSyncProtocol.Encode(type, message));

        private void OnControl(ulong from, byte[] data)
        {
            if (_disposed) return;
            if (_invalid)
            {
                if (_session.IsHost && data != null && data.Length <= 8192)
                    try
                    {
                        var hello = ModSyncProtocol.Decode(data);
                        if (hello.Kind == "hello" && hello.Session == _session.SessionId && hello.Wire == _connection.Config.ModVersion && _session.GetPlayer(from) != null)
                            Send(from, PacketType.ModCompatibilityResult, new ModSyncMessage { Kind = "error", Client = hello.Client,
                                Session = _session.SessionId, Wire = _connection.Config.ModVersion, Offer = _offer, Error = Status });
                    }
                    catch (Exception) { }
                return;
            }
            if (data?.Length > 8192)
            {
                if (_session.IsHost || from != 1 || data.Length > ModProfileManifest.MaxManifestBytes + 8192 || _largeOffer != null) return;
                var owned = (byte[])data.Clone(); var game = _context.Game;
                _largeOffer = Task.Run(() => { var parsed = ModSyncProtocol.Decode(owned); parsed.Profile?.Validate(game); _ = parsed.Profile?.Hash; return parsed; }, _lifetime.Token);
                return;
            }
            try { HandleControl(from, ModSyncProtocol.Decode(data), false); }
            catch (Exception ex) { SetStatus("Rejected mod-sync message: " + ex.Message); }
        }
        private void HandleControl(ulong from, ModSyncMessage message, bool profileValidated)
        {
            try
            {
                if (message.Session != _session.SessionId || message.Wire != _connection.Config.ModVersion) return;
                if (_session.IsHost)
                {
                    if (from == _session.LocalPeerId || _session.GetPlayer(from) == null) return;
                    if (message.Kind == "hello")
                    {
                        if (_hellos.TryGetValue(from, out var previous) && previous.Client != message.Client)
                        {
                            CleanupPeer(from);
                            SetSyncing(from, false);
                        }
                        _hellos[from] = message;
                        if (_local != null) Reply(from, message);
                        return;
                    }
                    HostRequest(from, message); return;
                }
                if (from != 1 || message.Client != _client) return;
                switch (message.Kind)
                {
                    case "accepted":
                        if (_local != null && _context.Unchanged() && message.Content == _local.ContentHash)
                        { CancelSync(); _remote = message; _helloWanted = false; SetVerified(_session.LocalPeerId, true); OnCompatibilityAccepted?.Invoke(); SetStatus("Loaded game mods verified."); }
                        break;
                    case "offer":
                        if (!Guid.TryParseExact(message.Offer, "N", out _) || message.Profile == null) return;
                        if (message.Profile.Game != _context.Game) throw new InvalidDataException("Host uses another game build.");
                        // Large frames were validated off the main thread. A small frame can
                        // still expand into a large profile, so its size cannot skip validation.
                        if (!profileValidated) message.Profile.Validate(_context.Game);
                        if (message.Plan != message.Profile.Hash) throw new InvalidDataException("Host mod list identity mismatch.");
                        if (IsSyncInProgress && _remote?.Offer == message.Offer && _remote?.Plan == message.Plan) return;
                        CancelSync(); _remote = message; _remoteFiles = message.Profile.Files.ToArray(); _helloWanted = false;
                        CurrentReview = Review(message.Profile); CurrentReview.CanSync = false; CurrentReview.ReviewPending = true;
                        CurrentReview.Reason += "\nChecking cached files and download size...";
                        OnCompatibilityMismatch?.Invoke(CurrentReview);
                        _reviewOffer = message; var profile = message.Profile;
                        _reviewing = Task.Run(() => {
                            var review = Review(profile); var seen = new HashSet<string>();
                            foreach (var file in profile.Files) if (seen.Add(file.Sha256))
                                foreach (int chunk in _context.Store.MissingChunks(file, _lifetime.Token)) review.DownloadBytes += ModContentStore.ChunkLength(file, chunk);
                            review.Reason += "\nDownload needed: " + FormatBytes(review.DownloadBytes) + ".";
                            return review;
                        }, _lifetime.Token); break;
                    case "begin-ack":
                        if (Matches(message) && IsSyncInProgress) _begun = true; break;
                    case "error":
                        if ((_remote == null || message.Offer == _remote.Offer) && (message.Operation == null || message.Operation == _operation)) Fail(message.Error ?? "Host could not provide these mods."); break;
                }
            }
            catch (Exception ex) { SetStatus("Rejected mod-sync message: " + ex.Message); }
        }

        private void Reply(ulong peer, ModSyncMessage hello)
        {
            if (_local == null || !_context.Unchanged()) return;
            bool compatible = hello.Loaded && hello.Content == _local.ContentHash;
            SetVerified(peer, compatible);
            var reply = new ModSyncMessage { Kind = compatible ? "accepted" : "offer", Session = _session.SessionId,
                Client = hello.Client, Offer = _offer, Plan = _local.Hash, Content = _local.ContentHash,
                Wire = _connection.Config.ModVersion, Profile = compatible ? null : _local };
            Send(peer, PacketType.ModCompatibilityResult, reply);
        }
        private void HostRequest(ulong peer, ModSyncMessage message)
        {
            if (_local == null || !_hellos.TryGetValue(peer, out var hello) || hello.Client != message.Client
                || message.Offer != _offer || message.Plan != _local.Hash || !Guid.TryParseExact(message.Operation, "N", out _)) return;
            // A delayed begin must never replace a later operation or revive a cancelled one.
            _lastTransfer.TryGetValue(peer, out uint last);
            if (message.Transfer == 0 || message.Transfer < last) return;
            _hosts.TryGetValue(peer, out var host);
            bool current = message.Transfer == last && host?.Operation == message.Operation;
            if (message.Kind == "cancel" || message.Kind == "complete")
            {
                if (message.Transfer == last && !current) return;
                _lastTransfer[peer] = message.Transfer;
                _hosts.Remove(peer);
                SetSyncing(peer, false);
                return;
            }
            if (message.Kind == "begin")
            {
                if (message.Transfer == last && !current) return;
                if (!current)
                {
                    _lastTransfer[peer] = message.Transfer;
                    _hosts[peer] = host = new HostTransfer { Operation = message.Operation };
                }
                host.LastActivity = _clock;
                SetSyncing(peer, true);
                message.Kind = "begin-ack";
                Send(peer, PacketType.ModCompatibilityResult, message);
                return;
            }
            if (!current || message.Kind != "range" || message.Count < 1 || message.Count > ModTransferWindow.MaxSteamRanges) return;
            var files = _localFiles ?? (_localFiles = _local.Files.ToArray());
            if (message.File < 0 || message.File >= files.Length || message.Chunk < 0
                || message.Chunk > files[message.File].Chunks.Count - message.Count) return;
            host.LastActivity = _clock;
            for (int i = 0; i < message.Count && host.Queue.Count < MaxHostQueuedRanges; ++i)
            {
                int chunk = message.Chunk + i;
                if (host.Enqueued.Add((message.File, chunk))) host.Queue.Enqueue(message.ForChunk(chunk));
            }
        }

        public void RequestSyncFromHost()
        {
            if (_disposed || _invalid || _session.IsHost || _remote?.Profile == null || IsSyncInProgress || CurrentReview?.CanSync != true || _reviewing != null) return;
            CancelSync(); IsSyncInProgress = true; _operation = Guid.NewGuid().ToString("N");
            ++_transfer;
            _context.Store.BeginTransferBatch(); _inTransferBatch = true;
            _download = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token); var token = _download.Token;
            var profile = _remote.Profile;
            _sampleBytes = _encoded = _received = _total = 0;
            _rate = 0;
            _sampleAt = _clock;
            Report(ModTransferStage.Checking);
            _planning = Task.Run(() =>
            {
                _context.Store.Preflight(profile, token); _context.Store.SaveManifest(profile);
                token.ThrowIfCancellationRequested();
                string transferLease = ModActivationJournal.Lease(_context.Store.Root, profile.Hash);
                token.Register(() => { try { File.Delete(transferLease); } catch (IOException) { } });
                token.ThrowIfCancellationRequested();
                var ranges = new Queue<Range>(); var files = profile.Files.ToArray(); var seen = new HashSet<string>();
                for (int i = 0; i < files.Length; i++) if (seen.Add(files[i].Sha256))
                    foreach (int chunk in _context.Store.MissingChunks(files[i], token)) ranges.Enqueue(new Range { File = i, Chunk = chunk });
                return ranges;
            }, token);
            SetStatus("Checking cached content and disk space. Your normal mods are unchanged.");
        }
        public void CancelSync() => StopSync(ModTransferStage.Cancelled);
        private void StopSync(ModTransferStage stage)
        {
            bool active = IsSyncInProgress || PreparedProfile != null;
            if (IsSyncInProgress && _remote != null && _operation != null && !_session.IsHost)
                Send(1, PacketType.ModSyncRequest, Message("cancel"));
            _download?.Cancel(); _download?.Dispose(); _download = null; IsSyncInProgress = false; _operation = null;
            if (_inTransferBatch) { _inTransferBatch = false; _context.Store.EndTransferBatch(); }
            _planning = null; _building = null; _ranges = null; _pending.Clear(); _begun = false;
            PreparedProfile = null; RestartRequired = false;
            if (active || stage == ModTransferStage.Failed) Report(stage);
        }
        private bool Matches(ModSyncMessage message) => message.Session == _session.SessionId && message.Client == _client
            && message.Offer == _remote?.Offer && message.Operation == _operation;
        private void OnChunk(ulong from, byte[] data)
        {
            if (_disposed || _session.IsHost || from != 1 || !IsSyncInProgress || !_begun) return;
            try
            {
                var chunk = ModSyncProtocol.ReadChunkHeader(data);
                if (!Matches(chunk.Scope)) return;
                string key = chunk.Scope.File + ":" + chunk.Scope.Chunk;
                if (!_pending.TryGetValue(key, out var pending) || pending.Write != null) return;
                var files = _remoteFiles ?? (_remoteFiles = _remote.Profile.Files.ToArray());
                var file = files[pending.Range.File]; var token = _download.Token;
                if (chunk.Length != ModContentStore.ChunkLength(file, pending.Range.Chunk))
                    throw new InvalidDataException("Chunk size does not match the manifest");
                pending.Write = Task.Run(() =>
                {
                    var decoded = ModSyncProtocol.DecodePayload(data, chunk.Length, chunk.Compressed);
                    _context.Store.StoreChunk(file, pending.Range.Chunk, decoded, token);
                }, token);
                pending.Bytes = chunk.Length;
                ContentBytesReceived += chunk.Length;
                if (_encoded == 0) _sampleAt = _clock;
                _encoded += chunk.EncodedLength;
                _lastChunkReceivedAt = _clock;
            }
            catch (Exception ex) { Fail("Mod download rejected: " + ex.Message); }
        }

        public void Update(float deltaTime)
        {
            if (_disposed || float.IsNaN(deltaTime) || float.IsInfinity(deltaTime) || deltaTime < 0) return;
            _clock += deltaTime;
            if (_snapshot == null && _local == null && !_invalid && _context.Ready()) StartSnapshot();
            if (_local != null && !_context.Unchanged() && !_invalid)
            {
                _invalid = true; CancelSync(); foreach (var player in _session.Players.Values) SetVerified(player.PeerId, false);
                if (_session.IsHost) foreach (var hello in _hellos)
                    Send(hello.Key, PacketType.ModCompatibilityResult, new ModSyncMessage { Kind = "error", Client = hello.Value.Client,
                        Session = _session.SessionId, Wire = _connection.Config.ModVersion, Offer = _offer,
                        Error = "The host's loaded mods changed. Rejoin after the host restarts; verified downloads are retained." });
                _hosts.Clear(); SetStatus("Loaded mods changed. Restart before continuing multiplayer."); return;
            }
            if (_snapshot?.IsCompleted == true)
            {
                var task = _snapshot; _snapshot = null;
                try
                {
                    _local = task.GetAwaiter().GetResult();
                    _localFiles = _local.Files.ToArray();
                    _context.Store.SaveManifest(_local);
                    _cacheLease = ModActivationJournal.Lease(_context.Store.Root, _local.Hash);
                    SetVerified(_session.LocalPeerId, _session.IsHost && _context.Unchanged());
                    if (_helloWanted || _session.IsHost) SendHello();
                    SetStatus("Loaded game mod inventory ready.");
                }
                catch (Exception ex) { _invalid = true; SetStatus("Game mods could not be verified: " + ex.Message); }
            }
            if (_invalid) return;
            if (_largeOffer?.IsCompleted == true)
            {
                var task = _largeOffer; _largeOffer = null;
                try { HandleControl(1, task.GetAwaiter().GetResult(), true); }
                catch (Exception ex) { SetStatus("Rejected mod list: " + ex.Message); }
            }
            if (_reviewing?.IsCompleted == true)
            {
                var task = _reviewing; _reviewing = null;
                if (_reviewOffer == _remote)
                    try { CurrentReview = task.GetAwaiter().GetResult(); OnCompatibilityMismatch?.Invoke(CurrentReview); }
                    catch (Exception ex) { CurrentReview.CanSync = false; CurrentReview.Reason = "Could not inspect cached mods: " + ex.Message; OnCompatibilityMismatch?.Invoke(CurrentReview); }
            }
            if (_session.IsHost) { UpdateHostTransfers(); return; }
            if (_helloWanted && _local != null && _clock - _lastHello >= 10) SendHello();
            if (!IsSyncInProgress) return;
            try { UpdateDownload(); } catch (Exception ex) { Fail(ex.Message); }
        }
        internal bool CanHostSendChunk(ulong peerId)
            => _connection.GetReliablePendingCount(peerId) < (UsesSteam ? 320
                : _hosts.TryGetValue(peerId, out var host) ? host.Window.DatagramLimit : 196)
                && _connection.HasReliableSendCapacity(peerId);
        private void UpdateHostTransfers()
        {
            var files = _localFiles ?? (_local != null ? (_localFiles = _local.Files.ToArray()) : null);
            foreach (var item in _hosts.ToArray())
            {
                var host = item.Value;
                if (_clock - host.LastActivity > 45) { _hosts.Remove(item.Key); SetSyncing(item.Key, false); continue; }
                bool failed = false;
                int initial = _connection.GetReliablePendingCount(item.Key);
                if (!UsesSteam) host.Window.Observe(initial, _connection.GetPeerSmoothedRttMs(item.Key), _clock);
                for (int i = 0; i < host.Reads.Count && CanHostSendChunk(item.Key); )
                {
                    if (!UsesSteam && _connection.GetReliablePendingCount(item.Key) - initial >= ModTransferWindow.MaxUdpBurst) break;
                    var active = host.Reads[i];
                    if (!active.Task.IsCompleted) { i++; continue; }
                    host.Reads.RemoveAt(i);
                    host.Enqueued.Remove((active.Request.File, active.Request.Chunk));
                    try
                    {
                        var frame = active.Task.GetAwaiter().GetResult();
                        _connection.SendReliable(item.Key, frame.Packet);
                        ContentBytesSent += frame.RawBytes;
                    }
                    catch (Exception ex)
                    {
                        active.Request.Kind = "error"; active.Request.Error = ex.Message;
                        Send(item.Key, PacketType.ModCompatibilityResult, active.Request);
                        _hosts.Remove(item.Key); SetSyncing(item.Key, false);
                        failed = true;
                        break;
                    }
                }
                if (failed || files == null) continue;
                if (!UsesSteam) host.Window.EndFrame(_connection.GetReliablePendingCount(item.Key));
                // Read ahead even when the transport queue is temporarily full.
                int readAhead = Math.Min(UsesSteam ? 64 : 12, Math.Max(4, 128 / _hosts.Count));
                while (host.Reads.Count < readAhead && host.Queue.Count > 0)
                {
                    var request = host.Queue.Dequeue();
                    var file = files[request.File];
                    host.Reads.Add(new HostRead
                    {
                        Request = request,
                        Task = Task.Run(() =>
                        {
                            var raw = _context.Store.ReadChunk(file, request.Chunk);
                            return (ModSyncProtocol.Chunk(request, raw), raw.Length);
                        }, _lifetime.Token)
                    });
                }
            }
        }
        private void UpdateDownload()
        {
            if (_planning?.IsCompleted == true)
            {
                var task = _planning; _planning = null; _ranges = task.GetAwaiter().GetResult();
                var files = _remote.Profile.Files.ToArray(); _total = _ranges.Sum(r => (long)ModContentStore.ChunkLength(files[r.File], r.Chunk));
                CurrentReview.DownloadBytes = _total;
                _sampleAt = _clock;
                if (_total > 0) Report(ModTransferStage.Downloading);
                if (_ranges.Count != 0) { Send(1, PacketType.ModSyncRequest, Message("begin")); _lastBegin = _clock; _beginDeadline = _clock + 30; _lastChunkReceivedAt = _clock; }
                SetStatus(_ranges.Count == 0 ? "All required files are cached. Preparing the lobby setup..." : "Downloading only missing game-mod content...");
            }
            if (_ranges == null) return;
            if (!_begun && _ranges.Count > 0)
            { if (_clock > _beginDeadline) throw new IOException("The host did not accept the transfer. Rejoin to resume cached progress."); if (_clock - _lastBegin > 5) { Send(1, PacketType.ModSyncRequest, Message("begin")); _lastBegin = _clock; } return; }
            foreach (var entry in _pending.ToArray())
            {
                var pending = entry.Value;
                if (pending.Write?.IsCompleted == true)
                { pending.Write.GetAwaiter().GetResult(); _received += pending.Bytes; _pending.Remove(entry.Key); }
                else if (pending.Write == null
                    && ((_clock - pending.SentAt > ChunkStallTimeoutSeconds && _clock - _lastChunkReceivedAt > ChunkIdleProgressSeconds)
                        || _clock - pending.SentAt > ChunkHardTimeoutSeconds))
                { if (++pending.Attempts > 3) throw new IOException("Download stalled. Retry to resume verified progress."); pending.SentAt = _clock; Request(pending.Range, 1); }
            }
            if (_building == null && _total > 0) SampleProgress();
            int maxPending = ModTransferWindow.RequestCount(UsesSteam, _rate, _connection.GetPeerSmoothedRttMs(1));
            while (_pending.Count < maxPending && _ranges.Count > 0)
            {
                var first = _ranges.Peek();
                int count = 0;
                do
                {
                    var range = _ranges.Dequeue();
                    _pending[range.File + ":" + range.Chunk] = new PendingRange { Range = range, SentAt = _clock };
                    ++count;
                }
                while (_pending.Count < maxPending && _ranges.Count > 0 && _ranges.Peek().File == first.File
                    && _ranges.Peek().Chunk == first.Chunk + count);
                Request(first, count);
            }
            if (_ranges.Count == 0 && _pending.Count == 0 && _building == null)
            {
                if (_inTransferBatch) { _inTransferBatch = false; _context.Store.EndTransferBatch(); }
                var token = _download.Token; var profile = _remote.Profile;
                Report(ModTransferStage.Verifying);
                _building = Task.Run(() => _context.Store.BuildProfile(profile, token), token); SetStatus("Verifying the complete lobby setup...");
            }
            if (_building?.IsCompleted == true)
            {
                _building.GetAwaiter().GetResult(); _building = null;
                Send(1, PacketType.ModSyncRequest, Message("complete"));
                PreparedProfile = _remote.Profile.Hash; RestartRequired = true; IsSyncInProgress = false;
                Report(ModTransferStage.Prepared);
                SetStatus("Lobby mods prepared. Restart and rejoin to load them. Your normal setup is preserved.");
            }
        }
        private void Request(Range first, int count)
        {
            var message = Message("range");
            message.File = first.File;
            message.Chunk = first.Chunk;
            message.Count = count;
            Send(1, PacketType.ModSyncRequest, message);
        }
        private void Fail(string reason)
        {
            StopSync(ModTransferStage.Failed); _helloWanted = false; SetVerified(_session.LocalPeerId, false); SetStatus(reason);
            if (_remote?.Profile != null) { CurrentReview = Review(_remote.Profile); CurrentReview.Reason = reason + "\n" + CurrentReview.Reason; OnCompatibilityMismatch?.Invoke(CurrentReview); }
            else { CurrentReview = new ModMismatchInfo { Reason = reason, CanSync = false }; OnCompatibilityMismatch?.Invoke(CurrentReview); }
        }
        private ModMismatchInfo Review(ModProfileManifest host)
        {
            string names = string.Join("\n", host.Mods.Select(m => "• " + SafeText(m.Name) + (string.IsNullOrEmpty(m.Version) ? "" : " · " + SafeText(m.Version)) + " — " + SafeText(m.Source)));
            var extras = _local?.Mods.Where(m => !host.Mods.Any(h => h.Id == m.Id)).Select(m => SafeText(m.Name)).ToArray() ?? Array.Empty<string>();
            string reason = (host.Mods.Count == 0 ? "This lobby uses no additional game mods." : "Required lobby mods, in load order:\n" + names)
                + (extras.Length > 0 ? "\nInactive only in this lobby: " + string.Join(", ", extras) : "")
                + "\nYour personal mods, Workshop files, settings and plugins stay untouched. Loaded content changes require a restart.";
            return new ModMismatchInfo { Reason = reason, CanSync = true, HostManifestHash = host.Hash, Profile = host };
        }
        private static string SafeText(string value) => (value ?? "").Replace("<", "‹").Replace(">", "›");
        public static string FormatBytes(long value) => value >= 1024L * 1024 * 1024 ? (value / (1024d * 1024 * 1024)).ToString("0.0") + " GiB"
            : value >= 1024 * 1024 ? (value / (1024d * 1024)).ToString("0.0") + " MiB" : (value / 1024d).ToString("0.0") + " KiB";
        private void SetVerified(ulong peer, bool value) { var player = _session.GetPlayer(peer); if (player != null) { player.IsModsVerified = value; if (value) player.IsModSyncing = false; } OnCompatibilityStateChanged?.Invoke(); }
        private void SetSyncing(ulong peer, bool value) { var player = _session.GetPlayer(peer); if (player != null) player.IsModSyncing = value; OnCompatibilityStateChanged?.Invoke(); }
        private void SetStatus(string value) { value = SafeText(value); if (value.Length > 2048) value = value.Substring(0, 2048); Status = value; Log.Info("MOD-SYNC", value); OnSyncStatus?.Invoke(value); }
        public void CleanupPeer(ulong peerId) { _hellos.Remove(peerId); _hosts.Remove(peerId); _lastTransfer.Remove(peerId); }
        public void Dispose()
        {
            if (_disposed) return; CancelSync(); _disposed = true; _lifetime.Cancel(); _hosts.Clear();
            if (_cacheLease != null) { try { System.IO.File.Delete(_cacheLease); } catch (IOException) { } }
            _router.Unregister(PacketType.ModManifest, OnControl); _router.Unregister(PacketType.ModCompatibilityResult, OnControl);
            _router.Unregister(PacketType.ModSyncRequest, OnControl); _router.Unregister(PacketType.ModSyncChunk, OnChunk);
        }
        public sealed class ModMismatchInfo
        {
            public string Reason, HostManifestHash;
            public bool CanSync;
            public bool ReviewPending;
            public long DownloadBytes;
            public ModProfileManifest Profile;
        }
        private sealed class Range { internal int File, Chunk; }
        private sealed class PendingRange { internal Range Range; internal float SentAt; internal int Attempts, Bytes; internal Task Write; }
        private sealed class HostRead { internal ModSyncMessage Request; internal Task<(byte[] Packet, int RawBytes)> Task; }
        private sealed class HostTransfer
        {
            internal readonly ModTransferWindow Window = new ModTransferWindow();
            internal readonly HashSet<(int File, int Chunk)> Enqueued = new HashSet<(int, int)>();
            internal readonly Queue<ModSyncMessage> Queue = new Queue<ModSyncMessage>();
            internal readonly List<HostRead> Reads = new List<HostRead>();
            internal string Operation;
            internal float LastActivity;
        }
    }
}
