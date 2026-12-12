using System;
using System.Collections.Generic;
using System.Reflection;
using Falcon;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using Falcon.Damage;
using Falcon.Factions;
using Falcon.Vehicles;
using TCAMultiplayer.Core;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;
using UnityEngine;

namespace TCAMultiplayer.Game
{
    /// <summary>
    /// Synchronizes host-owned campaign AI entities without mixing them into the
    /// player peer-ID dictionaries used by dogfight mode.
    /// </summary>
    public sealed partial class CampaignEntityStateManager : IDisposable
    {
        private const string Tag = "CAMPAIGN-ENTITY";
        private const float BroadcastInterval = 0.10f;
        private const float AircraftBroadcastInterval = 0.05f;
        private const float DestroyedVehicleRetentionSeconds = 60.0f;
        // Send-cadence thresholds feeding CampaignEntityBroadcastPolicy (the
        // pure tier decision lives there so it is unit-testable). The client
        // DespawnTimeoutSeconds above must comfortably exceed the slowest
        // cadence (the ~1 Hz idle keepalive).
        private const float IdleMoveThresholdSqr = 0.25f;   // 0.5 m
        private const float IdleRotateThresholdDeg = 2f;
        // Vehicle flags bit 3: any turret gun firing (see BuildVehicleFlags).
        private const byte VehicleFlagFiring = 0x08;
        // The broken-vehicle reaper needs a raw scene scan (broken units have no
        // Target and never register with TargetManagement); run it sparsely.
        private const float BrokenVehicleScanInterval = 5.0f;

        private readonly GameSession _session;
        private readonly AircraftSpawner _spawner;
        private readonly FloatingOriginService _originService;
        private readonly Dictionary<int, HostEntityState> _hostAircraft =
            new Dictionary<int, HostEntityState>();
        private readonly Dictionary<int, HostEntityState> _hostVehicles =
            new Dictionary<int, HostEntityState>();
        // Broken/dataless "_Vehicle2(Clone)" units that a base keeps producing
        // when its vehicle type is missing from this machine's data. Tracked
        // across two scans so we only reap ones that stay broken (never a vehicle
        // that's merely mid-initialisation).
        private HashSet<int> _brokenSeen = new HashSet<int>();
        private HashSet<int> _brokenNext = new HashSet<int>();
        private float _lastBrokenScanTime;
        private readonly Dictionary<uint, ClientEntityState> _clientAircraft =
            new Dictionary<uint, ClientEntityState>();
        private readonly Dictionary<uint, ClientVehicleState> _clientVehicles =
            new Dictionary<uint, ClientVehicleState>();
        // Host IDs are never reused within a match; only confirmed terminal states retire them.
        private readonly HashSet<uint> _endedEntityTombstones = new HashSet<uint>();

        // Scratch collections reused across broadcast/cleanup passes. All use is
        // local to a single synchronous pass on the Unity main thread (never held
        // across frames, no reentrancy), so hoisting them kills the per-pass GC
        // churn without behavior change.
        private readonly HashSet<int> _seenScratch = new HashSet<int>();
        private readonly List<int> _staleHostScratch = new List<int>();
        private readonly List<uint> _staleClientScratch = new List<uint>();
        private readonly List<Vector3> _interestPositionsScratch = new List<Vector3>(16);
        private readonly HashSet<Target> _priorityTargetsScratch = new HashSet<Target>();
        private int _interestAnchorsFrame = -1;
        internal Action<List<Vector3>, HashSet<Target>> CollectInterestAnchors;

        // Client bind scan: one Target->JVehicle2 map built at most once per frame
        // and shared by every pending entity whose bind attempt lands in the same
        // packet drain. Turns O(pending x targets) GetComponentInParent walks into
        // one O(targets) pass. Liveness checks (ShouldTrackClientVehicle) still run
        // at lookup time so nothing stale is baked in.
        private readonly Dictionary<Target, JVehicle2> _bindScanCache =
            new Dictionary<Target, JVehicle2>();
        private int _bindScanCacheFrame = -1;

        // Vehicles currently referenced by a ClientVehicleState (value = entity id).
        // Replaces the linear IsClientVehicleAlreadyBound scan during bind passes
        // and the linear reverse lookup in TryResolveEntityId(JVehicle2) on the
        // client combat path. Maintained at every ClientVehicleState.Vehicle
        // assignment (BindClientVehicle / DespawnClientVehicle / Reset).
        private readonly Dictionary<JVehicle2, uint> _boundClientVehicles =
            new Dictionary<JVehicle2, uint>();

        // Spawned client campaign aircraft -> entity id, replacing the linear scan
        // in TryResolveEntityId(UniAircraft) on the client combat path. Maintained
        // in SpawnClientEntity / DespawnClientEntity / Reset.
        private readonly Dictionary<UniAircraft, uint> _clientAircraftByInstance =
            new Dictionary<UniAircraft, uint>();

        // ── Spawn hitch smoothing (Phase 5.1) ─────────────────────────────
        // Client campaign spawns used to run fully inline on packet arrival
        // (native spawn + several GetComponentsInChildren sweeps, ~12 ms each);
        // a name burst (seq <= 20) could spawn several entities in one frame.
        // Aircraft spawns are queued here and drained at most one per frame
        // from Update(); vehicle bind/spawn attempts share the same one-per-
        // frame budget (they are packet-driven and already retried, so denial
        // just means the next packet tries again). Entries are validated at
        // dequeue time against _clientAircraft, so despawn/timeout/Reset paths
        // (which remove the entry) implicitly cancel pending work.
        private readonly Queue<uint> _pendingAircraftSpawns = new Queue<uint>();
        private int _spawnBudgetFrame = -1;

        /// <summary>At most one heavyweight entity spawn (aircraft dequeue or
        /// vehicle bind/spawn attempt) may run per rendered frame.</summary>
        private bool TrySpendSpawnBudget()
        {
            if (_spawnBudgetFrame == Time.frameCount)
                return false;
            _spawnBudgetFrame = Time.frameCount;
            return true;
        }

        // Host-side discovery rides the game's own target registry
        // (TargetManagement.OnTargetAdded/Removed) instead of FindObjectsByType
        // scene sweeps at 10 Hz. Component lookups happen once per target.
        private readonly Dictionary<Target, HostCandidate> _hostCandidates =
            new Dictionary<Target, HostCandidate>();
        private bool _targetEventsHooked;

        private uint _nextEntityId = 1;
        private float _lastBroadcastTime;
        private float _lastAircraftBroadcastTime;
        private Func<double> _hostClock;
        private bool _disposed;

        public void SetHostClock(Func<double> hostClock)
        {
            _hostClock = hostClock;
        }

        public CampaignEntityStateManager(
            GameSession session,
            AircraftSpawner spawner,
            FloatingOriginService originService)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _spawner = spawner ?? throw new ArgumentNullException(nameof(spawner));
            _originService = originService ?? throw new ArgumentNullException(nameof(originService));
        }

        public Func<Target, ulong> TargetIdResolver;
        public Func<ulong, Target> TargetResolver;
        internal Action<CampaignEntityStatePacket, Target> PublishWorldState;

        // [PERF] diagnostics: counts every vehicle/aircraft in the scene plus how
        // many are broken (no resolvable data — the runaway "_Vehicle2(Clone)"
        // units). FindObjectsByType is expensive; call this sparingly (the perf
        // report does, every ~2s) so we can see whether the world is accumulating
        // thousands of objects.
        public string GetDebugObjectCounts()
        {
            var vehicles = UnityEngine.Object.FindObjectsByType<JVehicle2>(FindObjectsSortMode.None);
            int broken = 0, aliveVeh = 0;
            foreach (var v in vehicles)
            {
                if (v == null) continue;
                if (string.IsNullOrWhiteSpace(v.Data?.Name) && string.IsNullOrWhiteSpace(v.Target?.DataName))
                    broken++;
                if (v.Damage != null && !v.Damage.IsDestroyed)
                    aliveVeh++;
            }
            var aircraft = UnityEngine.Object.FindObjectsByType<UniAircraft>(FindObjectsSortMode.None);
            return $"JVehicle2={vehicles.Length}(broken={broken},alive={aliveVeh}) UniAircraft={aircraft.Length} "
                + $"hostVeh={_hostVehicles.Count} hostAir={_hostAircraft.Count} "
                + $"clientVeh={_clientVehicles.Count} clientAir={_clientAircraft.Count}";
        }

        public UniAircraft GetAircraft(uint entityId)
        {
            return _spawner.GetCampaignAircraft(entityId);
        }

        internal UniAircraft GetTrackedAircraft(uint entityId)
        {
            if (entityId == 0) return null;
            if (_session.IsHost)
            {
                foreach (var candidate in _hostCandidates.Values)
                {
                    if (!candidate.IsAir || candidate.Aircraft == null) continue;
                    if (_hostAircraft.TryGetValue(candidate.Aircraft.GetInstanceID(), out var state)
                        && state.EntityId == entityId)
                        return candidate.Aircraft;
                }
                return null;
            }
            return _spawner.GetCampaignAircraft(entityId);
        }

        internal void GetLivingTrackedAircraft(List<UniAircraft> destination)
        {
            if (destination == null) return;
            if (_session.IsHost)
            {
                foreach (var candidate in _hostCandidates.Values)
                {
                    var aircraft = candidate.Aircraft;
                    if (!candidate.IsAir || aircraft == null) continue;
                    if (!_hostAircraft.ContainsKey(aircraft.GetInstanceID())) continue;
                    if (aircraft.ArePilotsEjected || (aircraft.Damage != null && aircraft.Damage.IsDestroyed)) continue;
                    destination.Add(aircraft);
                }
                return;
            }
            foreach (var state in _clientAircraft.Values)
            {
                var aircraft = state.Aircraft;
                if (!state.IsSpawned || aircraft == null) continue;
                if (aircraft.ArePilotsEjected || (aircraft.Damage != null && aircraft.Damage.IsDestroyed)) continue;
                destination.Add(aircraft);
            }
        }

        internal void GetLivingTrackedVehicles(List<JVehicle2> destination)
        {
            if (destination == null) return;
            if (_session.IsHost)
            {
                foreach (var state in _hostVehicles.Values)
                {
                    var vehicle = state.Vehicle;
                    if (vehicle == null || (vehicle.Damage != null && vehicle.Damage.IsDestroyed)) continue;
                    destination.Add(vehicle);
                }
                return;
            }
            foreach (var state in _clientVehicles.Values)
            {
                var vehicle = state.Vehicle;
                if (vehicle == null || (vehicle.Damage != null && vehicle.Damage.IsDestroyed)) continue;
                destination.Add(vehicle);
            }
        }

        public JVehicle2 GetVehicle(uint entityId)
        {
            if (_session.IsHost)
            {
                foreach (var kvp in _hostVehicles)
                {
                    if (kvp.Value.EntityId != entityId)
                        continue;
                    var vehicle = kvp.Value.Vehicle;
                    if (vehicle != null && vehicle.gameObject != null)
                        return vehicle;
                    return null;
                }
            }

            return _clientVehicles.TryGetValue(entityId, out var state)
                ? state.Vehicle
                : null;
        }

        public bool TryResolveEntityId(UniAircraft aircraft, out uint entityId)
        {
            entityId = 0;
            if (aircraft == null)
                return false;

            if (_session.IsHost)
            {
                int instanceId = aircraft.GetInstanceID();
                if (_hostAircraft.TryGetValue(instanceId, out var host))
                {
                    entityId = host.EntityId;
                    return true;
                }
            }

            // Reverse map mirrors _clientAircraft entries with IsSpawned && Aircraft
            // set (see SpawnClientEntity/DespawnClientEntity) — replaces a linear
            // scan on the hot combat path.
            if (_clientAircraftByInstance.TryGetValue(aircraft, out uint clientEntityId))
            {
                entityId = clientEntityId;
                return true;
            }

            return false;
        }

        public bool TryResolveEntityId(Target target, out uint entityId)
        {
            entityId = 0;
            if (target == null)
                return false;

            if (TryResolveEntityId(target.GetComponentInParent<UniAircraft>(), out entityId))
                return true;

            return TryResolveEntityId(target.GetComponentInParent<JVehicle2>(), out entityId);
        }

        public bool TryResolveEntityId(JVehicle2 vehicle, out uint entityId)
        {
            entityId = 0;
            if (vehicle == null)
                return false;

            if (_session.IsHost)
            {
                int instanceId = vehicle.GetInstanceID();
                if (_hostVehicles.TryGetValue(instanceId, out var host))
                {
                    entityId = host.EntityId;
                    return true;
                }

                if (ShouldSyncHostVehicle(vehicle))
                {
                    var state = RegisterHostVehicle(vehicle, instanceId);
                    entityId = state.EntityId;
                    return true;
                }
            }

            // Reverse map mirrors every ClientVehicleState.Vehicle assignment —
            // replaces a linear scan on the hot combat path.
            if (_boundClientVehicles.TryGetValue(vehicle, out uint clientEntityId))
            {
                entityId = clientEntityId;
                return true;
            }

            return false;
        }



        public bool IsCampaignEntityTarget(Target target)
        {
            return TryResolveEntityId(target, out _);
        }

        public Target GetTarget(uint entityId)
        {
            var aircraft = GetAircraft(entityId);
            if (aircraft != null)
                return aircraft.Target;

            var vehicle = GetVehicle(entityId);
            return vehicle != null ? vehicle.Target : null;
        }

        public void Update()
        {
            if (_disposed || _session.GameMode != TCAMultiplayer.Core.MultiplayerGameMode.CampaignPvE)
                return;

            if (_session.IsHost)
            {
                EnsureTargetEventsHooked();
                ReapBrokenVehicles();
                float now = Time.time;
                if (now - _lastAircraftBroadcastTime >= AircraftBroadcastInterval)
                {
                    _lastAircraftBroadcastTime = now;
                    BroadcastHostAircraft();
                }
                if (now - _lastBroadcastTime >= BroadcastInterval)
                {
                    _lastBroadcastTime = now;
                    BroadcastHostVehicles();
                }
            }
            else
            {
                CleanupTimedOutClientEntities();
                ProcessPendingAircraftSpawns();
            }
        }

        // Dequeue at most one pending campaign aircraft spawn per frame. Stale
        // entries (entity despawned/timed out before its turn, or already
        // spawned via a duplicate entry) are skipped without consuming the
        // frame's spawn budget.
        private void ProcessPendingAircraftSpawns()
        {
            while (_pendingAircraftSpawns.Count > 0)
            {
                uint entityId = _pendingAircraftSpawns.Peek();
                if (!_clientAircraft.TryGetValue(entityId, out var entity)
                    || entity.IsSpawned
                    || string.IsNullOrWhiteSpace(entity.DataName))
                {
                    if (entity != null)
                        entity.SpawnQueued = false;
                    _pendingAircraftSpawns.Dequeue();
                    continue;
                }

                if (!TrySpendSpawnBudget())
                    return;

                _pendingAircraftSpawns.Dequeue();
                entity.SpawnQueued = false;
                SpawnClientEntity(entity);
                return;
            }
        }

        // ── Host candidate registry (native TargetManagement) ────────

        private void EnsureTargetEventsHooked()
        {
            if (_targetEventsHooked)
                return;
            _targetEventsHooked = true;

            TargetManagement.OnTargetAdded += HandleTargetAdded;
            TargetManagement.OnTargetRemoved += HandleTargetRemoved;
            foreach (var target in TargetManagement.AllTargets ?? new List<Target>())
                HandleTargetAdded(target);
            Log.Info(Tag, $"Hooked TargetManagement; seeded {_hostCandidates.Count} candidates");
        }

        private void UnhookTargetEvents()
        {
            if (!_targetEventsHooked)
                return;
            _targetEventsHooked = false;
            TargetManagement.OnTargetAdded -= HandleTargetAdded;
            TargetManagement.OnTargetRemoved -= HandleTargetRemoved;
            _hostCandidates.Clear();
        }

        private void HandleTargetAdded(Target target)
        {
            if (target == null || _hostCandidates.ContainsKey(target))
                return;

            var type = target.TargetType;
            bool air = Target.IsAirTarget(type);
            bool surface = Target.IsSurfaceTarget(type) && type != TargetType.Structure;
            if (!air && !surface)
                return;

            // Component resolution can race the target registration during spawn;
            // unresolved candidates are retried from the broadcast loop.
            var candidate = new HostCandidate { Target = target, IsAir = air };
            TryResolveCandidate(candidate);
            _hostCandidates[target] = candidate;
        }

        private static void TryResolveCandidate(HostCandidate candidate)
        {
            candidate.ResolveAttempts++;
            if (candidate.Target == null)
                return;
            if (candidate.IsAir)
                candidate.Aircraft = candidate.Target.GetComponentInParent<UniAircraft>();
            else
                candidate.Vehicle = candidate.Target.GetComponentInParent<JVehicle2>();
        }

        // Unresolved for ~5s of broadcast passes → give up until re-registered.
        private const int MaxCandidateResolveAttempts = 50;

        private static bool CandidateNeedsResolve(HostCandidate candidate)
        {
            return candidate.Aircraft == null
                && candidate.Vehicle == null
                && candidate.ResolveAttempts < MaxCandidateResolveAttempts;
        }

        private void HandleTargetRemoved(Target target)
        {
            if (target != null)
                _hostCandidates.Remove(target);
        }

        public void HandleStatePacket(CampaignEntityStatePacket packet, double sourceHostTime = 0.0)
        {
            if (_disposed
                || _session.IsHost
                || _session.GameMode != TCAMultiplayer.Core.MultiplayerGameMode.CampaignPvE
                || packet.EntityId == 0)
            {
                return;
            }

            // A late/out-of-order packet for an entity that just despawned must
            // not resurrect it as a ghost. Ids are never reused by the host.
            if (_endedEntityTombstones.Contains(packet.EntityId))
                return;

            if (packet.EntityType == CampaignEntityStatePacket.EntityTypeVehicle)
            {
                HandleVehicleStatePacket(packet);
                return;
            }

            if (packet.EntityType != CampaignEntityStatePacket.EntityTypeAircraft)
                return;

            if (!_clientAircraft.TryGetValue(packet.EntityId, out var entity))
            {
                entity = new ClientEntityState
                {
                    EntityId = packet.EntityId,
                    Buffer = CreateAircraftInterpolationBuffer(),
                    DataName = packet.DataName ?? "",
                    FactionName = packet.FactionName ?? ""
                };
                _clientAircraft[packet.EntityId] = entity;
                Log.Info(Tag, $"Tracking campaign aircraft entity {packet.EntityId}: {entity.DataName}");
            }

            if (!entity.TryReceive(packet.SequenceNumber, packet.IsAlive))
            {
                Log.Debug(Tag, $"Ignoring stale campaign entity {packet.EntityId} state: seq={packet.SequenceNumber}, last={entity.LastSequenceNumber}");
                return;
            }

            if (!packet.IsAlive)
            {
                RememberTerminalAircraft(packet);
                _endedEntityTombstones.Add(packet.EntityId);
                DespawnClientEntity(packet.EntityId, entity);
                // Confirmed terminal IDs stay retired until the next match.
                _clientAircraft.Remove(packet.EntityId);
                return;
            }

            entity.DataName = string.IsNullOrWhiteSpace(packet.DataName) ? entity.DataName : packet.DataName;
            entity.FactionName = string.IsNullOrWhiteSpace(packet.FactionName) ? entity.FactionName : packet.FactionName;
            entity.Coalition = packet.Coalition;
            entity.LastFlags = packet.Flags;
            entity.LastPacket = packet;
            entity.Buffer.AddSample(ToInterpolationSample(packet, sourceHostTime));

            // Names arrive at ~1 Hz (not on every packet); wait for one instead
            // of spawning a placeholder type. The spawn itself is deferred to the
            // per-frame queue (see ProcessPendingAircraftSpawns) — running it
            // inline here let a name burst spawn several entities in one frame,
            // the measured ~12 ms/packet hitch. State keeps buffering meanwhile,
            // so interpolation picks up seamlessly once the puppet exists.
            if (!entity.IsSpawned && !string.IsNullOrWhiteSpace(entity.DataName))
                QueueClientEntitySpawn(entity, packet);

            ApplyNavLights(entity, packet.Flags);
            ApplyAircraftRadar(entity, packet);
        }

        // Mirror host AI aircraft radar emitter + locked target onto the client
        // puppet's native Radar so hostile AI fighter locks trigger the client's
        // native ThreatWarning/RWR warning tone without autonomous scanning.
        private void ApplyAircraftRadar(ClientEntityState entity, CampaignEntityStatePacket packet)
        {
            var radar = entity.Aircraft?.Radar;
            if (radar == null || (packet.Flags & CampaignEntityStatePacket.AircraftFlagRadarState) == 0)
                return;
            bool radarActive = packet.IsAlive
                && (packet.Flags & CampaignEntityStatePacket.AircraftFlagRadarActive) != 0;
            VehicleWeaponPresentation.ApplyRadar(radar, radarActive, packet.RadarTargetId, TargetResolver);
        }

        // Nav lights follow nav mode (bit 6 of Flags byte). Campaign AI clones
        // never had this synced before — their lights stayed off regardless of
        // the host's flight mode. Also called right after a deferred spawn with
        // the latest received flags, so a queued spawn doesn't wait one packet
        // interval for its lights.
        private static void ApplyNavLights(ClientEntityState entity, byte flags)
        {
            if (entity.Aircraft == null)
                return;

            entity.BoundTarget = entity.Aircraft.Target;
            bool navMode = (flags & 0x40) != 0;
            bool currentLightsOn = GetAreLightsOn(entity.Aircraft);
            if (currentLightsOn != navMode)
            {
                try { entity.Aircraft.SetLightsOn(navMode); }
                catch { /* never let cosmetic lighting break state sync */ }
            }
        }

        // Record the newest absolute spawn pose (origin conversion happens at
        // dequeue time — the floating origin may shift before the spawn runs)
        // and enqueue once. Later packets refresh the pose without re-queueing.
        private void QueueClientEntitySpawn(ClientEntityState entity, CampaignEntityStatePacket packet)
        {
            entity.PendingSpawnPosX = packet.PosX;
            entity.PendingSpawnPosY = packet.PosY;
            entity.PendingSpawnPosZ = packet.PosZ;
            entity.PendingSpawnRotX = packet.RotX;
            entity.PendingSpawnRotY = packet.RotY;
            entity.PendingSpawnRotZ = packet.RotZ;
            entity.PendingSpawnRotW = packet.RotW;

            if (entity.SpawnQueued || Time.time < entity.NextSpawnAttemptTime)
                return;
            entity.SpawnQueued = true;
            _pendingAircraftSpawns.Enqueue(entity.EntityId);
        }

        public void Reset()
        {
            UnhookTargetEvents();
            _hostAircraft.Clear();
            _hostVehicles.Clear();
            _brokenSeen.Clear();
            _brokenNext.Clear();
            foreach (var kvp in _clientAircraft)
                DespawnClientEntity(kvp.Key, kvp.Value);
            _clientAircraft.Clear();
            foreach (var kvp in _clientVehicles)
                DespawnClientVehicle(kvp.Value);
            _clientVehicles.Clear();
            _clientAircraftByInstance.Clear();
            _boundClientVehicles.Clear();
            _bindScanCache.Clear();
            _bindScanCacheFrame = -1;
            _pendingAircraftSpawns.Clear();
            _spawnBudgetFrame = -1;
            _endedEntityTombstones.Clear();
            _terminalClientReplicas.Clear();
            _nextEntityId = 1;
            _lastBroadcastTime = 0f;
            _lastAircraftBroadcastTime = 0f;
        }

        private void RefreshInterestAnchors()
        {
            int frame = Time.frameCount;
            if (_interestAnchorsFrame == frame) return;
            _interestAnchorsFrame = frame;
            _interestPositionsScratch.Clear();
            _priorityTargetsScratch.Clear();
            CollectInterestAnchors?.Invoke(_interestPositionsScratch, _priorityTargetsScratch);
        }

        private CampaignInterestBand ResolveInterestBand(Vector3 unitPosition, Target unitTarget)
        {
            if (unitTarget != null && _priorityTargetsScratch.Contains(unitTarget))
                return CampaignInterestBand.Near;
            int count = _interestPositionsScratch.Count;
            if (count == 0)
                return CampaignInterestBand.Near;
            double minDistSq = double.MaxValue;
            for (int i = 0; i < count; i++)
            {
                Vector3 anchor = _interestPositionsScratch[i];
                double dx = (double)unitPosition.x - anchor.x;
                double dy = (double)unitPosition.y - anchor.y;
                double dz = (double)unitPosition.z - anchor.z;
                double dSq = dx * dx + dy * dy + dz * dz;
                if (dSq < minDistSq) minDistSq = dSq;
            }
            return CampaignEntityBroadcastPolicy.ClassifyInterestBand(minDistSq);
        }

        private void BroadcastHostAircraft()
        {
            RefreshInterestAnchors();
            var seen = _seenScratch;
            seen.Clear();

            foreach (var candidate in _hostCandidates.Values)
            {
                if (CandidateNeedsResolve(candidate))
                    TryResolveCandidate(candidate);
                var ai = candidate.Aircraft;
                if (ai == null || !ShouldSyncHostAircraft(ai, candidate))
                    continue;

                int instanceId = ai.GetInstanceID();
                seen.Add(instanceId);
                if (!_hostAircraft.TryGetValue(instanceId, out var state))
                {
                    state = new HostEntityState
                    {
                        InstanceId = instanceId,
                        EntityId = _nextEntityId++,
                        DataName = ai.Data?.Name ?? "",
                        FactionName = ResolveFactionName(ai),
                        // Cached for packet building; a HostEntityState is keyed
                        // to this one aircraft instance for its whole life, so
                        // the cache can't leak across respawn/rebind.
                        Rigidbody = ai.GetComponent<Rigidbody>(),
                        RigidbodyChecked = true
                    };
                    _hostAircraft[instanceId] = state;
                    Log.Info(Tag, $"Registered campaign AI aircraft entity {state.EntityId}: {state.DataName}");
                }

                var rb = ResolveCachedRigidbody(ai, state);
                Vector3 velocity = rb != null ? rb.velocity : Vector3.zero;
                Vector3 angVel = rb != null ? rb.angularVelocity : Vector3.zero;
                byte flags = BuildFlags(ai);
                ulong radarTargetId = ai.Radar?.IsActive == true
                    ? (TargetIdResolver?.Invoke(ai.Radar.LockedTarget) ?? 0)
                    : 0;
                if (state.Sequence > 0)
                {
                    float deltaSpeedSq = (velocity - state.LastSentVelocity).sqrMagnitude;
                    float angSpeedSq = angVel.sqrMagnitude;
                    bool flagsChanged = flags != state.LastSentFlags;
                    bool radarChanged = radarTargetId != state.LastSentRadarTargetId;
                    bool urgent = flagsChanged || radarChanged || radarTargetId != 0;
                    var tier = CampaignEntityBroadcastPolicy.ClassifyAircraftSendTier(
                        angSpeedSq, deltaSpeedSq, flagsChanged, radarChanged);
                    var band = urgent
                        ? CampaignInterestBand.Near
                        : ResolveInterestBand(rb != null ? rb.position : ai.transform.position, ai.Target);
                    if (!CampaignEntityBroadcastPolicy.ShouldSendAircraftState(
                            tier, Time.time - state.LastSentTime, band, urgent))
                        continue;
                }

                state.LastSentVelocity = velocity;
                state.LastSentFlags = flags;
                state.LastSentRadarTargetId = radarTargetId;
                state.LastSentTime = Time.time;
                var packet = BuildStatePacket(ai, state, isAlive: true);
                Broadcast(packet, ai.Target);
            }

            if (_hostAircraft.Count == seen.Count)
                return;

            var stale = _staleHostScratch;
            stale.Clear();
            foreach (var kvp in _hostAircraft)
            {
                if (!seen.Contains(kvp.Key))
                    stale.Add(kvp.Key);
            }

            foreach (int instanceId in stale)
            {
                var state = _hostAircraft[instanceId];
                _hostAircraft.Remove(instanceId);
                Broadcast(new CampaignEntityStatePacket
                {
                    EntityId = state.EntityId,
                    EntityType = CampaignEntityStatePacket.EntityTypeAircraft,
                    SequenceNumber = ++state.Sequence,
                    DataName = state.DataName ?? "",
                    FactionName = state.FactionName ?? "",
                    RotW = 1f,
                    Timestamp = Time.time,
                    IsAlive = false
                });
                Log.Info(Tag, $"Campaign AI aircraft entity {state.EntityId} despawned");
            }
        }

        // Names repeat at ~1 Hz (and densely while an entity is young) instead
        // of on every 10 Hz packet — identity strings dominated per-entity
        // bandwidth. Clients keep the last non-empty name and defer spawning
        // until one arrives, so a late join only waits one name interval.
        // Returns the per-entity cached Rigidbody, refetching only when the cache
        // was never primed or the cached component was destroyed (Unity fake-null).
        // A genuinely absent Rigidbody stays a real null and is never re-queried —
        // these entities never gain one at runtime, and the packet builders already
        // handle the null fallback.
        private static Rigidbody ResolveCachedRigidbody(Component owner, HostEntityState state)
        {
            var rb = state.Rigidbody;
            if (!state.RigidbodyChecked || (!ReferenceEquals(rb, null) && rb == null))
            {
                rb = owner.GetComponent<Rigidbody>();
                state.Rigidbody = rb;
                state.RigidbodyChecked = true;
            }
            return rb;
        }

        private CampaignEntityStatePacket BuildStatePacket(UniAircraft aircraft, HostEntityState state, bool isAlive)
        {
            var rb = ResolveCachedRigidbody(aircraft, state);
            Vector3 position = rb != null ? rb.position : aircraft.transform.position;
            Quaternion rotation = rb != null ? rb.rotation : aircraft.transform.rotation;
            Vector3 velocity = rb != null ? rb.velocity : Vector3.zero;
            Vector3 angularVelocity = rb != null ? rb.angularVelocity : Vector3.zero;
            _originService.LocalToAbsolute(position, out double absX, out double absY, out double absZ);

            uint sequence = ++state.Sequence;
            ulong radarTargetId = isAlive && aircraft.Radar?.IsActive == true
                ? (TargetIdResolver?.Invoke(aircraft.Radar.LockedTarget) ?? 0)
                : 0;
            // World records carry immutable identity, so every capture names the entity.
            return new CampaignEntityStatePacket
            {
                EntityId = state.EntityId,
                EntityType = CampaignEntityStatePacket.EntityTypeAircraft,
                SequenceNumber = sequence,
                DataName = state.DataName ?? "",
                FactionName = state.FactionName ?? "",
                Coalition = ResolveCoalition(aircraft.Target ?? aircraft.GetComponentInChildren<Target>(true)),
                PosX = absX,
                PosY = absY,
                PosZ = absZ,
                RotX = rotation.x,
                RotY = rotation.y,
                RotZ = rotation.z,
                RotW = rotation.w,
                VelX = velocity.x,
                VelY = velocity.y,
                VelZ = velocity.z,
                AngVelX = angularVelocity.x,
                AngVelY = angularVelocity.y,
                AngVelZ = angularVelocity.z,
                Flags = BuildFlags(aircraft),
                Timestamp = Time.time,
                IsAlive = isAlive,
                RadarTargetId = radarTargetId
            };
        }

        // Reap broken/dataless units so the native sim can't choke on thousands
        // of them (a base producing a vehicle type missing from this machine's
        // data leaves uninitialised "_Vehicle2(Clone)" units that never count
        // toward the spawner's cap → it produces forever). Broken units have no
        // Target/faction so they never appear in TargetManagement — this is the
        // one place that still needs a raw scene scan, so it runs every few
        // seconds, not per broadcast. One-scan grace avoids touching a
        // mid-init vehicle.
        private void ReapBrokenVehicles()
        {
            if (Time.time - _lastBrokenScanTime < BrokenVehicleScanInterval)
                return;
            _lastBrokenScanTime = Time.time;

            var vehicles = UnityEngine.Object.FindObjectsByType<JVehicle2>(FindObjectsSortMode.None);
            List<JVehicle2> brokenToReap = null;
            foreach (var vehicle in vehicles)
            {
                if (vehicle == null || vehicle.gameObject == null || HasResolvableData(vehicle))
                    continue;

                int brokenId = vehicle.GetInstanceID();
                if (_brokenSeen.Contains(brokenId))
                    (brokenToReap ?? (brokenToReap = new List<JVehicle2>())).Add(vehicle);
                else
                    _brokenNext.Add(brokenId);
            }

            // Rotate the broken-tracking sets (this scan's broken become next
            // scan's reap candidates) and destroy the confirmed-broken units.
            var swap = _brokenSeen; _brokenSeen = _brokenNext; _brokenNext = swap; _brokenNext.Clear();
            if (brokenToReap != null)
            {
                foreach (var v in brokenToReap)
                    if (v != null && v.gameObject != null)
                        UnityEngine.Object.Destroy(v.gameObject);
                Log.Info(Tag, $"Reaped {brokenToReap.Count} broken/dataless campaign vehicles "
                    + "(missing vehicle mod data) to stop runaway accumulation");
            }
        }

        private void BroadcastHostVehicles()
        {
            RefreshInterestAnchors();
            var seen = _seenScratch;
            seen.Clear();

            foreach (var candidate in _hostCandidates.Values)
            {
                if (CandidateNeedsResolve(candidate))
                    TryResolveCandidate(candidate);
                var vehicle = candidate.Vehicle;
                if (vehicle == null || vehicle.gameObject == null)
                    continue;
                if (!ShouldSyncHostVehicle(vehicle))
                    continue;

                int instanceId = vehicle.GetInstanceID();
                seen.Add(instanceId);
                if (!_hostVehicles.TryGetValue(instanceId, out var state))
                    state = RegisterHostVehicle(vehicle, instanceId);

                state.Vehicle = vehicle;

                // Tiered + distance-scaled send rates (see CampaignEntityBroadcastPolicy):
                //   - full 10 Hz near players for movement, rotation, flag/turret transitions, gunfire;
                //   - ~5 Hz near players for engaged-but-not-firing turret aim tracking;
                //   - distance-scaled cadence beyond 10 km / 22 km for untracked background units;
                //   - relaxed keepalive (4-8 s) for truly unchanged idle vehicles (canonical world
                //     records own lifetime; turret radar/missile/engagement changes still send immediately).
                Vector3 pos = vehicle.transform.position;
                Quaternion rot = vehicle.transform.rotation;
                _originService.LocalToAbsolute(pos, out double absX, out double absY, out double absZ);
                double dx = absX - state.LastSentAbsX;
                double dy = absY - state.LastSentAbsY;
                double dz = absZ - state.LastSentAbsZ;
                bool moved = !state.HasSentAbsPosition
                    || (dx * dx + dy * dy + dz * dz) > IdleMoveThresholdSqr;
                byte flags = BuildVehicleFlags(vehicle);
                ulong turretDigest = ComputeTurretDigest(vehicle, out bool anyTurretEngaged);
                bool turretChanged = !state.HasSentAbsPosition || turretDigest != state.LastSentTurretDigest;
                bool flagsChanged = flags != state.LastSentFlags;
                bool firing = (flags & VehicleFlagFiring) != 0;
                bool urgent = !state.HasSentAbsPosition || flagsChanged || firing || turretChanged;
                var tier = CampaignEntityBroadcastPolicy.ClassifyVehicleSendTier(
                    moved: moved,
                    rotated: Quaternion.Angle(rot, state.LastSentRotation) > IdleRotateThresholdDeg,
                    flagsChanged: flagsChanged || turretChanged,
                    firing: firing,
                    turretEngaged: anyTurretEngaged);
                var band = urgent ? CampaignInterestBand.Near : ResolveInterestBand(pos, vehicle.Target);
                if (!CampaignEntityBroadcastPolicy.ShouldSendVehicleState(
                        tier, Time.time - state.LastSentTime, band, urgent))
                    continue;

                var turretStates = BuildTurretAimStates(vehicle, pos, out _);
                state.LastSentPosition = pos;
                state.LastSentAbsX = absX;
                state.LastSentAbsY = absY;
                state.LastSentAbsZ = absZ;
                state.HasSentAbsPosition = true;
                state.LastSentRotation = rot;
                state.LastSentFlags = flags;
                state.LastSentTurretDigest = turretDigest;
                state.LastSentTime = Time.time;
                Broadcast(BuildVehicleStatePacket(vehicle, state, isAlive: true, flags, turretStates), vehicle.Target);
            }

            if (_hostVehicles.Count == seen.Count)
                return;

            var stale = _staleHostScratch;
            stale.Clear();
            foreach (var kvp in _hostVehicles)
                if (!seen.Contains(kvp.Key))
                    stale.Add(kvp.Key);

            foreach (int instanceId in stale)
            {
                var state = _hostVehicles[instanceId];
                _hostVehicles.Remove(instanceId);
                bool hasVehicle = state.Vehicle != null && state.Vehicle.gameObject != null;
                bool wasDestroyed = hasVehicle
                    && ((state.Vehicle.Target != null && state.Vehicle.Target.IsDestroyed)
                        || (state.Vehicle.Damage != null && state.Vehicle.Damage.IsDestroyed));
                var packet = hasVehicle
                    ? BuildVehicleStatePacket(state.Vehicle, state, isAlive: false)
                    : new CampaignEntityStatePacket
                {
                    EntityId = state.EntityId,
                    EntityType = CampaignEntityStatePacket.EntityTypeVehicle,
                    SequenceNumber = ++state.Sequence,
                    DataName = state.DataName ?? "",
                    FactionName = state.FactionName ?? "",
                    RotW = 1f,
                    Timestamp = Time.time,
                    IsAlive = false
                };
                // Tell clients whether to play destruction or just remove quietly.
                packet.Destroyed = wasDestroyed;
                Broadcast(packet);
                Log.Info(Tag, wasDestroyed
                    ? $"Campaign vehicle entity {state.EntityId} destroyed"
                    : $"Campaign vehicle entity {state.EntityId} despawned");
            }
        }

        private HostEntityState RegisterHostVehicle(JVehicle2 vehicle, int instanceId)
        {
            var state = new HostEntityState
            {
                InstanceId = instanceId,
                EntityId = _nextEntityId++,
                DataName = GetVehicleDataName(vehicle),
                FactionName = ResolveFactionName(vehicle),
                Vehicle = vehicle,
                // Cached for packet building (see ResolveCachedRigidbody); the
                // NavMeshAgent fallback is resolved lazily on first velocity read.
                Rigidbody = vehicle.GetComponent<Rigidbody>(),
                RigidbodyChecked = true
            };
            _hostVehicles[instanceId] = state;
            Log.Info(Tag, $"Registered campaign vehicle entity {state.EntityId}: {state.DataName}");
            return state;
        }

        private CampaignEntityStatePacket BuildVehicleStatePacket(JVehicle2 vehicle, HostEntityState state, bool isAlive)
        {
            return BuildVehicleStatePacket(vehicle, state, isAlive, BuildVehicleFlags(vehicle));
        }

        /// <summary>
        /// Capture each turret's aim so clients can mirror the host's fire
        /// instead of running their own target acquisition. Idle turrets cost
        /// one byte; engaged turrets carry aim target offset + velocity.
        /// </summary>
        private TurretAimState[] BuildTurretAimStates(JVehicle2 vehicle, Vector3 vehiclePosition, out bool anyEngaged)
        {
            anyEngaged = false;
            try
            {
                var turrets = vehicle.Turrets;
                if (turrets == null || turrets.Count == 0)
                    return null;

                int count = Math.Min(turrets.Count, (int)byte.MaxValue);
                var states = new TurretAimState[count];
                for (int i = 0; i < count; i++)
                {
                    var turret = turrets[i];
                    if (turret == null)
                        continue;

                    bool engaged = turret.Mode != Turret2.AimingMode.Idle;
                    anyEngaged |= engaged;
                    byte flags = engaged ? TurretAimState.FlagEngaged : (byte)0;
                    if (turret.Launcher != null) flags |= TurretAimState.FlagLauncherState;
                    var radar = VehicleWeaponPresentation.GetRadar(turret);
                    if (radar != null) flags |= TurretAimState.FlagRadarState;
                    if (turret.Gun != null && turret.Gun.IsFiring)
                        flags |= TurretAimState.FlagFiring;
                    var trackedTarget = (turret.TargetingOverride ?? turret.Targeting)?.GetTarget();
                    if (trackedTarget != null && Target.IsAirTarget(trackedTarget.TargetType))
                        flags |= TurretAimState.FlagAirTarget;

                    Vector3 aimOffset = turret.AimTarget - vehiclePosition;
                    states[i] = new TurretAimState
                    {
                        Flags = flags,
                        AimOffsetX = aimOffset.x,
                        AimOffsetY = aimOffset.y,
                        AimOffsetZ = aimOffset.z,
                        AimVelX = turret.AimVelocity.x,
                        AimVelY = turret.AimVelocity.y,
                        AimVelZ = turret.AimVelocity.z,
                        LauncherMissiles = (ushort)Math.Min(ushort.MaxValue, turret.Launcher?.GetRemainingMissileCount() ?? 0),
                        RadarActive = radar?.IsActive ?? false,
                        RadarTargetId = radar != null ? TargetIdResolver?.Invoke(radar.LockedTarget) ?? 0 : 0
                    };
                }
                return states;
            }
            catch
            {
                return null;
            }
        }

        /// <summary>
        /// Allocation-free mirror of <see cref="BuildTurretAimStates"/> that reports
        /// engagement and hashes discrete turret states (launcher ammo, radar active/lock,
        /// firing, air-target flag) so idle vehicles wake immediately on any radar or
        /// weapon transition without building a TurretAimState[] every tick.
        /// </summary>
        private ulong ComputeTurretDigest(JVehicle2 vehicle, out bool anyEngaged)
        {
            anyEngaged = false;
            ulong hash = 14695981039346656037ul;
            try
            {
                var turrets = vehicle.Turrets;
                if (turrets == null || turrets.Count == 0)
                    return hash;

                int count = Math.Min(turrets.Count, (int)byte.MaxValue);
                hash = (hash ^ (ulong)count) * 1099511628211ul;
                for (int i = 0; i < count; i++)
                {
                    var turret = turrets[i];
                    if (turret == null)
                    {
                        hash = (hash ^ 0xFFul) * 1099511628211ul;
                        continue;
                    }
                    bool engaged = turret.Mode != Turret2.AimingMode.Idle;
                    anyEngaged |= engaged;
                    ulong word = engaged ? 1ul : 0ul;
                    if (turret.Launcher != null)
                    {
                        word |= 2ul;
                        word |= (ulong)(ushort)Math.Min(ushort.MaxValue, turret.Launcher.GetRemainingMissileCount()) << 8;
                    }
                    var radar = VehicleWeaponPresentation.GetRadar(turret);
                    ulong radarTargetId = 0;
                    if (radar != null)
                    {
                        word |= 4ul;
                        if (radar.IsActive) word |= 8ul;
                        radarTargetId = TargetIdResolver?.Invoke(radar.LockedTarget) ?? 0;
                    }
                    if (turret.Gun != null && turret.Gun.IsFiring) word |= 16ul;
                    var trackedTarget = (turret.TargetingOverride ?? turret.Targeting)?.GetTarget();
                    if (trackedTarget != null && Target.IsAirTarget(trackedTarget.TargetType)) word |= 32ul;

                    hash = (hash ^ word) * 1099511628211ul;
                    hash = (hash ^ radarTargetId) * 1099511628211ul;
                }
                return hash;
            }
            catch
            {
                return hash;
            }
        }

        private CampaignEntityStatePacket BuildVehicleStatePacket(JVehicle2 vehicle, HostEntityState state, bool isAlive, byte flags, TurretAimState[] turretStates = null)
        {
            var rb = ResolveCachedRigidbody(vehicle, state);
            Vector3 position = vehicle.transform.position;
            Quaternion rotation = vehicle.transform.rotation;
            Vector3 velocity = rb != null ? rb.velocity : ResolveVehicleVelocity(vehicle, state);
            Vector3 angularVelocity = rb != null ? rb.angularVelocity : Vector3.zero;
            _originService.LocalToAbsolute(position, out double absX, out double absY, out double absZ);

            uint sequence = ++state.Sequence;
            // World records carry immutable identity, so every capture names the entity.
            return new CampaignEntityStatePacket
            {
                EntityId = state.EntityId,
                EntityType = CampaignEntityStatePacket.EntityTypeVehicle,
                SequenceNumber = sequence,
                DataName = state.DataName ?? "",
                FactionName = state.FactionName ?? "",
                Coalition = ResolveCoalition(vehicle.Target),
                PosX = absX,
                PosY = absY,
                PosZ = absZ,
                RotX = rotation.x,
                RotY = rotation.y,
                RotZ = rotation.z,
                RotW = rotation.w,
                VelX = velocity.x,
                VelY = velocity.y,
                VelZ = velocity.z,
                AngVelX = angularVelocity.x,
                AngVelY = angularVelocity.y,
                AngVelZ = angularVelocity.z,
                Flags = flags,
                Timestamp = Time.time,
                IsAlive = isAlive,
                Turrets = turretStates,
                AirDefenseFormation = vehicle.Lead == vehicle
                    && !string.IsNullOrEmpty(vehicle.GroupName)
                    && GameData.Core.AirDefenseFormations.Data.ContainsKey(vehicle.GroupName)
                    ? vehicle.GroupName : ""
            };
        }

        // Same flag layout as aircraft: bit 3 (0x08) = weapons firing. Clients
        // tick a puppet's turret fire-control ONLY while this is set, so client
        // AA/gun fire mirrors the host's real battle instead of running its own.
        private static byte BuildVehicleFlags(JVehicle2 vehicle)
        {
            byte flags = 0;
            try
            {
                var turrets = vehicle.Turrets;
                if (turrets != null)
                {
                    foreach (var turret in turrets)
                    {
                        if (turret?.Gun != null && turret.Gun.IsFiring)
                        {
                            flags |= VehicleFlagFiring;
                            break;
                        }
                    }
                }
            }
            catch { }
            return flags;
        }

        private static byte ResolveCoalition(Target target)
        {
            try
            {
                if (target != null)
                    return (byte)target.Coalition;
            }
            catch { }
            return 0;
        }

        private void SpawnClientEntity(ClientEntityState entity)
        {
            Vector3 localPos = _originService.AbsoluteToLocal(
                entity.PendingSpawnPosX, entity.PendingSpawnPosY, entity.PendingSpawnPosZ);
            Quaternion rotation = new Quaternion(
                entity.PendingSpawnRotX, entity.PendingSpawnRotY,
                entity.PendingSpawnRotZ, entity.PendingSpawnRotW);
            if (rotation.x == 0f && rotation.y == 0f && rotation.z == 0f && rotation.w == 0f)
                rotation = Quaternion.identity;

            entity.NextSpawnAttemptTime = Time.time + 2f;
            entity.Aircraft = _spawner.SpawnCampaignAircraft(
                entity.EntityId,
                entity.DataName,
                entity.FactionName,
                entity.Coalition,
                localPos,
                rotation);

            if (entity.Aircraft == null)
                return;

            entity.Controller = entity.Aircraft.gameObject.AddComponent<RemoteAircraftController>();
            entity.Controller.Initialize(entity.Buffer, _originService, _hostClock);
            entity.IsSpawned = true;
            _clientAircraftByInstance[entity.Aircraft] = entity.EntityId;
            // Deferred spawn: apply the latest known nav-light and radar states
            // now instead of waiting for the next 10 Hz packet.
            ApplyNavLights(entity, entity.LastFlags);
            ApplyAircraftRadar(entity, entity.LastPacket);
            Log.Info(Tag, $"Spawned campaign aircraft puppet for entity {entity.EntityId}");
        }

        private void HandleVehicleStatePacket(CampaignEntityStatePacket packet)
        {
            if (!_clientVehicles.TryGetValue(packet.EntityId, out var vehicleState))
            {
                vehicleState = new ClientVehicleState
                {
                    EntityId = packet.EntityId,
                    Buffer = CreateInterpolationBuffer(),
                    DataName = packet.DataName ?? "",
                    FactionName = packet.FactionName ?? ""
                };
                _clientVehicles[packet.EntityId] = vehicleState;
                Log.Info(Tag, $"Tracking campaign vehicle entity {packet.EntityId}: {vehicleState.DataName}");
            }

            if (!vehicleState.TryReceive(packet.SequenceNumber, packet.IsAlive))
            {
                Log.Debug(Tag, $"Ignoring stale campaign vehicle {packet.EntityId} state: seq={packet.SequenceNumber}, last={vehicleState.LastSequenceNumber}");
                return;
            }

            vehicleState.DataName = string.IsNullOrWhiteSpace(packet.DataName) ? vehicleState.DataName : packet.DataName;
            vehicleState.FactionName = string.IsNullOrWhiteSpace(packet.FactionName) ? vehicleState.FactionName : packet.FactionName;
            vehicleState.Coalition = packet.Coalition;
            vehicleState.LastPacket = packet;
            vehicleState.Buffer?.AddSample(ToInterpolationSample(packet));
            if (!packet.IsAlive)
            {
                _endedEntityTombstones.Add(packet.EntityId);
                if (!RememberTerminalVehicle(packet, vehicleState)) return;
                // Despawned/culled (not killed): remove quietly without an explosion.
                if (!packet.Destroyed)
                {
                    DespawnClientVehicle(vehicleState);
                    _clientVehicles.Remove(packet.EntityId);
                    Log.Info(Tag, $"Campaign vehicle entity {packet.EntityId} despawned (not destroyed)");
                    return;
                }

                MarkClientVehicleDestroyed(vehicleState);
                return;
            }

            if (!ReferenceEquals(vehicleState.Vehicle, null) && !VehicleBindingMatches(vehicleState))
                ReleaseVehicleForRepair(vehicleState);

            if (vehicleState.IsDestroyed)
                return;

            ApplyVehicleState(vehicleState, packet);
        }

        private void ApplyVehicleState(ClientVehicleState state, CampaignEntityStatePacket packet, bool bypassSpawnBudget = false)
        {
            Vector3 position = _originService.AbsoluteToLocal(packet.PosX, packet.PosY, packet.PosZ);
            Quaternion rotation = new Quaternion(packet.RotX, packet.RotY, packet.RotZ, packet.RotW);
            if (rotation.x == 0f && rotation.y == 0f && rotation.z == 0f && rotation.w == 0f)
                rotation = Quaternion.identity;

            // Binding by position alone (no known type name) risks grabbing the
            // wrong nearby vehicle — names arrive within ~1s, so wait for one.
            // Acquire attempts (bind scan + spawn) are throttled per entity: an
            // entity that can't be materialized (missing data/faction) must not
            // retry on every 10 Hz packet — with dozens of such entities that
            // alone was tanking client FPS. They additionally share the global
            // one-spawn-per-frame budget (Phase 5.1): a denied attempt leaves
            // NextAcquireAttemptTime untouched, so the very next packet retries.
            if ((state.Vehicle == null || state.Vehicle.gameObject == null)
                && !string.IsNullOrWhiteSpace(state.DataName)
                && Time.time >= state.NextAcquireAttemptTime
                && (bypassSpawnBudget || TrySpendSpawnBudget()))
            {
                state.NextAcquireAttemptTime = Time.time + 0.5f;
                PerfProbe.CountAcquireAttempt();

                var bound = FindMatchingClientVehicle(state, position);
                if (bound != null)
                {
                    // A bound native vehicle still has its own brain/NavMeshAgent
                    // and vulnerable Damageable — it would fight the host pose
                    // every frame and could be killed locally. Puppet it exactly
                    // like a spawned clone.
                    MakeVehiclePuppet(state, bound);
                    BindClientVehicle(state, bound);
                }
                if (state.Vehicle == null || state.Vehicle.gameObject == null)
                    BindClientVehicle(state, SpawnClientVehicle(state, position, rotation));
            }

            var vehicle = state.Vehicle;
            if (vehicle == null || vehicle.gameObject == null)
            {
                Log.Debug(Tag, $"Campaign vehicle entity {state.EntityId} awaiting its native replica: {state.DataName}");
                return;
            }

            if (state.Buffer != null && state.Buffer.Count > 0)
            {
                var sample = state.Buffer.GetInterpolatedState(Time.fixedTime);
                position = _originService.AbsoluteToLocal(sample.PosX, sample.PosY, sample.PosZ);
                rotation = new Quaternion(sample.RotX, sample.RotY, sample.RotZ, sample.RotW);
                if (rotation.x == 0f && rotation.y == 0f && rotation.z == 0f && rotation.w == 0f)
                    rotation = Quaternion.identity;
            }

            vehicle.transform.SetPositionAndRotation(position, rotation);
            state.Controller?.SetTurretStates(packet.Turrets);
            state.Controller?.SetAirDefenseFormation(packet.AirDefenseFormation);
        }

        private JVehicle2 FindMatchingClientVehicle(ClientVehicleState state, Vector3 expectedPosition)
        {
            TryFindMatchingClientVehicle(state, expectedPosition, out var match);
            return match;
        }

        // A completed scan with no match proves absence; an unavailable registry
        // or ambiguous placement does not. Terminal verification must distinguish
        // those results while live replicas can still use their own factory.
        private bool TryFindMatchingClientVehicle(ClientVehicleState state, Vector3 expectedPosition, out JVehicle2 match)
        {
            match = null;
            if (TargetManagement.AllTargets == null) return false;
            JVehicle2 best = null;
            // The game's own target registry already tracks every live faction
            // unit — no scene-wide FindObjectsByType sweep needed. The
            // Target->vehicle component walk is cached per frame and shared by
            // all pending entities; liveness/bound checks still run per lookup.
            RefreshBindScanCache();
            foreach (var kvp in _bindScanCache)
            {
                var vehicle = kvp.Value;
                if (!ShouldTrackClientVehicle(vehicle))
                    continue;
                if (_boundClientVehicles.ContainsKey(vehicle) || !VehicleIdentityMatches(vehicle, state)
                    || vehicle.GetComponent<CampaignVehiclePuppetController>() != null)
                    continue;

                float score = (vehicle.transform.position - expectedPosition).sqrMagnitude;
                // A nearby type name alone is not placement identity. Native
                // scene matching is only justified within two metres; otherwise
                // use the canonical spawn descriptor rather than steal a unit.
                if (score > ClientVehiclePlacementTolerance * ClientVehiclePlacementTolerance) continue;
                // Two indistinguishable placements are not a justified binding.
                // Use our own factory rather than assign either native arbitrarily.
                if (best != null) return false;
                best = vehicle;
            }

            if (best == null)
            {
                Log.Debug(Tag, $"Campaign vehicle entity {state.EntityId} has no client match yet ({state.DataName})");
                return true;
            }

            Log.Info(Tag, $"Bound campaign vehicle entity {state.EntityId} to '{best.name}'");
            match = best;
            return true;
        }

        // Rebuilds the shared Target->JVehicle2 map at most once per frame. Bind
        // attempts are already throttled to 0.5 s per entity, so a vehicle spawned
        // later in the same frame is simply picked up on the next attempt — same
        // acquisition cadence as before, minus the redundant component walks.
        private void RefreshBindScanCache()
        {
            if (_bindScanCacheFrame == Time.frameCount)
                return;
            _bindScanCacheFrame = Time.frameCount;
            _bindScanCache.Clear();

            var targets = TargetManagement.AllTargets;
            if (targets == null)
                return;

            foreach (var target in targets)
            {
                if (target == null || !Target.IsSurfaceTarget(target.TargetType)
                    || target.TargetType == TargetType.Structure)
                {
                    continue;
                }

                var vehicle = target.GetComponentInParent<JVehicle2>();
                if (vehicle == null)
                    continue;
                _bindScanCache[target] = vehicle;
            }
        }

        private JVehicle2 SpawnClientVehicle(ClientVehicleState state, Vector3 position, Quaternion rotation)
        {
            if (string.IsNullOrWhiteSpace(state.DataName))
                return null;

            try
            {
                var faction = _spawner.ResolveCampaignFaction(state.FactionName, state.Coalition)
                    ?? ResolveFaction(state.FactionName);
                if (faction == null)
                {
                    Log.Debug(Tag, $"Campaign vehicle entity {state.EntityId} has no faction for '{state.FactionName}' yet");
                    return null;
                }

                var vehicle = JVehicle2.SpawnVehicle(state.DataName, faction, position, rotation, groundClamp: false);
                if (vehicle == null)
                    return null;
                if (!VehicleIdentityMatches(vehicle, state))
                {
                    UnityEngine.Object.Destroy(vehicle.gameObject);
                    return null;
                }

                vehicle.gameObject.name = $"MP_CampaignVehicle_{state.EntityId}_{state.DataName}";
                MakeVehiclePuppet(state, vehicle);
                Log.Info(Tag, $"Spawned campaign vehicle puppet {state.EntityId}: {state.DataName}");
                return vehicle;
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed spawning campaign vehicle puppet {state.EntityId} '{state.DataName}': {ex.Message}");
                return null;
            }
        }

        // Turn a client-side vehicle (freshly spawned clone OR a bound native
        // scene vehicle) into a host-driven puppet: autonomy off, invincible,
        // pose driven by the interpolation buffer.
        private void MakeVehiclePuppet(ClientVehicleState state, JVehicle2 vehicle)
        {
            if (vehicle == null || vehicle.gameObject == null)
                return;

            ConfigureClientVehiclePuppet(vehicle);
            var puppet = vehicle.gameObject.GetComponent<CampaignVehiclePuppetController>()
                ?? vehicle.gameObject.AddComponent<CampaignVehiclePuppetController>();
            puppet.Initialize(state.Buffer ?? (state.Buffer = CreateInterpolationBuffer()), _originService, TargetResolver);
            state.Controller = puppet;
            state.IsSpawnedPuppet = true;
        }

        private static void ConfigureClientVehiclePuppet(JVehicle2 vehicle)
        {
            if (vehicle == null)
                return;

            try
            {
                vehicle.enabled = false;

                // The vehicle's autonomous movement is driven by a NavMeshAgent
                // (and possibly other AI behaviours) that keep running even with
                // JVehicle2 disabled — they fight the network-interpolated pose.
                // Disable them so the host is the only driver.
                DisableVehicleAutonomy(vehicle);

                var damage = vehicle.Damage ?? vehicle.GetComponentInChildren<Damageable>(true);
                if (damage != null)
                {
                    damage.enabled = true;
                    // Host is the damage authority for campaign AI; a client must
                    // not be able to locally kill an AI the host still has alive.
                    // Destruction arrives via the IsAlive=false packet only.
                    damage.IsInvincible = true;
                }

                var target = vehicle.Target ?? vehicle.GetComponentInChildren<Target>(true);
                if (target != null)
                {
                    target.enabled = true;
                    target.IsDestroyed = false;
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed configuring campaign vehicle puppet: {ex.Message}");
            }
        }

        // Stop the vehicle's autonomous movement on clients. JVehicle2.enabled=false
        // halts the brain's Update, but the NavMeshAgent keeps driving the transform
        // toward its last destination independently — so it must be disabled too,
        // otherwise it fights the network-interpolated pose every FixedUpdate.
        private static void DisableVehicleAutonomy(JVehicle2 vehicle)
        {
            // NavMeshAgent lives in UnityEngine.AIModule, which this project doesn't
            // reference, so match it by type name and disable via reflection instead
            // of a compile-time dependency.
            try
            {
                foreach (var component in vehicle.GetComponentsInChildren<Component>(true))
                {
                    if (component == null)
                        continue;
                    if (component.GetType().FullName != "UnityEngine.AI.NavMeshAgent")
                        continue;

                    TrySetMember(component, "updatePosition", false);
                    TrySetMember(component, "updateRotation", false);
                    if (component is Behaviour behaviour)
                    {
                        try
                        {
                            // A repeated repair encounters an already disabled
                            // agent; native isStopped logs an engine error there.
                            // It also requires an actual NavMesh placement.
                            if (behaviour.isActiveAndEnabled
                                && component.GetType().GetProperty("isOnNavMesh", BindingFlags.Public | BindingFlags.Instance)
                                    ?.GetValue(component, null) is bool onMesh && onMesh)
                                TrySetMember(component, "isStopped", true);
                        }
                        finally { behaviour.enabled = false; }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed to disable campaign vehicle autonomy: {ex.Message}");
            }
        }

        private static void TrySetMember(object target, string property, object value)
        {
            try
            {
                target.GetType().GetProperty(property,
                    BindingFlags.Public | BindingFlags.Instance)?.SetValue(target, value, null);
            }
            catch
            {
            }
        }

        /// <summary>
        /// Single point of assignment for <see cref="ClientVehicleState.Vehicle"/>
        /// (outside despawn) so the bound-vehicle reverse map stays exact. Handles
        /// re-binding after an externally destroyed vehicle by dropping the stale key.
        /// </summary>
        private void BindClientVehicle(ClientVehicleState state, JVehicle2 vehicle)
        {
            if (vehicle != null && (!VehicleIdentityMatches(vehicle, state)
                || (_boundClientVehicles.TryGetValue(vehicle, out uint owner) && owner != state.EntityId))) return;
            if (!ReferenceEquals(state.Vehicle, null) && !ReferenceEquals(state.Vehicle, vehicle))
                _boundClientVehicles.Remove(state.Vehicle);
            state.Vehicle = vehicle;
            state.BoundVehicle = vehicle;
            state.BoundRoot = vehicle != null ? vehicle.gameObject : null;
            state.BoundTarget = vehicle != null ? vehicle.Target : null;
            if (!ReferenceEquals(vehicle, null))
                _boundClientVehicles[vehicle] = state.EntityId;
        }

        private static bool ShouldTrackClientVehicle(JVehicle2 vehicle)
        {
            return vehicle != null
                && vehicle.gameObject != null
                && vehicle.Target != null
                && !vehicle.Target.IsDestroyed;
        }

        private static bool HasUsableVehiclePose(CampaignEntityStatePacket packet)
        {
            return Math.Abs(packet.PosX) > 0.01
                || Math.Abs(packet.PosY) > 0.01
                || Math.Abs(packet.PosZ) > 0.01
                || Math.Abs(packet.RotX) > 0.001f
                || Math.Abs(packet.RotY) > 0.001f
                || Math.Abs(packet.RotZ) > 0.001f
                || Math.Abs(packet.RotW - 1f) > 0.001f;
        }

        private void MarkClientVehicleDestroyed(ClientVehicleState state)
        {
            if (state.IsDestroyed)
                return;

            state.IsDestroyed = true;
            state.DestroyedTime = Time.time;

            var vehicle = state.Vehicle;
            if (!VehicleBindingMatches(state) || vehicle.gameObject == null
                || (vehicle.Damage != null && vehicle.Damage.GetComponentInParent<JVehicle2>() != vehicle))
                return;

            try
            {
                vehicle.enabled = false;
                DisableVehicleAutonomy(vehicle);
                foreach (var puppet in vehicle.GetComponentsInChildren<CampaignVehiclePuppetController>(true))
                {
                    if (puppet == null) continue;
                    if (ControllerVehicle(puppet) == vehicle) puppet.StopForDestruction();
                    else puppet.enabled = false;
                }

                if (vehicle.Damage != null && !vehicle.Damage.IsDestroyed)
                {
                    vehicle.DestroyVehicle();
                    if (!vehicle.Damage.IsDestroyed)
                    {
                        // This IS the host-authoritative death being applied.
                        // InstantlyDestroy routes through ApplyDamageFromImpact,
                        // which DamagePatch blocks for campaign entities on
                        // clients (and echoes a spurious damage packet back to
                        // the host) — open the network-damage scope so the
                        // native death runs.
                        Patches.DamagePatch.NetworkDamageDepth++;
                        try { vehicle.Damage.InstantlyDestroy(); }
                        finally { Patches.DamagePatch.NetworkDamageDepth--; }
                    }
                }
                else if (vehicle.Target != null)
                {
                    vehicle.DestroyVehicle();
                }

                if (vehicle.Target != null)
                    vehicle.Target.IsDestroyed = true;

                Log.Info(Tag, $"Campaign vehicle entity {state.EntityId} destroyed on client: {state.DataName}");
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Failed destroying campaign vehicle entity {state.EntityId}: {ex.Message}");
            }
        }

        private void CleanupTimedOutClientEntities()
        {
            // Canonical world lifetime, not packet silence, owns unified
            // replicas. A temporarily unchanged record is still authoritative.
            float now = Time.time;
            var stale = _staleClientScratch;
            stale.Clear();
            foreach (var kvp in _clientVehicles)
            {
                var state = kvp.Value;
                if (state.IsDestroyed)
                {
                    if (now - state.DestroyedTime > DestroyedVehicleRetentionSeconds)
                        stale.Add(kvp.Key);
                }
            }

            foreach (uint entityId in stale)
            {
                DespawnClientVehicle(_clientVehicles[entityId]);
                _clientVehicles.Remove(entityId);
            }
        }

        private void DespawnClientEntity(uint entityId, ClientEntityState entity)
        {
            var owned = _spawner.GetCampaignAircraft(entityId);
            if (!ReferenceEquals(owned, null) && _clientAircraftByInstance.TryGetValue(owned, out uint ownerAtDespawn)
                && ownerAtDespawn != entityId) return;
            if (owned != null)
                VehicleWeaponPresentation.DeactivateRadar(owned.Radar);
            if (entity.Controller != null && owned != null && entity.Controller.gameObject == owned.gameObject)
            {
                UnityEngine.Object.Destroy(entity.Controller);
            }
            entity.Controller = null;

            _spawner.DestroyCampaignAircraft(entityId);
            if (!ReferenceEquals(owned, null) && _clientAircraftByInstance.TryGetValue(owned, out uint owner) && owner == entityId)
                _clientAircraftByInstance.Remove(owned);
            entity.Aircraft = null;
            entity.BoundTarget = null;
            entity.IsSpawned = false;
            entity.Buffer?.Clear();
        }

        private void DespawnClientVehicle(ClientVehicleState state)
        {
            if (state == null)
                return;

            var owned = state.BoundVehicle;
            if (!ReferenceEquals(owned, null) && _boundClientVehicles.TryGetValue(owned, out uint owner) && owner == state.EntityId)
            {
                try { TCAMultiplayer.Sync.VehicleWeaponPresentation.DeactivateAllRadars(owned); }
                catch (Exception ex) { Log.Warning(Tag, $"Failed deactivating vehicle puppet radars: {ex.Message}"); }
                if (state.IsSpawnedPuppet && state.BoundRoot != null)
                    UnityEngine.Object.Destroy(state.BoundRoot);
                _boundClientVehicles.Remove(owned);
            }
            state.Vehicle = null;
            state.BoundVehicle = null;
            state.BoundRoot = null;
            state.BoundTarget = null;
            state.Controller = null;
            state.IsSpawnedPuppet = false;
            state.Buffer?.Clear();
        }

        private void Broadcast(CampaignEntityStatePacket packet, Target nativeTarget = null)
        {
            PerfProbe.CountPacketOut();
            // The world publishes host entity state as canonical records.
            PublishWorldState?.Invoke(packet, nativeTarget);
        }

        internal bool EnsureClientReplica(uint id)
        {
            if (_disposed || _session.IsHost || _endedEntityTombstones.Contains(id)) return false;
            ValidateCurrentReplicaBinding(id);
            if (_clientAircraft.TryGetValue(id, out var lost) && lost.IsSpawned && lost.Aircraft == null)
            {
                DespawnClientEntity(id, lost);
                lost.Buffer.AddSample(ToInterpolationSample(lost.LastPacket));
            }
            if (_clientAircraft.TryGetValue(id, out var aircraft) && !aircraft.IsSpawned
                && !aircraft.SpawnQueued && !string.IsNullOrWhiteSpace(aircraft.DataName)
                && Time.time >= aircraft.NextSpawnAttemptTime)
            {
                QueueClientEntitySpawn(aircraft, aircraft.LastPacket);
            }
            if (_clientAircraft.TryGetValue(id, out var liveAircraft) && liveAircraft.IsSpawned)
                ApplyAircraftRadar(liveAircraft, liveAircraft.LastPacket);
            if (_clientVehicles.TryGetValue(id, out var vehicle) && !vehicle.IsDestroyed)
                ApplyVehicleState(vehicle, vehicle.LastPacket);
            return ClientReplicaMatches(id);
        }

        internal void RemoveClientReplica(uint id)
        {
            if (_session.IsHost) return;
            if (_clientAircraft.TryGetValue(id, out var aircraft))
            { DespawnClientEntity(id, aircraft); _clientAircraft.Remove(id); }
            if (_clientVehicles.TryGetValue(id, out var vehicle))
            { DespawnClientVehicle(vehicle); _clientVehicles.Remove(id); }
            _endedEntityTombstones.Add(id);
        }

        // RemoteAircraftController presence is sticky once seen: the controller
        // lives for the clone's entire lifetime, and the candidate dies with its
        // Target when the clone despawns (and erring toward "present" only ever
        // suppresses syncing, never syncs a wrong entity). While unseen, re-check
        // at 1 Hz instead of on every 10 Hz broadcast pass — spawn-order races
        // (Target registered before RemoteAircraftManager adds the controller)
        // are still caught within a second, and the MP_Remote_ name check in
        // ShouldSyncHostAircraft catches player clones on every pass regardless.
        private static bool HasRemoteAircraftController(UniAircraft aircraft, HostCandidate candidate)
        {
            if (candidate.HasRemoteController)
                return true;
            if (Time.time < candidate.NextRemoteControllerCheckTime)
                return false;
            candidate.NextRemoteControllerCheckTime = Time.time + 1f;
            if (aircraft.gameObject.GetComponent<RemoteAircraftController>() != null)
            {
                candidate.HasRemoteController = true;
                return true;
            }
            return false;
        }

        private static bool ShouldSyncHostAircraft(UniAircraft aircraft, HostCandidate candidate)
        {
            if (aircraft == null || aircraft.gameObject == null)
                return false;
            if (ReferenceEquals(aircraft, UniAircraft.Player))
                return false;
            if (HasRemoteAircraftController(aircraft, candidate))
                return false;
            // Local repair temporarily clears UniAircraft.Player; the host's own
            // MP_Local_ aircraft is still a player actor, never a campaign AI unit.
            if (aircraft.gameObject.name.StartsWith("MP_Remote_", StringComparison.Ordinal)
                || aircraft.gameObject.name.StartsWith("MP_Local_", StringComparison.Ordinal)
                || aircraft.gameObject.name.StartsWith("MP_CampaignEntity_", StringComparison.Ordinal))
            {
                return false;
            }

            var target = aircraft.GetComponentInChildren<Target>(true);
            if (target != null && target.IsDestroyed)
                return false;

            return aircraft.Data != null;
        }

        private static bool ShouldSyncHostVehicle(JVehicle2 vehicle)
        {
            return vehicle != null
                && vehicle.gameObject != null
                && vehicle.Target != null
                && !vehicle.Target.IsDestroyed
                && vehicle.Damage != null
                && !vehicle.Damage.IsDestroyed
                && HasResolvableData(vehicle);
        }

        // A campaign vehicle is only worth syncing if we can resolve its data
        // type — the client needs it to spawn a matching puppet. When a base
        // produces a unit whose data is missing on this machine (a mod/content
        // mismatch), the native game leaves an uninitialised "_Vehicle2(Clone)"
        // with no Data.Name. Those broken units don't count toward the spawner's
        // production cap, so the base keeps producing them forever — thousands of
        // them. Registering + broadcasting each one at 10 Hz is useless (the
        // client can't replicate an unknown type) and floods the network/log,
        // which is what was lagging the game. Skip them entirely.
        private static bool HasResolvableData(JVehicle2 vehicle)
        {
            return !string.IsNullOrWhiteSpace(vehicle?.Data?.Name)
                || !string.IsNullOrWhiteSpace(vehicle?.Target?.DataName);
        }

        // Reflection metadata for the NavMeshAgent velocity fallback. PropertyInfo
        // is per-type metadata and can never go stale across instances; the owner
        // type is tracked so a different vehicle/agent subclass re-resolves.
        private static PropertyInfo _navMeshAgentProperty;
        private static Type _navMeshAgentPropertyOwner;
        private static PropertyInfo _agentVelocityProperty;
        private static Type _agentVelocityPropertyOwner;

        private static Vector3 ResolveVehicleVelocity(JVehicle2 vehicle, HostEntityState state)
        {
            try
            {
                // Agent instance is cached per entity; refetch only when never
                // primed or when the cached agent was destroyed (Unity fake-null).
                var agent = state.NavAgent;
                if (!state.NavAgentChecked || (!ReferenceEquals(agent, null) && agent == null))
                {
                    state.NavAgentChecked = true;
                    agent = ResolveNavMeshAgent(vehicle);
                    state.NavAgent = agent;
                }
                if (agent == null)
                    return Vector3.zero;

                Type agentType = agent.GetType();
                if (_agentVelocityPropertyOwner != agentType)
                {
                    _agentVelocityProperty = agentType.GetProperty("velocity", BindingFlags.Public | BindingFlags.Instance);
                    _agentVelocityPropertyOwner = agentType;
                }
                if (_agentVelocityProperty?.GetValue(agent, null) is Vector3 velocity)
                    return velocity;
            }
            catch
            {
                // Agent destroyed mid-read or reflection failure — same posture
                // as before (report no velocity); a destroyed agent re-resolves
                // via the fake-null check on the next send.
            }
            return Vector3.zero;
        }

        private static Component ResolveNavMeshAgent(JVehicle2 vehicle)
        {
            Type vehicleType = vehicle.GetType();
            if (_navMeshAgentPropertyOwner != vehicleType)
            {
                _navMeshAgentProperty = vehicleType.GetProperty("NavMeshAgent", BindingFlags.Public | BindingFlags.Instance);
                _navMeshAgentPropertyOwner = vehicleType;
            }
            return _navMeshAgentProperty?.GetValue(vehicle, null) as Component;
        }

        private static byte BuildFlags(UniAircraft aircraft)
        {
            byte flags = 0;
            try
            {
                if (aircraft.LandingGear == null || aircraft.LandingGear.IsGearLowered)
                    flags |= 0x02;
                if (aircraft.Flaps != null && aircraft.Flaps.AreFlapsDown)
                    flags |= 0x04;
                if (aircraft.FireControl?.Gun != null && aircraft.FireControl.Gun.IsFiring)
                    flags |= 0x08;
                if (aircraft.Radar != null)
                {
                    flags |= CampaignEntityStatePacket.AircraftFlagRadarState;
                    if (aircraft.Radar.IsActive)
                        flags |= CampaignEntityStatePacket.AircraftFlagRadarActive;
                }
                // Nav mode controls formation lights (FireControl.IsNavMode drives the
                // native SetLightsOn call). Campaign AI clones need this synced so their
                // lights match the host's flight mode.
                if (aircraft.FireControl != null && aircraft.FireControl.IsNavMode)
                    flags |= 0x40;
                if (aircraft.LandingGear != null && aircraft.LandingGear.IsWeightOnWheels)
                    flags |= 0x80;
            }
            catch { }

            return flags;
        }

        private static string ResolveFactionName(UniAircraft aircraft)
        {
            try
            {
                var target = aircraft.GetComponentInChildren<Target>(true);
                if (!string.IsNullOrWhiteSpace(target?.Faction))
                    return target.Faction;
                string targetFaction = ReadTargetFactionName(target);
                if (!string.IsNullOrWhiteSpace(targetFaction))
                    return targetFaction;
            }
            catch { }

            return "";
        }

        private static string ResolveFactionName(JVehicle2 vehicle)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(vehicle?.Target?.Faction))
                    return vehicle.Target.Faction;
                string targetFaction = ReadTargetFactionName(vehicle?.Target);
                if (!string.IsNullOrWhiteSpace(targetFaction))
                    return targetFaction;
            }
            catch { }

            return "";
        }

        // Exact lookup only. Guessing a fallback faction flips IFF/radar
        // behaviour on clients; better to retry on the next packet (mods are
        // verified to match, so the name should resolve once data is loaded).
        private static JFaction ResolveFaction(string factionName)
        {
            try
            {
                if (!string.IsNullOrWhiteSpace(factionName))
                    return GameDataFactions.GetByName(factionName);
            }
            catch (Exception ex)
            {
                Log.Debug(Tag, $"Campaign vehicle faction lookup failed: {ex.Message}");
            }

            return null;
        }

        private static string GetVehicleDataName(JVehicle2 vehicle)
        {
            if (!string.IsNullOrWhiteSpace(vehicle?.Data?.Name))
                return vehicle.Data.Name;
            if (!string.IsNullOrWhiteSpace(vehicle?.Target?.DataName))
                return vehicle.Target.DataName;
            return vehicle?.name ?? "";
        }

        private static string ReadTargetFactionName(Target target)
        {
            if (target == null)
                return "";

            try
            {
                var flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance;
                var property = target.GetType().GetProperty("FactionName", flags)
                    ?? target.GetType().GetProperty("Faction", flags);
                object value = property?.GetValue(target, null);
                if (value is string name)
                    return name;

                var field = target.GetType().GetField("FactionName", flags)
                    ?? target.GetType().GetField("Faction", flags);
                value = field?.GetValue(target);
                return value as string ?? "";
            }
            catch
            {
                return "";
            }
        }

        private static InterpolationSample ToInterpolationSample(CampaignEntityStatePacket packet, double sourceHostTime = 0.0)
        {
            return new InterpolationSample
            {
                PosX = packet.PosX,
                PosY = packet.PosY,
                PosZ = packet.PosZ,
                RotX = packet.RotX,
                RotY = packet.RotY,
                RotZ = packet.RotZ,
                RotW = packet.RotW == 0f
                    && packet.RotX == 0f
                    && packet.RotY == 0f
                    && packet.RotZ == 0f
                        ? 1f
                        : packet.RotW,
                VelX = packet.VelX,
                VelY = packet.VelY,
                VelZ = packet.VelZ,
                AngVelX = packet.AngVelX,
                AngVelY = packet.AngVelY,
                AngVelZ = packet.AngVelZ,
                Flags = packet.Flags,
                RemoteTimestamp = packet.Timestamp,
                LocalReceiveTime = Time.time,
                SourceHostTime = sourceHostTime
            };
        }

        private static InterpolationBuffer CreateInterpolationBuffer()
        {
            float delay = ModConfig.RemoteInterpolationDelaySeconds?.Value ?? 0.18f;
            if (delay < 0.03f) delay = 0.03f;
            if (delay > 0.35f) delay = 0.35f;
            return new InterpolationBuffer(capacity: 120, interpolationDelay: delay);
        }

        private InterpolationBuffer CreateAircraftInterpolationBuffer()
        {
            var buf = CreateInterpolationBuffer();
            buf.ConfigureAdaptiveDelay(minDelay: 0.055f, maxDelay: 0.24f, enabled: true);
            buf.ConfigureLatencyCompensation(enabled: _hostClock != null, maxLeadSeconds: 0.28f);
            return buf;
        }

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            Reset();
        }

        // FieldInfo is per-type metadata — it can never go stale across aircraft
        // instances, so resolve it once instead of per state packet.
        private static FieldInfo _areLightsOnField;
        private static bool _areLightsOnFieldResolved;

        private static bool GetAreLightsOn(UniAircraft aircraft)
        {
            try
            {
                if (!_areLightsOnFieldResolved)
                {
                    _areLightsOnField = typeof(UniAircraft).GetField("AreLightsOn",
                        BindingFlags.NonPublic | BindingFlags.Instance);
                    _areLightsOnFieldResolved = true;
                }
                return _areLightsOnField != null && (bool)_areLightsOnField.GetValue(aircraft);
            }
            catch
            {
                return false;
            }
        }

        private sealed class HostEntityState
        {
            public int InstanceId;
            public uint EntityId;
            public uint Sequence;
            public string DataName;
            public string FactionName;
            public JVehicle2 Vehicle;
            // Idle-vehicle send suppression (see BroadcastHostVehicles).
            public Vector3 LastSentPosition;
            public double LastSentAbsX, LastSentAbsY, LastSentAbsZ;
            public bool HasSentAbsPosition;
            public Vector3 LastSentVelocity;
            public Quaternion LastSentRotation;
            public byte LastSentFlags;
            public ulong LastSentRadarTargetId;
            public ulong LastSentTurretDigest;
            public float LastSentTime;
            // Per-entity component caches for packet building. Safe against
            // rebind/respawn staleness: a HostEntityState is keyed by one
            // aircraft/vehicle instance id for its whole life and is dropped on
            // despawn/Reset; destroyed components are caught via Unity fake-null
            // checks and refetched (ResolveCachedRigidbody/ResolveVehicleVelocity).
            public Rigidbody Rigidbody;
            public bool RigidbodyChecked;
            public Component NavAgent;
            public bool NavAgentChecked;
        }

        /// <summary>A native Target registered with TargetManagement, resolved
        /// once to its owning aircraft/vehicle component.</summary>
        private sealed class HostCandidate
        {
            public Target Target;
            public UniAircraft Aircraft;
            public JVehicle2 Vehicle;
            public bool IsAir;
            public int ResolveAttempts;
            // Cached RemoteAircraftController presence (see
            // HasRemoteAircraftController): sticky once true, re-checked at
            // 1 Hz while false. Candidate lifetime is tied to one Target (and
            // thus one aircraft instance), so this can't go stale across respawn.
            public bool HasRemoteController;
            public float NextRemoteControllerCheckTime;
        }

        private sealed class ClientEntityState : CampaignReplicaLifetime
        {
            public CampaignEntityStatePacket LastPacket;
            public uint EntityId;
            public InterpolationBuffer Buffer;
            public UniAircraft Aircraft;
            public RemoteAircraftController Controller;
            public Target BoundTarget;
            public string DataName;
            public string FactionName;
            public byte Coalition;
            public bool IsSpawned;
            // Deferred-spawn bookkeeping (see QueueClientEntitySpawn /
            // ProcessPendingAircraftSpawns). Pose is stored in absolute
            // coordinates; conversion to local space happens at spawn time.
            public bool SpawnQueued;
            public float NextSpawnAttemptTime;
            public byte LastFlags;
            public double PendingSpawnPosX;
            public double PendingSpawnPosY;
            public double PendingSpawnPosZ;
            public float PendingSpawnRotX;
            public float PendingSpawnRotY;
            public float PendingSpawnRotZ;
            public float PendingSpawnRotW;
        }

        private sealed class ClientVehicleState : CampaignReplicaLifetime
        {
            public CampaignEntityStatePacket LastPacket;
            public uint EntityId;
            public JVehicle2 Vehicle;
            public CampaignVehiclePuppetController Controller;
            public JVehicle2 BoundVehicle;
            public GameObject BoundRoot;
            public Target BoundTarget;
            public InterpolationBuffer Buffer;
            public string DataName;
            public string FactionName;
            public byte Coalition;
            public bool IsSpawnedPuppet;
            public bool IsDestroyed;
            public float DestroyedTime;
            /// <summary>Earliest time the next bind/spawn attempt may run.</summary>
            public float NextAcquireAttemptTime;
        }
    }

    /// <summary>Host vehicle broadcast send-rate tier (see
    /// <see cref="CampaignEntityBroadcastPolicy"/>).</summary>
    internal enum CampaignVehicleSendTier : byte
    {
        /// <summary>Send on every broadcast pass (full 10 Hz).</summary>
        Immediate = 0,
        /// <summary>Engaged-but-not-firing turret aim tracking (~5 Hz).</summary>
        EngagedAim = 1,
        /// <summary>Parked/idle keepalive (~1 Hz).</summary>
        IdleKeepalive = 2,
    }

    /// <summary>Host AI aircraft broadcast send-rate tier (5–20 Hz adaptive).</summary>
    internal enum CampaignAircraftSendTier : byte
    {
        /// <summary>High-G maneuver, weapon/flag/radar transition (~20 Hz).</summary>
        HighManeuver = 0,
        /// <summary>Moderate banking/acceleration (~10 Hz).</summary>
        Cruise = 1,
        /// <summary>Steady straight-and-level flight (~5 Hz).</summary>
        Steady = 2,
    }

    /// <summary>Distance-based interest band relative to nearest human player / priority target.</summary>
    internal enum CampaignInterestBand : byte
    {
        /// <summary>Within 10 km of a player, or radar-locked / missile-targeted (full fidelity).</summary>
        Near = 0,
        /// <summary>10–22 km from all players (half cadence).</summary>
        Mid = 1,
        /// <summary>Beyond 22 km from all players (low background cadence).</summary>
        Far = 2,
    }

    /// <summary>
    /// Pure send-cadence policy for host campaign broadcasts, extracted
    /// from <see cref="CampaignEntityStateManager"/> so the tier decision and
    /// its hysteresis are unit-testable without Unity/game types. The caller
    /// still owns despawn/stale reconciliation (final IsAlive=false packets are
    /// always sent, reliably, and never pass through this policy).
    /// </summary>
    internal static class CampaignEntityBroadcastPolicy
    {
        internal const double NearInterestRadiusMeters = 10_000.0;
        internal const double MidInterestRadiusMeters = 22_000.0;
        internal const double NearInterestRadiusSqr = NearInterestRadiusMeters * NearInterestRadiusMeters;
        internal const double MidInterestRadiusSqr = MidInterestRadiusMeters * MidInterestRadiusMeters;

        internal const float CruiseAircraftSendIntervalSeconds = 0.095f;
        internal const float SteadyAircraftSendIntervalSeconds = 0.195f;
        internal const float MidHighManeuverAircraftIntervalSeconds = 0.095f;
        internal const float MidCruiseAircraftIntervalSeconds = 0.195f;
        internal const float MidSteadyAircraftIntervalSeconds = 0.395f;
        internal const float FarHighManeuverAircraftIntervalSeconds = 0.195f;
        internal const float FarCruiseAircraftIntervalSeconds = 0.395f;
        internal const float FarSteadyAircraftIntervalSeconds = 0.795f;

        internal const float NearUnifiedIdleVehicleSeconds = 4.0f;
        internal const float MidImmediateVehicleSeconds = 0.195f;
        internal const float MidEngagedVehicleSeconds = 0.395f;
        internal const float MidIdleVehicleSeconds = 5.0f;
        internal const float FarImmediateVehicleSeconds = 0.495f;
        internal const float FarEngagedVehicleSeconds = 0.995f;
        internal const float FarIdleVehicleSeconds = 8.0f;

        // Angular-rate & velocity-delta thresholds (squared) for AI aircraft cadence tiers:
        // HighManeuver: > 0.15 rad/s (~8.6 deg/s) or > 3.5 m/s delta-V
        // Cruise:       > 0.04 rad/s (~2.3 deg/s) or > 1.2 m/s delta-V
        internal const float HighManeuverAngSpeedSqr = 0.15f * 0.15f;
        internal const float HighManeuverDeltaSpeedSqr = 3.5f * 3.5f;
        internal const float CruiseAngSpeedSqr = 0.04f * 0.04f;
        internal const float CruiseDeltaSpeedSqr = 1.2f * 1.2f;

        internal static CampaignInterestBand ClassifyInterestBand(double minDistanceSquaredMeters)
        {
            if (minDistanceSquaredMeters <= NearInterestRadiusSqr)
                return CampaignInterestBand.Near;
            if (minDistanceSquaredMeters <= MidInterestRadiusSqr)
                return CampaignInterestBand.Mid;
            return CampaignInterestBand.Far;
        }

        internal static CampaignAircraftSendTier ClassifyAircraftSendTier(
            float angularSpeedSqr,
            float deltaSpeedSqr,
            bool flagsChanged,
            bool radarChanged)
        {
            if (flagsChanged || radarChanged
                || angularSpeedSqr > HighManeuverAngSpeedSqr
                || deltaSpeedSqr > HighManeuverDeltaSpeedSqr)
                return CampaignAircraftSendTier.HighManeuver;
            if (angularSpeedSqr > CruiseAngSpeedSqr
                || deltaSpeedSqr > CruiseDeltaSpeedSqr)
                return CampaignAircraftSendTier.Cruise;
            return CampaignAircraftSendTier.Steady;
        }

        internal static bool ShouldSendAircraftState(
            CampaignAircraftSendTier tier, float secondsSinceLastSend)
            => ShouldSendAircraftState(tier, secondsSinceLastSend, CampaignInterestBand.Near, urgentTransition: false);

        internal static bool ShouldSendAircraftState(
            CampaignAircraftSendTier tier,
            float secondsSinceLastSend,
            CampaignInterestBand band,
            bool urgentTransition)
        {
            if (urgentTransition) return true;
            switch (band)
            {
                case CampaignInterestBand.Mid:
                    return tier == CampaignAircraftSendTier.HighManeuver
                        ? secondsSinceLastSend >= MidHighManeuverAircraftIntervalSeconds
                        : tier == CampaignAircraftSendTier.Cruise
                            ? secondsSinceLastSend >= MidCruiseAircraftIntervalSeconds
                            : secondsSinceLastSend >= MidSteadyAircraftIntervalSeconds;
                case CampaignInterestBand.Far:
                    return tier == CampaignAircraftSendTier.HighManeuver
                        ? secondsSinceLastSend >= FarHighManeuverAircraftIntervalSeconds
                        : tier == CampaignAircraftSendTier.Cruise
                            ? secondsSinceLastSend >= FarCruiseAircraftIntervalSeconds
                            : secondsSinceLastSend >= FarSteadyAircraftIntervalSeconds;
                default:
                    switch (tier)
                    {
                        case CampaignAircraftSendTier.HighManeuver:
                            return true;
                        case CampaignAircraftSendTier.Cruise:
                            return secondsSinceLastSend >= CruiseAircraftSendIntervalSeconds;
                        default:
                            return secondsSinceLastSend >= SteadyAircraftSendIntervalSeconds;
                    }
            }
        }
        /// <summary>
        /// Minimum seconds between engaged-aim sends. Broadcast passes run at
        /// >= 0.1 s spacing (frame-quantized), so a threshold of 1.5x the pass
        /// interval reliably selects every other pass: one skipped pass leaves
        /// ~0.2 s elapsed (>= 0.15) while consecutive passes leave ~0.1 s
        /// (&lt; 0.15). Effective rate ~5 Hz regardless of frame timing jitter.
        /// </summary>
        internal const float EngagedAimSendIntervalSeconds = 0.15f;

        /// <summary>Stationary/idle vehicles resend at this interval instead of
        /// 10 Hz. The client-side despawn timeout (5 s) must comfortably exceed
        /// this so a quiet-but-alive vehicle is never reaped as stale.</summary>
        internal const float IdleKeepaliveSeconds = 1.0f;

        /// <summary>
        /// Classify a live host vehicle into a send tier. Any immediate change
        /// (hull movement/rotation past the idle thresholds, a flags-byte
        /// transition such as fire starting or stopping, or sustained gunfire)
        /// keeps the full broadcast rate; an engaged-but-quiet turret drops to
        /// the ~5 Hz aim tier; everything else idles at the keepalive rate.
        /// </summary>
        internal static CampaignVehicleSendTier ClassifyVehicleSendTier(
            bool moved,
            bool rotated,
            bool flagsChanged,
            bool firing,
            bool turretEngaged)
        {
            if (moved || rotated || flagsChanged || firing)
                return CampaignVehicleSendTier.Immediate;
            return turretEngaged
                ? CampaignVehicleSendTier.EngagedAim
                : CampaignVehicleSendTier.IdleKeepalive;
        }

        /// <summary>Whether a state packet should be sent this broadcast pass,
        /// given the tier and the seconds elapsed since the last send.</summary>
        internal static bool ShouldSendVehicleState(
            CampaignVehicleSendTier tier, float secondsSinceLastSend)
        {
            switch (tier)
            {
                case CampaignVehicleSendTier.Immediate:
                    return true;
                case CampaignVehicleSendTier.EngagedAim:
                    return secondsSinceLastSend >= EngagedAimSendIntervalSeconds;
                default:
                    return secondsSinceLastSend >= IdleKeepaliveSeconds;
            }
        }

        /// <summary>Distance-aware vehicle cadence for unified world-owned replicas
        /// (canonical records own lifetime, so truly unchanged idle vehicles can use
        /// relaxed keepalives while firing/flag/turret transitions always send immediately).</summary>
        internal static bool ShouldSendVehicleState(
            CampaignVehicleSendTier tier,
            float secondsSinceLastSend,
            CampaignInterestBand band,
            bool urgentTransition)
        {
            if (urgentTransition) return true;
            switch (band)
            {
                case CampaignInterestBand.Mid:
                    return tier == CampaignVehicleSendTier.Immediate
                        ? secondsSinceLastSend >= MidImmediateVehicleSeconds
                        : tier == CampaignVehicleSendTier.EngagedAim
                            ? secondsSinceLastSend >= MidEngagedVehicleSeconds
                            : secondsSinceLastSend >= MidIdleVehicleSeconds;
                case CampaignInterestBand.Far:
                    return tier == CampaignVehicleSendTier.Immediate
                        ? secondsSinceLastSend >= FarImmediateVehicleSeconds
                        : tier == CampaignVehicleSendTier.EngagedAim
                            ? secondsSinceLastSend >= FarEngagedVehicleSeconds
                            : secondsSinceLastSend >= FarIdleVehicleSeconds;
                default:
                    return tier == CampaignVehicleSendTier.Immediate
                        ? true
                        : tier == CampaignVehicleSendTier.EngagedAim
                            ? secondsSinceLastSend >= EngagedAimSendIntervalSeconds
                            : secondsSinceLastSend >= NearUnifiedIdleVehicleSeconds;
            }
        }
    }
}
