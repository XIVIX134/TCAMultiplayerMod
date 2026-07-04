using System;
using UnityEngine;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Game
{
    /// <summary>
    /// Handles the death → respawn screen → respawn cycle for N-player sessions.
    /// Registers packet handlers for RequestRespawn(50) and Respawned(51).
    /// Created per GameSession, disposed with it. No static state.
    /// </summary>
    public class RespawnManager : IDisposable
    {
        private const string Tag = "RESPAWN";
        private const float RespawnCooldown = 5.0f;

        private readonly GameSession _session;
        private readonly ConnectionManager _connection;
        private readonly PacketRouter _router;
        private readonly RemoteAircraftManager _remoteManager;

        private float _deathTime;
        private bool _awaitingRespawn;
        private bool _disposed;

        /// <summary>Raised when the local player's aircraft is destroyed.</summary>
        public event Action OnDeathDetected;

        /// <summary>Raised when respawn cooldown elapses (UI shows respawn button).</summary>
        public event Action OnRespawnReady;

        /// <summary>Raised when Campaign PvE uses no-respawn/spectator death flow.</summary>
        public event Action OnSpectateOnlyDeath;

        /// <summary>
        /// Raised when a Campaign PvE player dies but can still re-sortie. The
        /// session shows the native Arena briefing menu; pressing START SORTIE
        /// calls <see cref="RequestRespawn"/>.
        /// </summary>
        public event Action OnCampaignReSortie;

        /// <summary>Raised when any peer (local or remote) completes respawn. Args: (peerId, aircraftType).</summary>
        public event Action<ulong, string> OnPeerRespawned;

        /// <summary>
        /// Raised when the host rejects the local player's respawn request.
        /// Without this the requester would wait forever on an approval that
        /// never comes. Arg: human-readable reason.
        /// </summary>
        public event Action<string> OnRespawnDenied;

        /// <summary>
        /// Campaign PvE respawn gate. Returns true while the shared mission pilot
        /// pool allows another re-sortie. Wired by the session layer to the
        /// CampaignPvEManager; null/false means single-life/spectate-only.
        /// </summary>
        public Func<bool> CampaignRespawnAllowed;

        // ── Constructor ─────────────────────────────────────────────

        public RespawnManager(
            GameSession session,
            ConnectionManager connection,
            PacketRouter router,
            RemoteAircraftManager remoteManager)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _router = router ?? throw new ArgumentNullException(nameof(router));
            _remoteManager = remoteManager ?? throw new ArgumentNullException(nameof(remoteManager));

            _router.Register(PacketType.RequestRespawn, HandleRespawnRequestRaw);
            _router.Register(PacketType.Respawned, HandleRespawnedRaw);
            _router.Register(PacketType.RespawnDenied, HandleRespawnDeniedRaw);
            Log.Info(Tag, "Initialized");
        }

        // ── Death Detection ─────────────────────────────────────────

        /// <summary>
        /// Called when the local player's aircraft is destroyed
        /// (via GameEventBridge.OnAircraftDestroyed).
        /// Transitions to Respawning state and starts cooldown timer.
        /// </summary>
        public void HandleLocalDeath(UniAircraft aircraft)
        {
            if (_disposed) return;

            var currentState = _session.StateMachine.CurrentState;
            if (currentState != GameState.InGame)
            {
                Log.Warning(Tag, $"Death detected in state {currentState}, ignoring");
                return;
            }

            if (!_session.StateMachine.TryTransition(GameState.Respawning))
            {
                Log.Error(Tag, "Failed to transition InGame → Respawning");
                return;
            }

            var localPlayer = _session.GetLocalPlayer();
            uint lifeId = localPlayer != null ? _session.EndPlayerLife(localPlayer.PeerId) : 0;

            _deathTime = Time.time;

            bool campaign = _session.GameMode == Core.MultiplayerGameMode.CampaignPvE;
            bool canRespawn = !campaign || (CampaignRespawnAllowed?.Invoke() ?? false);
            _awaitingRespawn = canRespawn;

            if (campaign && !canRespawn)
            {
                Log.Info(Tag, $"Campaign PvE local death, life={lifeId}; no pilots remain, spectating");
                OnSpectateOnlyDeath?.Invoke();
            }
            else if (campaign)
            {
                // Re-sortie is driven by the native Arena briefing menu, not the
                // dogfight cooldown/respawn-screen. START SORTIE -> RequestRespawn.
                _awaitingRespawn = false;
                Log.Info(Tag, $"Campaign PvE local death, life={lifeId}; returning to briefing menu to re-sortie");
                OnCampaignReSortie?.Invoke();
            }
            else
            {
                Log.Info(Tag, $"Local death detected, life={lifeId}, cooldown {RespawnCooldown}s");
                OnDeathDetected?.Invoke();
            }
        }

        // ── Cooldown ────────────────────────────────────────────────

        /// <summary>
        /// Call each frame. Checks respawn cooldown and fires
        /// <see cref="OnRespawnReady"/> when the player may request respawn.
        /// </summary>
        public void Update()
        {
            if (_disposed) return;
            if (!_awaitingRespawn) return;

            // The session can leave Respawning by another path while the cooldown
            // runs (host return-to-lobby, mission end); don't fire a stale
            // OnRespawnReady into the lobby.
            if (_session.StateMachine.CurrentState != GameState.Respawning)
            {
                _awaitingRespawn = false;
                return;
            }

            if (Time.time - _deathTime >= RespawnCooldown)
            {
                _awaitingRespawn = false;
                Log.Info(Tag, "Respawn cooldown elapsed");
                OnRespawnReady?.Invoke();
            }
        }

        // ── Outbound: Client sends RequestRespawn to host ───────────

        /// <summary>
        /// Send a respawn request to the host. Called by UI after cooldown.
        /// Host processes locally; clients send over the network.
        /// </summary>
        public void RequestRespawn()
        {
            if (_disposed) return;

            if (_session.GameMode == Core.MultiplayerGameMode.CampaignPvE
                && (CampaignRespawnAllowed?.Invoke() != true))
            {
                Log.Warning(Tag, "Respawn requested in Campaign PvE but no pilots remain");
                return;
            }

            if (_session.StateMachine.CurrentState != GameState.Respawning)
            {
                Log.Warning(Tag, "RequestRespawn called outside Respawning state, ignoring");
                return;
            }

            if (_session.IsHost)
            {
                // Host processes own respawn locally — no network round-trip
                HandleRespawnRequest(_session.LocalPeerId);
            }
            else
            {
                var packet = new LobbyRespawnRequestPacket
                {
                    PeerId = _session.LocalPeerId
                };

                var payload = PacketSerializer.SerializeLobbyRespawnRequest(packet);
                var frame = PacketSerializer.Serialize(PacketType.RequestRespawn, payload);
                _connection.BroadcastReliable(frame);
                Log.Info(Tag, "Sent respawn request to host");
            }
        }

        // ── Inbound: Host receives RequestRespawn ───────────────────

        private void HandleRespawnRequestRaw(ulong fromPeerId, byte[] data)
        {
            if (_disposed) return;

            if (!_session.IsHost)
            {
                Log.Warning(Tag, $"Non-host received RequestRespawn from {fromPeerId}, ignoring");
                return;
            }

            var (_, payload) = PacketSerializer.Deserialize(data);
            if (payload == null)
            {
                Log.Warning(Tag, $"Null RequestRespawn payload from peer {fromPeerId}");
                return;
            }

            var packet = PacketSerializer.DeserializeLobbyRespawnRequest(payload);
            if (packet.PeerId != fromPeerId && fromPeerId != _session.LocalPeerId)
            {
                Log.Warning(Tag, $"Respawn request peer mismatch from {fromPeerId}: peer={packet.PeerId}");
                return;
            }
            HandleRespawnRequest(packet.PeerId);
        }

        /// <summary>
        /// Host validates a respawn request, then broadcasts Respawned(51)
        /// to all connected peers using AircraftChangedPacket format.
        /// </summary>
        private void HandleRespawnRequest(ulong peerId)
        {
            var player = _session.GetPlayer(peerId);
            if (player == null)
            {
                DenyRespawn(peerId, "Unknown player");
                return;
            }
            if (_session.GameMode == Core.MultiplayerGameMode.CampaignPvE
                && (CampaignRespawnAllowed?.Invoke() != true))
            {
                DenyRespawn(peerId, "No pilots remain to re-sortie");
                return;
            }
            if (player.IsAlive || !player.IsAwaitingRespawn)
            {
                DenyRespawn(peerId, "Respawn not available right now");
                return;
            }

            string aircraftType = player.SelectedAircraft ?? "F-16C";
            string loadoutName = player.SelectedLoadout ?? "";
            Log.Info(Tag, $"Host approving respawn: peer {peerId} ({aircraftType} / {loadoutName}) oldLife={player.LifeId}");

            // Broadcast Respawned(51) to all peers
            var respawnedPacket = new AircraftChangedPacket
            {
                PlayerId = peerId,
                AircraftType = aircraftType,
                IsAlive = true,
                LoadoutName = loadoutName
            };

            var payload = PacketSerializer.SerializeAircraftChanged(respawnedPacket);
            var frame = PacketSerializer.Serialize(PacketType.Respawned, payload);
            _connection.BroadcastReliable(frame);

            // Host processes the respawn locally as well
            HandleRespawned(peerId, aircraftType, loadoutName);
        }

        // ── Inbound: All peers receive Respawned ────────────────────

        private void HandleRespawnedRaw(ulong fromPeerId, byte[] data)
        {
            if (_disposed) return;

            var (_, payload) = PacketSerializer.Deserialize(data);
            if (payload == null)
            {
                Log.Warning(Tag, $"Null Respawned payload from peer {fromPeerId}");
                return;
            }

            var packet = PacketSerializer.DeserializeAircraftChanged(payload);
            if (_session.IsHost && fromPeerId != _session.LocalPeerId)
            {
                Log.Warning(Tag, $"Client sent Respawned from {fromPeerId}, ignoring");
                return;
            }
            HandleRespawned(packet.PlayerId, packet.AircraftType, packet.LoadoutName);
        }

        /// <summary>
        /// Process a Respawned notification for any peer.
        /// Remote peers: clean up old clone via RemoteAircraftManager.
        /// Local peer: transition back through Spawning → InGame.
        /// </summary>
        private void HandleRespawned(ulong peerId, string aircraftType, string loadoutName = null)
        {
            Log.Info(Tag, $"Peer {peerId} respawned with {aircraftType}");

            // For the local peer the state transition must succeed BEFORE we commit
            // a new life or spawn. A stray/late Respawned that arrives after we've
            // left the Respawning state (host return-to-lobby, mission end) would
            // otherwise spawn an aircraft in the lobby/loading screen.
            if (peerId == _session.LocalPeerId && !HandleLocalRespawn(aircraftType))
            {
                Log.Warning(Tag, "Ignoring Respawned for local peer: not in a respawnable state");
                return;
            }

            var player = _session.GetPlayer(peerId);
            uint lifeId = player != null ? _session.BeginPlayerLife(peerId) : 0;

            // Adopt the respawn selection so every peer's player info matches
            // (clone spawning reads SelectedAircraft/SelectedLoadout from here)
            if (player != null)
            {
                if (!string.IsNullOrEmpty(aircraftType))
                    player.SelectedAircraft = aircraftType;
                if (!string.IsNullOrEmpty(loadoutName))
                    player.SelectedLoadout = loadoutName;
            }

            if (peerId != _session.LocalPeerId)
            {
                HandleRemoteRespawn(peerId, aircraftType);
            }

            Log.Info(Tag, $"Peer {peerId} active life={lifeId}");
            OnPeerRespawned?.Invoke(peerId, aircraftType);
        }

        // ── Denied respawn (host rejection → requester) ─────────────

        private void DenyRespawn(ulong peerId, string reason)
        {
            Log.Warning(Tag, $"Rejected respawn request from peer {peerId}: {reason}");

            if (peerId == _session.LocalPeerId)
            {
                // Host rejecting its own request — no network round-trip.
                OnRespawnDenied?.Invoke(reason);
                return;
            }

            var packet = new RespawnDeniedPacket { PeerId = peerId, Reason = reason };
            var payload = PacketSerializer.SerializeRespawnDenied(packet);
            _connection.SendReliable(peerId, PacketSerializer.Serialize(PacketType.RespawnDenied, payload));
        }

        private void HandleRespawnDeniedRaw(ulong fromPeerId, byte[] data)
        {
            if (_disposed || _session.IsHost)
                return;
            if (fromPeerId != 1)
            {
                Log.Warning(Tag, $"Rejected RespawnDenied from non-host peer {fromPeerId}");
                return;
            }

            var (_, payload) = PacketSerializer.Deserialize(data);
            if (payload == null)
                return;

            var packet = PacketSerializer.DeserializeRespawnDenied(payload);
            if (packet.PeerId != _session.LocalPeerId)
                return;

            Log.Warning(Tag, $"Host denied respawn: {packet.Reason}");
            OnRespawnDenied?.Invoke(packet.Reason ?? "Respawn denied by host");
        }

        // ── Local respawn ───────────────────────────────────────────

        // Returns true only if the local peer actually entered Spawning; the caller
        // must not commit a new life or spawn when this fails.
        private bool HandleLocalRespawn(string aircraftType)
        {
            // Respawning → Spawning
            if (!_session.StateMachine.TryTransition(GameState.Spawning))
            {
                Log.Error(Tag, "Failed to transition Respawning → Spawning");
                return false;
            }

            Log.Info(Tag, $"Local respawn: entering Spawning ({aircraftType})");

            // Broadcast AircraftChanged(52) so all peers know our aircraft
            BroadcastAircraftChanged(aircraftType);

            // Spawning → InGame
            if (!_session.StateMachine.TryTransition(GameState.InGame))
            {
                Log.Warning(Tag, "Spawning → InGame transition deferred (may complete externally)");
            }

            return true;
        }

        private void BroadcastAircraftChanged(string aircraftType)
        {
            var changedPacket = new AircraftChangedPacket
            {
                PlayerId = _session.LocalPeerId,
                AircraftType = aircraftType,
                IsAlive = true
            };

            var payload = PacketSerializer.SerializeAircraftChanged(changedPacket);
            var frame = PacketSerializer.Serialize(PacketType.AircraftChanged, payload);
            _connection.BroadcastReliable(frame);
        }

        // ── Remote respawn ──────────────────────────────────────────

        private void HandleRemoteRespawn(ulong peerId, string aircraftType)
        {
            _remoteManager.RespawnPeer(peerId, aircraftType);
            Log.Info(Tag, $"Remote peer {peerId} marked for respawn ({aircraftType})");
        }

        // ── Dispose ─────────────────────────────────────────────────

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _router.Unregister(PacketType.RequestRespawn, HandleRespawnRequestRaw);
            _router.Unregister(PacketType.Respawned, HandleRespawnedRaw);
            _router.Unregister(PacketType.RespawnDenied, HandleRespawnDeniedRaw);

            _awaitingRespawn = false;

            OnDeathDetected = null;
            OnRespawnReady = null;
            OnSpectateOnlyDeath = null;
            OnCampaignReSortie = null;
            OnPeerRespawned = null;
            OnRespawnDenied = null;

            Log.Info(Tag, "Disposed");
        }
    }
}
