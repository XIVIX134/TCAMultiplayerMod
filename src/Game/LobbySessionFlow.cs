using System;
using System.Collections.Generic;
using System.Linq;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;

namespace TCAMultiplayer.Game
{
    public partial class LobbyManager
    {
        private sealed class JoinOperation
        {
            internal ulong Id;
            internal float Started;
            internal SessionStep Step;
            internal SessionControl Reply;
        }
        private readonly Dictionary<ulong, JoinOperation> _joins = new Dictionary<ulong, JoinOperation>();
        private ulong _joinOperation;
        internal ulong CurrentJoinOperation => _joinOperation;
        private float _joinStarted;
        private bool _joinReadySent;
        private uint _hostMatch;
        private float _loadStarted;
        internal const float JoinTimeoutSeconds = 180;
        internal Func<ulong, byte[]> CaptureJoinBaseline;
        internal Action<byte[]> AcceptJoinBaseline;
        internal Func<bool> JoinBaselineApplied;
        internal Func<ulong, string> ValidateMissionEntry;
        internal Action<ulong> ResetReturningInput;
        public event Action OnRejoinedDead;
        public bool IsMidSessionLoad => _joinOperation != 0 &&
            (_session.StateMachine.CurrentState == GameState.Loading || _session.StateMachine.CurrentState == GameState.CatchingUp);
        public bool CanJoinRunningMission => !_session.IsHost && HostGameInProgress && _hostMatch != 0
            && (_session.AllowMidSessionJoin || (_session.GetLocalPlayer()?.ParticipatedMatch == _hostMatch));

        public string LoadingStatus()
        {
            if (IsCurrentState(GameState.CatchingUp)) return _session.JoinProgress;
            if (!IsCurrentState(GameState.Loading)) return _session.JoinProgress;
            if (_session.GetLocalPlayer()?.IsLoaded != true) return "Loading the mission...";
            if (IsMidSessionLoad) return "Preparing the current battlefield...";
            var waiting = _session.Players.Values.Where(p => p.IsConnected && !p.IsLoaded
                && (!_session.IsHost || _loadingParticipants.Contains(p.PeerId))).Select(p => p.PlayerName).ToArray();
            return waiting.Length > 0 ? "Waiting for " + string.Join(", ", waiting) + " to finish loading..." : "Preparing aircraft...";
        }

        // A normal lobby return also clears IsLoaded while retaining life/match
        // identity. Only an active host mission can own a reserved aircraft.
        private bool IsReturningToAircraft(PlayerInfo player) => _session.IsHost && IsGameplayState()
            && player != null && player.IsAlive && !player.AwaitingFirstAircraft
            && player.ParticipatedMatch == MatchId && (player.IsJoiningMission || !player.IsLoaded);
        public bool RestoringExistingAircraft
        {
            get
            {
                var local = _session.GetLocalPlayer();
                if (_session.IsHost || !HostGameInProgress || _hostMatch == 0 || local == null
                    || !local.IsAlive || local.AwaitingFirstAircraft || local.ParticipatedMatch != _hostMatch) return false;
                // Active rosters also describe pilots already flying. Protect their
                // reserved aircraft only while waiting, entering or restoring it;
                // ordinary flight and new lives may queue the next selection.
                return IsCurrentState(GameState.ClientLobby) || IsMidSessionLoad
                    || (IsCurrentState(GameState.Spawning) && _session.RestoreAircraftOnJoin);
            }
        }

        public void SetAllowMidSessionJoin(bool enabled)
        {
            if (!_session.IsHost || _disposed) return;
            _session.AllowMidSessionJoin = enabled;
            if (ModConfig.HostAllowMidSessionJoin != null) { ModConfig.HostAllowMidSessionJoin.Value = enabled; ModConfig.Save(); }
            BroadcastLobbyState(); OnLobbyStateChanged?.Invoke();
        }

        public void PrepareReplay()
        {
            if (!_session.IsHost || _disposed) return;
            ReturnToLobby();
            SetJoinProgress("The same mission is selected. Ready up when you want to fly again.");
        }

        private CampaignMissionDescriptor NextCampaignMission()
        {
            if (!_session.IsCampaignPvE) return null;
            var missions = _campaignCatalog.GetAllUnlockedMissions();
            for (int i = 0; i < missions.Count - 1; i++)
                if (missions[i].Selection.Equals(_session.CampaignMission)
                    && missions[i + 1].CampaignName == missions[i].CampaignName) return missions[i + 1];
            return null;
        }

        public void PrepareNextCampaignMission()
        {
            if (!_session.IsHost || _disposed) return;
            var next = NextCampaignMission();
            if (next == null) { SetJoinProgress("This is the last available mission in this campaign."); return; }
            ReturnToLobby();
            SetCampaignMission(next.Selection);
            SetJoinProgress("The next mission is selected. Review your aircraft and ready up.");
        }

        public void JoinRunningMission()
        {
            if (_disposed || !IsCurrentState(GameState.ClientLobby) || !CanJoinRunningMission
                || _session.GetLocalPlayer()?.IsModsVerified != true || _joinOperation != 0) return;
            do { _joinOperation = BitConverter.ToUInt64(Guid.NewGuid().ToByteArray(), 0); } while (_joinOperation == 0);
            _joinStarted = GetTime(); _joinReadySent = false;
            SetJoinProgress("Requesting permission to join the mission...");
            SendSession(1, new SessionControl { Step = SessionStep.Request, Session = _session.SessionId,
                Match = _hostMatch, Operation = _joinOperation });
        }

        public void CancelMissionJoin()
        {
            if (_session.IsHost) { ReturnToLobby(); return; }
            if (_joinOperation == 0) return;
            SendSession(1, new SessionControl { Step = SessionStep.Cancel, Session = _session.SessionId,
                Match = _hostMatch, Operation = _joinOperation });
            ReturnLocalToWaitingLobby("Mission join cancelled. You can try again.");
        }

        private void SetJoinProgress(string message)
        {
            _session.JoinProgress = message; _connection.SetStatusMessage(message);
            OnLobbyStateChanged?.Invoke();
        }

        private void ReturnLocalToWaitingLobby(string message)
        {
            _joinOperation = 0; _joinReadySent = false; _session.RestoreAircraftOnJoin = false;
            var local = _session.GetLocalPlayer();
            if (local != null) { local.IsLoaded = false; local.IsJoiningMission = false; }
            if (!IsCurrentState(GameState.ClientLobby))
            {
                _session.StateMachine.TryTransition(GameState.ReturningToLobby);
                _session.StateMachine.TryTransition(GameState.ClientLobby);
            }
            SetJoinProgress(message);
        }

        private void UpdateSessionFlow()
        {
            float now = GetTime();
            if (_session.IsHost)
            {
                foreach (var pair in _joins.ToArray())
                    if (_session.GetPlayer(pair.Key)?.IsConnected != true || now - pair.Value.Started > JoinTimeoutSeconds)
                    {
                        // Enter completed the join. A pilot may still be on the campaign
                        // briefing; disconnect, not this timer, retires an unused grant.
                        if (pair.Value.Step == SessionStep.Enter)
                        { _joins.Remove(pair.Key); continue; }
                        var reply = new SessionControl { Session = _session.SessionId, Match = MatchId, Operation = pair.Value.Id,
                            Step = SessionStep.Denied, Message = "Joining timed out. Return to the lobby and try again." };
                        SendSession(pair.Key, reply); _joins.Remove(pair.Key);
                        var p = _session.GetPlayer(pair.Key);
                        if (p != null)
                        {
                            if (p.AwaitingFirstAircraft && p.IsAlive) _session.EndPlayerLife(p.PeerId);
                            p.IsJoiningMission = true;
                        }
                    }
                if (IsCurrentState(GameState.Loading) && now - _loadStarted > JoinTimeoutSeconds)
                { ReturnToLobby(); SetJoinProgress("A player did not finish loading. Check the roster, then start again."); }
            }
            else if (_joinOperation != 0)
            {
                if (now - _joinStarted > JoinTimeoutSeconds)
                { CancelMissionJoin(); SetJoinProgress("Joining timed out. You can retry or leave the lobby."); return; }
                if (IsCurrentState(GameState.CatchingUp) && !_joinReadySent && JoinBaselineApplied?.Invoke() == true)
                {
                    _joinReadySent = true;
                    SetJoinProgress("Battlefield ready. Waiting for permission to enter...");
                    SendSession(1, new SessionControl { Step = SessionStep.Ready, Session = _session.SessionId,
                        Match = MatchId, Operation = _joinOperation });
                }
            }
        }

        private bool CompleteMidSessionLoad()
        {
            if (!IsMidSessionLoad) return false;
            var local = _session.GetLocalPlayer(); if (local != null) local.IsLoaded = true;
            _session.StateMachine.TryTransition(GameState.CatchingUp);
            SetJoinProgress("Catching up with the battlefield...");
            SendSession(1, new SessionControl { Step = SessionStep.Loaded, Session = _session.SessionId,
                Match = MatchId, Operation = _joinOperation });
            return true;
        }

        private void HandleSessionControl(ulong from, byte[] data)
        {
            if (_disposed) return;
            var packet = SessionControl.Decode(data);
            if (packet == null || packet.Session != _session.SessionId) return;
            if (_session.IsHost) { HandleHostSessionControl(from, packet); return; }
            if (from != 1 || packet.Operation != _joinOperation || packet.Match != _hostMatch) return;
            if (packet.Step == SessionStep.Denied)
            { ReturnLocalToWaitingLobby(packet.Message); return; }
            if (packet.Step == SessionStep.Begin && IsCurrentState(GameState.ClientLobby))
            {
                var start = PacketSerializer.DeserializeLobbyStartGame(packet.Data);
                if (start.MatchId != packet.Match) return;
                _session.GetLocalPlayer().IsJoiningMission = true;
                SetJoinProgress("Loading the running mission...");
                ApplyStartGame(start); return;
            }
            if (packet.Step == SessionStep.Baseline && IsCurrentState(GameState.CatchingUp))
            { AcceptJoinBaseline?.Invoke(packet.Data); return; }
            if (packet.Step != SessionStep.Enter || !IsCurrentState(GameState.CatchingUp) || !_joinReadySent) return;
            var player = _session.GetLocalPlayer(); if (player == null) return;
            if (packet.Life != 0 && player.LifeId != 0 && packet.Life != player.LifeId && !IsNewerMatch(packet.Life, player.LifeId)) return;
            bool dead = packet.Life == 0 || (packet.RestoreAircraft && player.LifeId == packet.Life
                && !player.IsAlive && player.IsAwaitingRespawn);
            _joinOperation = 0; player.IsJoiningMission = false; player.ParticipatedMatch = MatchId;
            _session.RestoreAircraftOnJoin = !dead && packet.RestoreAircraft;
            SetJoinProgress("");
            if (dead)
            {
                player.IsAlive = false; player.IsAwaitingRespawn = true;
                _session.StateMachine.TryTransition(GameState.Respawning);
                OnRejoinedDead?.Invoke(); return;
            }
            if (player.LifeId != packet.Life && !_session.ApplyHostLife(player.PeerId, packet.Life)) return;
            player.IsAlive = true; player.IsAwaitingRespawn = false;
            if (_session.StateMachine.TryTransition(GameState.Spawning)) OnAllPlayersLoaded?.Invoke();
        }

        private void HandleHostSessionControl(ulong from, SessionControl packet)
        {
            var player = _session.GetPlayer(from);
            if (packet.Match != MatchId || player == null || player.IsHost || !player.IsConnected) return;
            bool active = IsGameplayState();
            if (packet.Step == SessionStep.Request)
            {
                if (_joins.TryGetValue(from, out var previous))
                { if (previous.Id == packet.Operation) SendSession(from, previous.Reply); return; }
                string reason = !active ? "The host is changing missions. Please wait for the lobby." :
                    !player.IsModsVerified ? "Verify the lobby mods before joining." :
                    !_session.AllowMidSessionJoin && player.ParticipatedMatch != MatchId ? "The host has disabled joining during a mission." :
                    ValidateMissionEntry?.Invoke(from);
                if (reason == null && (string.IsNullOrWhiteSpace(player.SelectedAircraft) ||
                    (_session.IsTeamMode && player.Team == Core.MultiplayerTeam.None)))
                    reason = "Choose your aircraft and team before joining.";
                if (reason != null)
                { packet.Step = SessionStep.Denied; packet.Message = reason; SendSession(from, packet); return; }
                player.IsJoiningMission = true; player.IsLoaded = false;
                var reply = new SessionControl { Step = SessionStep.Begin, Session = _session.SessionId, Match = MatchId,
                    Operation = packet.Operation, Data = PacketSerializer.SerializeLobbyStartGame(CurrentStartPacket()) };
                _joins[from] = new JoinOperation { Id = packet.Operation, Started = GetTime(), Step = SessionStep.Begin, Reply = reply };
                BroadcastLobbyState(); SendSession(from, reply); return;
            }
            if (!_joins.TryGetValue(from, out var operation) || operation.Id != packet.Operation) return;
            if (packet.Step == SessionStep.Cancel)
            {
                _joins.Remove(from); player.IsJoiningMission = true; player.IsLoaded = false;
                if (player.AwaitingFirstAircraft && player.IsAlive) _session.EndPlayerLife(from);
                BroadcastLobbyState(); return;
            }
            if (!active || !player.IsModsVerified) return;
            if (packet.Step == SessionStep.Loaded && operation.Step == SessionStep.Begin)
            {
                var baseline = CaptureJoinBaseline?.Invoke(from);
                if (baseline == null) return;
                player.IsLoaded = true;
                operation.Step = SessionStep.Baseline;
                operation.Reply = new SessionControl { Step = SessionStep.Baseline, Session = _session.SessionId,
                    Match = MatchId, Operation = operation.Id, Data = baseline };
                SendSession(from, operation.Reply); return;
            }
            if (packet.Step != SessionStep.Ready || operation.Step != SessionStep.Baseline || !player.IsLoaded) return;
            string entryError = ValidateMissionEntry?.Invoke(from);
            if (entryError != null)
            {
                _joins.Remove(from); player.IsLoaded = false; player.IsJoiningMission = true;
                SendSession(from, new SessionControl { Step = SessionStep.Denied, Session = _session.SessionId,
                    Match = MatchId, Operation = operation.Id, Message = entryError });
                return;
            }
            bool returning = player.ParticipatedMatch == MatchId;
            bool restore = returning && !player.AwaitingFirstAircraft;
            uint life = restore ? (player.IsAlive ? player.LifeId : 0) : _session.BeginPlayerLife(from);
            player.ParticipatedMatch = MatchId; player.IsJoiningMission = false;
            ResetReturningInput?.Invoke(from);
            operation.Step = SessionStep.Enter;
            operation.Reply = new SessionControl { Step = SessionStep.Enter, Session = _session.SessionId,
                Match = MatchId, Operation = operation.Id, Life = life, RestoreAircraft = restore && life != 0 };
            SendSession(from, operation.Reply); BroadcastLobbyState();
            // Reliable delivery owns retries. Completed operations cannot allocate another life.
        }

        private LobbyStartGamePacket CurrentStartPacket() => new LobbyStartGamePacket
        {
            MatchId = MatchId, MapName = _session.MapName, SpawnType = ToWire(_session.SpawnType),
            TimeOfDay = ToWire(_session.TimeOfDay), GameMode = ToWire(_session.GameMode),
            CampaignName = _session.CampaignMission.CampaignName,
            CampaignMissionName = _session.CampaignMission.CampaignMissionName,
            ArenaMissionName = _session.CampaignMission.ArenaMissionName
        };
        private void SendSession(ulong peer, SessionControl packet) => _connection.SendReliable(peer, packet.Encode());

        private void CopySessionPlayer(PlayerInfo player, LobbyPlayerInfo wire)
        {
            if (!wire.HasSessionState) return;
            player.IsConnected = wire.IsConnected; player.IsJoiningMission = wire.IsJoiningMission;
            player.IsLoaded |= wire.IsLoaded;
            player.ParticipatedMatch = wire.ParticipatedMatch;
            // During a mission, totals come from canonical world score snapshots.
            if (IsInLobbyState())
            { player.Kills = wire.Kills; player.Deaths = wire.Deaths; player.Assists = wire.Assists; player.Points = wire.Points; }
            _session.ObserveHostLife(player.PeerId, wire.LifeId, wire.LoadoutEpoch, wire.IsAlive, wire.IsAwaitingRespawn);
        }

        private void ApplyActiveRoster(LobbyStatePacket packet)
        {
            if (packet.ActiveMatch != MatchId || packet.Players == null) return;
            foreach (var wire in packet.Players)
            {
                var player = _session.GetPlayer(wire.PeerId) ?? _session.AddPlayer(wire.PeerId, wire.PlayerName);
                player.PlayerName = wire.PlayerName; player.IsHost = wire.IsHost;
                player.Team = FromWire(wire.Team);
                player.IsModsVerified = wire.IsModsVerified;
                if (player.LifeId == 0 || wire.PeerId != _session.LocalPeerId || IsCurrentState(GameState.CatchingUp))
                {
                    player.SelectedAircraft = wire.SelectedAircraft; player.SelectedLoadout = wire.SelectedLoadout;
                    player.SelectedAirfield = wire.SelectedAirfield;
                }
                CopySessionPlayer(player, wire);
            }
            var ids = new HashSet<ulong>(packet.Players.Select(p => p.PeerId));
            foreach (var id in _session.Players.Keys) if (!ids.Contains(id)) _session.RemovePlayer(id);
        }
    }
}
