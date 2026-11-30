using System;
using System.Collections.Generic;
using UnityEngine;
using Falcon.Targeting;
using Falcon.UniversalAircraft;
using TCAMultiplayer.Core;
using TCAMultiplayer.Game;
using TCAMultiplayer.Protocol;
using TCAMultiplayer.Sync;

namespace TCAMultiplayer.Combat
{
    /// <summary>
    /// Synchronizes radar lock/unlock between peers. Remote radars are added to
    /// Radar.ActiveRadars so ThreatWarning automatically triggers RWR on victims.
    /// </summary>
    public class RadarSyncSystem : IDisposable
    {
        private const string Tag = "RADAR-SYNC";
        private const float RadarCheckInterval = 0.1f;
        // Forced-threat maintenance is a keep-alive (HashSet adds are idempotent),
        // so ~6.7 Hz is plenty — running it per frame was pure wasted CPU.
        private const float ForcedThreatMaintainInterval = 0.15f;

        private readonly GameSession _session;
        private readonly ConnectionManager _connection;
        private readonly PacketRouter _router;
        private readonly RemoteAircraftManager _remoteManager;
        private readonly CampaignEntityStateManager _campaignEntities;
        private readonly Func<UniAircraft> _localAircraftProvider;

        private readonly Dictionary<ulong, Radar> _remoteRadars = new Dictionary<ulong, Radar>();
        private readonly Dictionary<ulong, RadarLockPacket> _pendingLocks = new Dictionary<ulong, RadarLockPacket>();
        // Pending locks retry while the peer has no aircraft (dead / on the
        // briefing map). Retrying every FRAME hammered SetupRemoteRadar and
        // wrote a warning line per frame — a measurable FPS hit on clients.
        private float _nextPendingLockRetryTime;
        private float _nextForcedThreatMaintainTime;
        // Missing-aircraft warning gate. Dead/awaiting-respawn peers are routine
        // and never warn; an ALIVE peer with no clone gets a grace period (spawn
        // packets in flight), then a warning repeated at a long throttle.
        internal const float NoAircraftWarnGraceSeconds = 5f;
        internal const float NoAircraftWarnRepeatSeconds = 30f;
        private struct NoAircraftWarnState
        {
            public float FirstMissingTime;
            public float LastWarnTime; // 0 = never warned yet
        }
        private readonly Dictionary<ulong, NoAircraftWarnState> _noAircraftWarnState
            = new Dictionary<ulong, NoAircraftWarnState>();
        // Fallback-radar warning gate. FindLocalRadar's ActiveRadars fallback is
        // routine for brief windows (spawn ordering); only a PERSISTENT fallback
        // warns, after a grace period and then at a long repeat throttle.
        internal const float FallbackRadarWarnGraceSeconds = 5f;
        internal const float FallbackRadarWarnRepeatSeconds = 30f;
        private float _fallbackRadarWarnFirstTime; // 0 = not currently in fallback
        private float _fallbackRadarWarnLastTime;  // 0 = never warned this stretch
        private readonly Dictionary<ulong, Target> _forcedLocalThreatTargets = new Dictionary<ulong, Target>();
        // Scratch buffer for iterating dictionary keys while mutating the dictionary.
        // Reused each pass (cleared first) to avoid a per-pass List allocation.
        // Safe to share: ApplyPendingLocks, MaintainForcedLocalThreats and
        // HandlePeerDeath run sequentially on the main thread and never nest.
        private readonly List<ulong> _scratchLockerIds = new List<ulong>();

        private Target _lastLockedTarget;
        private uint _lockSequence;
        // Each lock is scoped to the locker's current world aircraft stream.
        private Func<ulong, uint?> _aircraftInputStream;
        internal void UseWorldAuthority(Func<ulong, uint?> aircraftInputStream)
            => _aircraftInputStream = aircraftInputStream ?? throw new ArgumentNullException(nameof(aircraftInputStream));
        private readonly Dictionary<ulong, (WorldScope Scope, uint Life, uint Stream, uint Sequence)> _lockVersions
            = new Dictionary<ulong, (WorldScope, uint, uint, uint)>();
        private WorldScope _localLockScope;
        private uint _localLockLife, _localLockStream;
        private bool _hasLocalLockStream;
        private ulong _lastLockedPeerId;
        private bool _lastRadarActive;
        private Radar _localRadar;
        private float _nextCheckTime;
        private bool _disposed;

        // ── Per-frame lookup caches (perf) ───────────────────────────
        // FindLocalPlayerAircraft / IsRemoteCloneTarget / per-peer Target lookups
        // are called many times per frame from the Update path, forced-threat
        // maintenance and lock handling. Each uncached call walks component
        // hierarchies (GetComponentInParent/Children) and, worst case, scans the
        // whole scene with FindObjectsByType. All results are memoized for the
        // CURRENT frame only (stamped with Time.frameCount) so nothing can go
        // stale across frames — the same single-frame pattern used by
        // CampaignEntityStateManager and RemoteAircraftController.
        private int _localAircraftCacheFrame = -1;
        private UniAircraft _cachedLocalAircraft;
        // Negative-result cooldown for the expensive FindObjectsByType fallback:
        // while the local player has no aircraft (dead / briefing map), the cheap
        // provider / UniAircraft.Player paths fail every frame and the fallback
        // scene scan would otherwise run on every radar pass.
        internal const float FallbackScanCooldownSeconds = 0.5f;
        private float _nextFallbackScanTime;
        private int _cloneTargetCacheFrame = -1;
        private readonly Dictionary<Target, bool> _cloneTargetCache = new Dictionary<Target, bool>();
        private int _peerTargetCacheFrame = -1;
        private readonly Dictionary<ulong, Target> _peerTargetCache = new Dictionary<ulong, Target>();

        public RadarSyncSystem(
            GameSession session,
            ConnectionManager connection,
            PacketRouter router,
            RemoteAircraftManager remoteManager,
            Func<UniAircraft> localAircraftProvider = null,
            CampaignEntityStateManager campaignEntities = null)
        {
            _session = session ?? throw new ArgumentNullException(nameof(session));
            _connection = connection ?? throw new ArgumentNullException(nameof(connection));
            _router = router ?? throw new ArgumentNullException(nameof(router));
            _remoteManager = remoteManager ?? throw new ArgumentNullException(nameof(remoteManager));
            _localAircraftProvider = localAircraftProvider;
            _campaignEntities = campaignEntities;

            _router.Register(PacketType.RadarLock, HandleRadarLockRaw);
            Log.Info(Tag, "Initialized");
        }

        /// <summary>Poll local radar for state changes. Call each frame.</summary>
        public void Update()
        {
            if (_disposed) return;
            ApplyPendingLocks();
            MaintainForcedLocalThreats();
            if (Time.time < _nextCheckTime) return;
            _nextCheckTime = Time.time + RadarCheckInterval;

            // Re-resolve the local radar EVERY check. Caching it until the reference
            // "dies" is unsafe: a destroyed plane's Radar object never throws, so after
            // a death + respawn the cached reference silently points at the dead plane's
            // radar forever — and new locks are never detected or synced. (Same stale-
            // reference-after-respawn pattern that froze gear sync.)
            var currentRadar = FindLocalRadar();
            if (!ReferenceEquals(_localRadar, currentRadar))
            {
                // Local radar disappeared while a lock was held (death/despawn):
                // tell peers to drop our lock instead of leaving it orphaned on
                // their RWR until our next respawn.
                if (currentRadar == null && _localRadar != null && _lastLockedTarget != null)
                {
                    SendRadarLockPacket(0, false);
                    Log.Info(Tag, "Local radar lost while locked — sent unlock");
                }

                _localRadar = currentRadar;
                _lastLockedTarget = null;
                _lastLockedPeerId = 0;
                if (_localRadar == null) return;
                _lastRadarActive = _localRadar.IsActive;
                SendRadarLockPacket(0, false);
                Log.Info(Tag, "Local radar (re)acquired — monitoring for locks");
            }
            if (_localRadar == null) return;

            // The host advances the existing aircraft stream only after verified
            // entry and a successfully published new pose. A lock may have changed
            // before that marker reached us, so republish even if its target stayed
            // unchanged. Merely resetting a receive counter on disconnect would
            // allow delayed reliable requests to revive the old stream's lock.
            if (!_session.IsHost && NeedsStreamPublication())
            {
                ulong target = _localRadar.IsActive ? ResolveNetworkTargetId(_localRadar.LockedTarget) : 0;
                SendRadarLockPacket(target, target != 0);
            }

            CheckRadarActiveState();
            if (!_lastRadarActive) return;
            CheckLockedTargetState();
        }

        private void CheckRadarActiveState()
        {
            bool currentActive = _localRadar.IsActive;
            if (currentActive == _lastRadarActive) return;

            _lastRadarActive = currentActive;
            if (!currentActive && _lastLockedTarget != null)
            {
                _lastLockedTarget = null;
                Log.Info(Tag, "Radar deactivated, sent unlock");
            }
            ulong target = currentActive ? ResolveNetworkTargetId(_localRadar.LockedTarget) : 0;
            SendRadarLockPacket(target, target != 0);
        }

        private void CheckLockedTargetState()
        {
            Target currentTarget = _localRadar.LockedTarget;
            if (ReferenceEquals(currentTarget, _lastLockedTarget)) return;

            ulong targetPeerId = ResolveNetworkTargetId(currentTarget);
            if (currentTarget != null)
            {
                if (targetPeerId != 0)
                {
                    SendRadarLockPacket(targetPeerId, true);
                    Log.Info(Tag, $"{FormatTargetLock(targetPeerId)} locked - lock packet sent");
                }
                else
                {
                    if (_lastLockedPeerId != 0)
                    {
                        SendRadarLockPacket(0, false);
                        Log.Info(Tag, "Lock moved off peer, sent unlock");
                    }
                    // Always log non-peer locks: if a player locks another player and THIS
                    // line appears instead of "Locked peer", peer resolution is the bug.
                    Log.Info(Tag, $"Local radar locked non-network target '{currentTarget.name}' (not synced)");
                }
            }
            else if (_lastLockedTarget != null)
            {
                SendRadarLockPacket(0, false);
                Log.Info(Tag, "Lock released, sent unlock");
            }

            _lastLockedTarget = currentTarget;
            _lastLockedPeerId = targetPeerId;
        }

        // ── Outbound: send radar lock/unlock to all peers ────────────

        private void SendRadarLockPacket(ulong targetId, bool isLocked)
        {
            if (!TryCreateRadarLockPacket(targetId, isLocked, _localRadar?.IsActive == true, out var packet)) return;
            var payload = PacketSerializer.SerializeRadarLock(packet);
            var frame = PacketSerializer.Serialize(PacketType.RadarLock, payload);
            _connection.BroadcastReliable(frame);
        }

        private bool NeedsStreamPublication()
        {
            uint? stream = _aircraftInputStream?.Invoke(_session.LocalPeerId);
            return stream.HasValue && (!_hasLocalLockStream || _localLockStream != stream.Value
                || _localLockLife != _session.GetLocalPlayer()?.LifeId
                || !_localLockScope.Equals(new WorldScope(_session.SessionId, _session.MatchId)));
        }

        internal bool TryCreateRadarLockPacket(ulong targetId, bool isLocked, bool radarActive, out RadarLockPacket packet)
        {
            packet = default;
            if (_disposed || _session.IsHost || _session.RestoreAircraftOnJoin) return false;
            var local = _session.GetLocalPlayer();
            if (_session.SessionId == 0 || _session.MatchId == 0 || local == null || local.LifeId == 0) return false;
            uint? stream = _aircraftInputStream?.Invoke(_session.LocalPeerId);
            if (!stream.HasValue) return false;
            var scope = new WorldScope(_session.SessionId, _session.MatchId);
            if (!_hasLocalLockStream || !_localLockScope.Equals(scope) || _localLockLife != local.LifeId
                || _localLockStream != stream.Value)
            {
                _lockSequence = 0;
                _localLockScope = scope; _localLockLife = local.LifeId; _localLockStream = stream.Value;
                _hasLocalLockStream = true;
            }
            if (++_lockSequence == 0) _lockSequence = 1;
            packet = new RadarLockPacket
            {
                SessionId = _session.SessionId, MatchId = _session.MatchId, LifeId = local.LifeId,
                TargetLifeId = _session.GetPlayer(targetId)?.LifeId ?? 0, Sequence = _lockSequence,
                AircraftStream = stream.Value, RadarActive = local.IsAlive && radarActive,
                LockerId = _session.LocalPeerId,
                TargetId = targetId,
                IsLocked = isLocked,
                LockType = 0 // radar
            };

            return true;
        }

        // ── Inbound: handle radar lock/unlock from remote peers ──────

        private void HandleRadarLockRaw(ulong fromPeerId, byte[] data)
        {
            // Only the host admits lock intent; clients receive radar state through world records.
            if (_disposed || !_session.IsHost) return;

            var (_, payload) = PacketSerializer.Deserialize(data);
            if (payload == null)
            {
                Log.Warning(Tag, $"Null RadarLock payload from peer {fromPeerId}");
                return;
            }

            var packet = PacketSerializer.DeserializeRadarLock(payload);
            if (TryAcceptRadarLock(fromPeerId, packet)) HandleRadarLockPacket(packet);
        }

        internal bool TryAcceptRadarLock(ulong fromPeerId, RadarLockPacket packet)
        {
            if (_disposed || !_session.IsHost || !IsCurrentLock(packet)) return false;
            if (_session.IsHost && fromPeerId != _session.LocalPeerId && packet.LockerId != fromPeerId)
            {
                Log.Warning(Tag, $"Rejected RadarLock from peer {fromPeerId} for locker {packet.LockerId}");
                return false;
            }
            var scope = new WorldScope(packet.SessionId, packet.MatchId);
            if (_lockVersions.TryGetValue(packet.LockerId, out var last) && last.Scope.Equals(scope)
                && last.Life == packet.LifeId && last.Stream == packet.AircraftStream
                && !ReplicatedWorld.Newer(packet.Sequence, last.Sequence)) return false;
            _lockVersions[packet.LockerId] = (scope, packet.LifeId, packet.AircraftStream, packet.Sequence);
            // A newly admitted intent supersedes queued work even when it can
            // apply immediately. Otherwise an older missing target can win later.
            _pendingLocks.Remove(packet.LockerId);
            return true;
        }

        private bool IsCurrentLock(RadarLockPacket packet)
        {
            var owner = _session.GetPlayer(packet.LockerId);
            if (packet.SessionId == 0 || packet.SessionId != _session.SessionId
                || packet.MatchId == 0 || packet.MatchId != _session.MatchId || packet.Sequence == 0 || packet.LifeId == 0
                || owner == null || packet.LifeId != owner.LifeId || !owner.IsConnected || owner.IsJoiningMission
                || !owner.IsAlive || owner.IsAwaitingRespawn
                || (packet.IsLocked && packet.TargetLifeId != (_session.GetPlayer(packet.TargetId)?.LifeId ?? 0))) return false;
            uint? stream = _aircraftInputStream?.Invoke(packet.LockerId);
            return stream.HasValue && packet.AircraftStream == stream.Value;
        }

        // Only the caller's scoped local reconstruction proof invokes this.
        // Ordinary owner polling must never replay canonical radar intent over
        // the pilot's current controls. Resolve the provider again: reconstruction
        // can replace the aircraft after this frame's lookup was already cached.
        internal bool RestoreLocalWorldRadar(Target target, bool active)
        {
            if (_disposed) return false;
            var aircraft = _localAircraftProvider?.Invoke();
            if (aircraft == null || !aircraft.IsInitialized || aircraft.Target == null) return false;
            var radar = aircraft.Radar;
            // The supported native UniAircraft always constructs Radar, including
            // for default RadarData; there is no verified no-radar Data flag.
            // Missing Radar therefore cannot prove even an inactive/no-lock state.
            if (radar == null || !ReferenceEquals(radar.OwnTarget, aircraft.Target)) return false;

            if (radar.IsActive != active) radar.SetActive(active);
            int registrations = Radar.ActiveRadars.FindAll(r => ReferenceEquals(r, radar)).Count;
            if (registrations != (active ? 1 : 0))
            {
                Radar.ActiveRadars.RemoveAll(r => ReferenceEquals(r, radar));
                if (active) Radar.ActiveRadars.Add(radar);
            }
            if (target == null)
            {
                if (!ReferenceEquals(radar.LockedTarget, null)) radar.UnlockTarget();
            }
            else
            {
                // Preserve a matching native lock's time. A replacement Radar
                // legitimately reacquires; no time is copied across lives/epochs
                // or targets, and no second authority ledger is introduced.
                if (!ApplyRemoteLock(radar, target)) return false;
                if (!Radar.RadarLocked.TryGetValue(target, out var locked))
                    Radar.RadarLocked[target] = locked = new HashSet<Radar>();
                locked.Add(radar);
            }
            if (!ReferenceEquals(_localAircraftProvider?.Invoke(), aircraft)
                || !ReferenceEquals(aircraft.Radar, radar)
                || !NativeRadarMatches(radar, aircraft.Target, target, active)) return false;

            _cachedLocalAircraft = aircraft;
            _localAircraftCacheFrame = Time.frameCount;
            _peerTargetCache.Clear();
            _peerTargetCacheFrame = -1;
            _localRadar = radar;
            _lastLockedTarget = target;
            _lastLockedPeerId = ResolveNetworkTargetId(target);
            _lastRadarActive = active;
            ResetFallbackRadarWarnState();
            // Do not stamp _localLockScope/Life/Stream here. Reconnect still has
            // to publish the restored state in its newly admitted input stream.
            return true;
        }

        internal bool ApplyWorldRadar(ulong peer, Target target, bool active)
        {
            if (_disposed || peer == _session.LocalPeerId) return false;
            if (!TryGetRemoteRadar(peer, out var radar)) radar = SetupRemoteRadar(peer, active);
            if (radar == null) return false;
            if (radar.IsActive != active) radar.SetActive(active);
            // Registration can drift independently of IsActive. Mutate only this
            // radar's membership; repeated checks never reactivate healthy radars.
            int registrations = Radar.ActiveRadars.FindAll(r => ReferenceEquals(r, radar)).Count;
            if (registrations != (active ? 1 : 0))
            {
                Radar.ActiveRadars.RemoveAll(r => ReferenceEquals(r, radar));
                if (active) Radar.ActiveRadars.Add(radar);
            }
            if (target == null)
            {
                if (!ReferenceEquals(radar.LockedTarget, null)) radar.UnlockTarget();
                if (_forcedLocalThreatTargets.ContainsKey(peer)) ClearForcedLocalThreat(peer, radar, refreshThreatWarning: true);
            }
            else
            {
                if (!IsLocalTarget(target) || !active) ClearForcedLocalThreat(peer, radar, refreshThreatWarning: false);
                if (!ApplyRemoteLock(radar, target)) return false;
                // Repair the managed registration without LockTarget: its native
                // implementation resets lastLockTime even for the same target.
                if (!Radar.RadarLocked.TryGetValue(target, out var locked))
                    Radar.RadarLocked[target] = locked = new HashSet<Radar>();
                locked.Add(radar);
                if (active && IsLocalTarget(target))
                {
                    _forcedLocalThreatTargets[peer] = target;
                    EnsureLocalThreatState(radar, target);
                }
            }
            return WorldRadarMatches(peer, radar, target, active);
        }

        private bool WorldRadarMatches(ulong peer, Radar radar, Target target, bool active)
        {
            if (!IsRemoteRadarCurrent(peer, radar) || !NativeRadarMatches(radar, GetPeerTarget(peer), target, active)) return false;
            if (target == null) return !_forcedLocalThreatTargets.ContainsKey(peer);
            if (!active || !IsLocalTarget(target)) return !_forcedLocalThreatTargets.ContainsKey(peer);
            var warning = FindLocalPlayerAircraft()?.ThreatWarning;
            return radar.DetectedTargets.Contains(target) && Radar.RadarTracking.TryGetValue(target, out var tracking)
                && tracking.Contains(radar) && (warning == null || (warning.IsActive && warning.Threats.Contains(radar)
                    && warning.OwnRadar != null && ReferenceEquals(warning.OwnRadar.OwnTarget, target)));
        }

        internal static bool NativeRadarMatches(Radar radar, Target owner, Target target, bool active)
            => radar != null && owner != null && ReferenceEquals(radar.OwnTarget, owner) && radar.IsActive == active
                && ReferenceEquals(radar.LockedTarget, target)
                && Radar.ActiveRadars.FindAll(r => ReferenceEquals(r, radar)).Count == (active ? 1 : 0)
                && (target == null || (Radar.RadarLocked.TryGetValue(target, out var locked) && locked.Contains(radar)));

        internal bool IsLatestAcceptedLock(RadarLockPacket packet)
        {
            return IsCurrentLock(packet) && _lockVersions.TryGetValue(packet.LockerId, out var latest)
                && latest.Scope.Equals(new WorldScope(packet.SessionId, packet.MatchId))
                && latest.Life == packet.LifeId && latest.Stream == packet.AircraftStream
                && latest.Sequence == packet.Sequence;
        }

        private void HandleRadarLockPacket(RadarLockPacket packet)
        {
            // Unlock packets must clear any queued lock for this locker BEFORE
            // any early return below: if the peer's radar can't be set up right
            // now (dead / no aircraft), returning early would leave the stale
            // pending lock behind — and ApplyPendingLocks would resurrect it
            // after the unlock was already received.
            if (!IsLatestAcceptedLock(packet)) return;
            _pendingLocks.Remove(packet.LockerId);

            if (!TryGetRemoteRadar(packet.LockerId, out var remoteRadar))
            {
                remoteRadar = SetupRemoteRadar(packet.LockerId);
                if (remoteRadar == null)
                {
                    if (packet.IsLocked)
                        _pendingLocks[packet.LockerId] = packet;
                    Log.Debug(Tag, $"Cannot setup radar for peer {packet.LockerId}, queued={packet.IsLocked}");
                    return;
                }
            }

            if (packet.IsLocked)
            {
                if (remoteRadar.IsActive != packet.RadarActive) remoteRadar.SetActive(packet.RadarActive);
                Target lockTarget = ResolveTarget(packet.TargetId);
                if (lockTarget != null)
                {
                    // checkAgainstRadar=false: skip range/cone checks
                    // Sets LockedTarget. The local TWD is updated below when
                    // this lock targets the player.
                    if (!IsLocalTarget(lockTarget))
                        ClearForcedLocalThreat(packet.LockerId, remoteRadar, refreshThreatWarning: false);

                    if (!ApplyRemoteLock(remoteRadar, lockTarget)) { _pendingLocks[packet.LockerId] = packet; return; }
                    if (packet.RadarActive) ForceLocalThreatIfNeeded(packet.LockerId, remoteRadar, lockTarget);
                    Log.Info(Tag, $"Peer {packet.LockerId} locked target {packet.TargetId}");
                }
                else
                {
                    if (packet.TargetId != _session.LocalPeerId)
                        ClearForcedLocalThreat(packet.LockerId, remoteRadar, refreshThreatWarning: true);

                    _pendingLocks[packet.LockerId] = packet;
                    Log.Debug(Tag, $"Cannot resolve target {packet.TargetId} for lock from peer {packet.LockerId}, queued");
                }
            }
            else
            {
                if (remoteRadar.IsActive != packet.RadarActive) remoteRadar.SetActive(packet.RadarActive);
                // Pending lock already removed above, before the setup attempt.
                remoteRadar.UnlockTarget();
                ClearForcedLocalThreat(packet.LockerId, remoteRadar, refreshThreatWarning: false);
                RefreshLocalThreatWarning();
                Log.Info(Tag, $"Peer {packet.LockerId} unlocked");
            }
        }

        private void ApplyPendingLocks()
        {
            if (_pendingLocks.Count == 0) return;
            if (Time.time < _nextPendingLockRetryTime) return;
            _nextPendingLockRetryTime = Time.time + 0.5f;

            _scratchLockerIds.Clear();
            _scratchLockerIds.AddRange(_pendingLocks.Keys);
            foreach (var lockerId in _scratchLockerIds)
            {
                if (!_pendingLocks.TryGetValue(lockerId, out var packet)) continue;
                if (!IsLatestAcceptedLock(packet)) { _pendingLocks.Remove(lockerId); continue; }
                if (!packet.IsLocked)
                {
                    _pendingLocks.Remove(lockerId);
                    continue;
                }

                if (!TryGetRemoteRadar(packet.LockerId, out var remoteRadar))
                {
                    remoteRadar = SetupRemoteRadar(packet.LockerId);
                    if (remoteRadar == null) continue;
                }

                var target = ResolveTarget(packet.TargetId);
                if (target == null) continue;

                if (!IsLocalTarget(target))
                    ClearForcedLocalThreat(packet.LockerId, remoteRadar, refreshThreatWarning: false);

                if (remoteRadar.IsActive != packet.RadarActive) remoteRadar.SetActive(packet.RadarActive);
                if (!ApplyRemoteLock(remoteRadar, target)) continue;
                if (packet.RadarActive) ForceLocalThreatIfNeeded(packet.LockerId, remoteRadar, target);
                _pendingLocks.Remove(lockerId);
                Log.Info(Tag, $"Applied queued lock: peer {packet.LockerId} -> {packet.TargetId}");
            }
        }

        private static bool ApplyRemoteLock(Radar radar, Target target)
        {
            if (radar == null || target == null)
                return false;

            if (ReferenceEquals(radar.LockedTarget, target)) return true;
            radar.UnlockTarget();
            return radar.LockTarget(target, false) && ReferenceEquals(radar.LockedTarget, target);
        }

        // ── Remote radar lifecycle ───────────────────────────────────

        /// <summary>
        /// Resolve and activate the native Radar for a remote peer's aircraft.
        /// Adds to Radar.ActiveRadars so ThreatWarning can detect its locks.
        /// </summary>
        private Radar SetupRemoteRadar(ulong peerId, bool active = true)
        {
            var remoteAircraft = _remoteManager.GetAircraft(peerId);
            if (remoteAircraft == null)
            {
                NoteMissingAircraft(peerId);
                return null;
            }
            _noAircraftWarnState.Remove(peerId);

            try
            {
                var target = remoteAircraft.GetComponentInChildren<Target>();
                if (target == null)
                {
                    Log.Warning(Tag, $"No Target component on aircraft for peer {peerId}");
                    return null;
                }

                // Refresh the per-frame memo: the clone may have spawned in this
                // same frame AFTER a null was memoized for this peer.
                if (_peerTargetCacheFrame == Time.frameCount)
                    _peerTargetCache[peerId] = target;

                var radar = remoteAircraft.Radar;
                // A detached fallback Radar is not the aircraft's native Radar:
                // host capture would still see null and overwrite a saved lock.
                // Wait for the exact native instance/owner binding to initialize.
                if (radar == null || !ReferenceEquals(radar.OwnTarget, target)) return null;

                // Native aircraft spawns already activate their Radar. Calling SetActive(true)
                // on an active Radar adds duplicates to Radar.ActiveRadars, so only activate
                // when the native lifecycle has not already done it.
                if (radar.IsActive != active)
                    radar.SetActive(active);

                _remoteRadars[peerId] = radar;
                Log.Info(Tag, $"Using native remote radar for peer {peerId}");
                return radar;
            }
            catch (Exception ex)
            {
                Log.Error(Tag, $"Failed to create radar for peer {peerId}: {ex.Message}");
                return null;
            }
        }

        /// <summary>
        /// Rate-gates the "no aircraft for peer" warning while a remote radar
        /// cannot be created. Dead / awaiting-respawn / not-yet-spawned peers are
        /// a routine part of the death→respawn window and never warn; an alive
        /// peer with a missing clone warns only after a grace period and then
        /// repeats at a long throttle.
        /// </summary>
        private void NoteMissingAircraft(ulong peerId)
        {
            var player = _session.GetPlayer(peerId);
            bool expectedMissing = player == null
                || !player.IsAlive
                || player.IsAwaitingRespawn
                || player.LifeId == 0;
            if (expectedMissing)
            {
                // Reset the gate so the grace period restarts on the next life.
                _noAircraftWarnState.Remove(peerId);
                if (Log.DebugEnabled)
                    Log.Debug(Tag, $"No aircraft for peer {peerId} (dead/awaiting respawn) — radar setup deferred");
                return;
            }

            if (!_noAircraftWarnState.TryGetValue(peerId, out var warn))
            {
                _noAircraftWarnState[peerId] = new NoAircraftWarnState { FirstMissingTime = Time.time };
                return;
            }

            if (!ShouldWarnMissingAircraft(Time.time, warn.FirstMissingTime, warn.LastWarnTime))
                return;

            warn.LastWarnTime = Time.time;
            _noAircraftWarnState[peerId] = warn;
            Log.Warning(Tag, $"No aircraft for peer {peerId} after " +
                $"{Time.time - warn.FirstMissingTime:F0}s while marked alive — cannot create remote radar");
        }

        /// <summary>
        /// Pure warn gate: warn once after the grace period elapses, then repeat
        /// at the long throttle interval. Extracted for unit testing.
        /// </summary>
        internal static bool ShouldWarnMissingAircraft(float now, float firstMissingTime, float lastWarnTime)
        {
            return ShouldWarnAfterGrace(now, firstMissingTime, lastWarnTime,
                NoAircraftWarnGraceSeconds, NoAircraftWarnRepeatSeconds);
        }

        /// <summary>
        /// Generic pure warn gate shared by the "no aircraft" and "fallback radar"
        /// warnings: stay quiet during the grace period after the condition first
        /// appears, warn once, then repeat only at the throttle interval.
        /// lastWarnTime &lt;= 0 means "never warned yet". Extracted for unit testing.
        /// </summary>
        internal static bool ShouldWarnAfterGrace(
            float now, float firstTime, float lastWarnTime,
            float graceSeconds, float repeatSeconds)
        {
            if (now - firstTime < graceSeconds)
                return false;
            return lastWarnTime <= 0f || now - lastWarnTime >= repeatSeconds;
        }

        /// <summary>
        /// Purge per-peer lock state when a peer's aircraft life ends (death,
        /// end-sortie) or an old clone is replaced on respawn. Unlike the
        /// disconnect path this runs many times per session, and it must work
        /// even when <see cref="_remoteRadars"/> has no entry — stale pending
        /// locks and warn-throttle state are cleared unconditionally so they
        /// can't outlive the life they belonged to.
        /// </summary>
        public void HandlePeerDeath(ulong peerId)
        {
            if (_disposed) return;

            InvalidateLookupCaches(peerId);
            bool hadPending = _pendingLocks.Remove(peerId);
            // Also drop pending locks TARGETING the dead peer: their target
            // resolution will fail forever this life, and after a respawn they
            // would apply a lock the locker never re-sent for the new clone.
            int droppedTargeting = RemovePendingLocksTargeting(_pendingLocks, peerId, _scratchLockerIds);
            _noAircraftWarnState.Remove(peerId);

            if (_remoteRadars.TryGetValue(peerId, out var radar))
            {
                // Drops the lock, clears any forced local threat, deactivates the
                // radar and refreshes the local RWR.
                DeactivateRemoteRadar(peerId, radar);
                _remoteRadars.Remove(peerId);
                Log.Info(Tag, $"Cleared remote radar for peer {peerId} (death/respawn)");
            }
            else if (_forcedLocalThreatTargets.ContainsKey(peerId))
            {
                ClearForcedLocalThreat(peerId, refreshThreatWarning: true);
            }

            if (hadPending && Log.DebugEnabled)
                Log.Debug(Tag, $"Dropped stale pending lock from peer {peerId} (death/respawn)");
            if (droppedTargeting > 0 && Log.DebugEnabled)
                Log.Debug(Tag, $"Dropped {droppedTargeting} stale pending lock(s) targeting peer {peerId} (death/respawn)");
        }

        /// <summary>
        /// Pure helper: removes every pending lock whose TargetId is the given
        /// (dead) peer and returns how many were removed. Locks keyed by the
        /// peer itself (locks it OWNS) are the caller's responsibility. The
        /// scratch list is cleared and reused to avoid a per-call allocation;
        /// callers must not pass a list that is being iterated. Extracted
        /// static for unit testing.
        /// </summary>
        internal static int RemovePendingLocksTargeting(
            Dictionary<ulong, RadarLockPacket> pendingLocks,
            ulong targetPeerId,
            List<ulong> scratchKeys)
        {
            if (pendingLocks.Count == 0)
                return 0;

            scratchKeys.Clear();
            foreach (var kvp in pendingLocks)
            {
                if (kvp.Value.TargetId == targetPeerId)
                    scratchKeys.Add(kvp.Key);
            }

            for (int i = 0; i < scratchKeys.Count; i++)
                pendingLocks.Remove(scratchKeys[i]);

            int removed = scratchKeys.Count;
            scratchKeys.Clear();
            return removed;
        }

        /// <summary>
        /// Deactivate and remove a remote peer's radar.
        /// Call on peer disconnect or aircraft destruction.
        /// </summary>
        public void CleanupPeerRadar(ulong peerId)
        {
            // Purge queued/warn state even when no radar entry exists: a peer can
            // disconnect while dead (no radar yet) but still have a stale pending
            // lock or warn-throttle entry queued against it.
            InvalidateLookupCaches(peerId);
            _pendingLocks.Remove(peerId);
            _noAircraftWarnState.Remove(peerId);
            // Keep the receive barrier. Only a different canonical aircraft stream
            // may restart its sequence, after the host's verified entry seam.

            if (!_remoteRadars.TryGetValue(peerId, out var radar))
            {
                if (_forcedLocalThreatTargets.ContainsKey(peerId))
                    ClearForcedLocalThreat(peerId, refreshThreatWarning: true);
                return;
            }

            try
            {
                radar.UnlockTarget();
                ClearForcedLocalThreat(peerId, radar, refreshThreatWarning: false);
                radar.SetActive(false);
                RefreshLocalThreatWarning();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Error deactivating radar for peer {peerId}: {ex.Message}");
            }

            _remoteRadars.Remove(peerId);
            Log.Info(Tag, $"Cleaned up radar for peer {peerId}");
        }


        /// <summary>Find local player's radar.</summary>
        private Radar FindLocalRadar()
        {
            // The player's radar is directly available on their aircraft — use it.
            // NEVER rely on scanning Radar.ActiveRadars for this: that static list
            // contains every radar in the scene (AI planes, SAM sites, clones) ordered
            // by spawn time, so "first non-clone radar" silently grabs a ground radar
            // on missions that have them — and then player locks are never detected.
            //
            // IMPORTANT: do NOT require OwnTarget != null here. During routine
            // no-lock flight the radar is still the correct object to monitor, and
            // gating on OwnTarget made every scan tick fall through to the fallback
            // path below — which warned on each pass (log spam at 10 Hz).
            var localAircraft = FindLocalPlayerAircraft();
            if (localAircraft != null && localAircraft.Radar != null
                && IsRadarAlive(localAircraft.Radar))
            {
                ResetFallbackRadarWarnState();
                return localAircraft.Radar;
            }

            // When SpawnManager owns the local aircraft, its absence (briefing,
            // death, repair) must not fall back to Radar.ActiveRadars and adopt
            // a campaign AI aircraft or SAM radar.
            if (_localAircraftProvider != null)
            {
                ResetFallbackRadarWarnState();
                return null;
            }

            // Fallback only when no local aircraft provider is wired.
            var activeRadars = Radar.ActiveRadars;
            if (activeRadars == null || activeRadars.Count == 0)
            {
                ResetFallbackRadarWarnState();
                return null;
            }

            for (int i = 0; i < activeRadars.Count; i++)
            {
                var radar = activeRadars[i];
                if (radar == null || !radar.IsActive) continue;
                if (IsRemoteRadar(radar)) continue;
                if (radar.OwnTarget != null && IsRemoteCloneTarget(radar.OwnTarget)) continue;
                NoteFallbackRadarUse();
                return radar;
            }

            ResetFallbackRadarWarnState();
            return null;
        }

        /// <summary>
        /// Rate-gates the "fallback ActiveRadars scan" warning. A brief window
        /// where the aircraft's own radar is unavailable (spawn ordering, scene
        /// transitions) is routine and stays quiet during the grace period; a
        /// PERSISTENT fallback (own radar truly missing) warns once and then
        /// repeats at a long throttle so the diagnostic isn't lost.
        /// </summary>
        private void NoteFallbackRadarUse()
        {
            float now = Time.time;
            if (_fallbackRadarWarnFirstTime <= 0f)
                _fallbackRadarWarnFirstTime = now;

            if (Log.DebugEnabled)
                Log.Debug(Tag, "Local radar resolved via fallback ActiveRadars scan");

            if (!ShouldWarnAfterGrace(now, _fallbackRadarWarnFirstTime, _fallbackRadarWarnLastTime,
                    FallbackRadarWarnGraceSeconds, FallbackRadarWarnRepeatSeconds))
                return;

            _fallbackRadarWarnLastTime = now;
            Log.Warning(Tag, "Using fallback ActiveRadars scan for local radar for " +
                $"{now - _fallbackRadarWarnFirstTime:F0}s — lock detection may be unreliable");
        }

        private void ResetFallbackRadarWarnState()
        {
            _fallbackRadarWarnFirstTime = 0f;
            _fallbackRadarWarnLastTime = 0f;
        }

        private bool IsRemoteRadar(Radar radar)
        {
            foreach (var remote in _remoteRadars.Values)
            {
                if (ReferenceEquals(radar, remote)) return true;
            }
            return false;
        }

        private bool TryGetRemoteRadar(ulong peerId, out Radar radar)
        {
            if (_remoteRadars.TryGetValue(peerId, out radar) && IsRemoteRadarCurrent(peerId, radar))
                return true;

            if (radar != null)
                DeactivateRemoteRadar(peerId, radar);

            _remoteRadars.Remove(peerId);
            radar = null;
            return false;
        }

        private bool IsRemoteRadarCurrent(ulong peerId, Radar radar)
        {
            if (!IsRadarAlive(radar))
                return false;
            var aircraft = _remoteManager.GetAircraft(peerId);
            if (aircraft == null)
                return false;

            var target = GetPeerTarget(peerId);
            return target != null && ReferenceEquals(radar, aircraft.Radar) && ReferenceEquals(radar.OwnTarget, target);
        }

        /// <summary>
        /// Per-frame memoized lookup of a remote peer's Target component.
        /// GetComponentInChildren walks the clone hierarchy, and forced-threat
        /// maintenance / lock resolution can hit the same peer several times per
        /// pass. Negative results are cached too (valid for this frame only).
        /// </summary>
        private Target GetPeerTarget(ulong peerId)
        {
            if (_peerTargetCacheFrame != Time.frameCount)
            {
                _peerTargetCacheFrame = Time.frameCount;
                _peerTargetCache.Clear();
            }

            if (_peerTargetCache.TryGetValue(peerId, out var cached))
            {
                // Unity fake-null guard for a component destroyed mid-frame.
                return cached != null ? cached : null;
            }

            var aircraft = _remoteManager.GetAircraft(peerId);
            var target = aircraft != null ? aircraft.GetComponentInChildren<Target>() : null;
            _peerTargetCache[peerId] = target;
            return target;
        }

        /// <summary>
        /// Drop memoized lookups after a peer/session lifecycle event (death,
        /// respawn clone swap, disconnect, dispose). The caches are single-frame
        /// anyway, but the same frame that processes a death can still run lock
        /// handling afterwards — it must not see the pre-death results.
        /// </summary>
        private void InvalidateLookupCaches(ulong peerId)
        {
            _peerTargetCache.Remove(peerId);
            // Clone membership changed, which also feeds local-aircraft selection.
            _cloneTargetCache.Clear();
            _cloneTargetCacheFrame = -1;
            _localAircraftCacheFrame = -1;
            _cachedLocalAircraft = null;
            // Allow an immediate fallback scan on the next lookup.
            _nextFallbackScanTime = 0f;
        }

        private void DeactivateRemoteRadar(ulong peerId, Radar radar)
        {
            try
            {
                radar.UnlockTarget();
                ClearForcedLocalThreat(peerId, radar, refreshThreatWarning: false);
                if (radar.IsActive)
                    radar.SetActive(false);
                RefreshLocalThreatWarning();
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"Error deactivating radar for peer {peerId}: {ex.Message}");
            }
        }

        private bool IsRemoteCloneTarget(Target target)
        {
            if (target == null) return false;

            if (_cloneTargetCacheFrame != Time.frameCount)
            {
                _cloneTargetCacheFrame = Time.frameCount;
                _cloneTargetCache.Clear();
            }
            if (_cloneTargetCache.TryGetValue(target, out bool isClone))
                return isClone;

            isClone = ComputeIsRemoteCloneTarget(target);
            _cloneTargetCache[target] = isClone;
            return isClone;
        }

        private bool ComputeIsRemoteCloneTarget(Target target)
        {
            var ownerAircraft = target.GetComponentInParent<UniAircraft>();
            foreach (var peerId in _remoteManager.GetAllPeerIds())
            {
                var aircraft = _remoteManager.GetAircraft(peerId);
                if (aircraft != null && ownerAircraft == aircraft) return true;
            }
            return false;
        }

        private void ForceLocalThreatIfNeeded(ulong lockerId, Radar radar, Target target)
        {
            if (!IsLocalTarget(target))
                return;

            _forcedLocalThreatTargets[lockerId] = target;
            RefreshLocalThreatWarning();
            EnsureLocalThreatState(radar, target);
            LogRwrState($"lock-applied by peer {lockerId}");
        }

        private void MaintainForcedLocalThreats()
        {
            if (_forcedLocalThreatTargets.Count == 0)
                return;

            if (Time.time < _nextForcedThreatMaintainTime)
                return;
            _nextForcedThreatMaintainTime = Time.time + ForcedThreatMaintainInterval;

            _scratchLockerIds.Clear();
            _scratchLockerIds.AddRange(_forcedLocalThreatTargets.Keys);
            foreach (var lockerId in _scratchLockerIds)
            {
                if (!_forcedLocalThreatTargets.TryGetValue(lockerId, out var target)
                    || !IsLocalTarget(target))
                {
                    ClearForcedLocalThreat(lockerId, refreshThreatWarning: true);
                    continue;
                }

                if (!TryGetRemoteRadar(lockerId, out var radar))
                {
                    ClearForcedLocalThreat(lockerId, refreshThreatWarning: true);
                    continue;
                }

                if (!radar.IsActive || !ReferenceEquals(radar.LockedTarget, target))
                {
                    ClearForcedLocalThreat(lockerId, radar, refreshThreatWarning: true);
                    continue;
                }

                EnsureLocalThreatState(radar, target);
            }
        }

        private void EnsureLocalThreatState(Radar radar, Target target)
        {
            if (radar == null || target == null)
                return;

            if (!radar.IsActive)
                radar.SetActive(true);

            AddForcedDetectedTarget(radar, target);

            var localAircraft = FindLocalPlayerAircraft();
            if (localAircraft?.ThreatWarning == null)
                return;

            if (localAircraft.Radar != null && ReferenceEquals(localAircraft.Radar.OwnTarget, target))
                localAircraft.ThreatWarning.OwnRadar = localAircraft.Radar;
            localAircraft.ThreatWarning.IsActive = true;
            localAircraft.ThreatWarning.Threats.Add(radar);

            // Periodic deep diagnostic while a forced threat is active — this is the
            // exact data the HUD warning depends on, so any break in the chain shows here.
            if (Time.time - _lastRwrDiagnosticTime > 5f)
            {
                _lastRwrDiagnosticTime = Time.time;
                LogRwrState("maintain");
            }
        }

        private float _lastRwrDiagnosticTime;

        /// <summary>
        /// Dumps the complete chain the HUD's RWR warning depends on:
        /// UniAircraft.Player identity, ThreatWarning contents, lock matches,
        /// and the native visibility check inputs.
        /// </summary>
        private void LogRwrState(string context)
        {
            try
            {
                var localAircraft = FindLocalPlayerAircraft();
                var hudAircraft = UniAircraft.Player;
                var sb = new System.Text.StringBuilder(512);
                sb.Append($"[RWR-DBG] {context}: ");

                if (localAircraft == null)
                {
                    Log.Info(Tag, sb.Append("no local aircraft").ToString());
                    return;
                }

                // The HUD reads UniAircraft.Player.ThreatWarning — if that's a different
                // aircraft than the one we populate, the warning can never show.
                sb.Append($"sameAircraftAsHud={ReferenceEquals(localAircraft, hudAircraft)} ");

                var tw = localAircraft.ThreatWarning;
                if (tw == null)
                {
                    Log.Info(Tag, sb.Append("ThreatWarning=NULL").ToString());
                    return;
                }

                var ownTarget = tw.OwnRadar != null ? tw.OwnRadar.OwnTarget : null;
                sb.Append($"twActive={tw.IsActive} threats={tw.Threats.Count} ")
                  .Append($"lockedThreats={tw.GetNumberOfLockedThreats()} ")
                  .Append($"ownTarget={(ownTarget != null ? ownTarget.name : "<null>")} ");

                foreach (var threat in tw.Threats)
                {
                    if (threat == null) { sb.Append("| <null radar> "); continue; }
                    string lockedName = threat.LockedTarget != null ? threat.LockedTarget.name : "<none>";
                    bool matchesOwn = ownTarget != null && ReferenceEquals(threat.LockedTarget, ownTarget);
                    string distance = "?";
                    string visRange = "?";
                    try
                    {
                        if (threat.Transform != null && tw.OwnRadar != null && tw.OwnRadar.Transform != null)
                        {
                            float dist = Vector3.Distance(threat.Position, tw.OwnRadar.Position);
                            float angle = Vector3.Angle(tw.OwnRadar.Position - threat.Position, threat.Forward);
                            bool inCone = angle < threat.Data.FieldOfView * 0.6f;
                            float range = threat.Data.EffectiveRange * threat.Data.Detectability * (inCone ? 2f : 0.5f);
                            distance = dist.ToString("F0");
                            visRange = $"{range:F0}(cone={inCone})";
                        }
                    }
                    catch { }
                    sb.Append($"| threat: invalid={threat.IsInvalid} active={threat.IsActive} ")
                      .Append($"locked={lockedName} matchesOwn={matchesOwn} dist={distance} visRange={visRange} ");
                }

                Log.Info(Tag, sb.ToString());
            }
            catch (Exception ex)
            {
                Log.Warning(Tag, $"[RWR-DBG] failed: {ex.Message}");
            }
        }

        private void ClearForcedLocalThreat(
            ulong lockerId,
            Radar radar,
            bool refreshThreatWarning)
        {
            if (_forcedLocalThreatTargets.TryGetValue(lockerId, out var target))
                RemoveForcedDetectedTarget(radar, target);

            _forcedLocalThreatTargets.Remove(lockerId);

            var localAircraft = FindLocalPlayerAircraft();
            if (localAircraft?.ThreatWarning != null && radar != null)
                localAircraft.ThreatWarning.Threats.Remove(radar);

            if (refreshThreatWarning)
                RefreshLocalThreatWarning();
        }

        private void ClearForcedLocalThreat(ulong lockerId, bool refreshThreatWarning)
        {
            _remoteRadars.TryGetValue(lockerId, out var radar);
            ClearForcedLocalThreat(lockerId, radar, refreshThreatWarning);
        }

        private static void AddForcedDetectedTarget(Radar radar, Target target)
        {
            if (radar == null || target == null)
                return;

            radar.DetectedTargets.Add(target);
            if (!Radar.RadarTracking.TryGetValue(target, out var trackingRadars))
            {
                trackingRadars = new HashSet<Radar>();
                Radar.RadarTracking[target] = trackingRadars;
            }
            trackingRadars.Add(radar);
        }

        private static void RemoveForcedDetectedTarget(Radar radar, Target target)
        {
            if (radar == null || target == null)
                return;

            radar.DetectedTargets.Remove(target);
            if (Radar.RadarTracking.TryGetValue(target, out var trackingRadars))
            {
                trackingRadars.Remove(radar);
                if (trackingRadars.Count == 0)
                    Radar.RadarTracking.Remove(target);
            }
        }

        private bool IsLocalTarget(Target target)
        {
            if (target == null || IsRemoteCloneTarget(target))
                return false;

            var localAircraft = FindLocalPlayerAircraft();
            return localAircraft != null
                && target.GetComponentInParent<UniAircraft>() == localAircraft;
        }

        private void RefreshLocalThreatWarning()
        {
            try
            {
                var localAircraft = FindLocalPlayerAircraft();
                if (localAircraft?.ThreatWarning == null)
                    return;

                localAircraft.ThreatWarning.IsActive = true;
                localAircraft.ThreatWarning.Refresh();
            }
            catch (Exception ex)
            {
                Log.Debug(Tag, $"Threat warning refresh failed: {ex.Message}");
            }
        }

        private bool IsRadarAlive(Radar radar)
        {
            if (radar == null) return false;
            try
            {
                var _ = radar.OwnTarget;
                return true;
            }
            catch (Exception)
            {
                Log.Debug(Tag, "Local radar reference stale, will re-acquire");
                return false;
            }
        }

        /// <summary>Resolve Target to a network target ID. Returns 0 if unknown.</summary>
        private ulong ResolveNetworkTargetId(Target target)
        {
            if (target == null) return 0;

            if (_campaignEntities != null
                && _session.GameMode == Core.MultiplayerGameMode.CampaignPvE
                && _campaignEntities.TryResolveEntityId(target, out uint campaignEntityId))
            {
                return NetworkTargetId.FromCampaignEntity(campaignEntityId);
            }

            foreach (var peerId in _remoteManager.GetAllPeerIds())
            {
                var peerTarget = GetPeerTarget(peerId);
                if (peerTarget != null && ReferenceEquals(peerTarget, target)) return peerId;
            }

            return 0;
        }

        /// <summary>Resolve network target ID to Target component (local, remote, or campaign entity).</summary>
        private Target ResolveTarget(ulong peerId)
        {
            if (NetworkTargetId.TryGetCampaignEntity(peerId, out uint entityId))
                return _campaignEntities?.GetTarget(entityId);

            if (peerId == _session.LocalPeerId)
            {
                return FindLocalPlayerTarget()
                    ?? _localRadar?.OwnTarget
                    ?? FindLocalRadar()?.OwnTarget;
            }

            return GetPeerTarget(peerId);
        }

        private static string FormatTargetLock(ulong targetId)
        {
            return NetworkTargetId.TryGetCampaignEntity(targetId, out uint entityId)
                ? $"Locked campaign entity {entityId}"
                : $"Locked peer {targetId}";
        }

        private Target FindLocalPlayerTarget()
        {
            var providedAircraft = FindLocalPlayerAircraft();
            if (providedAircraft != null)
            {
                var target = providedAircraft.GetComponentInChildren<Target>();
                if (target != null) return target;
            }

            return null;
        }

        private UniAircraft FindLocalPlayerAircraft()
        {
            if (_localAircraftCacheFrame == Time.frameCount)
            {
                // Unity fake-null guard: a destroy earlier in this same frame makes
                // the cached reference compare == null via the engine operator.
                return _cachedLocalAircraft != null ? _cachedLocalAircraft : null;
            }

            _localAircraftCacheFrame = Time.frameCount;
            _cachedLocalAircraft = ResolveLocalPlayerAircraft();
            return _cachedLocalAircraft;
        }

        private UniAircraft ResolveLocalPlayerAircraft()
        {
            // Cheap paths run every frame so a fresh spawn is picked up immediately.
            var providedAircraft = _localAircraftProvider?.Invoke();
            if (providedAircraft != null && !IsRemoteCloneTarget(providedAircraft.Target))
                return providedAircraft;

            if (UniAircraft.Player != null && !IsRemoteCloneTarget(UniAircraft.Player.Target))
                return UniAircraft.Player;

            // The spawn manager owns the local aircraft. Without one (briefing,
            // death, repair) a scene scan would adopt a campaign AI aircraft.
            if (_localAircraftProvider != null)
                return null;

            // Expensive scene scan runs at most once per cooldown window while it
            // keeps coming up empty (death / briefing windows).
            if (Time.time < _nextFallbackScanTime)
                return null;

            var allAircraft = UnityEngine.Object.FindObjectsByType<UniAircraft>(FindObjectsSortMode.None);
            foreach (var aircraft in allAircraft)
            {
                if (aircraft == null) continue;
                var target = aircraft.GetComponentInChildren<Target>();
                if (target != null && !IsRemoteCloneTarget(target))
                    return aircraft;
            }

            _nextFallbackScanTime = Time.time + FallbackScanCooldownSeconds;
            return null;
        }

        // ── Lobby Return & Dispose ────────────────────────────────────

        /// <summary>
        /// Clears all match-scoped remote radars, forced native RWR threats,
        /// pending locks and target caches when returning to the lobby so
        /// Match 1 locks/radars never bleed into Match 2 while keeping the
        /// session router subscription active.
        /// </summary>
        public void ResetForLobbyReturn()
        {
            if (_disposed) return;
            ClearActiveRadarState();
            Log.Info(Tag, "Reset radar state for lobby return");
        }

        private void ClearActiveRadarState()
        {
            // Remove forced local threats from native static Radar.RadarTracking
            // before clearing _remoteRadars so dead radars do not leak across matches/sessions.
            foreach (var kvp in _forcedLocalThreatTargets)
            {
                try
                {
                    if (_remoteRadars.TryGetValue(kvp.Key, out var threatRadar))
                        RemoveForcedDetectedTarget(threatRadar, kvp.Value);
                }
                catch (Exception ex)
                {
                    Log.Warning(Tag, $"Error clearing forced threat for peer {kvp.Key}: {ex.Message}");
                }
            }
            _forcedLocalThreatTargets.Clear();

            foreach (var kvp in _remoteRadars)
            {
                try
                {
                    kvp.Value.UnlockTarget();
                    kvp.Value.SetActive(false);
                }
                catch (Exception ex)
                {
                    Log.Warning(Tag, $"Error cleaning up radar for peer {kvp.Key}: {ex.Message}");
                }
            }
            _remoteRadars.Clear();
            _pendingLocks.Clear();
            _lockVersions.Clear();
            _noAircraftWarnState.Clear();

            _peerTargetCache.Clear();
            _peerTargetCacheFrame = -1;
            _cloneTargetCache.Clear();
            _cloneTargetCacheFrame = -1;
            _cachedLocalAircraft = null;
            _localAircraftCacheFrame = -1;
            _nextFallbackScanTime = 0f;
            ResetFallbackRadarWarnState();

            _localRadar = null;
            _lastLockedTarget = null;
            _lastLockedPeerId = 0;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;

            _router.Unregister(PacketType.RadarLock, HandleRadarLockRaw);
            ClearActiveRadarState();
            Log.Info(Tag, "Disposed");
        }
    }
}
