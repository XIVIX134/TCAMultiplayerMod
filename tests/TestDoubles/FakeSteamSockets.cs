using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Steamworks;
using Steamworks.Data;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Tests.TestDoubles
{
    // Simulates only the Steam API. Tests exercise the production transport and session code.
    internal sealed class FakeSteamHub
    {
        internal sealed class Room
        {
            internal Lobby Lobby;
            internal ulong Owner;
            internal ulong Host;
            internal int Capacity;
            internal string Version = "";
            internal bool FriendsOnly;
            internal readonly HashSet<ulong> Members = new HashSet<ulong>();
        }
        private sealed class PacedMessage
        {
            internal long DeliverAtMs;
            internal byte[] Data;
        }
        private sealed class Link
        {
            internal FakeSteamSockets Local, Remote;
            internal uint Other;
            internal bool Connected, Closed;
            internal readonly Queue<byte[]> PendingSend = new Queue<byte[]>();
            internal readonly Queue<PacedMessage> InFlight = new Queue<PacedMessage>();
            internal long LastPaceMs;
            internal double TokenBytes;
            internal int PendingBytes;
            internal int InFlightBytes;
        }
        internal long Now;
        private uint _nextConnection = 1;
        private ulong _nextLobby = 1000;
        internal readonly Dictionary<ulong, FakeSteamSockets> Backends = new Dictionary<ulong, FakeSteamSockets>();
        internal readonly Dictionary<ulong, Room> Rooms = new Dictionary<ulong, Room>();
        private readonly Dictionary<uint, Link> _links = new Dictionary<uint, Link>();

        internal FakeSteamSockets Create(ulong id)
        { var backend = new FakeSteamSockets(this, id); Backends[id] = backend; return backend; }
        internal Lobby NewLobby(ulong owner, int capacity)
        {
            object boxed = default(Lobby);
            typeof(Lobby).GetProperty("Id").SetValue(boxed, (SteamId)_nextLobby++, null);
            var lobby = (Lobby)boxed;
            var room = new Room { Lobby = lobby, Owner = owner, Host = owner, Capacity = capacity };
            room.Members.Add(owner); Rooms.Add(lobby.Id.Value, room); return lobby;
        }
        internal uint Connect(FakeSteamSockets client, ulong host)
        {
            var server = Backends[host];
            uint outgoing = _nextConnection++, incoming = _nextConnection++;
            _links[outgoing] = new Link { Local = client, Remote = server, Other = incoming };
            _links[incoming] = new Link { Local = server, Remote = client, Other = outgoing };
            server.Enqueue(SteamSocketEventKind.Incoming, incoming, client.AccountId);
            return outgoing;
        }
        internal bool Accept(uint connection)
        {
            var link = _links[connection];
            if (link.Closed) return false;
            link.Connected = _links[link.Other].Connected = true;
            link.Local.Enqueue(SteamSocketEventKind.Connected, connection, link.Remote.AccountId);
            link.Remote.Enqueue(SteamSocketEventKind.Connected, link.Other, link.Local.AccountId);
            return true;
        }
        internal bool Send(uint connection, byte[] data, bool reliable = true)
        {
            if (!_links.TryGetValue(connection, out var link) || !link.Connected || link.Closed || link.Local.FailSend) return false;
            if (link.Local.PacedBytesPerSec > 0)
            {
                int totalQueued = link.PendingBytes + link.InFlightBytes;
                if (link.Local.SendBufferCapBytes > 0 && totalQueued + data.Length > link.Local.SendBufferCapBytes)
                {
                    link.Local.LimitExceededDrops++;
                    return false;
                }
                if (link.PendingSend.Count == 0 && link.LastPaceMs < Now)
                {
                    link.LastPaceMs = Now;
                    link.TokenBytes = Math.Min(link.TokenBytes, data.Length);
                }
                link.PendingSend.Enqueue((byte[])data.Clone());
                link.PendingBytes += data.Length;
                int peak = link.PendingBytes + link.InFlightBytes;
                if (peak > link.Local.PeakPendingReliableBytes)
                    link.Local.PeakPendingReliableBytes = peak;
                return true;
            }
            link.Remote.Events.Enqueue(new SteamSocketEvent { Kind = SteamSocketEventKind.Data,
                Connection = link.Other, SteamId = link.Local.AccountId, Data = (byte[])data.Clone() });
            return true;
        }
        internal void FlushPaced()
        {
            foreach (var entry in _links)
            {
                var link = entry.Value;
                if (link.Closed)
                {
                    link.PendingSend.Clear();
                    link.InFlight.Clear();
                    link.PendingBytes = 0;
                    link.InFlightBytes = 0;
                    continue;
                }
                if (link.Local.PacedBytesPerSec > 0)
                {
                    long dt = Math.Max(0, Now - link.LastPaceMs);
                    link.LastPaceMs = Now;
                    int rate = link.Local.ConnectionRates.TryGetValue(entry.Key, out var tuned) ? tuned : link.Local.LastUpdatedSendRate;
                    int effectiveRate = link.Local.RespectSendRateCap && rate > 0
                        ? Math.Min(link.Local.PacedBytesPerSec, rate)
                        : link.Local.PacedBytesPerSec;
                    // Idle time is not upload credit. Pump runs before Send on each frame.
                    if (dt > 0 && link.PendingSend.Count != 0)
                        link.TokenBytes = Math.Min(effectiveRate * 0.25 + 65536.0, link.TokenBytes + effectiveRate * (dt / 1000.0));
                    while (link.PendingSend.Count > 0)
                    {
                        var next = link.PendingSend.Peek();
                        if (link.TokenBytes < next.Length) break;
                        link.TokenBytes -= next.Length;
                        link.PendingSend.Dequeue();
                        link.PendingBytes = Math.Max(0, link.PendingBytes - next.Length);
                        link.InFlight.Enqueue(new PacedMessage { DeliverAtMs = Now + link.Local.OneWayLatencyMs, Data = next });
                        link.InFlightBytes += next.Length;
                    }
                    if (link.PendingSend.Count == 0) link.TokenBytes = 0;
                }
                while (link.InFlight.Count > 0 && link.InFlight.Peek().DeliverAtMs <= Now)
                {
                    var msg = link.InFlight.Dequeue();
                    link.InFlightBytes = Math.Max(0, link.InFlightBytes - msg.Data.Length);
                    link.Remote.Events.Enqueue(new SteamSocketEvent { Kind = SteamSocketEventKind.Data,
                        Connection = link.Other, SteamId = link.Local.AccountId, Data = msg.Data });
                }
            }
        }
        internal ConnectionStatus? Status(uint connection)
        {
            if (!_links.TryGetValue(connection, out var link) || link.Closed) return null;
            if (link.Local.PacedBytesPerSec <= 0) return null;
            object boxed = default(ConnectionStatus);
            var type = typeof(ConnectionStatus);
            type.GetField("cbPendingReliable", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(boxed, link.PendingBytes);
            type.GetField("cbSentUnackedReliable", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(boxed, link.InFlightBytes);
            type.GetField("ping", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(boxed, link.Local.OneWayLatencyMs * 2);
            type.GetField("connectionQualityLocal", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(boxed, link.Local.ReportedQualityLocal);
            type.GetField("connectionQualityRemote", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(boxed, link.Local.ReportedQualityRemote);
            return (ConnectionStatus)boxed;
        }
        internal void Close(uint connection)
        {
            if (!_links.TryGetValue(connection, out var link) || link.Closed) return;
            link.Closed = _links[link.Other].Closed = true;
            link.Remote.Enqueue(SteamSocketEventKind.Closed, link.Other, link.Local.AccountId, NetConnectionEnd.App_Generic);
        }
        internal void Drop(uint connection, NetConnectionEnd reason = NetConnectionEnd.Misc_Timeout)
        {
            var link = _links[connection];
            link.Closed = _links[link.Other].Closed = true;
            link.Local.Enqueue(SteamSocketEventKind.Closed, connection, link.Remote.AccountId, reason);
            link.Remote.Enqueue(SteamSocketEventKind.Closed, link.Other, link.Local.AccountId, reason);
        }
        internal void Stop(FakeSteamSockets network)
        { foreach (var entry in _links.Where(p => p.Value.Local == network).ToArray()) Close(entry.Key); network.Events.Clear(); }
    }

    internal sealed class FakeSteamSockets : SteamSocketsNetwork
    {
        private readonly FakeSteamHub _hub;
        private readonly ulong _id;
        internal readonly Queue<SteamSocketEvent> Events = new Queue<SteamSocketEvent>();
        internal readonly List<uint> Closed = new List<uint>();
        internal readonly List<ulong> LeftLobbies = new List<ulong>();
        internal readonly List<byte[]> Sent = new List<byte[]>();
        internal readonly List<bool> ReliableSends = new List<bool>();
        internal TaskCompletionSource<Lobby?> DelayedCreate;
        internal TaskCompletionSource<RoomEnter> DelayedJoin;
        internal Task<RoomEnter> ActiveJoin;
        internal int ConnectCalls, JoinCalls, FindLobbyCalls, FindLobbyByIdCalls, ConnectFailures, ListenCalls, StopCalls, IdentityReads, UnavailableIdentityReads;
        internal int PacedBytesPerSec, OneWayLatencyMs, SendBufferCapBytes, LimitExceededDrops, PeakPendingReliableBytes, LastUpdatedSendRate;
        internal bool RespectSendRateCap;
        internal float ReportedQualityLocal = -1f, ReportedQualityRemote = -1f;
        internal uint LatestConnection;
        internal bool FailSend, FailPublish, HideRemoteMembership, HideOwnerBeforeJoin, ForceZeroOwner, FailListen, LoseReadyOnListenFailure, ThrowIdentityWhileReady;
        internal bool Ready = true;
        // Remote callback metadata does not call the local Steam API.
        internal ulong AccountId => _id;
        internal FakeSteamSockets(FakeSteamHub hub, ulong id) { _hub = hub; _id = id; }
        internal override bool IsReady => Ready;
        internal override ulong LocalId
        {
            get
            {
                IdentityReads++;
                if (!Ready) { UnavailableIdentityReads++; throw new NullReferenceException("Steam user interface is unavailable"); }
                if (ThrowIdentityWhileReady) throw new InvalidOperationException("Steam identity failed");
                return _id;
            }
        }
        internal override void Listen()
        {
            ListenCalls++;
            if (!FailListen) return;
            if (LoseReadyOnListenFailure) Ready = false;
            throw new InvalidOperationException("Steam listener failed");
        }
        internal override uint Connect(ulong host)
        {
            ConnectCalls++;
            if (ConnectFailures-- > 0) throw new InvalidOperationException("Temporary route failure");
            return LatestConnection = _hub.Connect(this, host);
        }
        internal override bool Accept(uint connection) => _hub.Accept(connection);
        internal override bool Send(uint connection, byte[] data, bool reliable)
        { Sent.Add((byte[])data.Clone()); ReliableSends.Add(reliable); return _hub.Send(connection, data, reliable); }
        internal override void Close(uint connection, string reason) { Closed.Add(connection); _hub.Close(connection); }
        internal override void Pump() { _hub.FlushPaced(); }
        internal override bool TryRead(out SteamSocketEvent message)
        { message = Events.Count == 0 ? null : Events.Dequeue(); return message != null; }
        internal override ConnectionStatus? Status(uint connection) => _hub.Status(connection);
        internal override void Stop() { StopCalls++; if (Ready) _hub.Stop(this); else Events.Clear(); }
        internal override Task<Lobby?> CreateLobby(int capacity) => DelayedCreate?.Task ?? Task.FromResult<Lobby?>(_hub.NewLobby(_id, capacity));
        internal override Task<Lobby?> FindLobby(ulong host)
        {
            FindLobbyCalls++;
            // Public LobbyList omits FriendsOnly rooms, matching real Steam matchmaking behavior.
            return Task.FromResult(_hub.Rooms.Values.Where(r => r.Owner == host && !r.FriendsOnly).Select(r => (Lobby?)r.Lobby).FirstOrDefault());
        }
        internal override Task<Lobby?> FindLobbyById(ulong lobbyId, ulong host)
        {
            FindLobbyByIdCalls++;
            if (_hub.Rooms.TryGetValue(lobbyId, out var room) && (host == 0 || room.Owner == host))
                return Task.FromResult<Lobby?>(room.Lobby);
            return Task.FromResult<Lobby?>(null);
        }
        internal override Task<RoomEnter> JoinLobby(Lobby lobby) { JoinCalls++; return ActiveJoin = Join(lobby); }
        private async Task<RoomEnter> Join(Lobby lobby)
        {
            var result = DelayedJoin == null ? RoomEnter.Success : await DelayedJoin.Task;
            if (result == RoomEnter.Success) _hub.Rooms[lobby.Id.Value].Members.Add(_id);
            return result;
        }
        internal override void LeaveLobby(Lobby lobby) { LeftLobbies.Add(lobby.Id.Value); _hub.Rooms[lobby.Id.Value].Members.Remove(_id); }
        internal override SteamLobbyDetails Describe(Lobby lobby)
        {
            var room = _hub.Rooms[lobby.Id.Value];
            ulong owner = ForceZeroOwner || (HideOwnerBeforeJoin && !room.Members.Contains(_id)) ? 0UL : room.Owner;
            return new SteamLobbyDetails { Owner = owner, Host = room.Host, Version = room.Version,
                Capacity = room.Capacity, Members = room.Members.Count };
        }
        internal override bool HasMember(Lobby lobby, ulong peer)
            => (!HideRemoteMembership || peer == _id) && _hub.Rooms[lobby.Id.Value].Members.Contains(peer);
        internal override void PublishLobby(Lobby lobby, string version, string name, string map, bool friendsOnly)
        {
            if (FailPublish) throw new InvalidOperationException("Publication failed");
            var room = _hub.Rooms[lobby.Id.Value];
            room.Version = version;
            room.FriendsOnly = friendsOnly;
        }
        internal override void UpdateMap(Lobby lobby, string map) { }
        internal readonly Dictionary<uint, int> ConnectionRates = new Dictionary<uint, int>();
        internal override void UpdateSendRate(uint connection, int bytesPerSec, bool initialize = false)
        { ConnectionRates[connection] = LastUpdatedSendRate = bytesPerSec; }
        internal override void UpdateCapacity(Lobby lobby, int members)
        { _hub.Rooms[lobby.Id.Value].Capacity = Math.Max(1, members); }
        internal void Enqueue(SteamSocketEventKind kind, uint connection, ulong peer, NetConnectionEnd reason = NetConnectionEnd.Invalid)
            => Events.Enqueue(new SteamSocketEvent { Kind = kind, Connection = connection, SteamId = peer, EndReason = reason });
    }
}
