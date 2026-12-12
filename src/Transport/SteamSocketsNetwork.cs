using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using Steamworks;
using Steamworks.Data;

namespace TCAMultiplayer.Transport
{
    internal enum SteamSocketEventKind { Incoming, Connected, Closed, Data }

    internal sealed class SteamSocketEvent
    {
        internal SteamSocketEventKind Kind;
        internal uint Connection;
        internal ulong SteamId;
        internal byte[] Data;
        internal NetConnectionEnd EndReason;
        internal int Generation;
    }

    internal sealed class SteamLobbyDetails
    {
        internal ulong Owner, Host;
        internal string Version;
        internal int Members, Capacity;
    }

    // The only native Steam boundary. Lifecycle tests replace I/O, not the transport logic.
    internal class SteamSocketsNetwork
    {
        internal const int VirtualPort = 42; // Keep TCAMP separate from consumers of Steam's default virtual port.
        internal const int MaxMessageBytes = 512 * 1024;
        internal const int SendBufferSizeBytes = 16 * 1024 * 1024;
        // Valve's GameNetworkingSockets SNP rate estimator clamps to SendRateMin without
        // BBR upward probing. Start at 4 MiB/s and let SteamP2PTransport's AIMD controller
        // adapt SendRateMin dynamically to the real link capacity (256 KiB/s .. 64 MiB/s).
        internal const int SendRateMinFloorBytesPerSec = 256 * 1024;
        internal const int SendRateInitialBytesPerSec = 4 * 1024 * 1024;
        internal const int SendRateMaxBytesPerSec = 64 * 1024 * 1024;
        internal const int MaxQueuedDataEvents = 2048;
        internal const long MaxQueuedDataBytes = 16 * 1024 * 1024;
        private readonly ConcurrentQueue<SteamSocketEvent> _events = new ConcurrentQueue<SteamSocketEvent>();
        private int _queuedDataEvents;
        private long _queuedDataBytes;
        private SocketManager _listener;
        private Steamworks.ConnectionManager _client;
        private volatile int _generation;

        internal virtual bool IsReady => SteamClient.IsValid;
        internal virtual ulong LocalId => IsReady ? SteamClient.SteamId.Value
            : throw new InvalidOperationException("Steam is unavailable. Start Steam and launch the game through it.");

        // The bundled Facepunch wrapper exposes per-connection configuration on
        // its internal interface. Resolve once. Never overwrite global defaults.
        private static class ConnectionSettings
        {
            internal static readonly System.Reflection.PropertyInfo Interface = typeof(SteamNetworkingUtils)
                .GetProperty("Internal", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
            internal static readonly System.Reflection.MethodInfo Set = Interface?.PropertyType.GetMethod(
                "SetConnectionConfigValueInt32", System.Reflection.BindingFlags.NonPublic
                    | System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            internal static object Key(string name)
            {
                var type = Set?.GetParameters()[1].ParameterType;
                return type?.IsEnum == true && Enum.IsDefined(type, name) ? Enum.Parse(type, name) : null;
            }
            internal static readonly object Buffer = Key("SendBufferSize"), Min = Key("SendRateMin"), Max = Key("SendRateMax");
        }
        internal static bool HasConnectionTuning => ConnectionSettings.Buffer != null
            && ConnectionSettings.Min != null && ConnectionSettings.Max != null;

        private bool _warnedTuning;
        internal virtual void UpdateSendRate(uint connection, int bytesPerSec, bool initialize = false)
        {
            if (!IsReady || connection == 0) return;
            try
            {
                if (!HasConnectionTuning) throw new InvalidOperationException("Missing Steam connection settings");
                var api = ConnectionSettings.Interface.GetValue(null);
                void Apply(object key, int value)
                {
                    if (!(bool)ConnectionSettings.Set.Invoke(api, new[] { (object)(Connection)connection, key, value }))
                        throw new InvalidOperationException("Steam refused " + key);
                }
                if (initialize)
                {
                    Apply(ConnectionSettings.Buffer, SendBufferSizeBytes);
                    Apply(ConnectionSettings.Max, SendRateMaxBytesPerSec);
                }
                Apply(ConnectionSettings.Min, Math.Max(SendRateMinFloorBytesPerSec, Math.Min(SendRateMaxBytesPerSec, bytesPerSec)));
            }
            catch (Exception ex)
            {
                if (_warnedTuning) return;
                _warnedTuning = true;
                Core.Log.Warning("STEAM", "Could not tune individual connection: " + ex.GetBaseException().Message);
            }
        }

        internal virtual void Listen()
        {
            SteamNetworkingUtils.InitRelayNetworkAccess();
            _listener = SteamNetworkingSockets.CreateRelaySocket(VirtualPort, new Listener(this, _generation));
            if ((uint)_listener.Socket == 0) throw new InvalidOperationException("Steam could not open the host connection.");
        }

        internal virtual uint Connect(ulong host)
        {
            SteamNetworkingUtils.InitRelayNetworkAccess();
            var callbacks = new Client(this, _generation, host);
            _client = SteamNetworkingSockets.ConnectRelay((SteamId)host, VirtualPort, callbacks);
            callbacks.Attach(_client);
            if (_client.Connection.Id == 0) throw new InvalidOperationException("Steam could not start the connection.");
            return _client.Connection.Id;
        }

        internal virtual bool Accept(uint connection) => ((Connection)connection).Accept() == Result.OK;
        private int _reliableSendFailCount;
        internal virtual bool Send(uint connection, byte[] data, bool reliable)
        {
            var result = ((Connection)connection).SendMessage(data,
                (reliable ? SendType.Reliable : SendType.Unreliable | SendType.NoDelay) | SendType.NoNagle);
            if (result == Result.OK) return true;
            if (reliable)
            {
                int count = System.Threading.Interlocked.Increment(ref _reliableSendFailCount);
                if (count <= 5 || count % 50 == 0)
                    Core.Log.Warning("STEAM", $"Steam reliable SendMessage failed ({result}, len={data?.Length ?? 0}, count={count})");
            }
            return false;
        }

        internal virtual void Close(uint connection, string reason)
        {
            if (connection == 0) return;
            if (_client?.Connection.Id == connection) _client = null;
            if (IsReady) ((Connection)connection).Close(false, 0, reason);
        }

        internal virtual void Pump()
        {
            _listener?.Receive(256, false);
            _client?.Receive(256, false);
        }

        internal virtual bool TryRead(out SteamSocketEvent message)
        {
            while (_events.TryDequeue(out message))
            {
                if (message.Kind == SteamSocketEventKind.Data && message.Data != null)
                    ReleaseQueuedDataBudget(message.Data.Length);
                if (message.Generation == _generation) return true;
            }
            message = null; return false;
        }
        internal virtual ConnectionStatus? Status(uint connection) => ((Connection)connection).QuickStatus();

        internal virtual void Stop()
        {
            _generation++;
            var client = _client; var listener = _listener;
            _client = null; _listener = null;
            while (_events.TryDequeue(out _)) { }
            System.Threading.Interlocked.Exchange(ref _queuedDataEvents, 0);
            System.Threading.Interlocked.Exchange(ref _queuedDataBytes, 0);
            if (!IsReady) return;
            try { client?.Close(); }
            finally { listener?.Close(); }
        }

        internal virtual Task<Lobby?> CreateLobby(int members) => SteamMatchmaking.CreateLobbyAsync(members);
        internal virtual async Task<Lobby?> FindLobby(ulong host)
        {
            var lobbies = await SteamMatchmaking.LobbyList
                .WithKeyValue("game", "TCAMP")
                .WithKeyValue("host_steamid", host.ToString())
                .FilterDistanceWorldwide()
                .RequestAsync();
            if (lobbies != null)
            {
                for (int i = 0; i < lobbies.Length; i++)
                {
                    var candidate = lobbies[i];
                    if (candidate.Owner.Id.Value == host) return candidate;
                }
                if (lobbies.Length > 0) return lobbies[0];
            }
            return await FindFriendLobby(host);
        }

        internal virtual async Task<Lobby?> FindLobbyById(ulong lobbyId, ulong host)
        {
            if (lobbyId == 0 || !IsReady) return null;
            var candidate = new Lobby(lobbyId);
            if (!await RefreshLobbyDataAsync(candidate)) return null;
            var details = Describe(candidate);
            if (details.Owner == 0 && details.Host == 0 && string.IsNullOrEmpty(details.Version)) return null;
            if (host != 0 && details.Host != 0 && details.Host != host && details.Owner != host) return null;
            return candidate;
        }

        private async Task<Lobby?> FindFriendLobby(ulong host)
        {
            if (host == 0 || !IsReady) return null;
            Lobby? candidate = null;
            try
            {
                var direct = new Friend(host);
                candidate = direct.GameInfo?.Lobby;
                if (!candidate.HasValue)
                {
                    foreach (var friend in SteamFriends.GetFriends())
                    {
                        if (friend.Id.Value != host) continue;
                        candidate = friend.GameInfo?.Lobby;
                        break;
                    }
                }
            }
            catch { return null; }
            if (!candidate.HasValue || candidate.Value.Id.Value == 0) return null;
            await RefreshLobbyDataAsync(candidate.Value);
            return candidate;
        }

        internal static async Task<bool> RefreshLobbyDataAsync(Lobby lobby, int timeoutMs = 3000)
        {
            if (lobby.Id.Value == 0) return false;
            var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            Action<Lobby> handler = updated =>
            {
                if (updated.Id.Value == lobby.Id.Value) tcs.TrySetResult(true);
            };
            SteamMatchmaking.OnLobbyDataChanged += handler;
            try
            {
                if (!lobby.Refresh()) return false;
                var completed = await Task.WhenAny(tcs.Task, Task.Delay(timeoutMs));
                return completed == tcs.Task && tcs.Task.Result;
            }
            catch { return false; }
            finally { SteamMatchmaking.OnLobbyDataChanged -= handler; }
        }
        internal virtual Task<RoomEnter> JoinLobby(Lobby lobby) => lobby.Join();
        internal virtual void LeaveLobby(Lobby lobby) { if (IsReady) lobby.Leave(); }
        internal virtual SteamLobbyDetails Describe(Lobby lobby)
        {
            ulong.TryParse(lobby.GetData("host_steamid"), out ulong host);
            return new SteamLobbyDetails { Owner = lobby.Owner.Id.Value, Host = host,
                Version = lobby.GetData("version") ?? "", Members = lobby.MemberCount, Capacity = lobby.MaxMembers };
        }
        internal virtual bool HasMember(Lobby lobby, ulong peer) => lobby.Members.Any(m => m.Id.Value == peer);
        internal virtual void PublishLobby(Lobby lobby, string version, string name, string map, bool friendsOnly)
        {
            if (!lobby.SetData("game", "TCAMP") || !lobby.SetData("name", name)
                || !lobby.SetData("host_name", SteamClient.Name ?? "Host")
                || !lobby.SetData("version", version) || !lobby.SetData("host_steamid", LocalId.ToString())
                || !lobby.SetData("map", map ?? ""))
                throw new InvalidOperationException("Steam could not publish the lobby details.");
            lobby.SetData("mod_version", Core.PluginMetadata.DisplayVersion);
            bool visible = friendsOnly ? lobby.SetFriendsOnly() : lobby.SetPublic();
            if (!visible || !lobby.SetJoinable(true)) throw new InvalidOperationException("Steam could not open the lobby.");
        }
        internal virtual void UpdateMap(Lobby lobby, string map) => lobby.SetData("map", map ?? "");
        internal virtual void UpdateCapacity(Lobby lobby, int members) => lobby.MaxMembers = Math.Max(1, members);

        private void ReleaseQueuedDataBudget(int size)
        {
            if (System.Threading.Interlocked.Decrement(ref _queuedDataEvents) < 0)
                System.Threading.Interlocked.Exchange(ref _queuedDataEvents, 0);
            if (System.Threading.Interlocked.Add(ref _queuedDataBytes, -size) < 0)
                System.Threading.Interlocked.Exchange(ref _queuedDataBytes, 0);
        }

        private bool Enqueue(int generation, SteamSocketEvent message)
        {
            message.Generation = generation;
            if (generation != _generation) return false;
            _events.Enqueue(message);
            return true;
        }

        private void Message(int generation, uint connection, ulong peer, IntPtr data, int size)
        {
            if (generation != _generation || data == IntPtr.Zero || size <= 0 || size > MaxMessageBytes) return;
            int eventsNow = System.Threading.Interlocked.Increment(ref _queuedDataEvents);
            long bytesNow = System.Threading.Interlocked.Add(ref _queuedDataBytes, size);
            if (eventsNow > MaxQueuedDataEvents || bytesNow > MaxQueuedDataBytes)
            {
                ReleaseQueuedDataBudget(size);
                return;
            }
            var bytes = new byte[size];
            Marshal.Copy(data, bytes, 0, size);
            if (!Enqueue(generation, new SteamSocketEvent { Kind = SteamSocketEventKind.Data,
                Connection = connection, SteamId = peer, Data = bytes }))
                ReleaseQueuedDataBudget(size);
        }

        private sealed class Listener : ISocketManager
        {
            private readonly SteamSocketsNetwork _owner;
            private readonly int _generation;
            internal Listener(SteamSocketsNetwork owner, int generation) { _owner = owner; _generation = generation; }
            public void OnConnecting(Connection connection, ConnectionInfo info) => Change(SteamSocketEventKind.Incoming, connection, info);
            public void OnConnected(Connection connection, ConnectionInfo info) => Change(SteamSocketEventKind.Connected, connection, info);
            public void OnDisconnected(Connection connection, ConnectionInfo info) => Change(SteamSocketEventKind.Closed, connection, info);
            private void Change(SteamSocketEventKind kind, Connection connection, ConnectionInfo info)
                => _owner.Enqueue(_generation, new SteamSocketEvent { Kind = kind, Connection = connection.Id,
                    SteamId = info.Identity.IsSteamId ? info.Identity.SteamId.Value : 0, EndReason = info.EndReason });
            public void OnMessage(Connection connection, NetIdentity identity, IntPtr data, int size, long messageNum, long recvTime, int channel)
                => _owner.Message(_generation, connection.Id, identity.IsSteamId ? identity.SteamId.Value : 0, data, size);
        }

        private sealed class Client : IConnectionManager
        {
            private readonly SteamSocketsNetwork _owner;
            private readonly int _generation;
            private readonly ulong _host;
            private Steamworks.ConnectionManager _manager;
            private readonly object _gate = new object();
            private readonly Queue<(SteamSocketEventKind Kind, ConnectionInfo Info)> _early = new Queue<(SteamSocketEventKind, ConnectionInfo)>();
            internal Client(SteamSocketsNetwork owner, int generation, ulong host) { _owner = owner; _generation = generation; _host = host; }
            public void OnConnecting(ConnectionInfo info) { }
            public void OnConnected(ConnectionInfo info) => Change(SteamSocketEventKind.Connected, info);
            public void OnDisconnected(ConnectionInfo info) => Change(SteamSocketEventKind.Closed, info);
            internal void Attach(Steamworks.ConnectionManager manager)
            {
                lock (_gate)
                {
                    _manager = manager;
                    while (_early.Count > 0) { var change = _early.Dequeue(); Publish(change.Kind, change.Info); }
                }
            }
            private void Change(SteamSocketEventKind kind, ConnectionInfo info)
            {
                lock (_gate)
                {
                    if (_manager == null) _early.Enqueue((kind, info));
                    else Publish(kind, info);
                }
            }
            private void Publish(SteamSocketEventKind kind, ConnectionInfo info)
                => _owner.Enqueue(_generation, new SteamSocketEvent { Kind = kind, Connection = _manager.Connection.Id,
                    SteamId = info.Identity.IsSteamId ? info.Identity.SteamId.Value : _host, EndReason = info.EndReason });
            public void OnMessage(IntPtr data, int size, long messageNum, long recvTime, int channel)
                => _owner.Message(_generation, _manager?.Connection.Id ?? 0, _host, data, size);
        }
    }
}
