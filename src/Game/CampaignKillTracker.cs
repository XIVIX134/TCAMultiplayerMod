using System;
using System.Collections.Generic;
using Falcon.Damage;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using TCAMultiplayer.Core;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Game
{
    /// <summary>
    /// Host-only: converts native campaign AI/entity destruction into one
    /// authoritative kill credit via ScoreTracker (which broadcasts the
    /// sentinel ScoreEvent to clients). Attribution mirrors the native
    /// results path — the fatal DamageSource.SourceTarget decides credit —
    /// so AI/SAM/environment kills are never miscredited to a player.
    /// Mirrors DeathEventCoordinator's destruction handling for players.
    /// </summary>
    public sealed class CampaignKillTracker : IDisposable
    {
        private const string Tag = "CAMPAIGN-KILL";

        private readonly GameSession _session;
        private readonly CampaignEntityStateManager _campaignEntities;
        private readonly RemoteAircraftManager _remoteManager;
        private readonly Func<UniAircraft> _localAircraftProvider;
        private readonly ScoreTracker _scoreTracker;
        private readonly Func<Target, ulong> _attackerPeerProvider;
        private readonly Func<uint, ulong, IEnumerable<ulong>> _assistPeersProvider;
        // Entities already routed to ScoreTracker (which dedupes again); this
        // set just keeps repeated part-destruction events cheap to ignore.
        private readonly HashSet<uint> _handledEntities = new HashSet<uint>();
        private bool _disposed;

        public CampaignKillTracker(
            GameSession session,
            CampaignEntityStateManager campaignEntities,
            RemoteAircraftManager remoteManager,
            Func<UniAircraft> localAircraftProvider,
            ScoreTracker scoreTracker,
            Func<Target, ulong> attackerPeerProvider = null,
            Func<uint, ulong, IEnumerable<ulong>> assistPeersProvider = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _campaignEntities = campaignEntities ?? throw new ArgumentNullException(nameof(campaignEntities));
            _remoteManager = remoteManager ?? throw new ArgumentNullException(nameof(remoteManager));
            _localAircraftProvider = localAircraftProvider ?? throw new ArgumentNullException(nameof(localAircraftProvider));
            _scoreTracker = scoreTracker ?? throw new ArgumentNullException(nameof(scoreTracker));
            _attackerPeerProvider = attackerPeerProvider;
            _assistPeersProvider = assistPeersProvider;

            Damageable.OnAnythingDestroyed += HandleAnythingDestroyed;
            Log.Info(Tag, "Initialized");
        }

        private void HandleAnythingDestroyed(DestroyedEvent evt)
        {
            if (_disposed) return;
            // Host is the campaign damage authority: only its native destruction
            // events carry trustworthy MostRecentDamage attribution. Clients
            // learn credited kills from the host's ScoreEvent broadcast.
            if (!_session.IsHost) return;
            if (_session.GameMode != MultiplayerGameMode.CampaignPvE) return;

            var destroyed = evt.Destroyed;
            if (destroyed == null) return;

            if (!TryResolvePrimaryEntity(destroyed, out uint entityId, out Target victimTarget))
                return;

            // Count each campaign entity once, no matter how many of its
            // damageable parts raise destruction events.
            if (!_handledEntities.Add(entityId))
                return;

            var damage = evt.DamageSource;
            ulong killerId = ResolveKillerPeerId(damage.SourceTarget, victimTarget, entityId, out bool friendlyKill);
            if (killerId == 0)
            {
                Log.Debug(Tag, $"Campaign entity {entityId} destroyed without player credit "
                    + $"(source={(damage.SourceTarget != null ? damage.SourceTarget.DataName : "none")})");
                return;
            }

            string victimName = victimTarget != null && !string.IsNullOrEmpty(victimTarget.DataName)
                ? victimTarget.DataName
                : "Ground target";

            if (friendlyKill)
            {
                Log.Info(Tag, $"Friendly campaign kill penalized: killer={killerId} entity={entityId} victim={victimName}");
                _scoreTracker.RecordFriendlyAiKill(killerId, entityId, victimName);
                return;
            }

            byte targetTypeCode = victimTarget != null ? (byte)victimTarget.TargetType : (byte)TargetType.None;
            string weapon = string.IsNullOrEmpty(damage.Weapon) ? "Unknown" : damage.Weapon;

            Log.Info(Tag, $"Campaign kill: killer={killerId} entity={entityId} victim={victimName} weapon={weapon}");
            _scoreTracker.RecordCampaignEntityKill(killerId, entityId, victimName, weapon, targetTypeCode);

            if (_assistPeersProvider != null)
            {
                foreach (ulong assistPeer in _assistPeersProvider(entityId, killerId))
                    _scoreTracker.RecordAssist(assistPeer, 0, victimName, ScorePoints.AiKillAssist, "AI Kill Assist");
            }
        }

        /// <summary>
        /// Resolve a destroyed Damageable to its whole campaign entity. Sub-part
        /// destruction (turrets, wings) is ignored — only the primary damageable
        /// marks the entity as killed, matching DeathEventCoordinator's
        /// primary-damageable rule for player aircraft.
        /// </summary>
        private bool TryResolvePrimaryEntity(Damageable destroyed, out uint entityId, out Target victimTarget)
        {
            entityId = 0;
            victimTarget = null;

            var aircraft = destroyed.GetComponentInParent<UniAircraft>();
            if (aircraft != null)
            {
                if (!IsPrimaryDamageable(destroyed, aircraft.Damage, aircraft.gameObject)) return false;
                if (!_campaignEntities.TryResolveEntityId(aircraft, out entityId)) return false;
                victimTarget = aircraft.GetComponentInChildren<Target>();
                return true;
            }

            var vehicle = destroyed.GetComponentInParent<JVehicle2>();
            if (vehicle != null)
            {
                if (!IsPrimaryDamageable(destroyed, vehicle.Damage, vehicle.gameObject)) return false;
                if (!_campaignEntities.TryResolveEntityId(vehicle, out entityId)) return false;
                victimTarget = vehicle.Target ?? vehicle.GetComponentInChildren<Target>();
                return true;
            }

            return false;
        }

        private static bool IsPrimaryDamageable(Damageable destroyed, Damageable primary, UnityEngine.GameObject owner)
        {
            if (primary != null)
                return ReferenceEquals(destroyed, primary);
            return ReferenceEquals(destroyed, owner.GetComponentInChildren<Damageable>());
        }

        /// <summary>
        /// Map the fatal DamageSource back to a player peer. Campaign-entity
        /// sources (AI aircraft, vehicles, SAM/AAA) and unresolvable sources
        /// yield 0 — no credit — so AI/environment kills can never be
        /// misattributed to the host or any other player. Friendly campaign
        /// kills (same coalition) are also uncredited, mirroring the
        /// player-vs-player friendly-fire suppression.
        /// </summary>
        private ulong ResolveKillerPeerId(Target sourceTarget, Target victimTarget, uint entityId, out bool friendlyKill)
        {
            friendlyKill = false;
            // In-flight native weapons retain the managed Target after its Unity
            // object is gone, or after the host rebuilds that aircraft's replica.
            // Shared attribution retains its canonical owner until match reset.
            if (ReferenceEquals(sourceTarget, null))
                return 0;

            ulong killerId = _attackerPeerProvider != null
                ? _attackerPeerProvider(sourceTarget)
                : ResolveLiveKillerPeerId(sourceTarget, entityId);
            if (killerId == 0)
                return 0;

            // Target.Coalition is a managed field-backed getter in the supported
            // native game. Reading it is safe on a retained, Unity-destroyed Target;
            // hierarchy/component access below is reserved for live-only fallback.
            if (victimTarget != null && sourceTarget.Coalition == victimTarget.Coalition)
            {
                friendlyKill = true;
                return killerId;
            }

            return killerId;
        }

        private ulong ResolveLiveKillerPeerId(Target sourceTarget, uint entityId)
        {
            if (sourceTarget == null)
                return 0;

            // AI-vs-AI (or SAM/AAA) kill: the source is itself a campaign entity.
            if (_campaignEntities.TryResolveEntityId(sourceTarget, out uint sourceEntityId))
            {
                Log.Debug(Tag, $"Campaign entity {entityId} destroyed by campaign entity {sourceEntityId}; no player credit");
                return 0;
            }

            var ownerAircraft = sourceTarget.GetComponentInParent<UniAircraft>();
            if (ownerAircraft == null)
                return 0;

            ulong killerId = 0;
            var localAircraft = _localAircraftProvider();
            if (localAircraft != null && ReferenceEquals(ownerAircraft, localAircraft))
            {
                killerId = _session.LocalPeerId;
            }
            else
            {
                foreach (var peerId in _remoteManager.GetAllPeerIds())
                {
                    var peerAircraft = _remoteManager.GetAircraft(peerId);
                    if (peerAircraft != null && ReferenceEquals(ownerAircraft, peerAircraft))
                    {
                        killerId = peerId;
                        break;
                    }
                }
            }

            return killerId;
        }

        public void Reset()
        {
            if (_disposed) return;
            _handledEntities.Clear();
            Log.Debug(Tag, "Campaign kill dedupe reset");
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            Damageable.OnAnythingDestroyed -= HandleAnythingDestroyed;
            _handledEntities.Clear();
            Log.Info(Tag, "Disposed");
        }
    }
}
