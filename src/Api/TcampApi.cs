using System;
using System.Collections.Generic;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Patches;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;
using MultiplayerGameMode = TCAMultiplayer.Core.MultiplayerGameMode;
using MultiplayerTeam = TCAMultiplayer.Core.MultiplayerTeam;

namespace TCAMultiplayer.Api
{
    /// <summary>
    /// Stable public session phase exposed by <see cref="TcampApi"/>.
    /// </summary>
    public enum TcampPhase : byte
    {
        Disconnected = 0,
        Lobby = 1,
        Loading = 2,
        Spawning = 3,
        InGame = 4,
        Respawning = 5,
        CatchingUp = 6
    }

    /// <summary>
    /// Stable public multiplayer game mode exposed by <see cref="TcampApi"/>.
    /// </summary>
    public enum TcampGameMode : byte
    {
        FreeForAll = 0,
        TeamDogfight = 1,
        CampaignPvE = 2
    }

    /// <summary>
    /// Immutable point-in-time snapshot of a player in the active TCAMP session.
    /// </summary>
    public readonly struct TcampPlayerSnapshot
    {
        public readonly ulong PeerId;
        public readonly string PlayerName;
        public readonly string SelectedAircraft;
        public readonly string SelectedLoadout;
        public readonly string SelectedAirfield;
        public readonly uint LifeId;
        public readonly uint LoadoutEpoch;
        public readonly int TeamId;
        public readonly int Kills;
        public readonly int Deaths;
        public readonly int Assists;
        public readonly int Points;
        public readonly bool IsReady;
        public readonly bool IsAlive;
        public readonly bool IsConnected;
        public readonly bool IsHost;
        public readonly bool IsLocal;

        public readonly TcampAircraftId Aircraft;

        internal TcampPlayerSnapshot(
            TcampAircraftId aircraft,
            string playerName,
            string selectedAircraft,
            string selectedLoadout,
            string selectedAirfield,
            int teamId,
            int kills,
            int deaths,
            int assists,
            int points,
            bool isReady,
            bool isAlive,
            bool isConnected,
            bool isHost,
            bool isLocal)
        {
            Aircraft = aircraft;
            PeerId = aircraft.PeerId;
            PlayerName = playerName;
            SelectedAircraft = selectedAircraft;
            SelectedLoadout = selectedLoadout;
            SelectedAirfield = selectedAirfield;
            LifeId = aircraft.LifeId;
            LoadoutEpoch = aircraft.LoadoutEpoch;
            TeamId = teamId;
            Kills = kills;
            Deaths = deaths;
            Assists = assists;
            Points = points;
            IsReady = isReady;
            IsAlive = isAlive;
            IsConnected = isConnected;
            IsHost = isHost;
            IsLocal = isLocal;
        }
    }

    /// <summary>
    /// Immutable point-in-time snapshot of active match settings and session metadata.
    /// </summary>
    public readonly struct TcampMatchSnapshot
    {
        public readonly ulong SessionId;
        public readonly uint MatchId;
        public readonly TcampPhase Phase;
        public readonly TcampGameMode GameMode;
        public readonly string MapName;
        public readonly string HostName;
        public readonly int TeamCount;
        public readonly int MaxPlayers;
        public readonly int PlayerCount;
        public readonly bool CollisionsEnabled;
        public readonly bool AllowMidSessionJoin;
        public readonly string CampaignDisplayName;
        public readonly string CampaignMissionDisplayName;

        public TcampMatchSnapshot(
            ulong sessionId,
            uint matchId,
            TcampPhase phase,
            TcampGameMode gameMode,
            string mapName,
            string hostName,
            int teamCount,
            int maxPlayers,
            int playerCount,
            bool collisionsEnabled,
            bool allowMidSessionJoin,
            string campaignDisplayName,
            string campaignMissionDisplayName)
        {
            SessionId = sessionId;
            MatchId = matchId;
            Phase = phase;
            GameMode = gameMode;
            MapName = mapName;
            HostName = hostName;
            TeamCount = teamCount;
            MaxPlayers = maxPlayers;
            PlayerCount = playerCount;
            CollisionsEnabled = collisionsEnabled;
            AllowMidSessionJoin = allowMidSessionJoin;
            CampaignDisplayName = campaignDisplayName;
            CampaignMissionDisplayName = campaignMissionDisplayName;
        }
    }

    /// <summary>
    /// Context passed to <see cref="TcampApi.OnBeforePlayerAircraftSpawn"/>,
    /// <see cref="TcampApi.OnAfterPlayerAircraftSpawn"/>, and
    /// <see cref="TcampApi.OnPlayerAircraftDespawning"/> for player aircraft.
    /// </summary>
    public readonly struct TcampAircraftSpawnContext
    {
        public readonly ulong PeerId;
        public readonly string AircraftType;
        public readonly bool IsLocal;
        public readonly bool IsSameLifeRebuild;
        public readonly uint LifeId;

        public TcampAircraftSpawnContext(
            ulong peerId,
            string aircraftType,
            bool isLocal,
            bool isSameLifeRebuild,
            uint lifeId)
        {
            PeerId = peerId;
            AircraftType = aircraftType;
            IsLocal = isLocal;
            IsSameLifeRebuild = isSameLifeRebuild;
            LifeId = lifeId;
        }
    }

    /// <summary>
    /// Authoritative player kill, death, or ejection event emitted via <see cref="TcampApi.OnPlayerKillOrDeath"/>.
    /// </summary>
    public readonly struct TcampKillEvent
    {
        public readonly ulong KillerPeerId;
        public readonly ulong VictimPeerId;
        public readonly string KillerName;
        public readonly string VictimName;
        public readonly string WeaponName;
        public readonly bool IsFriendlyFire;
        public readonly bool IsEjection;
        public readonly bool IsSelfOrEnvironment;
        public readonly int PointsDelta;
        public readonly int VictimPointsDelta;

        public TcampKillEvent(
            ulong killerPeerId,
            ulong victimPeerId,
            string killerName,
            string victimName,
            string weaponName,
            bool isFriendlyFire,
            bool isEjection,
            bool isSelfOrEnvironment,
            int pointsDelta,
            int victimPointsDelta)
        {
            KillerPeerId = killerPeerId;
            VictimPeerId = victimPeerId;
            KillerName = killerName;
            VictimName = victimName;
            WeaponName = weaponName;
            IsFriendlyFire = isFriendlyFire;
            IsEjection = isEjection;
            IsSelfOrEnvironment = isSelfOrEnvironment;
            PointsDelta = pointsDelta;
            VictimPointsDelta = victimPointsDelta;
        }
    }

    /// <summary>
    /// Authoritative campaign AI destruction event emitted via <see cref="TcampApi.OnCampaignEntityKilled"/>.
    /// </summary>
    public readonly struct TcampCampaignKillEvent
    {
        public readonly ulong KillerPeerId;
        public readonly uint EntityId;
        public readonly string VictimName;
        public readonly string WeaponName;
        public readonly byte TargetTypeCode;

        public TcampCampaignKillEvent(
            ulong killerPeerId,
            uint entityId,
            string victimName,
            string weaponName,
            byte targetTypeCode)
        {
            KillerPeerId = killerPeerId;
            EntityId = entityId;
            VictimName = victimName;
            WeaponName = weaponName;
            TargetTypeCode = targetTypeCode;
        }
    }

    /// <summary>
    /// Confirmed host-authoritative weapon hit received by the local player's aircraft.
    /// </summary>
    public readonly struct TcampLocalDamageEvent
    {
        public readonly ulong AttackerPeerId;
        public readonly string WeaponName;

        public TcampLocalDamageEvent(ulong attackerPeerId, string weaponName)
        {
            AttackerPeerId = attackerPeerId;
            WeaponName = weaponName;
        }
    }

    /// <summary>
    /// Authoritative point bonus or penalty event emitted via <see cref="TcampApi.OnPointsAwarded"/>.
    /// </summary>
    public readonly struct TcampPointsEvent
    {
        public readonly ulong PeerId;
        public readonly string PlayerName;
        public readonly int PointsDelta;
        public readonly string Label;

        public TcampPointsEvent(ulong peerId, string playerName, int pointsDelta, string label)
        {
            PeerId = peerId;
            PlayerName = playerName;
            PointsDelta = pointsDelta;
            Label = label;
        }
    }

    /// <summary>
    /// Stable, versioned public modding facade for third-party BepInEx plugins integrating with TCAMP.
    /// Preserves TCAMP's unified host-authoritative architecture, session scoping, and fault isolation.
    /// </summary>
    public static partial class TcampApi
    {
        private const string Tag = "MOD-API";

        /// <summary>Public modding API contract version.</summary>
        public const int ApiVersion = 2;

        internal static ModChannelManager Channels { get; private set; } = new ModChannelManager();
        internal static ModPropertyStore Properties { get; private set; } = new ModPropertyStore();

        private static GameSession _session;
        private static SpawnManager _spawnManager;
        private static RemoteAircraftManager _remoteManager;
        private static NativeWorldReplication _world;
        private static ScoreTracker _scoreTracker;
        private static CampaignEntityStateManager _campaignEntities;
        private static FloatingOriginService _originService;

        private static ulong _notifiedSessionId;
        private static uint _notifiedMatchId;
        private static TcampPhase _lastNotifiedPhase = TcampPhase.Disconnected;
        private static bool _sessionBound;

        // Per-frame cached living player positions for zero-GC hot Update queries.
        private static int _cachedPositionsFrame = -1;
        private static readonly List<Vector3> CachedPlayerPositions = new List<Vector3>(16);

        static TcampApi()
        {
            WirePropertyStoreEvents();
        }

        // ── Pillar 1: Session, Match, Team, Score & Lifecycle Queries ───────

        public static bool InSession =>
            _session != null && _session.StateMachine.CurrentState != GameState.Disconnected;

        public static bool IsHost => InSession && _session.IsHost;

        public static bool IsWorldActive => InSession && _world?.Active == true;

        public static ulong LocalPeerId => InSession ? _session.LocalPeerId : 0UL;

        public static ulong SessionId => InSession ? _session.SessionId : 0UL;

        public static uint MatchId => InSession ? _session.MatchId : 0u;

        public static TcampPhase Phase => MapPhase(_session?.StateMachine.CurrentState ?? GameState.Disconnected);

        public static TcampGameMode GameMode => MapGameMode(_session?.GameMode ?? MultiplayerGameMode.FreeForAllDogfight);

        public static string MapName => InSession ? (_session.MapName ?? "") : "";

        public static int TeamCount => InSession ? _session.TeamCount : 0;

        /// <summary>Synchronized host simulation clock in seconds when the world is active; otherwise 0.</summary>
        public static double GetHostTime() => IsWorldActive && _world != null ? _world.GetHostTime() : 0.0;

        /// <summary>Estimated client-to-host round-trip time in seconds (0 on Host or when inactive).</summary>
        public static double RoundTripSeconds => IsWorldActive && _world != null ? _world.GetRoundTripSeconds() : 0.0;

        public static bool TryGetMatchInfo(out TcampMatchSnapshot match)
        {
            var session = _session;
            if (session == null || session.StateMachine.CurrentState == GameState.Disconnected)
            {
                match = default;
                return false;
            }
            match = new TcampMatchSnapshot(
                sessionId: session.SessionId,
                matchId: session.MatchId,
                phase: MapPhase(session.StateMachine.CurrentState),
                gameMode: MapGameMode(session.GameMode),
                mapName: session.MapName ?? "",
                hostName: session.HostName ?? "",
                teamCount: session.TeamCount,
                maxPlayers: session.MaxPlayersTotal,
                playerCount: session.PlayerCount,
                collisionsEnabled: session.AircraftCollisionsEnabled,
                allowMidSessionJoin: session.AllowMidSessionJoin,
                campaignDisplayName: session.CampaignDisplayName ?? "",
                campaignMissionDisplayName: session.CampaignMissionDisplayName ?? "");
            return true;
        }

        public static bool TryGetLocalPlayer(out TcampPlayerSnapshot player)
        {
            var session = _session;
            if (session == null || session.StateMachine.CurrentState == GameState.Disconnected)
            {
                player = default;
                return false;
            }
            var info = session.GetLocalPlayer();
            if (info == null)
            {
                player = default;
                return false;
            }
            player = ToSnapshot(info, session.LocalPeerId);
            return true;
        }

        public static bool TryGetPlayer(ulong peerId, out TcampPlayerSnapshot player)
        {
            var session = _session;
            if (session == null || session.StateMachine.CurrentState == GameState.Disconnected || peerId == 0)
            {
                player = default;
                return false;
            }
            var info = session.GetPlayer(peerId);
            if (info == null)
            {
                player = default;
                return false;
            }
            player = ToSnapshot(info, session.LocalPeerId);
            return true;
        }

        public static void GetPlayers(List<TcampPlayerSnapshot> destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            destination.Clear();
            var session = _session;
            if (session == null || session.StateMachine.CurrentState == GameState.Disconnected)
                return;

            ulong localPeer = session.LocalPeerId;
            foreach (var info in session.Players.Values)
            {
                if (info != null)
                    destination.Add(ToSnapshot(info, localPeer));
            }
        }

        /// <summary>
        /// True when both peers are the same player, or are teammates in Team Dogfight / Campaign PvE.
        /// Always false for distinct players in Free-For-All.
        /// </summary>
        public static bool ArePlayersFriendly(ulong peerA, ulong peerB)
        {
            if (!InSession || peerA == 0 || peerB == 0)
                return false;
            if (peerA == peerB)
                return true;
            return _session.ArePlayersOnSameTeam(peerA, peerB);
        }

        /// <summary>Read-only canonical team kill count (teamId 1..4).</summary>
        public static int GetTeamKills(int teamId)
        {
            if (!InSession || _scoreTracker == null || teamId < 1 || teamId > 4)
                return 0;
            return _scoreTracker.GetTeamKills((MultiplayerTeam)teamId);
        }

        /// <summary>Read-only canonical team point total (teamId 1..4).</summary>
        public static int GetTeamPoints(int teamId)
        {
            if (!InSession || _scoreTracker == null || teamId < 1 || teamId > 4)
                return 0;
            return _scoreTracker.GetTeamPoints((MultiplayerTeam)teamId);
        }

        public static event Action<ulong> OnSessionStarted;
        public static event Action OnSessionEnded;
        public static event Action<ulong> OnPeerJoined;
        public static event Action<ulong> OnPeerLeft;
        public static event Action<uint> OnMatchChanged;
        public static event Action<TcampPhase, TcampPhase> OnPhaseChanged;

        // ── Pillar 2: Scoped Custom Mod Channels & Synced Properties ────────

        public static IDisposable RegisterChannel(string channelId, TcampModMessageHandler handler, SyncScope scope = SyncScope.Session)
            => Channels.Register(channelId, handler, scope);

        public static bool SendToHost(string channelId, byte[] payload, bool reliable = true)
            => Channels.SendToHost(channelId, payload, reliable);

        public static bool SendToPeer(ulong targetPeerId, string channelId, byte[] payload, bool reliable = true)
            => Channels.SendToPeer(targetPeerId, channelId, payload, reliable);

        public static bool Broadcast(string channelId, byte[] payload, ulong? exceptPeerId = null, bool reliable = true)
            => Channels.Broadcast(channelId, payload, exceptPeerId, reliable);

        /// <summary>
        /// Set or remove (<paramref name="value"/> null/empty) a synced key-value property for the local player.
        /// Automatically validated by Host, broadcast to all peers, and delivered to late joiners.
        /// </summary>
        public static bool SetLocalPlayerProperty(string key, string value)
            => !IsTypedKey(key) && Properties.SetLocalPlayerProperty(key, value);

        public static bool TryGetPlayerProperty(ulong peerId, string key, out string value)
            => Properties.TryGetPlayerProperty(peerId, key, out value);

        public static void GetPlayerProperties(ulong peerId, Dictionary<string, string> destination)
            => Properties.GetPlayerProperties(peerId, destination);

        /// <summary>
        /// Host-only: set or remove (<paramref name="value"/> null/empty) a synced match-wide property.
        /// Delivered reliably to all peers and late joiners, and refreshes the lobby UI if visible.
        /// </summary>
        public static bool HostSetMatchProperty(string key, string value)
            => !IsTypedKey(key) && Properties.HostSetMatchProperty(key, value);

        public static bool TryGetMatchProperty(string key, out string value)
            => Properties.TryGetMatchProperty(key, out value);

        public static void GetMatchProperties(Dictionary<string, string> destination)
            => Properties.GetMatchProperties(destination);

        /// <summary>Fired whenever any player's synced mod property changes (<c>(peerId, key, valueOrNull)</c>).</summary>
        public static event Action<ulong, string, string> OnPlayerPropertyChanged;

        /// <summary>Fired whenever a host-controlled match property changes (<c>(key, valueOrNull)</c>).</summary>
        public static event Action<string, string> OnMatchPropertyChanged;

        // ── Pillar 3: Handshake Compatibility Tags ──────────────────────────

        public static IDisposable RegisterCompatibilityTag(string modId, string fingerprint)
            => ModHandshakeRegistry.Register(modId, fingerprint);

        // ── Pillar 4: Player vs. AI, Campaign AI, Floating Origin & Guards ──

        public static bool IsPlayerAircraft(UniAircraft aircraft)
        {
            if (ReferenceEquals(aircraft, null) || aircraft == null)
                return false;
            if (!InSession)
                return ReferenceEquals(aircraft, UniAircraft.Player);

            var local = _spawnManager?.LocalAircraft;
            if (!ReferenceEquals(local, null) && ReferenceEquals(aircraft, local))
                return true;
            if (IsRemotePlayerAircraft(aircraft))
                return true;
            var nativePlayer = UniAircraft.Player;
            return !ReferenceEquals(nativePlayer, null) && ReferenceEquals(aircraft, nativePlayer);
        }

        public static bool IsRemotePlayerAircraft(UniAircraft aircraft)
        {
            if (!InSession || ReferenceEquals(aircraft, null) || aircraft == null || _remoteManager == null)
                return false;
            foreach (ulong peerId in _remoteManager.GetAllPeerIds())
            {
                var remote = _remoteManager.GetAircraft(peerId);
                if (!ReferenceEquals(remote, null) && ReferenceEquals(remote, aircraft))
                    return true;
            }
            return false;
        }

        public static bool IsPlayerTarget(Target target)
        {
            if (ReferenceEquals(target, null) || target == null)
                return false;
            if (!InSession)
            {
                var single = UniAircraft.Player;
                return !ReferenceEquals(single, null) && single != null && ReferenceEquals(single.Target, target);
            }

            var local = _spawnManager?.LocalAircraft;
            if (!ReferenceEquals(local, null) && local != null && ReferenceEquals(local.Target, target))
                return true;
            if (_remoteManager != null && _remoteManager.IsRemoteTarget(target))
                return true;
            var nativePlayer = UniAircraft.Player;
            return !ReferenceEquals(nativePlayer, null) && nativePlayer != null && ReferenceEquals(nativePlayer.Target, target);
        }

        public static ulong GetOwnerPeerId(UniAircraft aircraft)
        {
            if (!InSession || ReferenceEquals(aircraft, null) || aircraft == null)
                return 0UL;

            var local = _spawnManager?.LocalAircraft;
            if (!ReferenceEquals(local, null) && ReferenceEquals(aircraft, local))
                return _session.LocalPeerId;

            if (_remoteManager != null)
            {
                foreach (ulong peerId in _remoteManager.GetAllPeerIds())
                {
                    var remote = _remoteManager.GetAircraft(peerId);
                    if (!ReferenceEquals(remote, null) && ReferenceEquals(remote, aircraft))
                        return peerId;
                }
            }

            var nativePlayer = UniAircraft.Player;
            if (!ReferenceEquals(nativePlayer, null) && ReferenceEquals(aircraft, nativePlayer))
                return _session.LocalPeerId;

            return 0UL;
        }

        public static UniAircraft GetPlayerAircraft(ulong peerId)
        {
            if (!InSession || peerId == 0)
                return null;
            if (peerId == _session.LocalPeerId)
            {
                var local = _spawnManager?.LocalAircraft;
                return local != null ? local : null;
            }
            var remote = _remoteManager?.GetAircraft(peerId);
            return remote != null ? remote : null;
        }

        public static void GetLivingPlayerAircraft(List<UniAircraft> destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            destination.Clear();

            if (!InSession)
            {
                var single = UniAircraft.Player;
                if (IsLivingAircraft(single))
                    destination.Add(single);
                return;
            }

            var local = _spawnManager?.LocalAircraft;
            if (IsLivingAircraft(local))
                destination.Add(local);

            if (_remoteManager != null)
            {
                foreach (ulong peerId in _remoteManager.GetAllPeerIds())
                {
                    var remote = _remoteManager.GetAircraft(peerId);
                    if (IsLivingAircraft(remote) && !ReferenceEquals(remote, local))
                        destination.Add(remote);
                }
            }
        }

        public static void GetLivingPlayerPositions(List<Vector3> destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            destination.Clear();

            int frame = -1;
            try { frame = Time.frameCount; } catch { }

            if (frame >= 0 && frame == _cachedPositionsFrame)
            {
                for (int i = 0; i < CachedPlayerPositions.Count; i++)
                    destination.Add(CachedPlayerPositions[i]);
                return;
            }

            CachedPlayerPositions.Clear();
            if (!InSession)
            {
                var single = UniAircraft.Player;
                if (IsLivingAircraft(single))
                    CachedPlayerPositions.Add(single.transform.position);
            }
            else
            {
                var local = _spawnManager?.LocalAircraft;
                if (IsLivingAircraft(local))
                    CachedPlayerPositions.Add(local.transform.position);

                if (_remoteManager != null)
                {
                    foreach (ulong peerId in _remoteManager.GetAllPeerIds())
                    {
                        var remote = _remoteManager.GetAircraft(peerId);
                        if (IsLivingAircraft(remote) && !ReferenceEquals(remote, local))
                            CachedPlayerPositions.Add(remote.transform.position);
                    }
                }
            }

            if (frame >= 0)
                _cachedPositionsFrame = frame;

            for (int i = 0; i < CachedPlayerPositions.Count; i++)
                destination.Add(CachedPlayerPositions[i]);
        }

        public static bool IsCampaignAiAircraft(UniAircraft aircraft)
            => InSession && _campaignEntities != null && aircraft != null
                && _campaignEntities.TryResolveEntityId(aircraft, out _);

        public static bool IsCampaignAiVehicle(JVehicle2 vehicle)
            => InSession && _campaignEntities != null && vehicle != null
                && _campaignEntities.TryResolveEntityId(vehicle, out _);

        public static bool IsCampaignAiTarget(Target target)
            => InSession && _campaignEntities != null && target != null
                && _campaignEntities.IsCampaignEntityTarget(target);

        public static bool TryGetCampaignEntityId(Target target, out uint entityId)
        {
            entityId = 0;
            return InSession && _campaignEntities != null && target != null
                && _campaignEntities.TryResolveEntityId(target, out entityId);
        }

        public static UniAircraft GetCampaignAiAircraft(uint entityId)
        {
            if (!InSession || _campaignEntities == null || entityId == 0)
                return null;
            var aircraft = _campaignEntities.GetTrackedAircraft(entityId);
            return aircraft != null ? aircraft : null;
        }

        public static JVehicle2 GetCampaignAiVehicle(uint entityId)
        {
            if (!InSession || _campaignEntities == null || entityId == 0)
                return null;
            var vehicle = _campaignEntities.GetVehicle(entityId);
            return vehicle != null ? vehicle : null;
        }

        public static void GetLivingCampaignAiAircraft(List<UniAircraft> destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            destination.Clear();
            if (!InSession || _campaignEntities == null) return;
            _campaignEntities.GetLivingTrackedAircraft(destination);
        }

        public static void GetLivingCampaignAiVehicles(List<JVehicle2> destination)
        {
            if (destination == null) throw new ArgumentNullException(nameof(destination));
            destination.Clear();
            if (!InSession || _campaignEntities == null) return;
            _campaignEntities.GetLivingTrackedVehicles(destination);
        }

        /// <summary>
        /// Convert a local Unity scene position into floating-origin-safe absolute world coordinates
        /// suitable for sending over <see cref="RegisterChannel"/> across peers at different origins.
        /// </summary>
        public static bool LocalToWorldPosition(Vector3 localPos, out double x, out double y, out double z)
        {
            var origin = _originService;
            if (origin != null)
            {
                origin.LocalToAbsolute(localPos, out x, out y, out z);
                return true;
            }
            x = localPos.x;
            y = localPos.y;
            z = localPos.z;
            return true;
        }

        /// <summary>
        /// Convert floating-origin-safe absolute world coordinates back into this peer's local Unity position.
        /// </summary>
        public static bool WorldToLocalPosition(double x, double y, double z, out Vector3 localPos)
        {
            var origin = _originService;
            if (origin != null)
            {
                localPos = origin.AbsoluteToLocal(x, y, z);
                return true;
            }
            localPos = new Vector3((float)x, (float)y, (float)z);
            return true;
        }

        /// <summary>True while TCAMP is applying host-replicated damage to a native Damageable.</summary>
        public static bool IsApplyingNetworkDamage => DamagePatch.NetworkDamageDepth > 0;

        /// <summary>True while TCAMP is materializing a replicated munition/weapon clone.</summary>
        public static bool IsMaterializingReplica => _world?.IsMaterializingReplica == true;

        // ── Pillar 5: Spawn/Despawn, Combat Events & Host Gameplay Tools ────

        public static event Action<TcampAircraftSpawnContext> OnBeforePlayerAircraftSpawn;
        public static event Action<TcampAircraftSpawnContext, UniAircraft> OnAfterPlayerAircraftSpawn;
        public static event Action<TcampAircraftSpawnContext, UniAircraft> OnPlayerAircraftDespawning;
        public static event Action<TcampKillEvent> OnPlayerKillOrDeath;
        public static event Action<TcampCampaignKillEvent> OnCampaignEntityKilled;
        public static event Action<TcampLocalDamageEvent> OnLocalDamageReceived;
        public static event Action<TcampPointsEvent> OnPointsAwarded;
        public static event Action OnScoresChanged;

        /// <summary>
        /// Request a host-validated airfield repair and refuel for the local player's aircraft
        /// through TCAMP's scoped <c>WorldInput</c> pipeline.
        /// </summary>
        public static bool RequestAirfieldRepair(Action<bool, string> onResult = null)
        {
            if (!IsWorldActive || _world == null)
            {
                InvokeResultSafe(onResult, false, "Multiplayer world is not active");
                return false;
            }
            return _world.SubmitAirfieldRepair(onResult);
        }

        /// <summary>True during the native application of a host-approved station refill.</summary>
        public static bool IsApplyingStoreRefill => _world?.ApplyingStoreRefill == true;

        /// <summary>
        /// Host-only helper that awards or deducts canonical scoreboard points for a player
        /// and broadcasts the official HUD point notification.
        /// </summary>
        public static bool HostAwardPoints(ulong peerId, int delta, string label, bool showInFeed = true)
        {
            if (!IsHost || _scoreTracker == null || peerId == 0 || delta == 0)
                return false;
            string cleanLabel = string.IsNullOrWhiteSpace(label) ? (delta > 0 ? "Bonus" : "Penalty") : label.Trim();
            if (cleanLabel.Length > 64)
                cleanLabel = cleanLabel.Substring(0, 64);
            return _scoreTracker.AwardPoints(peerId, delta, cleanLabel, showInFeed);
        }

        // ── Pillar 6: Lobby & In-Flight HUD UI Extension Points ─────────────

        public static IDisposable RegisterLobbyAircraftAction(TcampLobbyAction action)
            => ModLobbyRegistry.Register(action);

        public static IDisposable RegisterLobbySettingAction(TcampLobbySettingAction action)
            => ModLobbyRegistry.RegisterSetting(action);

        /// <summary>Requests TCAMP's lobby UI to redraw immediately if currently open.</summary>
        public static void RefreshLobbyUi()
            => ModLobbyRegistry.NotifyChanged();

        /// <summary>
        /// Displays a clean in-flight HUD notification using Tiny Combat Arena's native
        /// <c>FlightMessages2</c> feed. Works in both multiplayer and single-player.
        /// </summary>
        public static bool ShowHudMessage(string message, float durationSeconds = 4.5f, bool missionChannel = false)
        {
            if (string.IsNullOrWhiteSpace(message))
                return false;
            string clean = message.Trim();
            if (clean.Length > 160)
                clean = clean.Substring(0, 160);
            float clampedDuration = float.IsNaN(durationSeconds) || float.IsInfinity(durationSeconds)
                ? 4.5f
                : Math.Max(1f, Math.Min(15f, durationSeconds));
            try
            {
                Falcon.Game2.UI.FlightMessages2.AddMessage(
                    clean,
                    missionChannel ? Falcon.Game2.UI.FlightMessageType.Mission : Falcon.Game2.UI.FlightMessageType.Flight,
                    Falcon.Game2.UI.FlightMessageSound.None,
                    clampedDuration);
                return true;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"ShowHudMessage failed: {ex.Message}");
                return false;
            }
        }

        // ── Internal Session Wiring & Fault-Isolated Dispatch ───────────────

        internal static void BindSession(
            GameSession session,
            ConnectionManager connection,
            SpawnManager spawnManager,
            RemoteAircraftManager remoteManager,
            NativeWorldReplication world,
            ScoreTracker scoreTracker = null,
            CampaignEntityStateManager campaignEntities = null,
            FloatingOriginService originService = null,
            Compatibility.ModManifestCollector modSync = null)
        {
            UnbindSession();
            if (session == null || connection == null) return;

            _session = session;
            _spawnManager = spawnManager;
            _remoteManager = remoteManager;
            _world = world;
            _scoreTracker = scoreTracker;
            _campaignEntities = campaignEntities;
            _originService = originService;
            _modSync = modSync;
            if (modSync != null) modSync.TransferChanged += QueueProgress;
            _sessionBound = true;
            _notifiedSessionId = 0;
            _notifiedMatchId = 0;
            _lastNotifiedPhase = TcampPhase.Disconnected;
            _cachedPositionsFrame = -1;
            CachedPlayerPositions.Clear();

            Channels.BindSession(session, connection);
            Properties.BindSession(session, connection);
            session.OnPlayerJoined += HandlePlayerJoined;
            session.OnPlayerLeft += HandlePlayerLeft;
            session.OnStateChanged += HandleSessionStateChanged;

            if (_scoreTracker != null)
            {
                _scoreTracker.OnKillFeedUpdated += HandleKillFeedUpdated;
                _scoreTracker.OnCampaignKillRecorded += HandleCampaignKillRecorded;
                _scoreTracker.OnPointsEvent += HandlePointsEvent;
                _scoreTracker.OnScoresChanged += HandleScoresChanged;
            }
            if (_world != null)
            {
                _world.LocalDamageConfirmed += HandleLocalDamageConfirmed;
            }

            Tick();
        }

        internal static void Tick()
        {
            var session = _session;
            if (session == null || !_sessionBound) return;

            TcampPhase currentPhase = MapPhase(session.StateMachine.CurrentState);
            if (currentPhase != _lastNotifiedPhase)
            {
                TcampPhase previous = _lastNotifiedPhase;
                _lastNotifiedPhase = currentPhase;
                InvokeSafe(OnPhaseChanged, previous, currentPhase, nameof(OnPhaseChanged));
            }

            Properties.Tick();
            ulong sid = session.SessionId;
            if (sid != 0 && sid != _notifiedSessionId)
            {
                _notifiedSessionId = sid;
                ScopeChanged?.Invoke();
                InvokeSafe(OnSessionStarted, sid, nameof(OnSessionStarted));
            }

            ObserveSession(session);
        }

        internal static void UnbindSession()
        {
            bool hadStartedSession = _notifiedSessionId != 0;
            TcampPhase prevPhase = _lastNotifiedPhase;
            if (_session != null)
            {
                _session.OnPlayerJoined -= HandlePlayerJoined;
                _session.OnPlayerLeft -= HandlePlayerLeft;
                _session.OnStateChanged -= HandleSessionStateChanged;
            }
            if (_scoreTracker != null)
            {
                _scoreTracker.OnKillFeedUpdated -= HandleKillFeedUpdated;
                _scoreTracker.OnCampaignKillRecorded -= HandleCampaignKillRecorded;
                _scoreTracker.OnPointsEvent -= HandlePointsEvent;
                _scoreTracker.OnScoresChanged -= HandleScoresChanged;
            }
            if (_world != null)
            {
                _world.LocalDamageConfirmed -= HandleLocalDamageConfirmed;
            }
            Channels.UnbindSession();
            Properties.UnbindSession();
            _session = null;
            _spawnManager = null;
            _remoteManager = null;
            _world = null;
            _scoreTracker = null;
            _campaignEntities = null;
            _originService = null;
            _sessionBound = false;
            DetachObservers();
            _notifiedSessionId = 0;
            _notifiedMatchId = 0;
            _lastNotifiedPhase = TcampPhase.Disconnected;
            _cachedPositionsFrame = -1;
            CachedPlayerPositions.Clear();

            if (prevPhase != TcampPhase.Disconnected)
                InvokeSafe(OnPhaseChanged, prevPhase, TcampPhase.Disconnected, nameof(OnPhaseChanged));
            if (hadStartedSession)
                InvokeSafe(OnSessionEnded, nameof(OnSessionEnded));
        }

        internal static void NotifyBeforePlayerAircraftSpawn(TcampAircraftSpawnContext context)
            => InvokeSafe(OnBeforePlayerAircraftSpawn, context, nameof(OnBeforePlayerAircraftSpawn));

        internal static void NotifyAfterPlayerAircraftSpawn(TcampAircraftSpawnContext context, UniAircraft aircraft)
            => InvokeSafe(OnAfterPlayerAircraftSpawn, context, aircraft, nameof(OnAfterPlayerAircraftSpawn));

        internal static void NotifyPlayerAircraftDespawning(TcampAircraftSpawnContext context, UniAircraft aircraft)
            => InvokeSafe(OnPlayerAircraftDespawning, context, aircraft, nameof(OnPlayerAircraftDespawning));

        internal static void ResetForTests(Func<double> channelClock = null, Func<double> propertyClock = null)
        {
            ClearObserversForTests();
            OnSessionStarted = null;
            OnSessionEnded = null;
            OnPeerJoined = null;
            OnPeerLeft = null;
            OnMatchChanged = null;
            OnPhaseChanged = null;
            OnPlayerPropertyChanged = null;
            OnMatchPropertyChanged = null;
            OnBeforePlayerAircraftSpawn = null;
            OnAfterPlayerAircraftSpawn = null;
            OnPlayerAircraftDespawning = null;
            OnPlayerKillOrDeath = null;
            OnCampaignEntityKilled = null;
            OnLocalDamageReceived = null;
            OnPointsAwarded = null;
            OnScoresChanged = null;
            UnbindSession();
            Channels = new ModChannelManager(channelClock);
            Properties = new ModPropertyStore(propertyClock ?? channelClock);
            WirePropertyStoreEvents();
            Mods.Clear();
            ModHandshakeRegistry.ClearForTests();
            ModLobbyRegistry.ClearForTests();
        }

        private static void WirePropertyStoreEvents()
        {
            Properties.PlayerPropertyChanged += (peerId, key, val) =>
            {
                if (peerId == LocalPeerId && Values.TryGetValue(key, out var refresh)) refresh();
                InvokeSafe(OnPlayerPropertyChanged, peerId, key, val, nameof(OnPlayerPropertyChanged));
            };
            Properties.MatchPropertyChanged += (key, val) =>
            {
                if (Values.TryGetValue(key, out var refresh)) refresh();
                InvokeSafe(OnMatchPropertyChanged, key, val, nameof(OnMatchPropertyChanged));
                if (Phase == TcampPhase.Lobby)
                    ModLobbyRegistry.NotifyChanged();
            };
        }

        private static void HandlePlayerJoined(PlayerInfo info)
        {
            if (info != null)
                InvokeSafe(OnPeerJoined, info.PeerId, nameof(OnPeerJoined));
        }

        private static void HandlePlayerLeft(PlayerInfo info)
        {
            if (info != null)
            {
                Observed.Remove(info.PeerId);
                InvokeSafe(OnPeerLeft, info.PeerId, nameof(OnPeerLeft));
            }
        }

        private static void HandleSessionStateChanged(GameState oldState, GameState newState)
        {
            TcampPhase next = MapPhase(newState);
            if (next != _lastNotifiedPhase)
            {
                TcampPhase prev = _lastNotifiedPhase;
                _lastNotifiedPhase = next;
                InvokeSafe(OnPhaseChanged, prev, next, nameof(OnPhaseChanged));
            }
        }

        private static void HandleKillFeedUpdated(KillFeedEntry entry)
        {
            if (entry.IsSystemMessage || entry.IsPointEvent)
                return;
            if (entry.VictimId == ScoreEventPacket.CampaignVictimSentinelId || entry.VictimId == 0)
                return;

            bool isFriendly = entry.KillerId != 0 && !entry.HasKillCredit
                && string.Equals(entry.KillerName, "Friendly fire", StringComparison.OrdinalIgnoreCase);
            bool isEjection = string.Equals(entry.KillerName, "Ejected", StringComparison.OrdinalIgnoreCase)
                || (entry.WeaponName != null && entry.WeaponName.IndexOf("Ejected", StringComparison.OrdinalIgnoreCase) >= 0)
                || string.Equals(entry.WeaponName, "Ejection", StringComparison.OrdinalIgnoreCase)
                || string.Equals(entry.WeaponName, "Bailout", StringComparison.OrdinalIgnoreCase);
            bool isSelfOrEnv = entry.KillerId == 0;

            var evt = new TcampKillEvent(
                killerPeerId: entry.KillerId,
                victimPeerId: entry.VictimId,
                killerName: entry.KillerName ?? "",
                victimName: entry.VictimName ?? "",
                weaponName: entry.WeaponName ?? "",
                isFriendlyFire: isFriendly,
                isEjection: isEjection,
                isSelfOrEnvironment: isSelfOrEnv,
                pointsDelta: entry.PointsDelta,
                victimPointsDelta: entry.VictimPointsDelta);
            InvokeSafe(OnPlayerKillOrDeath, evt, nameof(OnPlayerKillOrDeath));
        }

        private static void HandleCampaignKillRecorded(CampaignKillEvent entry)
        {
            var evt = new TcampCampaignKillEvent(
                killerPeerId: entry.KillerId,
                entityId: entry.EntityId,
                victimName: entry.VictimName ?? "",
                weaponName: entry.WeaponName ?? "",
                targetTypeCode: entry.TargetTypeCode);
            InvokeSafe(OnCampaignEntityKilled, evt, nameof(OnCampaignEntityKilled));
        }

        private static void HandleLocalDamageConfirmed(ulong attackerPeerId, string weaponName)
        {
            var evt = new TcampLocalDamageEvent(attackerPeerId, weaponName ?? "");
            InvokeSafe(OnLocalDamageReceived, evt, nameof(OnLocalDamageReceived));
        }

        private static void HandlePointsEvent(PointsFeedEvent entry)
        {
            var evt = new TcampPointsEvent(
                peerId: entry.PeerId,
                playerName: entry.PlayerName ?? "",
                pointsDelta: entry.PointsDelta,
                label: entry.Label ?? "");
            InvokeSafe(OnPointsAwarded, evt, nameof(OnPointsAwarded));
        }

        private static void HandleScoresChanged()
            => InvokeSafe(OnScoresChanged, nameof(OnScoresChanged));

        private static bool IsLivingAircraft(UniAircraft aircraft)
        {
            if (ReferenceEquals(aircraft, null) || aircraft == null)
                return false;
            if (aircraft.ArePilotsEjected)
                return false;
            if (aircraft.Damage != null && aircraft.Damage.IsDestroyed)
                return false;
            return true;
        }

        internal static TcampPhase MapPhase(GameState state)
        {
            switch (state)
            {
                case GameState.HostingLobby:
                case GameState.ClientLobby:
                case GameState.ReturningToLobby:
                    return TcampPhase.Lobby;
                case GameState.Loading:
                    return TcampPhase.Loading;
                case GameState.Spawning:
                    return TcampPhase.Spawning;
                case GameState.InGame:
                    return TcampPhase.InGame;
                case GameState.Respawning:
                    return TcampPhase.Respawning;
                case GameState.CatchingUp:
                    return TcampPhase.CatchingUp;
                default:
                    return TcampPhase.Disconnected;
            }
        }

        internal static TcampGameMode MapGameMode(MultiplayerGameMode mode)
        {
            switch (mode)
            {
                case MultiplayerGameMode.TeamDogfight:
                    return TcampGameMode.TeamDogfight;
                case MultiplayerGameMode.CampaignPvE:
                    return TcampGameMode.CampaignPvE;
                default:
                    return TcampGameMode.FreeForAll;
            }
        }

        private static TcampPlayerSnapshot ToSnapshot(PlayerInfo info, ulong localPeerId)
        {
            return new TcampPlayerSnapshot(
                aircraft: new TcampAircraftId(SessionId, MatchId, info.PeerId, info.LifeId, info.LoadoutEpoch),
                playerName: info.PlayerName ?? "",
                selectedAircraft: info.SelectedAircraft ?? "",
                selectedLoadout: info.SelectedLoadout ?? "",
                selectedAirfield: info.SelectedAirfield ?? "",
                teamId: (int)info.Team,
                kills: info.Kills,
                deaths: info.Deaths,
                assists: info.Assists,
                points: info.Points,
                isReady: info.IsReady,
                isAlive: info.IsAlive,
                isConnected: info.IsConnected,
                isHost: info.IsHost,
                isLocal: info.PeerId == localPeerId);
        }

        private static void InvokeSafe(Action evt, string eventName)
        {
            if (evt == null) return;
            foreach (Delegate d in evt.GetInvocationList())
            {
                try { ((Action)d)(); }
                catch (Exception ex) { Log.Warning(Tag, $"{eventName} subscriber threw {ex.GetType().Name}: {ex.Message}"); }
            }
        }

        internal static void InvokeSafe<T>(Action<T> evt, T arg, string eventName)
        {
            if (evt == null) return;
            foreach (Delegate d in evt.GetInvocationList())
            {
                try { ((Action<T>)d)(arg); }
                catch (Exception ex) { Log.Warning(Tag, $"{eventName} subscriber threw {ex.GetType().Name}: {ex.Message}"); }
            }
        }

        private static void InvokeSafe<T1, T2>(Action<T1, T2> evt, T1 arg1, T2 arg2, string eventName)
        {
            if (evt == null) return;
            foreach (Delegate d in evt.GetInvocationList())
            {
                try { ((Action<T1, T2>)d)(arg1, arg2); }
                catch (Exception ex) { Log.Warning(Tag, $"{eventName} subscriber threw {ex.GetType().Name}: {ex.Message}"); }
            }
        }

        private static void InvokeSafe<T1, T2, T3>(Action<T1, T2, T3> evt, T1 arg1, T2 arg2, T3 arg3, string eventName)
        {
            if (evt == null) return;
            foreach (Delegate d in evt.GetInvocationList())
            {
                try { ((Action<T1, T2, T3>)d)(arg1, arg2, arg3); }
                catch (Exception ex) { Log.Warning(Tag, $"{eventName} subscriber threw {ex.GetType().Name}: {ex.Message}"); }
            }
        }

        internal static void InvokeResultSafe(Action<bool, string> callback, bool ok, string message)
        {
            if (callback == null) return;
            try { callback(ok, message); }
            catch (Exception ex) { Log.Warning(Tag, $"AirfieldRepair result callback threw {ex.GetType().Name}: {ex.Message}"); }
        }
    }
}
