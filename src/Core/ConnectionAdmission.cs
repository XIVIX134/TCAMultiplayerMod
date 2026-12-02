using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Transport;

namespace TCAMultiplayer.Core
{
    public partial class ConnectionManager
    {
        internal const double RejoinReservationSeconds = 180;
        internal const int PendingRecoveryConnections = 2;
        private const int MaxRejectedConnections = 4;
        private const double RejectedGraceSeconds = 2.0;
        private const double RejectedAckCloseSeconds = 0.25;
        private const double AdmissionWelcomeMinIntervalSeconds = 1.0;
        private readonly Dictionary<ulong, ulong> _peerByWire = new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, ulong> _wireByPeer = new Dictionary<ulong, ulong>();
        private readonly Dictionary<ulong, double> _pendingAdmission = new Dictionary<ulong, double>();
        private readonly Dictionary<ulong, double> _rejectedAdmission = new Dictionary<ulong, double>();
        private readonly Dictionary<ulong, double> _lastAdmissionReplyAt = new Dictionary<ulong, double>();
        private readonly Dictionary<ulong, string> _admissionAttempts = new Dictionary<ulong, string>();
        private readonly HashSet<ulong> _returningWires = new HashSet<ulong>();
        private double _sessionClock;
        private float _admissionSweepElapsed;
        private ulong _nextPlayerId = 2;
        private string _joinAttempt, _resumeToken, _resumeAddress, _resumeTransport;
        private int _resumePort;
        private ulong _resumeSession, _resumeSteamLobbyId;
        private SessionRecoveryStore _recoveryStore;
        private DateTime _resumeExpiresUtc = DateTime.MaxValue;
        private float _recoveryElapsed;
        internal string JoinAttempt => _joinAttempt;
        public bool CanReconnect => _session == null && !string.IsNullOrEmpty(_resumeToken) && DateTime.UtcNow < _resumeExpiresUtc
            && (_resumeTransport == _transport.GetType().FullName || _resumeTransport == typeof(DirectUdpTransport).FullName
                || _resumeTransport == typeof(SteamP2PTransport).FullName);

        public void Reconnect()
        {
            if (!CanReconnect) return;
            try
            {
                if (_resumeTransport != _transport.GetType().FullName)
                    SetTransport(_resumeTransport == typeof(SteamP2PTransport).FullName ? (ITransport)new SteamP2PTransport(_config) : new DirectUdpTransport(_config));
                if (_transport is SteamP2PTransport steam && _resumeSteamLobbyId != 0)
                    steam.PrepareLobbyIdJoin(_resumeSteamLobbyId);
                JoinSession(_resumeAddress, _resumePort);
            }
            catch (Exception ex) { FailSession("Could not reconnect: " + ex.Message); }
        }

        internal void ConfigureRecoveryStore(string root)
        {
            _recoveryStore = new SessionRecoveryStore(root, _config.ModVersion);
            var ticket = _recoveryStore.Read(); if (ticket == null) return;
            _resumeAddress = ticket.Address; _resumePort = ticket.Port; _resumeToken = ticket.Token;
            _resumeSession = ticket.Session; _resumeSteamLobbyId = ticket.SteamLobbyId;
            _resumeTransport = ticket.Transport; _resumeExpiresUtc = ticket.ExpiresUtc;
        }

        private void SaveRecovery()
        {
            if (string.IsNullOrEmpty(_resumeToken) || _session?.IsHost != false || _session.SessionId != _resumeSession) return;
            _resumeExpiresUtc = DateTime.UtcNow.AddSeconds(RejoinReservationSeconds + 60);
            _recoveryStore?.Write(new SessionRecoveryTicket { Address = _resumeAddress, Port = _resumePort,
                Token = _resumeToken, Session = _resumeSession, SteamLobbyId = _resumeSteamLobbyId,
                Transport = _resumeTransport, ExpiresUtc = _resumeExpiresUtc });
            _recoveryElapsed = 0;
        }

        private ulong WirePeer(ulong peer) => _wireByPeer.TryGetValue(peer, out var wire) ? wire : _session?.IsHost == true ? 0 : peer;
        private void ConfigureTransportAdmission()
        {
            if (_transport is ITransportAdmission admission)
            {
                admission.CanAcceptPendingConnection = () => _session?.IsHost == true
                    && _session.PlayerCount > 1
                    && _pendingAdmission.Count < PendingRecoveryConnections
                    && _rejectedAdmission.Count < MaxRejectedConnections;
                admission.IsAdmittedWire = wire => _peerByWire.ContainsKey(wire);
            }
        }
        private void ClearAdmission()
        {
            _peerByWire.Clear(); _wireByPeer.Clear(); _pendingAdmission.Clear(); _rejectedAdmission.Clear();
            _lastAdmissionReplyAt.Clear(); _admissionAttempts.Clear(); _returningWires.Clear();
            _nextPlayerId = 2; _sessionClock = 0; _admissionSweepElapsed = 0; InvalidateConnectedPeersSnapshot();
        }

        private void AdmissionContact(ulong wire)
        {
            if (_session == null) return;
            if (_session.IsHost)
            {
                if (!_peerByWire.ContainsKey(wire)) _pendingAdmission[wire] = _sessionClock;
                return;
            }
            if (wire != 1) return;
            _transportConnectedAwaitingWelcome = true;
            SetStatusMessage("Connected to host; checking session...");
            bool resume = DateTime.UtcNow < _resumeExpiresUtc && _resumeAddress == _pendingJoinAddress && _resumePort == _pendingJoinPort
                && _resumeTransport == _transport.GetType().FullName;
            _reliability.SendReliable(1, new SessionHello { Attempt = _joinAttempt,
                Session = resume ? _resumeSession : 0, ResumeToken = resume ? _resumeToken : "" }.Encode());
        }

        private bool ReceiveAdmission(ulong wire, byte[] data)
        {
            if (_session?.IsHost != true || data == null || data.Length == 0
                || data[0] != (byte)PacketType.SessionHello) return false;
            var hello = SessionHello.Decode(data);
            if (hello == null) return true;
            if (_peerByWire.TryGetValue(wire, out ulong known))
            {
                if (_admissionAttempts.TryGetValue(wire, out var attempt) && attempt == hello.Attempt
                    && (!_lastAdmissionReplyAt.TryGetValue(wire, out double lastReply)
                        || _sessionClock - lastReply >= AdmissionWelcomeMinIntervalSeconds))
                {
                    _lastAdmissionReplyAt[wire] = _sessionClock;
                    SendAdmissionWelcome(wire, _session.GetPlayer(known), hello.Attempt, _returningWires.Contains(wire));
                }
                return true;
            }
            if (_rejectedAdmission.ContainsKey(wire)) return true;
            if (!_pendingAdmission.ContainsKey(wire)) return true;
            PlayerInfo player = null;
            if (hello.Session == _session.SessionId && !string.IsNullOrEmpty(hello.ResumeToken))
            {
                player = _session.Players.Values.FirstOrDefault(p => p.ResumeToken == hello.ResumeToken);
                if (player != null && !player.IsConnected && _sessionClock - player.DisconnectedAt > RejoinReservationSeconds)
                { RejectAdmission(wire, hello.Attempt, "Your place in this session has expired. Join again as a new player."); return true; }
                if (player != null && player.IsConnected)
                {
                    if (!_wireByPeer.TryGetValue(player.PeerId, out ulong previousWire)) return true;
                    // The private, session-bound proof authorizes replacement, even
                    // before a crashed connection times out. Revoke its routing first.
                    // Cleanup is idempotent when a transport defers its disconnect event.
                    HandlePeerDisconnected(previousWire);
                    _transport.DisconnectPeer(previousWire);
                }
            }
            bool returning = player != null;
            if (player == null)
            {
                int connectionLimit = (_transport as ITransportAdmission)?.ConnectionLimit ?? _config.MaxConnections;
                if (_session.PlayerCount >= _session.MaxPlayersTotal
                    || (connectionLimit >= 0 && _session.PlayerCount - 1 >= connectionLimit))
                { RejectAdmission(wire, hello.Attempt, "This lobby is full, including places reserved for reconnecting players."); return true; }
                while (_session.GetPlayer(_nextPlayerId) != null) _nextPlayerId++;
                player = _session.AddPlayer(_nextPlayerId++, "Joining player");
                var token = new byte[32];
                using (var random = RandomNumberGenerator.Create()) random.GetBytes(token);
                player.ResumeToken = BitConverter.ToString(token).Replace("-", "");
            }
            player.IsConnected = true; player.IsModsVerified = false; player.IsModSyncing = false;
            player.IsLoaded = false; player.IsReady = false;
            player.IsJoiningMission = player.ParticipatedMatch == _session.MatchId && _session.MatchId != 0;
            _peerByWire.Add(wire, player.PeerId); _wireByPeer.Add(player.PeerId, wire);
            _admissionAttempts[wire] = hello.Attempt; _pendingAdmission.Remove(wire);
            _lastAdmissionReplyAt[wire] = _sessionClock;
            if (returning) _returningWires.Add(wire);
            InvalidateConnectedPeersSnapshot();
            SendAdmissionWelcome(wire, player, hello.Attempt, returning);
            return true;
        }

        private void SendAdmissionWelcome(ulong wire, PlayerInfo player, string attempt, bool returning)
        {
            if (player == null) return;
            _reliability.SendReliable(wire, PacketSerializer.Serialize(PacketType.LobbyWelcome,
                PacketSerializer.SerializeLobbyWelcome(new LobbyWelcomePacket { AssignedPeerId = player.PeerId,
                    HostName = _session.HostName, SessionId = _session.SessionId, Attempt = attempt,
                    ResumeToken = player.ResumeToken, Returning = returning })));
        }

        internal bool AcceptAdmissionWelcome(LobbyWelcomePacket packet)
        {
            if (packet.Attempt == _joinAttempt && packet.AssignedPeerId == 0)
            { FailSession(packet.HostName); return false; }
            if (packet.Attempt != _joinAttempt || packet.ResumeToken?.Length != 64) return false;
            if (!TryCompleteLobbyWelcome(1, packet.AssignedPeerId, packet.SessionId)) return false;
            _resumeSession = packet.SessionId; _resumeToken = packet.ResumeToken;
            _resumeAddress = _pendingJoinAddress; _resumePort = _pendingJoinPort;
            _resumeTransport = _transport.GetType().FullName;
            _resumeSteamLobbyId = (_transport as SteamP2PTransport)?.CurrentLobbyId ?? 0;
            _session.IsReturningPlayer = packet.Returning;
            SaveRecovery();
            return true;
        }

        private void RejectAdmission(ulong wire, string attempt, string reason)
        {
            // Release the pending slot immediately so returning players are not
            // blocked, send one reliable refusal, and close once ACKed or expired.
            _pendingAdmission.Remove(wire);
            if (_rejectedAdmission.ContainsKey(wire)) return;
            _rejectedAdmission[wire] = _sessionClock;
            _reliability.SendReliable(wire, PacketSerializer.Serialize(PacketType.LobbyWelcome,
                PacketSerializer.SerializeLobbyWelcome(new LobbyWelcomePacket { Attempt = attempt,
                    SessionId = _session.SessionId, HostName = reason, AssignedPeerId = 0 })));
        }

        private void UpdateAdmission(float delta)
        {
            if (_session?.IsHost == false)
            { _recoveryElapsed += Math.Max(0, delta); if (_recoveryElapsed >= 30) SaveRecovery(); }
            if (_session?.IsHost != true) return;
            _sessionClock += Math.Max(0, delta);
            _admissionSweepElapsed += Math.Max(0, delta);
            if (_admissionSweepElapsed < .25f) return;
            _admissionSweepElapsed = 0;
            foreach (var pair in _pendingAdmission.ToArray())
                if (_sessionClock - pair.Value > 15) { _pendingAdmission.Remove(pair.Key); _transport.DisconnectPeer(pair.Key); }
            foreach (var pair in _rejectedAdmission.ToArray())
            {
                double elapsed = _sessionClock - pair.Value;
                if (elapsed >= RejectedGraceSeconds
                    || (elapsed >= RejectedAckCloseSeconds && _reliability.GetPendingCount(pair.Key) == 0))
                {
                    _rejectedAdmission.Remove(pair.Key);
                    _reliability.RemovePeer(pair.Key);
                    _transport.DisconnectPeer(pair.Key);
                }
            }
            foreach (var player in _session.Players.Values)
                if (!player.IsConnected && _sessionClock - player.DisconnectedAt >= RejoinReservationSeconds)
                { _session.RemovePlayer(player.PeerId); OnPeerLeft?.Invoke(player.PeerId); }
        }
    }
}
