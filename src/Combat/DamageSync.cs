using System;
using System.Collections.Generic;
using UnityEngine;
using Falcon;
using Falcon.Damage;
using Falcon.Stores;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using TCAMultiplayer.Patches;

namespace TCAMultiplayer.Combat
{
    /// <summary>
    /// Synchronizes damage and impact VFX across N players.
    /// Per-shooter authority: each shooter is authoritative for their own hits.
    /// Native aircraft destruction is reported by DeathEventCoordinator.
    /// Created per GameSession, disposed with it. No static mutable state.
    /// </summary>
    public class DamageSyncSystem : IDisposable
    {
        private const string Tag = "DAMAGE-SYNC";

        private readonly GameSession _session;
        private readonly ConnectionManager _connection;
        private readonly PacketRouter _router;
        private readonly RemoteAircraftManager _remoteManager;
        private readonly CampaignEntityStateManager _campaignEntities;
        private readonly FloatingOriginService _originService;
        private readonly Func<UniAircraft> _localAircraftProvider;
        private readonly ApplicationEventSequencer _damageSequencer = new ApplicationEventSequencer();
        private readonly ApplicationEventDedupCache _damageDedup = new ApplicationEventDedupCache();

        // Local part-destruction sync: per-life dedupe + part membership
        // (instance ids survive the native unparent-before-destroy race).
        private readonly LocalPartDestructionTracker _partTracker = new LocalPartDestructionTracker();
        private readonly List<WingDamage> _hookedParts = new List<WingDamage>();
        private UniAircraft _hookedLocalAircraft;

        private float _lastForwardDiagnosticTime;
        private bool _disposed;

        public event Action<ulong, string> OnRemoteDamageApplied;

        public DamageSyncSystem(
            GameSession session,
            ConnectionManager connection,
            PacketRouter router,
            RemoteAircraftManager remoteManager,
            CampaignEntityStateManager campaignEntities,
            FloatingOriginService originService,
            Func<UniAircraft> localAircraftProvider = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _router = router ?? throw new ArgumentNullException(nameof(router));
            _remoteManager = remoteManager ?? throw new ArgumentNullException(nameof(remoteManager));
            _campaignEntities = campaignEntities;
            _originService = originService ?? throw new ArgumentNullException(nameof(originService));
            _localAircraftProvider = localAircraftProvider;

            _router.Register(PacketType.DamageDealt, OnDamageDealtReceived);
            _router.Register(PacketType.PartDestroyed, OnPartDestroyedReceived);

            DamagePatch.OnCloneDamageBlocked += OnCloneDamageBlocked;
            Damageable.OnAnythingDestroyed += HandleAnythingDestroyed;
            Log.Info(Tag, "Initialized");
        }

        // ── Outbound: local shooter hits remote clone ────────────────

        /// <summary>Send DamagePacket when local weapon hits a remote clone.</summary>
        public void SendDamage(ulong victimPeerId, DamagePacket packet)
        {
            if (_disposed) return;
            var payload = PacketSerializer.SerializeDamage(packet);
            var data = PacketSerializer.Serialize(PacketType.DamageDealt, payload);
            _connection.BroadcastReliable(data);
            if (Log.DebugEnabled)
                Log.Debug(Tag, $"Sent damage: {packet.Damage} to victim {victimPeerId} " +
                               $"category={FormatWeaponCategory(packet.WeaponCategory)} weapon={packet.WeaponName}");
        }

        // ── Inbound: receive damage from remote shooter ──────────────

        private void OnDamageDealtReceived(ulong fromPeerId, byte[] rawData)
        {
            var (_, payload) = PacketSerializer.Deserialize(rawData);
            if (payload == null) return;

            var packet = PacketSerializer.DeserializeDamage(payload);
            if (_session.IsHost && fromPeerId != _session.LocalPeerId && packet.AttackerId != fromPeerId)
            {
                Log.Warning(Tag, $"Rejected DamageDealt from peer {fromPeerId} for attacker {packet.AttackerId}");
                return;
            }
            // Clients may report player-origin (0) or non-player-origin
            // (sentinel) damage, but only the host — the campaign damage
            // authority — may name a concrete campaign entity as attacker.
            if (_session.IsHost && fromPeerId != _session.LocalPeerId
                && DamageAttributionPolicy.ShouldRejectClientCampaignAttacker(packet.AttackerCampaignEntityId))
            {
                // Strip the disallowed attribution but keep the damage.
                // Dropping the whole packet would desync hull state (not just
                // scoring) for a buggy-but-honest client; the unattributed
                // (sentinel) path already exists for receivers.
                Log.Warning(Tag, $"Stripped campaign attacker {packet.AttackerCampaignEntityId} from peer {fromPeerId}; applying damage unattributed");
                packet.AttackerCampaignEntityId = DamagePacket.NonPlayerAttackerCampaignEntityId;
            }
            if (packet.VictimId == 0 && packet.VictimCampaignEntityId == 0)
                return;
            if (packet.AttackerId == _session.LocalPeerId)
                return;
            if (!TryAcceptDamageEvent(packet))
                return;

            if (packet.VictimCampaignEntityId != 0)
            {
                ApplyDamageToCampaignEntity(packet);
                return;
            }

            if (_session.ShouldSuppressFriendlyPlayerDamage(packet.AttackerId, packet.VictimId))
            {
                if (Log.DebugEnabled)
                    Log.Debug(Tag, $"Ignoring friendly damage attacker={packet.AttackerId} victim={packet.VictimId}");
                return;
            }
            if (_session.StateMachine.CurrentState != GameState.InGame)
            {
                if (Log.DebugEnabled)
                    Log.Debug(Tag, $"Ignoring damage outside InGame state ({_session.StateMachine.CurrentState}) weapon={packet.WeaponName}");
                return;
            }

            if (packet.VictimId == _session.LocalPeerId)
            {
                ApplyDamageToLocalVictim(packet);
                return;
            }

            ApplyDamageToRemoteVictimClone(packet);
        }

        private bool TryAcceptDamageEvent(DamagePacket packet)
        {
            if (packet.AttackerLifeId == 0)
                return true;

            var id = new ApplicationEventId(
                packet.AttackerId,
                packet.AttackerLifeId,
                ApplicationEventKind.Damage,
                packet.DamageSequence,
                packet.DamageType);
            if (_damageDedup.TryAccept(id))
                return true;

            if (Log.DebugEnabled)
                Log.Debug(Tag, $"Ignoring duplicate/stale damage event {id} weapon={packet.WeaponName}");
            return false;
        }

        private void ApplyDamageToLocalVictim(DamagePacket packet)
        {
            var localPlayer = _session.GetLocalPlayer();
            if (localPlayer != null && !localPlayer.IsAlive)
            {
                if (Log.DebugEnabled)
                    Log.Debug(Tag, $"Ignoring damage while local player is dead weapon={packet.WeaponName}");
                return;
            }

            var localAircraft = FindLocalAircraft();
            var localDamageable = FindPrimaryDamageable(localAircraft);
            if (localDamageable == null)
            {
                if (localPlayer != null && !localPlayer.IsAlive)
                    Log.Debug(Tag, "Ignoring damage while local aircraft is not alive");
                else
                    Log.Warning(Tag, "Received damage but local Damageable not found");
                return;
            }
            if (localDamageable.IsDestroyed)
            {
                Log.Debug(Tag, "Ignoring damage for already-destroyed local aircraft");
                return;
            }

            Target attackerTarget = ResolveAttackerTarget(packet);
            ApplyDamageToAircraft(localAircraft, localDamageable, packet, attackerTarget, isLocalVictim: true);
        }

        private void ApplyDamageToRemoteVictimClone(DamagePacket packet)
        {
            var victim = _session.GetPlayer(packet.VictimId);
            if (victim != null
                && (victim.IsAwaitingRespawn || (victim.LifeId != 0 && !victim.IsAlive)))
            {
                if (Log.DebugEnabled)
                    Log.Debug(Tag, $"Ignoring clone damage for dead/respawning peer {packet.VictimId} weapon={packet.WeaponName}");
                return;
            }

            var aircraft = _remoteManager.GetAircraft(packet.VictimId);
            if (aircraft == null)
            {
                if (Log.DebugEnabled)
                    Log.Debug(Tag, $"Ignoring damage for unspawned remote victim {packet.VictimId} weapon={packet.WeaponName}");
                return;
            }

            var damageable = FindPrimaryDamageable(aircraft);
            if (damageable == null || damageable.IsDestroyed)
                return;

            Target attackerTarget = ResolveAttackerTarget(packet);
            ApplyDamageToAircraft(
                aircraft,
                damageable,
                packet,
                attackerTarget,
                isLocalVictim: false,
                allowDestroyOverride: _session.IsHost);
        }

        private void ApplyDamageToCampaignEntity(DamagePacket packet)
        {
            if (_campaignEntities == null || packet.VictimCampaignEntityId == 0)
                return;

            if (TryApplyDamageToCampaignAircraft(packet))
                return;

            if (TryApplyDamageToCampaignVehicle(packet))
                return;

            if (Log.DebugEnabled)
                Log.Debug(Tag, $"Ignoring damage for unspawned campaign entity {packet.VictimCampaignEntityId} weapon={packet.WeaponName}");
        }

        private bool TryApplyDamageToCampaignAircraft(DamagePacket packet)
        {
            var aircraft = _campaignEntities.GetAircraft(packet.VictimCampaignEntityId);
            if (aircraft == null)
            {
                return false;
            }

            var damageable = FindPrimaryDamageable(aircraft);
            if (damageable == null || damageable.IsDestroyed)
                return true;

            Target attackerTarget = ResolveAttackerTarget(packet);
            // Host is the damage authority for campaign AI; allow the final
            // blow to actually destroy the aircraft (vehicle path already does).
            ApplyDamageToAircraft(aircraft, damageable, packet, attackerTarget, isLocalVictim: false,
                allowDestroyOverride: _session.IsHost);
            return true;
        }

        private bool TryApplyDamageToCampaignVehicle(DamagePacket packet)
        {
            var vehicle = _campaignEntities.GetVehicle(packet.VictimCampaignEntityId);
            if (vehicle == null)
                return false;

            var damageable = vehicle.Damage ?? vehicle.GetComponentInChildren<Damageable>();
            if (damageable == null || damageable.IsDestroyed)
                return true;

            Vector3 localHitPos = _originService.AbsoluteToLocal(
                packet.HitPosX, packet.HitPosY, packet.HitPosZ);
            var damageSource = new DamageSource(
                packet.Damage,
                packet.Penetration,
                packet.CriticalHitChance,
                packet.MaxCriticalHits,
                ResolveAttackerTarget(packet),
                damageable.GetComponent<Collider>() ?? damageable.GetComponentInChildren<Collider>(),
                localHitPos,
                true,
                packet.WeaponName ?? "Unknown");

            ApplyNetworkDamage(damageable, damageSource, packet.DamageType, allowDestroy: _session.IsHost);
            Log.Info(Tag, $"Applied {packet.Damage} dmg from {packet.AttackerId} to campaign vehicle {packet.VictimCampaignEntityId} weapon={packet.WeaponName}");
            return true;
        }

        private void ApplyDamageToAircraft(
            UniAircraft aircraft,
            Damageable primaryDamageable,
            DamagePacket packet,
            Target attackerTarget,
            bool isLocalVictim,
            bool? allowDestroyOverride = null)
        {
            Vector3 localHitPos = _originService.AbsoluteToLocal(
                packet.HitPosX, packet.HitPosY, packet.HitPosZ);

            var targetDamageable = ResolveHitPart(aircraft, packet.HitPartName) ?? primaryDamageable;
            var hitCollider = ResolveHitCollider(aircraft, targetDamageable, packet.HitColliderPath);
            var damageSource = new DamageSource(
                packet.Damage,
                packet.Penetration,
                packet.CriticalHitChance,
                packet.MaxCriticalHits,
                attackerTarget,
                hitCollider,
                localHitPos,
                true,
                packet.WeaponName ?? "Unknown"
            );

            // Campaign AI/SAM damage is forwarded by the host (and non-player
            // sentinel damage by any peer), so AttackerId is just the sender's
            // peer id — remembering it would let the death fall back to
            // "recent-remote-damage" and miscredit the kill to that peer.
            // Only true player-origin damage feeds the recent-attacker memory.
            if (DamageAttributionPolicy.ShouldSeedRecentAttacker(isLocalVictim, packet.AttackerCampaignEntityId))
                OnRemoteDamageApplied?.Invoke(packet.AttackerId, packet.WeaponName);

            bool allowDestroy = allowDestroyOverride ?? isLocalVictim;
            ApplyNetworkDamage(targetDamageable, damageSource, packet.DamageType, allowDestroy);

            Log.Info(Tag, $"{(isLocalVictim ? "Applied" : "Mirrored clone")} {packet.Damage} dmg " +
                          $"from {packet.AttackerId} to {packet.VictimId} " +
                          $"(type={packet.DamageType}, category={FormatWeaponCategory(packet.WeaponCategory)}, " +
                          $"part={FormatPart(packet.HitPartName)}, " +
                          $"collider={packet.HitColliderPath ?? ""}) hullHP={primaryDamageable.HitPoints}");
        }

        private static void ApplyNetworkDamage(
            Damageable targetDamageable,
            DamageSource damageSource,
            byte damageType,
            bool allowDestroy)
        {
            if (!allowDestroy)
            {
                int cappedDamage = Math.Min(damageSource.Damage, Math.Max(0, targetDamageable.HitPoints - 1));
                if (cappedDamage <= 0)
                    return;
                damageSource.Damage = cappedDamage;
            }

            DamagePatch.NetworkDamageDepth++;
            try
            {
                if (damageType == DamageApplicationType.Explosion)
                    targetDamageable.ApplyDamageFromExplosion(damageSource);
                else
                    targetDamageable.ApplyDamageFromImpact(damageSource);
            }
            finally
            {
                DamagePatch.NetworkDamageDepth--;
            }
        }

        // ── Helpers ──────────────────────────────────────────────────

        /// <summary>Find local player's Damageable (non-remote UniAircraft).</summary>
        private Damageable FindLocalDamageable()
        {
            return FindPrimaryDamageable(FindLocalAircraft());
        }

        private UniAircraft FindLocalAircraft()
        {
            var providedAircraft = _localAircraftProvider?.Invoke();
            if (providedAircraft != null && !IsRemoteClone(providedAircraft))
                return providedAircraft;

            var player = UniAircraft.Player;
            if (player != null && !IsRemoteClone(player))
                return player;

            var allAircraft = UnityEngine.Object.FindObjectsByType<UniAircraft>(FindObjectsSortMode.None);
            foreach (var aircraft in allAircraft)
            {
                var damageable = aircraft.gameObject.GetComponentInChildren<Damageable>();
                if (damageable != null
                    && !_remoteManager.IsRemoteCloneDamageable(damageable)
                    && !(_campaignEntities?.IsCampaignEntityDamageable(damageable) ?? false))
                    return aircraft;
            }
            return null;
        }

        private static Damageable FindPrimaryDamageable(UniAircraft aircraft)
        {
            if (aircraft == null) return null;
            return aircraft.Damage != null
                ? aircraft.Damage
                : aircraft.GetComponentInChildren<Damageable>();
        }

        /// <summary>Resolve attacker peer ID → their aircraft's Target component.</summary>
        private Target ResolveAttackerTarget(ulong attackerPeerId)
        {
            var aircraft = _remoteManager.GetAircraft(attackerPeerId);
            if (aircraft == null) return null;
            return aircraft.gameObject.GetComponentInChildren<Target>();
        }

        private Target ResolveAttackerTarget(DamagePacket packet)
        {
            // Non-player origin (AI munition with unresolvable owner, SAM/AAA,
            // environment): apply the damage with no source Target so the fatal
            // DamageSource can never resolve to a player — matching native
            // behavior where an ownerless weapon yields no kill credit.
            if (DamageAttributionPolicy.IsNonPlayerAttacker(packet.AttackerCampaignEntityId))
                return null;
            if (packet.AttackerCampaignEntityId != 0)
                return _campaignEntities?.GetTarget(packet.AttackerCampaignEntityId);
            return ResolveAttackerTarget(packet.AttackerId);
        }

        /// <summary>
        /// Find the local aircraft's damageable part matching the name the
        /// shooter hit on their clone. Returns null when no part matches
        /// (hull hit, part already gone, or a pre-part-sync sender).
        /// </summary>
        private Damageable ResolveLocalHitPart(string hitPartName)
        {
            return ResolveHitPart(FindLocalAircraft(), hitPartName);
        }

        private static Damageable ResolveHitPart(UniAircraft aircraft, string hitPartName)
        {
            if (aircraft == null || string.IsNullOrEmpty(hitPartName)) return null;

            foreach (var wing in aircraft.GetComponentsInChildren<Falcon.Vehicles.WingDamage>())
            {
                if (wing == null || wing.gameObject.name != hitPartName) continue;
                var partDamageable = wing.GetComponent<Damageable>();
                if (partDamageable != null && !partDamageable.IsDestroyed)
                    return partDamageable;
            }
            return null;
        }

        // ── Part destruction sync ─────────────────────────────────────

        /// <summary>
        /// (Re)hook WingDamage destruction events on the local aircraft's
        /// parts. Called every frame from Plugin.Update — no-ops while the
        /// hooked aircraft is unchanged, resets and rehooks across respawns
        /// and aircraft changes. The direct WingDamage hook is the primary
        /// broadcast path: native DestroyWing (collision shears, cascades)
        /// unparents the part before any Damageable event fires, so the
        /// global fallback alone misses those losses.
        /// </summary>
        public void HookLocalAircraft(UniAircraft aircraft)
        {
            if (_disposed) return;

            if (aircraft == null) // Unity overload: also true for destroyed
            {
                if (!ReferenceEquals(_hookedLocalAircraft, null))
                    ResetLocalPartHooks();
                return;
            }
            if (ReferenceEquals(aircraft, _hookedLocalAircraft)) return;
            if (IsRemoteClone(aircraft))
            {
                // Hook-order edge: if a remote clone is ever presented as the
                // "local" aircraft after a real local aircraft was hooked,
                // drop the stale hooks instead of silently keeping them.
                if (!ReferenceEquals(_hookedLocalAircraft, null))
                    ResetLocalPartHooks();
                return;
            }

            ResetLocalPartHooks();
            _hookedLocalAircraft = aircraft;
            foreach (var wing in aircraft.GetComponentsInChildren<WingDamage>(true))
            {
                if (wing == null) continue;
                wing.OnWingDestroyedAction += HandleLocalWingDestroyed;
                _hookedParts.Add(wing);
                _partTracker.RegisterLocalPart(wing.gameObject.GetInstanceID());
            }
            Log.Info(Tag, $"Hooked {_hookedParts.Count} destructible parts on local aircraft");
        }

        /// <summary>
        /// Drop all local part hooks and clear the per-life dedupe set.
        /// Called on local aircraft change/despawn and on Dispose.
        /// </summary>
        public void ResetLocalPartHooks()
        {
            foreach (var wing in _hookedParts)
            {
                // Unity-destroyed wings already dropped their delegates
                // natively (OnDestroy nulls OnWingDestroyedAction).
                if (wing == null) continue;
                try { wing.OnWingDestroyedAction -= HandleLocalWingDestroyed; }
                catch { /* teardown must never throw */ }
            }
            _hookedParts.Clear();
            _partTracker.Reset();
            _hookedLocalAircraft = null;
        }

        /// <summary>
        /// Force a reset + immediate re-hook of the current local aircraft's
        /// destructible parts. Called after a completed runway rearm: native
        /// rearm (LoadLoadout) restores stores/pylons/fuel/ammo on the SAME
        /// UniAircraft instance — it does NOT repair destroyed WingDamage
        /// parts — but HookLocalAircraft no-ops while the instance is
        /// unchanged, so this realigns hooks and per-life dedupe entries with
        /// the post-rearm part set instead of leaving them stale.
        /// </summary>
        public void RefreshLocalPartHooks()
        {
            if (_disposed) return;
            var aircraft = _hookedLocalAircraft != null ? _hookedLocalAircraft : FindLocalAircraft();
            ResetLocalPartHooks();
            HookLocalAircraft(aircraft); // logs the re-hooked part count
        }

        /// <summary>Primary path: a hooked local part was destroyed.</summary>
        private void HandleLocalWingDestroyed(WingDamage wing)
        {
            if (_disposed || !_connection.HasSession) return;

            string partName;
            int partId;
            try
            {
                partName = wing != null ? wing.gameObject.name : null;
                partId = wing != null ? wing.gameObject.GetInstanceID() : 0;
            }
            catch { partName = null; partId = 0; } // destroyed mid-callback
            if (string.IsNullOrEmpty(partName)) return;

            BroadcastLocalPartDestroyed(partName, partId, "wing-event");
        }

        /// <summary>
        /// Fallback path: broadcast when one of OUR damageable parts is
        /// destroyed so every peer shears the same part off their clone of us.
        /// Membership check prefers the instance ids registered at hook time —
        /// native WingDamage.DestroyWing unparents the part BEFORE this global
        /// event fires, so transform.IsChildOf(aircraft) races. The hierarchy
        /// check remains only for aircraft whose parts were never hooked.
        /// </summary>
        private void HandleAnythingDestroyed(DestroyedEvent evt)
        {
            if (_disposed || !_connection.HasSession) return;
            var destroyed = evt.Destroyed;
            if (destroyed == null) return;
            var wing = destroyed.GetComponent<WingDamage>();
            if (wing == null) return;

            int partId = wing.gameObject.GetInstanceID();
            bool isLocalPart = _partTracker.IsRegisteredLocalPart(partId);
            if (!isLocalPart)
            {
                var aircraft = _localAircraftProvider?.Invoke();
                if (aircraft == null) return;
                if (!destroyed.transform.IsChildOf(aircraft.transform)) return;
            }

            BroadcastLocalPartDestroyed(destroyed.name, partId, "damageable-destroyed");
        }

        /// <summary>
        /// Send PartDestroyed once per part per local life. Dedupe is keyed by
        /// GameObject instance id (both broadcast paths see the same object),
        /// so duplicate-NAMED parts each report their own loss — the wire
        /// format stays name-only; receivers shear one still-attached
        /// name-match per packet.
        /// Caveat: callers that cannot resolve an instance id pass 0, which
        /// degrades the tracker dedupe to once-per-NAME-per-life — two
        /// same-named parts both dying in that degraded window yields only
        /// one broadcast (low probability, but the receiver's part-count
        /// convergence depends on both losses being sent).
        /// </summary>
        private void BroadcastLocalPartDestroyed(string partName, int partInstanceId, string source)
        {
            if (!_partTracker.TryMarkReported(partName, partInstanceId))
                return; // both paths fire for one loss; only report once

            var packet = new PartDestroyedPacket
            {
                VictimId = _session.LocalPeerId,
                PartName = partName
            };
            var payload = PacketSerializer.SerializePartDestroyed(packet);
            _connection.BroadcastReliable(PacketSerializer.Serialize(PacketType.PartDestroyed, payload));
            Log.Info(Tag, $"Broadcast part destroyed: {partName} ({source})");
        }

        /// <summary>Shear the named part off the victim's remote clone.</summary>
        private void OnPartDestroyedReceived(ulong fromPeerId, byte[] rawData)
        {
            if (_disposed) return;

            var (_, payload) = PacketSerializer.Deserialize(rawData);
            if (payload == null) return;

            var packet = PacketSerializer.DeserializePartDestroyed(payload);
            if (_session.IsHost && fromPeerId != _session.LocalPeerId && packet.VictimId != fromPeerId)
            {
                Log.Warning(Tag, $"Rejected PartDestroyed from peer {fromPeerId} for victim {packet.VictimId}");
                return;
            }
            if (packet.VictimId == _session.LocalPeerId) return; // already happened locally
            if (string.IsNullOrEmpty(packet.PartName)) return;

            var aircraft = _remoteManager.GetAircraft(packet.VictimId);
            if (aircraft == null) return;

            bool anyNameMatch = false;
            bool sheared = false;
            foreach (var wing in aircraft.GetComponentsInChildren<Falcon.Vehicles.WingDamage>())
            {
                if (wing == null || wing.gameObject.name != packet.PartName) continue;
                anyNameMatch = true;

                // Idempotent apply: duplicate packets (e.g. wing event + local
                // fallback racing a life reset) or a part already sheared off
                // locally must not spawn debris / drop engine mass twice.
                // Duplicate-named parts: the wire format is name-only, so keep
                // scanning past already-detached matches — each packet shears
                // exactly one still-attached wing with that name. Caveat (live/
                // audit): with duplicate names the enumeration order picks
                // which twin detaches first, which may differ per peer; part
                // COUNT still converges.
                if (!IsWingStillAttached(aircraft, wing))
                    continue;

                try
                {
                    wing.DestroyWing();
                    Log.Info(Tag, $"Sheared part '{packet.PartName}' off clone of peer {packet.VictimId}");
                    sheared = true;
                }
                catch (Exception ex)
                {
                    // Keep scanning: with duplicate-named twins the first
                    // match can throw mid-detach (already-detaching race)
                    // while a second still-attached twin remains.
                    Log.Warning(Tag, $"Clone part destroy failed ({packet.PartName}): {ex.Message}");
                    continue;
                }
                break;
            }

            if (anyNameMatch && !sheared && Log.DebugEnabled)
                Log.Debug(Tag, $"Part '{packet.PartName}' not sheared on clone of peer {packet.VictimId} (already detached or destroy failed); skipping");
        }

        /// <summary>
        /// True while the wing (and its visual model) is still attached to the
        /// aircraft hierarchy. Native DestroyWing unparents WingModel and would
        /// no-op/red-flag on a second call, but the debris/engine side effects
        /// of our own apply path must not run twice.
        /// </summary>
        private static bool IsWingStillAttached(UniAircraft aircraft, Falcon.Vehicles.WingDamage wing)
        {
            if (aircraft == null || wing == null) return false;

            var wingTransform = wing.transform;
            if (wingTransform == null
                || wingTransform.parent == null
                || !wingTransform.IsChildOf(aircraft.transform))
                return false;

            var model = wing.WingModel;
            if (model == null) return false; // native DestroyWing no-ops without a model
            return model.transform.IsChildOf(aircraft.transform);
        }

        private bool IsRemoteClone(UniAircraft aircraft)
        {
            if (aircraft == null) return false;
            if (_campaignEntities?.TryResolveEntityId(aircraft, out _) == true)
                return true;
            foreach (var peerId in _remoteManager.GetAllPeerIds())
            {
                if (_remoteManager.GetAircraft(peerId) == aircraft)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// True only when the damage source Target provably belongs to the
        /// local player's own aircraft. Deliberately strict — no "assume
        /// local" fallback scan: a null/Unity-destroyed source, a Target
        /// without an aircraft parent (AI munition, SAM/AAA vehicle), or any
        /// aircraft other than the local player's yields false. Matches the
        /// native rule that kill credit requires a live, resolvable fatal
        /// SourceTarget. Fire-and-forget munitions that outlive their shooter
        /// still attribute: the shooter's hull is Damageable-destroyed but its
        /// GameObject (and Target) survive through the detonation frame.
        /// </summary>
        private bool IsLocalPlayerOwnedSource(Target sourceTarget)
        {
            if (sourceTarget == null) // includes Unity-destroyed (fake-null)
                return false;

            var ownerAircraft = sourceTarget.GetComponentInParent<UniAircraft>();
            if (ownerAircraft == null)
                return false;

            var providedAircraft = _localAircraftProvider?.Invoke();
            if (providedAircraft != null)
                return ReferenceEquals(ownerAircraft, providedAircraft);

            var player = UniAircraft.Player;
            return player != null
                && !IsRemoteClone(player)
                && ReferenceEquals(ownerAircraft, player);
        }

        private bool IsLocalAircraft(UniAircraft aircraft)
        {
            if (aircraft == null || IsRemoteClone(aircraft)) return false;

            var providedAircraft = _localAircraftProvider?.Invoke();
            if (providedAircraft != null)
                return ReferenceEquals(aircraft, providedAircraft);

            var player = UniAircraft.Player;
            if (player != null && !IsRemoteClone(player))
                return ReferenceEquals(aircraft, player);

            return true;
        }

        private void OnCloneDamageBlocked(Damageable cloneDamageable, DamageSource source, bool isExplosion)
        {
            if (_disposed) return;
            if (string.Equals(source.Weapon, "Collision", StringComparison.OrdinalIgnoreCase))
                return;

            // The local shooter does NOT need to be alive or InGame here:
            // fire-and-forget munitions detonate after their shooter died (a
            // nuke usually kills its own shooter, and that death is applied
            // synchronously inside the same Explosion.Trigger loop — before the
            // enemy clone's collider is even processed). Requiring IsAlive or
            // state==InGame silently dropped every bomb hit in that window.
            // Only block states where the flight scene itself is gone.
            var state = _session.StateMachine.CurrentState;
            if (state != GameState.InGame
                && state != GameState.Respawning
                && state != GameState.Spawning)
            {
                if (Log.DebugEnabled)
                    Log.Debug(Tag, $"Ignoring clone damage outside flight states ({state}) weapon={source.Weapon}");
                return;
            }
            if (IsEnvironmentWeapon(source.Weapon) && !IsRecentLocalWeaponDamage(source))
            {
                if (Log.DebugEnabled)
                    Log.Debug(Tag, $"Ignoring environment clone damage weapon={source.Weapon}");
                return;
            }

            // Find which peer owns this clone. Resolve via the parent aircraft:
            // the blocked damageable is often a PART Damageable (wing, stab, ...),
            // not the hull. The old first-child comparison only matched hull hits,
            // silently dropping every part hit — the main cause of "my hits
            // didn't register" desync.
            ulong victimPeerId = 0;
            uint victimCampaignEntityId = 0;
            var ownerAircraft = cloneDamageable.GetComponentInParent<UniAircraft>();
            if (ownerAircraft != null
                && _campaignEntities?.TryResolveEntityId(ownerAircraft, out victimCampaignEntityId) != true)
            {
                foreach (var peerId in _remoteManager.GetAllPeerIds())
                {
                    if (_remoteManager.GetAircraft(peerId) == ownerAircraft)
                    {
                        victimPeerId = peerId;
                        break;
                    }
                }
            }
            if (victimPeerId == 0 && victimCampaignEntityId == 0)
            {
                var ownerVehicle = cloneDamageable.GetComponentInParent<JVehicle2>();
                if (ownerVehicle != null)
                    _campaignEntities?.TryResolveEntityId(ownerVehicle, out victimCampaignEntityId);
            }
            if (victimPeerId == 0 && victimCampaignEntityId == 0)
            {
                Log.Warning(Tag, $"Blocked clone damage with unresolvable owner " +
                                 $"(damageable={cloneDamageable.name}, weapon={source.Weapon ?? "Unknown"})");
                return;
            }
            if (victimPeerId != 0 && _session.ShouldSuppressFriendlyPlayerDamage(_session.LocalPeerId, victimPeerId))
            {
                if (Log.DebugEnabled)
                    Log.Debug(Tag, $"Ignoring friendly clone damage victim={victimPeerId} weapon={source.Weapon}");
                return;
            }
            var victim = victimPeerId != 0 ? _session.GetPlayer(victimPeerId) : null;
            if (victimPeerId != 0
                && victim != null
                && (victim.IsAwaitingRespawn || (victim.LifeId != 0 && !victim.IsAlive)))
            {
                if (Log.DebugEnabled)
                    Log.Debug(Tag, $"Ignoring clone damage for dead/respawning peer {victimPeerId} weapon={source.Weapon}");
                return;
            }

            // Get hit position in absolute coordinates
            Vector3 hitPos = source.HitPosition;
            _originService.LocalToAbsolute(hitPos, out double absX, out double absY, out double absZ);
            LogForwardDiagnostic(victimPeerId, source, isExplosion);
            var localLifeId = GetLocalLifeId();
            byte damageType = isExplosion
                ? DamageApplicationType.Explosion
                : DamageApplicationType.Impact;
            byte weaponCategory = ResolveWeaponCategory(source, isExplosion);
            // Attribution stamp: a resolved campaign entity id wins; otherwise
            // only damage from the local player's own aircraft keeps player
            // attribution. Everything else (AI munition carrying its own
            // Target, destroyed/unregistered SAM or AAA, damage observed while
            // the local player is dead or in briefing) is marked non-player so
            // receivers apply it unattributed — locally simulated AI weapons
            // must never be stamped as owned by the forwarding peer.
            uint attackerCampaignEntityId = 0;
            _campaignEntities?.TryResolveEntityId(source.SourceTarget, out attackerCampaignEntityId);
            attackerCampaignEntityId = DamageAttributionPolicy.ResolveAttackerCampaignEntityId(
                attackerCampaignEntityId,
                IsLocalPlayerOwnedSource(source.SourceTarget));
            var eventId = _damageSequencer.Next(
                _session.LocalPeerId,
                localLifeId,
                ApplicationEventKind.Damage,
                damageType);

            // Identify the damageable part that was hit on the clone (part
            // Damageables carry a WingDamage and are named after the JSON part)
            string hitPartName = cloneDamageable.GetComponent<Falcon.Vehicles.WingDamage>() != null
                ? cloneDamageable.name
                : "";
            string hitColliderPath = GetTransformPath(ownerAircraft?.transform, source.HitCollider?.transform);

            var packet = new DamagePacket
            {
                VictimId = victimPeerId,
                AttackerId = _session.LocalPeerId,
                AttackerLifeId = eventId.LifeId,
                DamageSequence = eventId.Sequence,
                Damage = source.Damage,
                Penetration = source.Penetration,
                CriticalHitChance = source.CriticalHitChance,
                MaxCriticalHits = source.MaxCriticalHits,
                DamageType = damageType,
                WeaponCategory = weaponCategory,
                HitPosX = absX,
                HitPosY = absY,
                HitPosZ = absZ,
                WeaponName = source.Weapon ?? "Unknown",
                HitPartName = hitPartName,
                HitColliderPath = hitColliderPath,
                AttackerCampaignEntityId = attackerCampaignEntityId,
                VictimCampaignEntityId = victimCampaignEntityId
            };

            ApplyNetworkDamage(cloneDamageable, source, packet.DamageType, allowDestroy: false);
            SendDamage(victimPeerId, packet);
            string victimLabel = victimCampaignEntityId != 0
                ? $"campaign entity {victimCampaignEntityId}"
                : $"peer {victimPeerId}";
            Log.Info(Tag, $"Forwarded {source.Damage} damage to {victimLabel} " +
                          $"type={(isExplosion ? "explosion" : "impact")} " +
                          $"category={FormatWeaponCategory(weaponCategory)} weapon={source.Weapon} event={eventId}");
        }

        private static Collider ResolveHitCollider(
            UniAircraft aircraft,
            Damageable targetDamageable,
            string hitColliderPath)
        {
            if (aircraft != null && !string.IsNullOrEmpty(hitColliderPath))
            {
                var transform = FindTransformByPath(aircraft.transform, hitColliderPath);
                var collider = transform != null ? transform.GetComponent<Collider>() : null;
                if (collider != null)
                    return collider;
            }

            if (targetDamageable == null)
                return null;

            var wing = targetDamageable.GetComponent<Falcon.Vehicles.WingDamage>();
            if (wing != null && wing.Hitbox != null)
                return wing.Hitbox;

            return targetDamageable.GetComponent<Collider>()
                ?? targetDamageable.GetComponentInChildren<Collider>();
        }

        private static string GetTransformPath(Transform root, Transform target)
        {
            if (root == null || target == null || !target.IsChildOf(root))
                return "";

            var names = new List<string>();
            var current = target;
            while (current != null && current != root)
            {
                names.Add(current.name);
                current = current.parent;
            }
            names.Reverse();
            return string.Join("/", names.ToArray());
        }

        private static Transform FindTransformByPath(Transform root, string path)
        {
            if (root == null || string.IsNullOrEmpty(path))
                return null;

            var current = root;
            var parts = path.Split('/');
            for (int i = 0; i < parts.Length; i++)
            {
                if (string.IsNullOrEmpty(parts[i]))
                    continue;

                Transform next = null;
                for (int childIndex = 0; childIndex < current.childCount; childIndex++)
                {
                    var child = current.GetChild(childIndex);
                    if (child.name == parts[i])
                    {
                        next = child;
                        break;
                    }
                }
                if (next == null)
                    return FindDeepChildByName(root, parts[parts.Length - 1]);
                current = next;
            }

            return current;
        }

        private static Transform FindDeepChildByName(Transform root, string name)
        {
            if (root == null || string.IsNullOrEmpty(name))
                return null;

            foreach (var transform in root.GetComponentsInChildren<Transform>(true))
            {
                if (transform != null && transform.name == name)
                    return transform;
            }
            return null;
        }

        private static string FormatPart(string partName)
        {
            return string.IsNullOrEmpty(partName) ? "hull" : partName;
        }

        // Memo for the pure name-based heuristic classification below
        // (LooksLikeGun/Missile/Rocket/Bomb repeatedly scan the string with
        // OrdinalIgnoreCase searches). Keyed by normalized weapon name with an
        // OrdinalIgnoreCase comparer to match the heuristics' comparisons.
        // The active-munition lookup and the isExplosion/IsCausedByWeapon
        // fallback stay outside the cache because they depend on live state.
        // Weapon names come from a small fixed set of weapon definitions, so
        // the bound is only a safety valve against pathological inputs.
        private static readonly Dictionary<string, byte> _heuristicCategoryCache =
            new Dictionary<string, byte>(StringComparer.OrdinalIgnoreCase);
        private const int HeuristicCategoryCacheLimit = 256;

        private static byte ResolveWeaponCategory(DamageSource source, bool isExplosion)
        {
            string weaponName = NormalizeWeaponName(source.Weapon);
            byte activeMunitionCategory = ResolveActiveMunitionCategory(weaponName);
            if (activeMunitionCategory != DamageWeaponCategory.Unknown)
                return activeMunitionCategory;

            byte heuristicCategory = ClassifyWeaponNameHeuristic(weaponName);
            if (heuristicCategory != DamageWeaponCategory.Unknown)
                return heuristicCategory;

            return isExplosion && source.IsCausedByWeapon
                ? DamageWeaponCategory.OtherMunition
                : DamageWeaponCategory.Unknown;
        }

        private static byte ClassifyWeaponNameHeuristic(string weaponName)
        {
            if (string.IsNullOrEmpty(weaponName))
                return DamageWeaponCategory.Unknown;

            byte category;
            if (_heuristicCategoryCache.TryGetValue(weaponName, out category))
                return category;

            if (LooksLikeGun(weaponName))
                category = DamageWeaponCategory.Gun;
            else if (LooksLikeMissile(weaponName))
                category = DamageWeaponCategory.Missile;
            else if (LooksLikeRocket(weaponName))
                category = DamageWeaponCategory.Rocket;
            else if (LooksLikeBomb(weaponName))
                category = DamageWeaponCategory.Bomb;
            else
                category = DamageWeaponCategory.Unknown;

            if (_heuristicCategoryCache.Count >= HeuristicCategoryCacheLimit)
                _heuristicCategoryCache.Clear();
            _heuristicCategoryCache[weaponName] = category;
            return category;
        }

        private static byte ResolveActiveMunitionCategory(string weaponName)
        {
            if (string.IsNullOrEmpty(weaponName))
                return DamageWeaponCategory.Unknown;

            var missiles = Munition.LaunchedMissiles;
            if (missiles != null)
            {
                for (int i = 0; i < missiles.Count; i++)
                {
                    var munition = missiles[i];
                    if (MunitionNameMatches(munition, weaponName))
                        return DamageWeaponCategory.Missile;
                }
            }

            var munitions = Munition.LaunchedMunitions;
            if (munitions != null)
            {
                for (int i = 0; i < munitions.Count; i++)
                {
                    var munition = munitions[i];
                    if (!MunitionNameMatches(munition, weaponName))
                        continue;
                    if (munition.HasSeeker)
                        return DamageWeaponCategory.Missile;
                    if (HasMotorStages(munition))
                        return DamageWeaponCategory.Rocket;
                    return DamageWeaponCategory.Bomb;
                }
            }

            return DamageWeaponCategory.Unknown;
        }

        private static bool MunitionNameMatches(Munition munition, string weaponName)
        {
            if (munition == null || string.IsNullOrEmpty(weaponName))
                return false;

            string munitionName = NormalizeWeaponName(munition.name);
            if (string.Equals(munitionName, weaponName, StringComparison.OrdinalIgnoreCase))
                return true;

            string displayName = NormalizeWeaponName(munition.Data?.DisplayName);
            return string.Equals(displayName, weaponName, StringComparison.OrdinalIgnoreCase);
        }

        private static bool HasMotorStages(Munition munition)
        {
            try
            {
                return munition?.Data?.MotorStages != null && munition.Data.MotorStages.Count > 0;
            }
            catch
            {
                return false;
            }
        }

        private static string NormalizeWeaponName(string weaponName)
        {
            if (string.IsNullOrWhiteSpace(weaponName))
                return "";

            string normalized = weaponName.Trim();
            int cloneIndex = normalized.IndexOf("(Clone)", StringComparison.Ordinal);
            if (cloneIndex >= 0)
                normalized = normalized.Substring(0, cloneIndex).TrimEnd();
            return normalized;
        }

        private static bool LooksLikeGun(string weaponName)
        {
            if (string.IsNullOrEmpty(weaponName))
                return false;
            return ContainsAny(weaponName, "gun", "cannon", "vulcan", "gatling", "m61", "gau-", "gau_", "mg-");
        }

        private static bool LooksLikeMissile(string weaponName)
        {
            if (string.IsNullOrEmpty(weaponName))
                return false;
            return StartsWithAny(weaponName, "aim", "agm", "sam")
                || ContainsAny(weaponName, "missile", "sidewinder", "sparrow", "amraam", "maverick", "hellfire");
        }

        private static bool LooksLikeRocket(string weaponName)
        {
            if (string.IsNullOrEmpty(weaponName))
                return false;
            return ContainsAny(weaponName, "rocket", "hydra", "zuni", "ffar", "s-5", "s-8", "s8");
        }

        private static bool LooksLikeBomb(string weaponName)
        {
            if (string.IsNullOrEmpty(weaponName))
                return false;
            return StartsWithAny(weaponName, "mk-", "gbu", "cbu", "bdu", "fab", "kab", "b61")
                || ContainsAny(weaponName, "bomb", "jdam", "paveway");
        }

        private static bool StartsWithAny(string value, params string[] prefixes)
        {
            for (int i = 0; i < prefixes.Length; i++)
                if (value.StartsWith(prefixes[i], StringComparison.OrdinalIgnoreCase))
                    return true;
            return false;
        }

        private static bool ContainsAny(string value, params string[] patterns)
        {
            for (int i = 0; i < patterns.Length; i++)
                if (value.IndexOf(patterns[i], StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            return false;
        }

        private static string FormatWeaponCategory(byte weaponCategory)
        {
            switch (weaponCategory)
            {
                case DamageWeaponCategory.Gun:
                    return "gun";
                case DamageWeaponCategory.Missile:
                    return "missile";
                case DamageWeaponCategory.Bomb:
                    return "bomb";
                case DamageWeaponCategory.Rocket:
                    return "rocket";
                case DamageWeaponCategory.OtherMunition:
                    return "munition";
                default:
                    return "unknown";
            }
        }

        // ── Dispose ──────────────────────────────────────────────────

        public void Dispose()
        {
            if (_disposed) return;
            ResetLocalPartHooks();
            _disposed = true;

            DamagePatch.OnCloneDamageBlocked -= OnCloneDamageBlocked;
            Damageable.OnAnythingDestroyed -= HandleAnythingDestroyed;
            _router.Unregister(PacketType.DamageDealt, OnDamageDealtReceived);
            _router.Unregister(PacketType.PartDestroyed, OnPartDestroyedReceived);
            OnRemoteDamageApplied = null;

            Log.Info(Tag, "Disposed");
        }

        private static bool IsEnvironmentWeapon(string weaponName)
        {
            return string.Equals(weaponName, "World", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weaponName, "Ground", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weaponName, "Water", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weaponName, "Terrain", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weaponName, "Unknown", StringComparison.OrdinalIgnoreCase)
                || string.IsNullOrEmpty(weaponName);
        }

        private static bool IsRecentLocalWeaponDamage(DamageSource source)
        {
            return source.IsCausedByWeapon
                && source.SourceTarget != null;
        }

        private uint GetLocalLifeId()
        {
            var player = _session.GetLocalPlayer();
            if (player == null)
                return 0;
            return player.LifeId != 0
                ? player.LifeId
                : _session.BeginPlayerLife(player.PeerId);
        }

        private void LogForwardDiagnostic(ulong victimPeerId, DamageSource source, bool isExplosion)
        {
            if (Time.time - _lastForwardDiagnosticTime < 1f)
                return;
            _lastForwardDiagnosticTime = Time.time;

            Log.Info(
                Tag,
                $"Forward diag: victim={victimPeerId} damage={source.Damage} " +
                $"weapon={source.Weapon ?? "Unknown"} kind={(isExplosion ? "explosion" : "impact")} " +
                $"hitCollider={SafeObjectName(source.HitCollider)} sourceTarget={SafeObjectName(source.SourceTarget)}");
        }

        /// <summary>
        /// Read a Unity object's name for logging without throwing. `?.name`
        /// bypasses Unity's destroyed-object null overload, so a destroyed
        /// collider/target raised NREs/MissingReferenceExceptions here.
        /// </summary>
        private static string SafeObjectName(UnityEngine.Object obj)
        {
            if (obj == null) // Unity overload: also true for destroyed objects
                return "null";
            try
            {
                return obj.name;
            }
            catch (Exception)
            {
                return "<destroyed>";
            }
        }
    }
}
