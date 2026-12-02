using System;
using Falcon.Damage;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;

namespace TCAMultiplayer.Game
{
    /// <summary>
    /// Converts native local-aircraft destruction into one multiplayer death report.
    /// ScoreTracker owns the host ledger; damage systems only apply native damage.
    /// </summary>
    public sealed class DeathEventCoordinator : IDisposable
    {
        private const string Tag = "DEATH-COORD";
        private const float RecentRemoteDamageCreditWindow = 8f;

        private readonly GameSession _session;
        private readonly RemoteAircraftManager _remoteManager;
        private readonly GameEventBridge _eventBridge;
        private readonly Func<UniAircraft> _localAircraftProvider;
        private readonly Func<uint> _lifeIdProvider;
        private readonly Action<DeathReportPacket> _deathReporter;

        private Damageable _lastReportedDamageable;
        private UniAircraft _lastReportedAircraft;
        private UniAircraft _criticalAircraft;
        private ulong _recentRemoteAttackerId;
        private string _recentRemoteWeaponName;
        private float _recentRemoteDamageTime;
        private bool _disposed;

        public DeathEventCoordinator(
            GameSession session,
            RemoteAircraftManager remoteManager,
            GameEventBridge eventBridge,
            Func<UniAircraft> localAircraftProvider,
            Func<uint> lifeIdProvider,
            Action<DeathReportPacket> deathReporter)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _remoteManager = remoteManager ?? throw new ArgumentNullException(nameof(remoteManager));
            _eventBridge = eventBridge ?? throw new ArgumentNullException(nameof(eventBridge));
            _localAircraftProvider = localAircraftProvider ?? throw new ArgumentNullException(nameof(localAircraftProvider));
            _lifeIdProvider = lifeIdProvider ?? throw new ArgumentNullException(nameof(lifeIdProvider));
            _deathReporter = deathReporter ?? throw new ArgumentNullException(nameof(deathReporter));

            _eventBridge.OnAircraftDestroyed += HandleAircraftDestroyed;
            Damageable.OnAnythingDestroyed += HandleAnythingDestroyed;
            Log.Info(Tag, "Initialized");
        }

        public void RememberRemoteDamage(ulong attackerId, string weaponName)
        {
            if (_disposed) return;
            if (attackerId == 0 || attackerId == _session.LocalPeerId)
                return;

            bool keepExisting = IsEnvironmentWeapon(weaponName)
                && _recentRemoteAttackerId == attackerId
                && Time.time - _recentRemoteDamageTime <= RecentRemoteDamageCreditWindow
                && !IsEnvironmentWeapon(_recentRemoteWeaponName);

            _recentRemoteAttackerId = attackerId;
            if (!keepExisting)
                _recentRemoteWeaponName = string.IsNullOrEmpty(weaponName) ? "Unknown" : weaponName;
            _recentRemoteDamageTime = Time.time;
        }

        public void MarkLocalRespawned()
        {
            _lastReportedDamageable = null;
            _lastReportedAircraft = null;
            _criticalAircraft = null;
            _recentRemoteAttackerId = 0;
            _recentRemoteWeaponName = null;
            _recentRemoteDamageTime = 0f;
        }

        private void HandleAircraftDestroyed(UniAircraft aircraft)
        {
            if (_disposed) return;
            if (!IsLocalAircraft(aircraft)) return;

            // Capture the damage snapshot NOW — the aircraft may be gone after
            // the defer (FinalDestroyAircraft destroys the GameObject).
            var damageable = aircraft.Damage ?? aircraft.GetComponentInChildren<Damageable>();
            var damage = damageable != null ? damageable.MostRecentDamage : default(DamageSource);
            ClassifyAndReportDeferred(aircraft, damageable, damage, "critical", finalDestroyEvent: false).Forget();
        }

        private void HandleAnythingDestroyed(DestroyedEvent evt)
        {
            if (_disposed) return;

            var destroyed = evt.Destroyed;
            if (destroyed == null) return;
            if (_remoteManager.IsRemoteCloneDamageable(destroyed)) return;
            if (ReferenceEquals(destroyed, _lastReportedDamageable)) return;

            var aircraft = destroyed.GetComponentInParent<UniAircraft>();
            if (!IsLocalAircraft(aircraft)) return;
            if (!IsPrimaryAircraftDamageable(aircraft, destroyed)) return;

            ClassifyAndReportDeferred(aircraft, destroyed, evt.DamageSource, "final-destroy", finalDestroyEvent: true).Forget();
        }

        /// <summary>
        /// Native OnAircraftDestroyed fires for the critical burn, the final
        /// destruction, AND EjectPilots() — which raises the event before
        /// setting ArePilotsEjected (same problem ExplosionSyncSystem solves).
        /// Defer one frame so the native call stack unwinds, then classify:
        /// ejection is aircraft loss without a pilot death, critical burn waits
        /// for a later event, and only a real death produces a death report.
        /// </summary>
        private async Cysharp.Threading.Tasks.UniTaskVoid ClassifyAndReportDeferred(
            UniAircraft aircraft,
            Damageable damageable,
            DamageSource damage,
            string nativePhase,
            bool finalDestroyEvent)
        {
            uint life = _lifeIdProvider();
            uint match = _session.MatchId;
            await Cysharp.Threading.Tasks.UniTask.Yield();
            if (_disposed || _lifeIdProvider() != life || _session.MatchId != match) return;

            // Unity-alive checks: after FinalDestroyAircraft the reference
            // compares null even though it still works for dedup bookkeeping.
            bool aircraftAlive = aircraft != null;
            bool pilotsEjected = aircraftAlive && aircraft.ArePilotsEjected;
            bool hullDestroyed = !aircraftAlive
                || aircraft.Damage == null
                || aircraft.Damage.IsDestroyed;

            switch (DeathClassifier.Classify(pilotsEjected, aircraftAlive, hullDestroyed, finalDestroyEvent))
            {
                case AircraftLossKind.Ejection:
                    ReportLocalEjection(aircraft, damageable, nativePhase);
                    break;
                case AircraftLossKind.Undetermined:
                    Log.Debug(Tag, $"Critical burn (phase={nativePhase}) — deferring death classification and watching for pilot ejection");
                    if (!ReferenceEquals(_criticalAircraft, aircraft))
                    {
                        _criticalAircraft = aircraft;
                        WatchCriticalBurnForEjection(aircraft, damageable, life, match).Forget();
                    }
                    break;
                default:
                    ReportLocalAircraftDeath(aircraft, damageable, damage, nativePhase);
                    break;
            }
        }

        /// <summary>
        /// SpawnManager clears _localAircraft on critical burn, and native
        /// UniAircraft.EjectPilots() may not re-fire OnAircraftDestroyed once
        /// the airframe is already burning. Poll ArePilotsEjected on the
        /// burning airframe so a pilot who punches out during the burn window
        /// is immediately credited as an ejection (Forced Ejection / Pilot
        /// Survived) instead of waiting for the empty husk to explode as a death.
        /// </summary>
        private async Cysharp.Threading.Tasks.UniTaskVoid WatchCriticalBurnForEjection(
            UniAircraft aircraft,
            Damageable damageable,
            uint life,
            uint match)
        {
            while (!_disposed && _lifeIdProvider() == life && _session.MatchId == match)
            {
                if (ReferenceEquals(aircraft, _lastReportedAircraft))
                    return;
                if (aircraft == null)
                    return;
                if (aircraft.ArePilotsEjected)
                {
                    ReportLocalEjection(aircraft, damageable, "critical-eject");
                    return;
                }
                if (aircraft.Damage == null || aircraft.Damage.IsDestroyed)
                    return;
                await Cysharp.Threading.Tasks.UniTask.Yield();
            }
        }

        /// <summary>
        /// Ejection: report the aircraft loss so the host ends this life (the
        /// re-sortie/respawn request stays valid) without a death counter,
        /// kill credit, or campaign pilot cost. The dedup marks also swallow
        /// the pilotless husk's eventual crash events.
        /// </summary>
        private void ReportLocalEjection(UniAircraft aircraft, Damageable damageable, string nativePhase)
        {
            if (aircraft is null) return;
            if (ReferenceEquals(aircraft, _lastReportedAircraft)) return;
            if (damageable != null && ReferenceEquals(damageable, _lastReportedDamageable)) return;

            _lastReportedAircraft = aircraft;
            if (damageable != null)
                _lastReportedDamageable = damageable;

            var report = new DeathReportPacket
            {
                VictimId = _session.LocalPeerId,
                KillerId = 0,
                LifeId = _lifeIdProvider(),
                WeaponName = "Ejection",
                Reason = DeathReportPacket.ReasonEjected
            };

            Log.Info(Tag, $"Native ejection: phase={nativePhase} victim={report.VictimId} life={report.LifeId} — aircraft lost, pilot survives");
            _deathReporter(report);
        }

        private void ReportLocalAircraftDeath(
            UniAircraft aircraft,
            Damageable damageable,
            DamageSource damage,
            string nativePhase)
        {
            // Reference-null check: a fully destroyed aircraft is Unity-fake-null
            // by the time the deferred classification runs, but its death must
            // still be reported (dedup below also works on the raw reference).
            if (aircraft is null) return;
            if (ReferenceEquals(aircraft, _lastReportedAircraft)) return;
            if (damageable != null && ReferenceEquals(damageable, _lastReportedDamageable)) return;

            _lastReportedAircraft = aircraft;
            if (damageable != null)
                _lastReportedDamageable = damageable;

            ulong killerId = ResolveKillerPeerId(damage.SourceTarget);
            string weapon = string.IsNullOrEmpty(damage.Weapon) ? "Unknown" : damage.Weapon;
            string reason = "terrain/self";

            if (killerId == 0 && TryUseRecentRemoteDamage(weapon, out var fallbackKiller, out var fallbackWeapon))
            {
                killerId = fallbackKiller;
                weapon = fallbackWeapon;
                reason = "recent-remote-damage";
            }
            if (_session.ShouldSuppressFriendlyPlayerDamage(killerId, _session.LocalPeerId))
            {
                killerId = 0;
                reason = "friendly-fire";
            }
            else if (killerId != 0)
            {
                reason = "killed";
            }
            else if (!IsSelfTarget(aircraft, damage.SourceTarget)
                && (damage.IsCausedByWeapon || !IsEnvironmentWeapon(weapon)))
            {
                string aiName = ResolveAiTargetName(damage.SourceTarget);
                reason = DeathReportPacket.EncodeAiKillReason(aiName);
            }

            var report = new DeathReportPacket
            {
                VictimId = _session.LocalPeerId,
                KillerId = killerId,
                LifeId = _lifeIdProvider(),
                WeaponName = weapon,
                Reason = reason
            };

            Log.Info(Tag, $"Native death: phase={nativePhase} victim={report.VictimId} killer={report.KillerId} life={report.LifeId} weapon={report.WeaponName} reason={report.Reason}");
            _deathReporter(report);
        }

        private bool TryUseRecentRemoteDamage(string nativeWeapon, out ulong killerId, out string weaponName)
        {
            killerId = 0;
            weaponName = null;

            if (_recentRemoteAttackerId == 0)
                return false;
            if (Time.time - _recentRemoteDamageTime > RecentRemoteDamageCreditWindow)
                return false;

            killerId = _recentRemoteAttackerId;
            weaponName = !IsEnvironmentWeapon(nativeWeapon)
                ? nativeWeapon
                : (_recentRemoteWeaponName ?? "Unknown");
            return true;
        }

        private ulong ResolveKillerPeerId(Target sourceTarget)
        {
            if (sourceTarget == null)
                return 0;

            var ownerAircraft = sourceTarget.GetComponentInParent<UniAircraft>();
            foreach (var peerId in _remoteManager.GetAllPeerIds())
            {
                var peerAircraft = _remoteManager.GetAircraft(peerId);
                if (peerAircraft != null && ownerAircraft == peerAircraft)
                    return peerId;
            }

            return 0;
        }

        private bool IsLocalAircraft(UniAircraft aircraft)
        {
            if (aircraft == null)
                return false;
            if (IsRemoteClone(aircraft))
                return false;

            var localAircraft = _localAircraftProvider();
            if (localAircraft != null)
                return ReferenceEquals(aircraft, localAircraft);
            if (_criticalAircraft != null && ReferenceEquals(aircraft, _criticalAircraft))
                return true;

            var player = UniAircraft.Player;
            return player != null && !IsRemoteClone(player) && ReferenceEquals(aircraft, player);
        }

        private bool IsRemoteClone(UniAircraft aircraft)
        {
            if (aircraft == null)
                return false;

            foreach (var peerId in _remoteManager.GetAllPeerIds())
            {
                if (_remoteManager.GetAircraft(peerId) == aircraft)
                    return true;
            }

            return false;
        }

        private static bool IsPrimaryAircraftDamageable(UniAircraft aircraft, Damageable damageable)
        {
            if (aircraft == null || damageable == null)
                return false;
            if (aircraft.Damage != null)
                return ReferenceEquals(damageable, aircraft.Damage);

            return ReferenceEquals(damageable, aircraft.GetComponentInChildren<Damageable>());
        }

        private static bool IsSelfTarget(UniAircraft localAircraft, Target sourceTarget)
        {
            if (ReferenceEquals(localAircraft, null) || ReferenceEquals(sourceTarget, null))
                return false;
            return ReferenceEquals(sourceTarget, localAircraft.Target);
        }

        private static string ResolveAiTargetName(Target sourceTarget)
        {
            if (ReferenceEquals(sourceTarget, null)) return null;
            if (!string.IsNullOrWhiteSpace(sourceTarget.DataName))
                return sourceTarget.DataName.Trim();
            if (sourceTarget != null && !string.IsNullOrWhiteSpace(sourceTarget.name))
                return sourceTarget.name.Trim();
            return null;
        }

        private static bool IsEnvironmentWeapon(string weaponName)
        {
            return string.IsNullOrEmpty(weaponName)
                || string.Equals(weaponName, "Fire", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weaponName, "World", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weaponName, "Ground", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weaponName, "Water", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weaponName, "Terrain", StringComparison.OrdinalIgnoreCase)
                || string.Equals(weaponName, "Unknown", StringComparison.OrdinalIgnoreCase);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _eventBridge.OnAircraftDestroyed -= HandleAircraftDestroyed;
            Damageable.OnAnythingDestroyed -= HandleAnythingDestroyed;
            _lastReportedDamageable = null;
            _lastReportedAircraft = null;
            _criticalAircraft = null;
            Log.Info(Tag, "Disposed");
        }
    }
}
