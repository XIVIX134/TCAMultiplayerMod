using System;
using System.Collections.Generic;

namespace TCAMultiplayer.Core
{
    /// <summary>
    /// THE single source of all mutable session state.
    /// Created when joining/hosting. Disposed when disconnecting.
    /// NO STATIC FIELDS allowed — verified by grep.
    /// </summary>
    public class GameSession : IDisposable
    {
        private readonly object _lock = new object();
        private readonly Dictionary<ulong, PlayerInfo> _players = new Dictionary<ulong, PlayerInfo>();
        // A roster can observe a respawn life before its permission arrives.
        // These are unconsumed permissions, never another source of life IDs.
        private readonly Dictionary<ulong, (ulong Session, uint Match, uint Life)> _observedRespawnGrants =
            new Dictionary<ulong, (ulong, uint, uint)>();
        private bool _disposed;

        /// <summary>State machine governing the session lifecycle.</summary>
        public GameStateMachine StateMachine { get; }
        public ulong SessionId { get; internal set; }
        public uint MatchId { get; internal set; }

        /// <summary>Whether the local peer is the host of this session.</summary>
        public bool IsHost { get; }

        /// <summary>Network peer ID assigned to the local player.</summary>
        public ulong LocalPeerId { get; set; }

        /// <summary>Thread-safe read-only snapshot of the current player roster.</summary>
        public IReadOnlyDictionary<ulong, PlayerInfo> Players
        {
            get
            {
                lock (_lock)
                {
                    return new Dictionary<ulong, PlayerInfo>(_players);
                }
            }
        }

        // ── Lobby settings ──────────────────────────────────────────────
        public string MapName { get; set; } = "ActionIsland2";
        public string HostName { get; set; } = "Host";
        public LobbySpawnType SpawnType { get; set; } = LobbySpawnType.Runway;
        public TimeOfDaySetting TimeOfDay { get; set; } = TimeOfDaySetting.Morning;
        public bool AircraftCollisionsEnabled { get; set; } = true;
        public bool AllowMidSessionJoin { get; set; } = true;
        public bool IsReturningPlayer { get; internal set; }
        public bool RestoreAircraftOnJoin { get; internal set; }
        public string JoinProgress { get; internal set; } = "";
        // Campaign PvE always allows aircraft/loadout selection — the briefing
        // menu's LOADOUT button shows the full aircraft list, so forcing mission
        // defaults is obsolete. The setter is a no-op so every existing call
        // site (lobby toggle, wire sync, config) keeps compiling and the value
        // can never be turned off by an older host.
        public bool CampaignAllowCustomLoadouts { get => true; set { } }
        /// <summary>
        /// The spawn type actually used when launching a sortie. Campaign PvE
        /// always launches from the home-base runway (native arena behaviour);
        /// the lobby's spawn-type setting only applies to dogfight modes, so a
        /// stale "In Air" pick from free-for-all can't leak into a campaign.
        /// </summary>
        public LobbySpawnType EffectiveSpawnType => IsCampaignPvE ? LobbySpawnType.Runway : SpawnType;
        public MultiplayerGameMode GameMode { get; set; } = MultiplayerGameMode.FreeForAllDogfight;
        public int MaxPlayersTotal { get; set; } = 8;
        public int TeamCount { get; set; } = 2;
        public CampaignMissionSelection CampaignMission { get; set; } = CampaignMissionSelection.Empty;
        /// <summary>
        /// Host's Campaign PvE respawn policy, synced to clients via lobby
        /// state. Clients must NOT read their own HostCampaignRespawn config —
        /// that's the policy they'd apply when hosting, not this session's.
        /// </summary>
        public bool CampaignRespawnEnabled { get; set; } = true;
        public string CampaignDisplayName { get; set; } = "";
        public string CampaignMissionDisplayName { get; set; } = "";
        public string CampaignArenaDisplayName { get; set; } = "";

        // ── Events ──────────────────────────────────────────────────────
        public event Action<PlayerInfo> OnPlayerJoined;
        public event Action<PlayerInfo> OnPlayerLeft;
        public event Action<GameState, GameState> OnStateChanged;

        // ── Constructor ─────────────────────────────────────────────────

        public GameSession(bool isHost)
        {
            IsHost = isHost;
            if (isHost)
            {
                var bytes = new byte[8];
                using (var random = System.Security.Cryptography.RandomNumberGenerator.Create())
                    do { random.GetBytes(bytes); SessionId = BitConverter.ToUInt64(bytes, 0); } while (SessionId == 0);
            }
            StateMachine = new GameStateMachine();
            StateMachine.OnStateChanged += HandleStateChanged;
        }

        // ── Player roster ───────────────────────────────────────────────

        /// <summary>
        /// Add a player to the session. Returns the new <see cref="PlayerInfo"/>,
        /// or the existing one if the peer is already registered.
        /// </summary>
        public PlayerInfo AddPlayer(ulong peerId, string name)
        {
            ThrowIfDisposed();

            lock (_lock)
            {
                if (_players.TryGetValue(peerId, out var existing))
                {
                    existing.PlayerName = name;
                    return existing;
                }

                var info = new PlayerInfo
                {
                    PeerId = peerId,
                    PlayerName = name,
                    IsHost = (peerId == LocalPeerId && IsHost)
                };
                info.IsModsVerified = info.IsHost;

                _players[peerId] = info;
                OnPlayerJoined?.Invoke(info);
                return info;
            }
        }

        /// <summary>Remove a player from the session.</summary>
        public void RemovePlayer(ulong peerId)
        {
            ThrowIfDisposed();

            PlayerInfo removed;
            lock (_lock)
            {
                if (!_players.TryGetValue(peerId, out removed))
                    return;

                _players.Remove(peerId);
                _observedRespawnGrants.Remove(peerId);
            }

            OnPlayerLeft?.Invoke(removed);
        }

        internal void CopyRosterTo(List<PlayerInfo> destination)
        {
            lock (_lock)
            {
                destination.Clear();
                foreach (var info in _players.Values) destination.Add(info);
            }
        }

        /// <summary>Get a player by peer ID, or null if not found.</summary>
        public PlayerInfo GetPlayer(ulong peerId)
        {
            lock (_lock)
            {
                return _players.TryGetValue(peerId, out var info) ? info : null;
            }
        }

        /// <summary>Get the local player's info, or null if not yet registered.</summary>
        public PlayerInfo GetLocalPlayer()
        {
            return GetPlayer(LocalPeerId);
        }

        public bool IsTeamMode => GameMode == MultiplayerGameMode.TeamDogfight;
        public bool IsCampaignPvE => GameMode == MultiplayerGameMode.CampaignPvE;

        public static int ClampMaxPlayersTotal(int value)
        {
            if (value < 1) return 1;
            if (value > 8) return 8;
            return value;
        }

        public static int ClampTeamCount(int value)
        {
            if (value < 2) return 2;
            if (value > 4) return 4;
            return value;
        }

        public static int ClampTeamCountForPlayers(int value, int playerCount)
        {
            int maxTeams = Math.Min(4, Math.Max(2, playerCount));
            if (value < 2) return 2;
            if (value > maxTeams) return maxTeams;
            return value;
        }

        public static MultiplayerTeam ClampTeam(MultiplayerTeam team, int teamCount)
        {
            if (team == MultiplayerTeam.None)
                return MultiplayerTeam.None;

            int maxTeam = ClampTeamCount(teamCount);
            int numericTeam = (int)team;
            return numericTeam >= 1 && numericTeam <= maxTeam
                ? team
                : MultiplayerTeam.None;
        }

        public bool ArePlayersOnSameTeam(ulong firstPeerId, ulong secondPeerId)
        {
            if (firstPeerId == secondPeerId)
                return false;
            if (!IsTeamMode && !IsCampaignPvE)
                return false;

            var first = GetPlayer(firstPeerId);
            var second = GetPlayer(secondPeerId);
            return first != null
                && second != null
                && first.Team != MultiplayerTeam.None
                && first.Team == second.Team;
        }

        public bool ShouldSuppressFriendlyPlayerDamage(ulong firstPeerId, ulong secondPeerId)
        {
            return IsTeamMode && ArePlayersOnSameTeam(firstPeerId, secondPeerId);
        }

        public bool ShouldTreatPlayerKillAsFriendly(ulong firstPeerId, ulong secondPeerId)
        {
            // Campaign co-op teammates never earn credit for killing each other;
            // damage suppression stays a TeamDogfight-only rule (see
            // ShouldSuppressFriendlyPlayerDamage) so campaign damage flow is unchanged.
            return (IsTeamMode || IsCampaignPvE) && ArePlayersOnSameTeam(firstPeerId, secondPeerId);
        }

        /// <summary>
        /// Start a new aircraft life for a player after native spawn/respawn.
        /// Mirrors the game's one-active-PlayerAircraft lifecycle.
        /// </summary>
        public uint BeginPlayerLife(ulong peerId)
        {
            ThrowIfDisposed();

            lock (_lock)
            {
                if (!_players.TryGetValue(peerId, out var player))
                    return 0;

                unchecked
                {
                    player.LifeId++;
                    if (player.LifeId == 0)
                        player.LifeId = 1;
                }

                player.IsAlive = true;
                player.IsAwaitingRespawn = false;
                player.AwaitingFirstAircraft = true;
                player.LoadoutEpoch = 1;
                _observedRespawnGrants.Remove(peerId);
                return player.LifeId;
            }
        }

        /// <summary>Adopt a host-issued life exactly, including when joining after earlier respawns.</summary>
        internal bool ApplyHostLife(ulong peerId, uint lifeId)
        {
            ThrowIfDisposed();
            lock (_lock)
            {
                if (lifeId == 0 || !_players.TryGetValue(peerId, out var player)) return false;
                uint delta = unchecked(lifeId - player.LifeId);
                if (player.LifeId != 0 && (delta == 0 || delta >= 0x80000000u)) return false;
                player.LifeId = lifeId;
                player.IsAlive = true;
                player.IsAwaitingRespawn = false;
                player.LoadoutEpoch = 1;
                _observedRespawnGrants.Remove(peerId);
                return true;
            }
        }

        /// <summary>Observe roster state without consuming its separately delivered spawn permission.</summary>
        internal void ObserveHostLife(ulong peerId, uint lifeId, uint epoch, bool alive, bool awaitingRespawn)
        {
            ThrowIfDisposed();
            lock (_lock)
            {
                if (!_players.TryGetValue(peerId, out var player)) return;
                uint delta = unchecked(lifeId - player.LifeId);
                if (lifeId != 0 && (player.LifeId == 0 || (delta != 0 && delta < 0x80000000u)))
                {
                    _observedRespawnGrants.Remove(peerId);
                    player.LifeId = lifeId; player.LoadoutEpoch = epoch;
                    player.IsAlive = alive; player.IsAwaitingRespawn = awaitingRespawn;
                    var state = StateMachine.CurrentState;
                    if (!IsHost && alive && !awaitingRespawn &&
                        (state == GameState.InGame || state == GameState.Respawning || state == GameState.Spawning))
                        _observedRespawnGrants[peerId] = (SessionId, MatchId, lifeId);
                }
                else if (lifeId == player.LifeId && !alive)
                {
                    player.IsAlive = false; player.IsAwaitingRespawn = awaitingRespawn;
                    _observedRespawnGrants.Remove(peerId);
                }
            }
        }

        /// <summary>Consume an exact host permission once, including one observed first in a roster.</summary>
        internal bool TryConsumeRespawnGrant(ulong peerId, uint lifeId)
        {
            lock (_lock)
            {
                if (ApplyHostLife(peerId, lifeId)) return true;
                if (!_players.TryGetValue(peerId, out var player) || !IsCurrentLiveLife(peerId, lifeId)
                    || !_observedRespawnGrants.TryGetValue(peerId, out var grant)
                    || grant.Session != SessionId || grant.Match != MatchId || grant.Life != lifeId) return false;
                _observedRespawnGrants.Remove(peerId);
                return true;
            }
        }

        /// <summary>Mark the active aircraft life dead until a host-approved respawn starts the next one.</summary>
        public uint EndPlayerLife(ulong peerId)
        {
            ThrowIfDisposed();

            lock (_lock)
            {
                if (!_players.TryGetValue(peerId, out var player))
                    return 0;

                if (player.LifeId == 0)
                    player.LifeId = 1;

                player.IsAlive = false;
                player.IsAwaitingRespawn = true;
                _observedRespawnGrants.Remove(peerId);
                return player.LifeId;
            }
        }

        /// <summary>Returns true when incoming gameplay for a peer's life should still be accepted.</summary>
        public bool IsCurrentLiveLife(ulong peerId, uint lifeId)
        {
            lock (_lock)
            {
                if (!_players.TryGetValue(peerId, out var player))
                    return false;

                return player.IsAlive
                    && !player.IsAwaitingRespawn
                    && player.LifeId != 0
                    && player.LifeId == lifeId;
            }
        }

        /// <summary>Current number of players in the session.</summary>
        public int PlayerCount
        {
            get
            {
                lock (_lock)
                {
                    return _players.Count;
                }
            }
        }

        // ── Dispose ─────────────────────────────────────────────────────

        /// <summary>
        /// Clear ALL state and unsubscribe ALL events.
        /// This is THE ONLY cleanup path — no scattered Reset() methods.
        /// </summary>
        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;

            // Reset state machine (fires final Disconnected event if needed)
            StateMachine.OnStateChanged -= HandleStateChanged;
            StateMachine.Reset();

            // Clear player roster
            lock (_lock)
            {
                _players.Clear();
                _observedRespawnGrants.Clear();
            }

            // Null out all event subscribers to prevent leaks
            OnPlayerJoined = null;
            OnPlayerLeft = null;
            OnStateChanged = null;
        }

        // ── Private helpers ─────────────────────────────────────────────

        private void HandleStateChanged(GameState oldState, GameState newState)
        {
            OnStateChanged?.Invoke(oldState, newState);
        }

        private void ThrowIfDisposed()
        {
            if (_disposed)
                throw new ObjectDisposedException(nameof(GameSession));
        }
    }
}
