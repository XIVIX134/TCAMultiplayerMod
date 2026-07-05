using System;
using System.Collections.Generic;
using UnityEngine;
using Falcon;
using Falcon.Damage;
using Falcon.Weapons;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Vehicles;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Combat
{
    /// <summary>
    /// Synchronizes gun firing state and bullet spawning across multiplayer peers.
    /// Detects local gun fire via Gun2.IsFiring, sends state-change packets,
    /// and spawns remote bullets via Bullet2Manager for visual tracer sync.
    /// </summary>
    public class GunSyncSystem : IDisposable
    {
        private const string Tag = "GUN-SYNC";
        private const float FireSyncInterval = 0.05f; // 20Hz for continuous fire updates

        private readonly GameSession _session;
        private readonly ConnectionManager _connection;
        private readonly PacketRouter _router;
        private readonly RemoteAircraftManager _remoteManager;

        // Local gun state tracking
        private bool _lastFiringState;

        // Per-peer remote gun state
        private readonly Dictionary<ulong, bool> _remoteFiringState = new Dictionary<ulong, bool>();
        private readonly Dictionary<int, float> _lastGunSafetyRefresh = new Dictionary<int, float>();

        // Phase 3.1: shared damageable-derived ignore lists, rebuilt at most once
        // per DamageableCacheInterval and shared across all remote guns instead of
        // running FindObjectsByType<Damageable> per gun on every safety refresh.
        private const float DamageableCacheInterval = 1f;
        private static readonly List<Collider> _damageableIgnoredColliders = new List<Collider>();
        private static readonly List<Rigidbody> _damageableIgnoredRigidbodies = new List<Rigidbody>();
        private static float _damageableCacheTime = float.NegativeInfinity;

        // Phase 3.1: per-FireControl shooter collider/rigidbody cache keyed by
        // instance ID. Validated by reference against the current shooter lookup,
        // so despawn (Unity fake-null) or reparenting triggers a rebuild.
        private sealed class ShooterIgnoreCache
        {
            public UniAircraft Shooter;
            public Collider[] Colliders;
            public Rigidbody[] Rigidbodies;
        }
        private readonly Dictionary<int, ShooterIgnoreCache> _shooterIgnoreCache = new Dictionary<int, ShooterIgnoreCache>();

        private bool _disposed;
        private bool _loggedGunCheck;
        private readonly HashSet<ulong> _loggedRemoteGunCheck = new HashSet<ulong>();

        public GunSyncSystem(
            GameSession session,
            ConnectionManager connection,
            PacketRouter router,
            RemoteAircraftManager remoteManager)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _router = router ?? throw new ArgumentNullException(nameof(router));
            _remoteManager = remoteManager ?? throw new ArgumentNullException(nameof(remoteManager));

            _router.Register(PacketType.GunFiring, HandleGunFiringRaw);
            _router.Register(PacketType.GunStopped, HandleGunStoppedRaw);

            Log.Info(Tag, "Gun sync system initialized");
        }

        // ── Local State Detection ────────────────────────────────────────

        /// <summary>
        /// Called every frame. Detects local gun firing state changes
        /// and sends GunFiring/GunStopped packets to all peers.
        /// </summary>
        public void Update(UniAircraft localAircraft)
        {
            if (_disposed || localAircraft == null) return;

            var gun = localAircraft.FireControl?.Gun;
            if (!_loggedGunCheck)
            {
                _loggedGunCheck = true;
                Log.Info(Tag, $"Local Gun2: found={gun != null}, barrels={gun?.Barrels?.Count ?? 0} (via FireControl)");
            }
            if (gun == null) return;

            bool currentFiring = gun.IsFiring && gun.HasAmmo();

            if (currentFiring != _lastFiringState)
            {
                _lastFiringState = currentFiring;

                if (currentFiring)
                {
                    SendGunFiring();
                }
                else
                {
                    SendGunStopped();
                }
            }
        }

        /// <summary>
        /// Called at physics rate. Spawns bullets for all remotely-firing peers
        /// to create visible tracers on the local client.
        /// </summary>
        public void FixedUpdate()
        {
            // Remote Gun2 is driven by FireControlPatch through the game's native
            // Gun2.Update path. Do not spawn extra manual Bullet2Manager streams here.
        }

        // ── Sending ──────────────────────────────────────────────────────

        private void SendGunFiring()
        {
            var packet = new WeaponFirePacket
            {
                PlayerId = _session.LocalPeerId,
                WeaponType = 0, // Gun
                WeaponIndex = 0,
                TargetId = 0
            };

            var payload = PacketSerializer.SerializeWeaponFire(packet);
            var frame = PacketSerializer.Serialize(PacketType.GunFiring, payload);
            _connection.BroadcastReliable(frame);

            Log.Debug(Tag, $"Sent GunFiring for local peer {_session.LocalPeerId}");
        }

        private void SendGunStopped()
        {
            var payload = BitConverter.GetBytes(_session.LocalPeerId);
            var frame = PacketSerializer.Serialize(PacketType.GunStopped, payload);
            _connection.BroadcastReliable(frame);

            Log.Debug(Tag, $"Sent GunStopped for local peer {_session.LocalPeerId}");
        }

        // ── Receiving ────────────────────────────────────────────────────

        private void HandleGunFiringRaw(ulong fromPeerId, byte[] data)
        {
            var (_, payload) = PacketSerializer.Deserialize(data);
            if (payload == null) return;

            var packet = PacketSerializer.DeserializeWeaponFire(payload);
            ulong peerId = packet.PlayerId;
            if (_session.IsHost && fromPeerId != _session.LocalPeerId && peerId != fromPeerId)
            {
                Log.Warning(Tag, $"Rejected GunFiring from peer {fromPeerId} for peer {peerId}");
                return;
            }

            // Ignore our own packets
            if (peerId == _session.LocalPeerId) return;

            _remoteFiringState[peerId] = true;

            Log.Info(Tag, $"Remote peer {peerId} started firing");
        }

        private void HandleGunStoppedRaw(ulong fromPeerId, byte[] data)
        {
            var (_, payload) = PacketSerializer.Deserialize(data);
            if (payload == null || payload.Length < 8) return;

            ulong peerId = BitConverter.ToUInt64(payload, 0);
            if (_session.IsHost && fromPeerId != _session.LocalPeerId && peerId != fromPeerId)
            {
                Log.Warning(Tag, $"Rejected GunStopped from peer {fromPeerId} for peer {peerId}");
                return;
            }

            // Ignore our own packets
            if (peerId == _session.LocalPeerId) return;

            _remoteFiringState[peerId] = false;

            Log.Info(Tag, $"Remote peer {peerId} stopped firing");
        }

        /// <summary>
        /// Called by FireControlPatch before native Gun2.Update on a remote clone.
        /// This keeps native tracers/muzzle effects while preventing receiver-side
        /// bullets from becoming a second damage authority.
        /// </summary>
        public void ConfigureRemoteGunSafety(FireControl fireControl)
        {
            if (_disposed || fireControl?.Gun == null) return;

            var gun = fireControl.Gun;
            int gunId = fireControl.GetInstanceID();
            float now = Time.time;
            if (_lastGunSafetyRefresh.TryGetValue(gunId, out float lastRefresh)
                && now - lastRefresh < 1f)
                return;
            _lastGunSafetyRefresh[gunId] = now;

            try
            {
                // Clone guns are cosmetic; keep them fed so they never run dry
                // ahead of the owner's real gun (the owner's HasAmmo gate stops
                // the firing packets when the real gun is actually empty).
                if (gun.UseAmmo && gun.Ammo <= 0)
                    gun.Reload();

                var shooter = fireControl.GetComponentInParent<UniAircraft>();

                // Per-shooter self-collider lists, cached per FireControl and
                // rebuilt when the shooter reference changes (including despawn,
                // where GetComponentInParent returns a different/null reference).
                if (!_shooterIgnoreCache.TryGetValue(gunId, out var shooterCache)
                    || !ReferenceEquals(shooterCache.Shooter, shooter))
                {
                    shooterCache = new ShooterIgnoreCache
                    {
                        Shooter = shooter,
                        Colliders = shooter != null
                            ? shooter.GetComponentsInChildren<Collider>(true)
                            : Array.Empty<Collider>(),
                        Rigidbodies = shooter != null
                            ? shooter.GetComponentsInChildren<Rigidbody>(true)
                            : Array.Empty<Rigidbody>()
                    };
                    _shooterIgnoreCache[gunId] = shooterCache;
                }

                // Global damageable-derived lists, shared across all remote guns.
                RefreshDamageableCaches(now);

                // Gun2.AddIgnoredCollider/AddIgnoredRigidbody dedup via HashSet,
                // so re-feeding cached entries is cheap. Skip Unity fake-nulls
                // from destroyed objects that may linger in the caches.
                foreach (var collider in shooterCache.Colliders)
                    if (collider != null)
                        gun.AddIgnoredCollider(collider);
                foreach (var rb in shooterCache.Rigidbodies)
                    if (rb != null)
                        gun.AddIgnoredRigidbody(rb);

                foreach (var collider in _damageableIgnoredColliders)
                    if (collider != null)
                        gun.AddIgnoredCollider(collider);
                foreach (var rb in _damageableIgnoredRigidbodies)
                    if (rb != null)
                        gun.AddIgnoredRigidbody(rb);
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Remote gun safety refresh failed: {ex.Message}");
            }
        }

        /// <summary>
        /// Rebuilds the shared damageable-derived ignore lists at most once per
        /// DamageableCacheInterval. A newly spawned damageable is picked up within
        /// that interval, matching the pre-existing ~1s refresh cadence.
        /// </summary>
        private static void RefreshDamageableCaches(float now)
        {
            if (now - _damageableCacheTime < DamageableCacheInterval) return;
            _damageableCacheTime = now;

            _damageableIgnoredColliders.Clear();
            _damageableIgnoredRigidbodies.Clear();

            var colliderSet = new HashSet<Collider>();
            var rigidbodySet = new HashSet<Rigidbody>();

            var damageables = UnityEngine.Object.FindObjectsByType<Damageable>(FindObjectsSortMode.None);
            foreach (var damageable in damageables)
            {
                if (damageable == null) continue;
                AddColliders(colliderSet, damageable.GetComponentsInChildren<Collider>(true));
                var rb = damageable.GetComponentInParent<Rigidbody>();
                if (rb != null)
                    rigidbodySet.Add(rb);
            }

            _damageableIgnoredColliders.AddRange(colliderSet);
            _damageableIgnoredRigidbodies.AddRange(rigidbodySet);
        }

        private static void AddColliders(HashSet<Collider> set, Collider[] colliders)
        {
            if (colliders == null) return;
            foreach (var collider in colliders)
                if (collider != null)
                    set.Add(collider);
        }

        // ── Cleanup ──────────────────────────────────────────────────────

        /// <summary>
        /// Clean up a disconnected peer's firing state.
        /// </summary>
        public void RemovePeer(ulong peerId)
        {
            _remoteFiringState.Remove(peerId);
        }

        public void SetPeerFiring(ulong peerId, bool isFiring)
        {
            if (peerId == 0 || peerId == _session.LocalPeerId) return;
            _remoteFiringState[peerId] = isFiring;
        }

        /// <summary>Check if a remote Target's gun is currently firing (used by FireControlPatch).</summary>
        public bool IsRemoteFiring(Falcon.Targeting.Target target)
        {
            if (target == null) return false;
            var ownerAircraft = target.GetComponentInParent<UniAircraft>();
            foreach (var kvp in _remoteFiringState)
            {
                var aircraft = _remoteManager?.GetAircraft(kvp.Key);
                if (aircraft != null && ownerAircraft == aircraft)
                    return kvp.Value;
            }
            return false;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _router.Unregister(PacketType.GunFiring, HandleGunFiringRaw);
            _router.Unregister(PacketType.GunStopped, HandleGunStoppedRaw);

            _remoteFiringState.Clear();
            _lastGunSafetyRefresh.Clear();
            _shooterIgnoreCache.Clear();

            // Reset shared caches so a new session never feeds stale scene objects.
            _damageableIgnoredColliders.Clear();
            _damageableIgnoredRigidbodies.Clear();
            _damageableCacheTime = float.NegativeInfinity;

            Log.Info(Tag, "Gun sync system disposed");
        }
    }
}
